using System.Text.Json;
using System.Text.Json.Serialization;

namespace AutoClicker.Agent.Flows;

/// <summary>
/// Top-level flow definition — compatible with the existing recordings/flows/*.json format.
/// </summary>
public sealed class Flow
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("slug")]
    public string Slug { get; set; } = "";

    [JsonPropertyName("version")]
    public int Version { get; set; } = 1;

    [JsonPropertyName("saved_at")]
    public double SavedAt { get; set; }

    [JsonPropertyName("action_count")]
    public int ActionCount { get; set; }

    [JsonPropertyName("actions")]
    public List<FlowAction> Actions { get; set; } = [];

    [JsonPropertyName("generated_templates")]
    public List<string> GeneratedTemplates { get; set; } = [];

    [JsonPropertyName("teach_crop_config")]
    public CropConfig? TeachCropConfig { get; set; }

    /// <summary>Window title used during recording — used to auto-select capture target on replay.</summary>
    [JsonPropertyName("capture_window_title")]
    public string? CaptureWindowTitle { get; set; }

    /// <summary>Process name used during recording — fallback when title is empty.</summary>
    [JsonPropertyName("capture_process_name")]
    public string? CaptureProcessName { get; set; }

    // ── Serialisation ───────────────────────────────────────────────────────────

    public static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static Flow? FromJson(string json) =>
        JsonSerializer.Deserialize<Flow>(json, JsonOpts);

    public string ToJson() => JsonSerializer.Serialize(this, JsonOpts);
}

/// <summary>
/// A single step in a flow. All fields are nullable — only those relevant to the
/// action type are populated, matching the existing JSON format exactly.
/// </summary>
public sealed class FlowAction
{
    [JsonPropertyName("action")]
    public string Action { get; set; } = "";

    [JsonPropertyName("key")]
    public string? Key { get; set; }

    [JsonPropertyName("button")]
    public string? Button { get; set; }

    [JsonPropertyName("duration")]
    public double? Duration { get; set; }

    [JsonPropertyName("x")]
    public double? X { get; set; }

    [JsonPropertyName("y")]
    public double? Y { get; set; }

    [JsonPropertyName("dx")]
    public int? Dx { get; set; }

    // click_match / wait_for_match / break_if_match
    [JsonPropertyName("match")]
    public string? Match { get; set; }

    [JsonPropertyName("click_target")]
    public string? ClickTarget { get; set; }

    [JsonPropertyName("offset_x")]
    public double? OffsetX { get; set; }

    [JsonPropertyName("offset_y")]
    public double? OffsetY { get; set; }

    // Post-click verification
    [JsonPropertyName("post_match")]
    public string? PostMatch { get; set; }

    [JsonPropertyName("post_timeout")]
    public double? PostTimeout { get; set; }

    [JsonPropertyName("post_fallback")]
    public int? PostFallback { get; set; }

    // wait_for_match timeout
    [JsonPropertyName("timeout")]
    public double? Timeout { get; set; }

    // break_if_match negation
    [JsonPropertyName("negate")]
    public bool? Negate { get; set; }

    // log_ocr / break_if_ocr_match
    [JsonPropertyName("ocr_region")]
    public OcrRegion? OcrRegion { get; set; }

    [JsonPropertyName("ocr_pattern")]
    public string? OcrPattern { get; set; }

    [JsonPropertyName("ocr_label")]
    public string? OcrLabel { get; set; }

    public override string ToString() => Action switch
    {
        "keypress"       => $"keypress  '{Key}'  {Duration:F3}s",
        "key_down"       => $"key_down  '{Key}'",
        "key_up"         => $"key_up  '{Key}'",
        "wait"           => $"wait  {Duration:F2}s",
        "click"          => $"click  ({X:F3}, {Y:F3})  {Duration:F3}s",
        "click_match"    => $"click_match  [{Match}]  ({X:F3}, {Y:F3})",
        "wait_for_match" => $"wait_for  [{Match}]  timeout={Timeout ?? 30}s",
        "scroll"         => $"scroll  Δ{Dx}  ({X:F3}, {Y:F3})",
        "break_if_match"     => $"break_if  [{Match}]{(Negate == true ? " (neg)" : "")}",
        "log_ocr"            => $"log_ocr  [{OcrLabel ?? "?"}]  ({OcrRegion?.X:F2},{OcrRegion?.Y:F2} {OcrRegion?.W:F2}x{OcrRegion?.H:F2})",
        "break_if_ocr_match" => $"break_if_ocr  [{OcrPattern}]{(Negate == true ? " (neg)" : "")}",
        "gamepad_button"     => $"gamepad  '{Key}'  {Duration:F3}s",
        "gamepad_axis"   => $"axis  {Key}={X:F3}",
        _                => Action,
    };
}

/// <summary>Normalised [0.0–1.0] rectangle used to define an OCR region.</summary>
public sealed class OcrRegion
{
    [JsonPropertyName("x")]
    public double X { get; set; }

    [JsonPropertyName("y")]
    public double Y { get; set; }

    [JsonPropertyName("w")]
    public double W { get; set; }

    [JsonPropertyName("h")]
    public double H { get; set; }
}

/// <summary>Template crop configuration saved alongside a flow.</summary>
public sealed class CropConfig
{
    [JsonPropertyName("strategy")]
    public string Strategy { get; set; } = "manual_only";

    [JsonPropertyName("width_ratio")]
    public double WidthRatio { get; set; } = 0.14;

    [JsonPropertyName("height_ratio")]
    public double HeightRatio { get; set; } = 0.09;

    [JsonPropertyName("anchor_x")]
    public double AnchorX { get; set; } = 0.5;

    [JsonPropertyName("anchor_y")]
    public double AnchorY { get; set; } = 0.5;

    [JsonPropertyName("square_crop")]
    public bool SquareCrop { get; set; } = true;

    [JsonPropertyName("square_expand")]
    public double SquareExpand { get; set; } = 1.35;

    [JsonPropertyName("square_min_ratio")]
    public double SquareMinRatio { get; set; } = 0.12;

    [JsonPropertyName("click_target")]
    public string ClickTarget { get; set; } = "recorded_click";
}
