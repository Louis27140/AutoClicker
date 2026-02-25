namespace MHWilds.Agent.Config;

/// <summary>
/// All agent configuration loaded from environment variables (or .env fed via
/// the launch script).  Copy .env.example → .env and adjust before running.
/// </summary>
public sealed record AgentSettings
{
    // ── WebSocket ─────────────────────────────────────────────────────────────
    public string WsUrl              { get; init; } = Env("WS_URL",            "ws://127.0.0.1:8765");
    public double ReconnectDelaySec  { get; init; } = Dbl("RECONNECT_DELAY",   2.0);
    public int    ReconnectMaxTries  { get; init; } = Int("RECONNECT_MAX",      10);
    public int    SendTimeoutMs      { get; init; } = Int("SEND_TIMEOUT_MS",    5_000);

    // ── Capture ───────────────────────────────────────────────────────────────
    public int    MonitorIndex        { get; init; } = Int("MONITOR_INDEX",      0);
    public int    TargetFps           { get; init; } = Int("TARGET_FPS",         15);
    public int    JpegQuality         { get; init; } = Int("JPEG_QUALITY",       75);
    public int    MoveToClickDelayMs  { get; init; } = Int("MOVE_TO_CLICK_DELAY_MS", 25);

    /// <summary>
    /// Partial window title to capture (case-insensitive substring match).
    /// When set, WindowCapture is used instead of DxCapture (full monitor).
    /// Takes priority over <see cref="TargetProcessName"/> if both are set.
    /// Leave empty to capture the whole monitor.
    /// </summary>
    public string TargetWindowTitle   { get; init; } = Env("TARGET_WINDOW_TITLE",   "");

    /// <summary>
    /// Process name (without .exe) to capture.
    /// Used only when <see cref="TargetWindowTitle"/> is empty.
    /// </summary>
    public string TargetProcessName   { get; init; } = Env("TARGET_PROCESS_NAME",   "");

    // ── On-demand capture ─────────────────────────────────────────────────────
    /// <summary>
    /// Milliseconds to wait after the last pending action completes before
    /// capturing the next frame.  Gives the game UI time to settle.
    /// </summary>
    public int PostActionDelayMs { get; init; } = Int("POST_ACTION_DELAY_MS", 150);

    /// <summary>
    /// Fallback capture rate (frames/sec) when no action triggers a frame.
    /// Keeps the service responsive even when the game produces no input.
    /// </summary>
    public int HeartbeatFps      { get; init; } = Int("HEARTBEAT_FPS", 1);

    // ── Kill switch ───────────────────────────────────────────────────────────
    /// Virtual-key code of the kill key (decimal). Default 123 = F12.
    public int KillVKey      { get; init; } = Int("KILL_VKEY",  123);

    // ── Logging ───────────────────────────────────────────────────────────────
    public string LogLevel   { get; init; } = Env("LOG_LEVEL", "Information");

    // ── Helpers ───────────────────────────────────────────────────────────────
    private static string Env(string k, string d)   => Environment.GetEnvironmentVariable(k) ?? d;
    private static int    Int(string k, int d)       => int.TryParse(Env(k, ""), out var v) ? v : d;
    private static double Dbl(string k, double d)   => double.TryParse(Env(k, ""), out var v) ? v : d;
}
