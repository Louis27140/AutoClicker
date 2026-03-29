using System.Collections.Concurrent;
using OpenCvSharp;
using System.IO;
using System.Text.Json;

namespace AutoClicker.Agent.Detection;

/// <summary>
/// OpenCV template matching engine.
/// Loads PNG templates from directories and matches them against JPEG frames.
/// Thread safety: _templates is NOT thread-safe; _thresholds is ConcurrentDictionary
/// so threshold reads/writes from any thread are safe.
/// </summary>
public sealed class TemplateDetector : IDisposable
{
    private readonly Dictionary<string, Mat>             _templates  = new();
    private readonly ConcurrentDictionary<string, double> _thresholds = new();
    private const double DefaultThreshold = 0.80;

    private string? _thresholdsPath;

    // ── Template loading ────────────────────────────────────────────────────────

    /// <summary>Load all PNG files from a directory (top-level only).</summary>
    public void LoadDirectory(string directory)
    {
        if (!Directory.Exists(directory)) return;
        foreach (var file in Directory.GetFiles(directory, "*.png", SearchOption.TopDirectoryOnly))
            LoadTemplate(file);
    }

    /// <summary>Load (or reload) a single PNG into the cache.</summary>
    public void LoadTemplate(string filePath)
    {
        var name = Path.GetFileNameWithoutExtension(filePath);
        if (_templates.TryGetValue(name, out var old)) old.Dispose();

        var mat = Cv2.ImRead(filePath, ImreadModes.Color);
        if (mat.Empty()) return;
        _templates[name] = mat;

        // Extract per-file threshold from suffix: icon_t90.png → 0.90
        var tIdx = name.LastIndexOf("_t", StringComparison.OrdinalIgnoreCase);
        if (tIdx >= 0 && int.TryParse(name[(tIdx + 2)..], out var pct) && pct is > 0 and <= 100)
            _thresholds.TryAdd(name, pct / 100.0);
    }

    /// <summary>Remove all cached templates and free GPU/CPU memory.</summary>
    public void UnloadAll()
    {
        foreach (var mat in _templates.Values) mat.Dispose();
        _templates.Clear();
    }

    public void SetThreshold(string name, double value) =>
        _thresholds[name] = Math.Clamp(value, 0.0, 1.0);

    public double GetThreshold(string name) =>
        _thresholds.TryGetValue(name, out var t) ? t : DefaultThreshold;

    public IReadOnlyCollection<string> TemplateNames => _templates.Keys;

    // ── Detection (Mat overloads) ───────────────────────────────────────────────

    /// <summary>Detect a single named template; returns null if below threshold.</summary>
    public TemplateMatch? DetectOne(Mat frame, string name)
    {
        if (!_templates.TryGetValue(name, out var tmpl)) return null;
        if (tmpl.Width > frame.Width || tmpl.Height > frame.Height) return null;

        using var result = new Mat();
        Cv2.MatchTemplate(frame, tmpl, result, TemplateMatchModes.CCoeffNormed);
        result.MinMaxLoc(out _, out double maxVal, out _, out OpenCvSharp.Point maxLoc);

        if (maxVal < GetThreshold(name)) return null;

        return new TemplateMatch(
            name,
            (float)maxVal,
            (double)maxLoc.X / frame.Width,
            (double)maxLoc.Y / frame.Height,
            (double)tmpl.Width  / frame.Width,
            (double)tmpl.Height / frame.Height);
    }

    /// <summary>
    /// Like DetectOne but searches only within a crop region centred on
    /// (<paramref name="normCx"/>, <paramref name="normCy"/>) ± <paramref name="margin"/>
    /// (normalised, 0-1).  Falls back to full-frame search when the ROI is too
    /// small to fit the template.
    /// </summary>
    public TemplateMatch? DetectOneNear(Mat frame, string name,
                                        double normCx, double normCy,
                                        double margin = 0.20)
    {
        if (!_templates.TryGetValue(name, out var tmpl)) return null;

        int fw = frame.Width, fh = frame.Height;
        int marginPx = (int)(Math.Max(fw, fh) * margin);

        int rx = Math.Max(0, (int)(normCx * fw) - marginPx);
        int ry = Math.Max(0, (int)(normCy * fh) - marginPx);
        int rw = Math.Min(fw - rx, marginPx * 2 + tmpl.Width);
        int rh = Math.Min(fh - ry, marginPx * 2 + tmpl.Height);

        // ROI too small — fall back to full-frame
        if (rw < tmpl.Width || rh < tmpl.Height)
            return DetectOne(frame, name);

        using var roi    = new Mat(frame, new Rect(rx, ry, rw, rh));
        using var result = new Mat();
        Cv2.MatchTemplate(roi, tmpl, result, TemplateMatchModes.CCoeffNormed);
        result.MinMaxLoc(out _, out double maxVal, out _, out OpenCvSharp.Point maxLoc);

        if (maxVal < GetThreshold(name)) return null;

        // Offset back to full-frame normalised coordinates
        return new TemplateMatch(
            name,
            (float)maxVal,
            (double)(rx + maxLoc.X) / fw,
            (double)(ry + maxLoc.Y) / fh,
            (double)tmpl.Width  / fw,
            (double)tmpl.Height / fh);
    }

    /// <summary>Detect all loaded templates above threshold.</summary>
    public IReadOnlyList<TemplateMatch> DetectAll(Mat frame)
    {
        var results = new List<TemplateMatch>();
        foreach (var name in _templates.Keys)
        {
            var m = DetectOne(frame, name);
            if (m is not null) results.Add(m);
        }
        return results;
    }

    /// <summary>
    /// Returns raw match scores for ALL loaded templates, without threshold filtering.
    /// Used for the live-score monitor in the Templates tab.
    /// </summary>
    public IReadOnlyList<(string Name, float Score)> ScoreAllRaw(Mat frame)
    {
        var results = new List<(string, float)>(_templates.Count);
        foreach (var (name, tmpl) in _templates)
        {
            if (tmpl.Width > frame.Width || tmpl.Height > frame.Height) continue;
            using var result = new Mat();
            Cv2.MatchTemplate(frame, tmpl, result, TemplateMatchModes.CCoeffNormed);
            result.MinMaxLoc(out _, out double maxVal, out _, out OpenCvSharp.Point _);
            results.Add((name, (float)maxVal));
        }
        return results;
    }

    // ── Detection (JPEG byte[] overloads) ──────────────────────────────────────

    public TemplateMatch? DetectOne(byte[] jpeg, string name)
    {
        using var mat = Cv2.ImDecode(jpeg, ImreadModes.Color);
        return mat.Empty() ? null : DetectOne(mat, name);
    }

    public IReadOnlyList<TemplateMatch> DetectAll(byte[] jpeg)
    {
        using var mat = Cv2.ImDecode(jpeg, ImreadModes.Color);
        return mat.Empty() ? [] : DetectAll(mat);
    }

    // ── Threshold persistence ───────────────────────────────────────────────────

    public void LoadThresholds(string jsonPath)
    {
        _thresholdsPath = jsonPath;
        if (!File.Exists(jsonPath)) return;
        try
        {
            var dict = JsonSerializer.Deserialize<Dictionary<string, double>>(File.ReadAllText(jsonPath));
            if (dict is null) return;
            foreach (var (k, v) in dict) _thresholds[k] = v;
        }
        catch { /* ignore malformed file */ }
    }

    public void SaveThresholds()
    {
        if (_thresholdsPath is null) return;
        try
        {
            var dir = Path.GetDirectoryName(_thresholdsPath);
            if (!string.IsNullOrWhiteSpace(dir))
                Directory.CreateDirectory(dir);

            var snapshot = _thresholds
                .OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(kv => kv.Key, kv => kv.Value);

            File.WriteAllText(_thresholdsPath,
                JsonSerializer.Serialize(snapshot, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { /* ignore write errors */ }
    }

    public void Dispose()
    {
        foreach (var mat in _templates.Values) mat.Dispose();
        _templates.Clear();
    }
}
