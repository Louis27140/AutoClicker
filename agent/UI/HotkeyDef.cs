using System.Text.Json;
using System.Text.Json.Serialization;
using System.IO;

namespace AutoClicker.Agent.UI;

public sealed class HotkeyDef
{
    [JsonPropertyName("key_code")]      public int     KeyCode      { get; set; } = 112; // F1
    [JsonPropertyName("action")]        public string  Action       { get; set; } = "stop_all";
    [JsonPropertyName("pipeline_slug")] public string? PipelineSlug { get; set; }
    [JsonPropertyName("loop")]          public bool    Loop         { get; set; } = true;

    [JsonIgnore]
    public string KeyName => KeyNames.TryGetValue(KeyCode, out var n) ? n : $"VK{KeyCode}";

    [JsonIgnore]
    public string ActionLabel => Action switch
    {
        "start_pipeline" => $"Start '{PipelineSlug}'" + (Loop ? " (loop)" : ""),
        "stop_flow"      => "Stop flow",
        "stop_pipeline"  => "Stop pipeline",
        "stop_all"       => "Stop all",
        _                => Action,
    };

    public override string ToString() => $"{KeyName,-5}  →  {ActionLabel}";

    // ── Persistence ───────────────────────────────────────────────────────────────

    private static readonly JsonSerializerOptions JsonOpts =
        new() { WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    public static List<HotkeyDef> Load(string path)
    {
        if (!File.Exists(path)) return [];
        try { return JsonSerializer.Deserialize<List<HotkeyDef>>(File.ReadAllText(path), JsonOpts) ?? []; }
        catch { return []; }
    }

    public static void Save(IEnumerable<HotkeyDef> hotkeys, string path)
    {
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(path, JsonSerializer.Serialize(hotkeys.ToList(), JsonOpts));
        }
        catch { /* ignore write errors */ }
    }

    // ── Key name map (common VK codes) ────────────────────────────────────────────

    public static readonly IReadOnlyDictionary<int, string> KeyNames =
        new Dictionary<int, string>
        {
            [112] = "F1",  [113] = "F2",  [114] = "F3",  [115] = "F4",
            [116] = "F5",  [117] = "F6",  [118] = "F7",  [119] = "F8",
            [120] = "F9",  [121] = "F10", [122] = "F11",
            // F12 (123) intentionally omitted — reserved for kill switch
            [36]  = "Home", [35] = "End",
            [45]  = "Ins",  [46] = "Del",
        };

    public static readonly IReadOnlyList<string> ActionNames =
        ["start_pipeline", "stop_all", "stop_pipeline", "stop_flow"];
}
