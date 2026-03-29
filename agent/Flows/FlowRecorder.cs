using AutoClicker.Agent.Protocol;
using OpenCvSharp;
using System.IO;
using System.Text.RegularExpressions;

namespace AutoClicker.Agent.Flows;

/// <summary>
/// Records teach-mode user inputs into a Flow and crops PNG template images
/// from the latest captured frame around each click position.
/// </summary>
public sealed class FlowRecorder
{
    private readonly string _flowsDir;
    private readonly double _defaultPostTimeoutSeconds;
    private readonly int    _defaultPostFallbackSteps;
    private readonly bool   _insertAutoWaits;
    private readonly double _minAutoWaitSeconds;

    // Active recording state
    private readonly List<FlowAction> _actions = [];
    private readonly List<string>     _generatedTemplates = [];
    private string _name  = "";
    private string _slug  = "";
    private int    _templateIndex;
    private double? _lastActionEndTimestamp;
    private string? _captureWindowTitle;
    private string? _captureProcessName;

    // Latest JPEG frame kept for template cropping on clicks
    private byte[]? _latestJpeg;

    public bool IsRecording { get; private set; }
    public int  ActionCount  => _actions.Count;

    // Crop configuration (mutable from UI)
    public double CropWidthRatio  { get; set; } = 0.14;
    public double CropHeightRatio { get; set; } = 0.09;
    public bool   SquareCrop      { get; set; } = true;
    public double SquareExpand    { get; set; } = 1.35;
    public double SquareMinRatio  { get; set; } = 0.12;

    public FlowRecorder(
        string flowsDir,
        double defaultPostTimeoutSeconds = 5.0,
        int defaultPostFallbackSteps = 1,
        bool insertAutoWaits = true,
        double minAutoWaitSeconds = 0.08)
    {
        _flowsDir                   = flowsDir;
        _defaultPostTimeoutSeconds  = Math.Max(0.1, defaultPostTimeoutSeconds);
        _defaultPostFallbackSteps   = Math.Max(0, defaultPostFallbackSteps);
        _insertAutoWaits            = insertAutoWaits;
        _minAutoWaitSeconds         = Math.Max(0.0, minAutoWaitSeconds);
    }

    // ── Capture loop feeds this ─────────────────────────────────────────────────

    public void UpdateLatestFrame(byte[] jpeg) => _latestJpeg = jpeg;

    // ── Lifecycle ───────────────────────────────────────────────────────────────

    public void StartRecording(string name,
                               string? captureWindowTitle = null,
                               string? captureProcessName = null)
    {
        _name  = name.Trim();
        _slug  = Slugify(_name);
        _captureWindowTitle = captureWindowTitle;
        _captureProcessName = captureProcessName;
        _actions.Clear();
        _generatedTemplates.Clear();
        _templateIndex = 0;
        _lastActionEndTimestamp = null;
        IsRecording    = true;

        // Create template sub-folder for this flow up-front
        Directory.CreateDirectory(Path.Combine(_flowsDir, _slug));
    }

    /// <summary>Finalise recording, save JSON + templates, return the Flow.</summary>
    public Flow StopRecording()
    {
        IsRecording = false;
        BackfillPostMatches();

        var flow = new Flow
        {
            Name       = _name,
            Slug       = _slug,
            Version    = 1,
            SavedAt    = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
            ActionCount = _actions.Count,
            Actions    = _actions.ToList(),
            GeneratedTemplates = _generatedTemplates.ToList(),
            CaptureWindowTitle = _captureWindowTitle,
            CaptureProcessName = _captureProcessName,
            TeachCropConfig = new CropConfig
            {
                Strategy       = "manual_only",
                WidthRatio     = CropWidthRatio,
                HeightRatio    = CropHeightRatio,
                AnchorX        = 0.5,
                AnchorY        = 0.5,
                SquareCrop     = SquareCrop,
                SquareExpand   = SquareExpand,
                SquareMinRatio = SquareMinRatio,
                ClickTarget    = "recorded_click",
            },
        };

        SaveFlow(flow);
        return flow;
    }

    // ── Input event handling ────────────────────────────────────────────────────

    public void RecordEvent(UserInputEvent evt)
    {
        if (!IsRecording) return;

        switch (evt.Action)
        {
            case "keypress":
                InsertWaitBeforeEvent(evt);
                _actions.Add(new FlowAction
                {
                    Action   = "keypress",
                    Key      = evt.Key,
                    Duration = Round3(evt.Duration),
                });
                MarkEventEnd(evt);
                break;

            case "key_down":
                InsertWaitBeforeEvent(evt);
                _actions.Add(new FlowAction { Action = "key_down", Key = evt.Key });
                MarkEventEnd(evt);
                break;

            case "key_up":
                InsertWaitBeforeEvent(evt);
                _actions.Add(new FlowAction { Action = "key_up", Key = evt.Key });
                MarkEventEnd(evt);
                break;

            case "click":
            {
                InsertWaitBeforeEvent(evt);
                var tplName = $"{_slug}_{_templateIndex:D3}";
                bool cropped = TryCropTemplate(evt.X, evt.Y, tplName);

                _actions.Add(new FlowAction
                {
                    Action      = cropped ? "click_match" : "click",
                    Match       = cropped ? tplName : null,
                    Button      = evt.Button is "left" or "" ? null : evt.Button,
                    Duration    = Round3(evt.Duration),
                    ClickTarget = cropped ? "recorded_click" : null,
                    X           = Round4(evt.X),
                    Y           = Round4(evt.Y),
                    OffsetX     = cropped ? 0.5 : null,
                    OffsetY     = cropped ? 0.5 : null,
                });

                if (cropped)
                {
                    _generatedTemplates.Add(tplName);
                    _templateIndex++;
                }
                MarkEventEnd(evt);
                break;
            }

            case "scroll":
                InsertWaitBeforeEvent(evt);
                _actions.Add(new FlowAction
                {
                    Action = "scroll",
                    X      = Round4(evt.X),
                    Y      = Round4(evt.Y),
                    Dx     = evt.Dx,
                });
                MarkEventEnd(evt);
                break;

            case "gamepad_button":
                InsertWaitBeforeEvent(evt);
                _actions.Add(new FlowAction
                {
                    Action   = "gamepad_button",
                    Key      = evt.Key,
                    Duration = Round3(evt.Duration),
                });
                MarkEventEnd(evt);
                break;

            case "gamepad_button_down":
                InsertWaitBeforeEvent(evt);
                _actions.Add(new FlowAction { Action = "gamepad_button_down", Key = evt.Key });
                MarkEventEnd(evt);
                break;

            case "gamepad_button_up":
                InsertWaitBeforeEvent(evt);
                _actions.Add(new FlowAction { Action = "gamepad_button_up", Key = evt.Key });
                MarkEventEnd(evt);
                break;

            case "gamepad_axis":
                InsertWaitBeforeEvent(evt);
                _actions.Add(new FlowAction
                {
                    Action = "gamepad_axis",
                    Key    = evt.Key,
                    X      = Round3(evt.X),
                });
                MarkEventEnd(evt);
                break;
        }
    }

    // ── Template cropping ───────────────────────────────────────────────────────

    private bool TryCropTemplate(double normX, double normY, string templateName)
    {
        if (_latestJpeg is null) return false;

        try
        {
            using var mat = Cv2.ImDecode(_latestJpeg, ImreadModes.Color);
            if (mat.Empty()) return false;

            int fw = mat.Width;
            int fh = mat.Height;

            double cropW = fw * CropWidthRatio;
            double cropH = fh * CropHeightRatio;

            if (SquareCrop)
            {
                double side = Math.Max(cropW, cropH) * SquareExpand;
                double minSide = Math.Max(fw, fh) * SquareMinRatio;
                side   = Math.Max(side, minSide);
                cropW  = cropH = side;
            }

            int x = (int)(normX * fw - cropW * 0.5);
            int y = (int)(normY * fh - cropH * 0.5);
            int w = (int)cropW;
            int h = (int)cropH;

            x = Math.Clamp(x, 0, Math.Max(0, fw - w));
            y = Math.Clamp(y, 0, Math.Max(0, fh - h));
            w = Math.Min(w, fw - x);
            h = Math.Min(h, fh - y);
            if (w <= 0 || h <= 0) return false;

            using var crop = mat[new Rect(x, y, w, h)];
            var path = Path.Combine(_flowsDir, _slug, $"{templateName}.png");
            Cv2.ImWrite(path, crop);
            return true;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[FlowRecorder] Crop failed: {ex.Message}");
            return false;
        }
    }

    // ── Post-match backfill ─────────────────────────────────────────────────────

    /// <summary>
    /// For each click_match action, set post_match to the template name of the
    /// next click_match. This creates a verification chain that confirms each
    /// click worked before the next step begins.
    /// </summary>
    private void BackfillPostMatches()
    {
        for (int i = 0; i < _actions.Count - 1; i++)
        {
            if (_actions[i].Action != "click_match") continue;
            for (int j = i + 1; j < _actions.Count; j++)
            {
                if (_actions[j].Action != "click_match") continue;
                _actions[i].PostMatch    = _actions[j].Match;
                _actions[i].PostTimeout  = _defaultPostTimeoutSeconds;
                _actions[i].PostFallback = _defaultPostFallbackSteps;
                break;
            }
        }
    }

    // ── Persistence ─────────────────────────────────────────────────────────────

    public void SaveFlow(Flow flow)
    {
        Directory.CreateDirectory(_flowsDir);
        File.WriteAllText(Path.Combine(_flowsDir, $"{flow.Slug}.json"), flow.ToJson());
    }

    public IReadOnlyList<FlowInfo> ListFlows()
    {
        if (!Directory.Exists(_flowsDir)) return [];
        return Directory
            .GetFiles(_flowsDir, "*.json")
            .Select(p =>
            {
                try
                {
                    var flow = Flow.FromJson(File.ReadAllText(p));
                    return flow is null ? null : new FlowInfo(flow.Name, flow.Slug, flow.ActionCount, p);
                }
                catch { return null; }
            })
            .Where(x => x is not null)
            .Select(x => x!)
            .OrderBy(x => x.Name)
            .ToList();
    }

    public Flow? LoadFlow(string slug)
    {
        var path = Path.Combine(_flowsDir, $"{slug}.json");
        if (!File.Exists(path)) return null;
        try { return Flow.FromJson(File.ReadAllText(path)); }
        catch { return null; }
    }

    public void DeleteFlow(string slug)
    {
        var jsonPath = Path.Combine(_flowsDir, $"{slug}.json");
        if (File.Exists(jsonPath)) File.Delete(jsonPath);

        var dir = Path.Combine(_flowsDir, slug);
        if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
    }

    // ── Helpers ─────────────────────────────────────────────────────────────────

    private static string Slugify(string name) =>
        Regex.Replace(name.ToLowerInvariant().Trim(), @"[^a-z0-9]+", "_").Trim('_');

    private void InsertWaitBeforeEvent(UserInputEvent evt)
    {
        if (!_insertAutoWaits)
            return;

        double eventStart = evt.Timestamp - EventDurationForGap(evt);
        if (_lastActionEndTimestamp is not double prevEnd)
            return;

        double gap = eventStart - prevEnd;
        if (gap < _minAutoWaitSeconds)
            return;

        _actions.Add(new FlowAction
        {
            Action = "wait",
            Duration = Round3(gap),
        });
    }

    private void MarkEventEnd(UserInputEvent evt)
    {
        double eventEnd = evt.Timestamp;
        if (_lastActionEndTimestamp is null || eventEnd > _lastActionEndTimestamp.Value)
            _lastActionEndTimestamp = eventEnd;
    }

    private static double EventDurationForGap(UserInputEvent evt)
    {
        return evt.Action switch
        {
            "keypress" or "click" or "gamepad_button" =>
                Math.Max(0.0, evt.Duration),
            _ => 0.0,
        };
    }

    private static double Round3(double v) => Math.Round(v, 3);
    private static double Round4(double v) => Math.Round(v, 4);
}

/// <summary>Summary info about a saved flow (shown in the UI list).</summary>
public sealed record FlowInfo(string Name, string Slug, int ActionCount, string FilePath)
{
    public override string ToString() => Name;
}
