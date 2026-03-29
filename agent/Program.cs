using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using AutoClicker.Agent.UI;

static class Program
{
    [STAThread]
    static void Main()
    {
        using var mutex = new Mutex(initiallyOwned: true,
                                    name: "AutoClicker.Agent.SingleInstance",
                                    out bool createdNew);
        if (!createdNew)
        {
            System.Windows.MessageBox.Show(
                "AutoClicker Agent is already running.",
                "Already running",
                System.Windows.MessageBoxButton.OK,
                System.Windows.MessageBoxImage.Information);
            return;
        }

        EnableHighDpiMode();

        // Load .env file next to the executable before anything reads env vars.
        LoadDotEnv(".env");

        var app = new System.Windows.Application();
        app.Run(new AgentWindow());
    }

    // ── Minimal .env loader ────────────────────────────────────────────────────
    static void LoadDotEnv(string path)
    {
        if (!File.Exists(path)) return;
        foreach (var line in File.ReadAllLines(path))
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith('#') || !trimmed.Contains('=')) continue;
            var idx = trimmed.IndexOf('=');
            var key = trimmed[..idx].Trim();
            var val = trimmed[(idx + 1)..].Trim().Trim('"');
            if (!string.IsNullOrEmpty(key))
                Environment.SetEnvironmentVariable(key, val);
        }
    }

    static void EnableHighDpiMode()
    {
        // Must run before any UI is created.
        // PER_MONITOR_AWARE_V2 gives consistent physical-pixel coordinates
        // across capture APIs and input APIs on high-DPI displays.
        if (SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2))
            return;

        // Fallback for older Windows versions.
        SetProcessDPIAware();
    }

    private static readonly nint DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2 = new(-4);

    [DllImport("user32.dll")]
    private static extern bool SetProcessDpiAwarenessContext(nint value);

    [DllImport("user32.dll")]
    private static extern bool SetProcessDPIAware();
}
