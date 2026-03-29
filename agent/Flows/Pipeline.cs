using System.Text.Json.Serialization;

namespace AutoClicker.Agent.Flows;

/// <summary>One entry in a pipeline — a flow to run N times.</summary>
public sealed class PipelineStep
{
    [JsonPropertyName("flow_slug")] public string FlowSlug { get; set; } = "";
    [JsonPropertyName("flow_name")] public string FlowName { get; set; } = "";
    [JsonPropertyName("repeat")]    public int    Repeat   { get; set; } = 1;

    public override string ToString() => $"{FlowName}  ×{Repeat}";
}

/// <summary>Summary record for listing saved pipelines in the UI.</summary>
public sealed record PipelineInfo(string Name, string Slug, string FilePath)
{
    public override string ToString() => Name;
}
