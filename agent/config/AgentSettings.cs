namespace AutoClicker.Agent.Config;

/// <summary>
/// All agent configuration loaded from environment variables (or .env file).
/// Copy .env.example to .env and adjust before running.
/// </summary>
public sealed record AgentSettings
{
    // Capture
    public int MonitorIndex       { get; init; } = Int("MONITOR_INDEX", 0);
    public int TargetFps          { get; init; } = Int("TARGET_FPS", 30);
    public int JpegQuality        { get; init; } = Int("JPEG_QUALITY", 75);
    public int MoveToClickDelayMs { get; init; } = Int("MOVE_TO_CLICK_DELAY_MS", 25);
    public int MinClickHoldMs     { get; init; } = Int("MIN_CLICK_HOLD_MS", 50);
    public int MinKeyHoldMs       { get; init; } = Int("MIN_KEY_HOLD_MS", 50);
    public int InputOffsetXPx     { get; init; } = Int("INPUT_OFFSET_X_PX", 0);
    public int InputOffsetYPx     { get; init; } = Int("INPUT_OFFSET_Y_PX", 0);

    /// <summary>Partial window title (case-insensitive substring). Prefers this over ProcessName.</summary>
    public string TargetWindowTitle { get; init; } = Env("TARGET_WINDOW_TITLE", "");
    /// <summary>Process name (without .exe) to target when title is empty.</summary>
    public string TargetProcessName { get; init; } = Env("TARGET_PROCESS_NAME", "");

    // Idle heartbeat
    /// <summary>Capture FPS when no flow is running (keeps kill-switch polling alive).</summary>
    public int HeartbeatFps { get; init; } = Int("HEARTBEAT_FPS", 1);

    // Kill switch
    /// <summary>Virtual-key code of the emergency stop key. Default 123 = F12.</summary>
    public int KillVKey { get; init; } = Int("KILL_VKEY", 123);

    // Paths
    /// <summary>Directory where flow JSON files are stored.</summary>
    public string FlowsDir { get; init; } = Env("FLOWS_DIR", "recordings/flows");
    /// <summary>Directory for global (non-flow-specific) template PNGs.</summary>
    public string TemplatesDir   { get; init; } = Env("TEMPLATES_DIR",   "templates");
    /// <summary>Directory where saved pipeline JSON files are stored.</summary>
    public string PipelinesDir   { get; init; } = Env("PIPELINES_DIR",   "recordings/pipelines");

    // Post-click verification fallback defaults
    /// <summary>Default delay used by click_match post verification before fallback.</summary>
    public double PostVerifyTimeoutSeconds { get; init; } = Double("POST_VERIFY_TIMEOUT_SECONDS", 5.0);
    /// <summary>Default number of steps to rewind when post verification fails.</summary>
    public int PostVerifyFallbackSteps { get; init; } = Int("POST_VERIFY_FALLBACK_STEPS", 1);

    // Teaching / recording
    /// <summary>Insert automatic wait actions between recorded inputs.</summary>
    public bool TeachInsertWaits { get; init; } = Bool("TEACH_INSERT_WAITS", true);
    /// <summary>Minimum non-action gap (seconds) before a wait action is inserted.</summary>
    public double TeachMinWaitSeconds { get; init; } = Double("TEACH_MIN_WAIT_SECONDS", 0.08);

    // Helpers
    private static string Env(string k, string d) => Environment.GetEnvironmentVariable(k) ?? d;

    private static int Int(string k, int d) =>
        int.TryParse(Env(k, ""), out var v) ? v : d;

    private static double Double(string k, double d) =>
        double.TryParse(
            Env(k, ""),
            System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture,
            out var v) ? v : d;

    private static bool Bool(string k, bool d) =>
        bool.TryParse(Env(k, ""), out var v) ? v : d;
}
