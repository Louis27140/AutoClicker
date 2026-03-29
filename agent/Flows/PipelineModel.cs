using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace AutoClicker.Agent.Flows;

/// <summary>
/// A saved pipeline — an ordered sequence of flow steps with optional loop and
/// target-window hints, persisted as JSON in the pipelines directory.
/// </summary>
public sealed class PipelineModel
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    [JsonPropertyName("name")]     public string Name    { get; set; } = "";
    [JsonPropertyName("slug")]     public string Slug    { get; set; } = "";
    [JsonPropertyName("version")]  public int    Version { get; set; } = 1;
    [JsonPropertyName("saved_at")] public double SavedAt { get; set; }
    [JsonPropertyName("loop")]     public bool   Loop    { get; set; }
    [JsonPropertyName("steps")]    public List<PipelineStep> Steps { get; set; } = [];

    /// <summary>Window title hint — used to auto-select the capture target on load.</summary>
    [JsonPropertyName("capture_window_title")]
    public string? CaptureWindowTitle { get; set; }

    /// <summary>Process name hint — fallback when title is empty.</summary>
    [JsonPropertyName("capture_process_name")]
    public string? CaptureProcessName { get; set; }

    public string ToJson() => JsonSerializer.Serialize(this, JsonOpts);

    public static PipelineModel? FromJson(string json) =>
        JsonSerializer.Deserialize<PipelineModel>(json, JsonOpts);

    // ── Static store helpers ────────────────────────────────────────────────────

    public static void Save(PipelineModel model, string pipelinesDir)
    {
        Directory.CreateDirectory(pipelinesDir);
        File.WriteAllText(Path.Combine(pipelinesDir, $"{model.Slug}.json"), model.ToJson());
    }

    public static PipelineModel? Load(string slug, string pipelinesDir)
    {
        var path = Path.Combine(pipelinesDir, $"{slug}.json");
        if (!File.Exists(path)) return null;
        try { return FromJson(File.ReadAllText(path)); }
        catch { return null; }
    }

    public static IReadOnlyList<PipelineInfo> List(string pipelinesDir)
    {
        if (!Directory.Exists(pipelinesDir)) return [];
        return Directory
            .GetFiles(pipelinesDir, "*.json")
            .Select(p =>
            {
                try
                {
                    var m = FromJson(File.ReadAllText(p));
                    return m is null ? null : new PipelineInfo(m.Name, m.Slug, p);
                }
                catch { return null; }
            })
            .Where(x => x is not null)
            .Select(x => x!)
            .OrderBy(x => x.Name)
            .ToList();
    }

    public static string Slugify(string name) =>
        Regex.Replace(name.ToLowerInvariant().Trim(), @"[^a-z0-9]+", "_").Trim('_');
}
