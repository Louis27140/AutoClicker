using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace AutoClicker.Agent.Input;

/// <summary>
/// Blocks automation when the configured target window is not the foreground window.
/// Uses the same selection priority as WindowCapture: title first, then process name.
/// </summary>
public sealed class ForegroundWindowGuard
{
    private readonly string _targetTitle;
    private readonly string _targetProcess;
    private long _lastLogTickMs;

    public ForegroundWindowGuard(string targetWindowTitle, string targetProcessName)
    {
        _targetTitle = (targetWindowTitle ?? "").Trim();
        _targetProcess = (targetProcessName ?? "").Trim();
    }

    public bool IsEnabled => !string.IsNullOrEmpty(_targetTitle) || !string.IsNullOrEmpty(_targetProcess);

    public bool IsTargetForeground()
    {
        if (!IsEnabled)
            return true;

        var hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero)
            return false;

        // Match WindowCapture priority: title > process name.
        if (!string.IsNullOrEmpty(_targetTitle))
            return ForegroundTitleContains(hwnd, _targetTitle);

        return ForegroundProcessMatches(hwnd, _targetProcess);
    }

    public void LogBlocked(string reason)
    {
        var now = Environment.TickCount64;
        if (now - _lastLogTickMs < 1000)
            return;
        _lastLogTickMs = now;
        Console.WriteLine($"[Safety] Automation blocked: target window not foreground ({reason}).");
    }

    private static bool ForegroundTitleContains(IntPtr hwnd, string partialTitle)
    {
        int len = GetWindowTextLength(hwnd);
        if (len <= 0)
            return false;

        var sb = new StringBuilder(len + 1);
        _ = GetWindowText(hwnd, sb, sb.Capacity);
        return sb.ToString().Contains(partialTitle, StringComparison.OrdinalIgnoreCase);
    }

    private static bool ForegroundProcessMatches(IntPtr hwnd, string processName)
    {
        _ = GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == 0)
            return false;

        try
        {
            using var p = Process.GetProcessById((int)pid);
            return string.Equals(p.ProcessName, processName, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern int GetWindowTextLength(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
}
