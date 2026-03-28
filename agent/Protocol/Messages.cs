namespace AutoClicker.Agent.Protocol;

/// <summary>
/// A single user input event captured by InputPollingRecorder during teach mode.
/// </summary>
public sealed record UserInputEvent
{
    public string Type      { get; init; } = "user_input";
    public string Action    { get; init; } = "noop";
    public double X         { get; init; }
    public double Y         { get; init; }
    public string Button    { get; init; } = "left";
    public string Key       { get; init; } = "";
    public double Duration  { get; init; } = 0.05;
    public int    Dx        { get; init; }
    public double Timestamp { get; init; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
}
