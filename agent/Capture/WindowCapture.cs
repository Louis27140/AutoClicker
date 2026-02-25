using System.Diagnostics;
using System.Runtime.InteropServices;

namespace MHWilds.Agent.Capture;

/// <summary>
/// Captures a specific application window by cropping the DXGI full-monitor
/// frame to the window's current bounds (via DwmGetWindowAttribute).
///
/// The window can be identified by a partial title match or by process name.
/// The DXGI monitor used for underlying capture defaults to 0 (primary) and can
/// be overridden via <see cref="monitorIndex"/> when the target runs on a
/// secondary display.
///
/// Usage:
///   using var cap = WindowCapture.FromTitle("Monster Hunter Wilds");
///   if (cap.TryCapture()) { var jpeg = cap.GetLatestJpeg(75); }
/// </summary>
public sealed class WindowCapture : ICapture
{
    private readonly DxCapture _dx;
    private readonly IntPtr    _hwnd;

    private byte[]? _bgraBuffer;   // cropped BGRA — reallocated if window resizes

    // Current window dimensions and position (refreshed each frame)
    public int Width      { get; private set; }
    public int Height     { get; private set; }
    /// <summary>Window left edge in virtual-desktop pixels (updated each <see cref="TryCapture"/>).</summary>
    public int ScreenLeft { get; private set; }
    /// <summary>Window top edge in virtual-desktop pixels (updated each <see cref="TryCapture"/>).</summary>
    public int ScreenTop  { get; private set; }

    // Monitor origin in virtual-screen coords (constant after construction)
    private readonly int _monLeft;
    private readonly int _monTop;

    // ── Factory methods ────────────────────────────────────────────────────────

    /// <summary>Find a visible window whose title contains <paramref name="partialTitle"/>.</summary>
    public static WindowCapture FromTitle(string partialTitle, int monitorIndex = 0)
    {
        var hwnd = FindWindowByTitle(partialTitle)
            ?? throw new InvalidOperationException(
                $"No visible window found with title containing \"{partialTitle}\".");
        return new WindowCapture(hwnd, monitorIndex);
    }

    /// <summary>Find the main window of the first running process named <paramref name="processName"/>.</summary>
    public static WindowCapture FromProcess(string processName, int monitorIndex = 0)
    {
        var procs = Process.GetProcessesByName(processName);
        if (procs.Length == 0)
            throw new InvalidOperationException($"No running process named \"{processName}\".");
        var hwnd = procs[0].MainWindowHandle;
        if (hwnd == IntPtr.Zero)
            throw new InvalidOperationException(
                $"Process \"{processName}\" has no main window handle.");
        return new WindowCapture(hwnd, monitorIndex);
    }

    // ── Construction ───────────────────────────────────────────────────────────

    private WindowCapture(IntPtr hwnd, int monitorIndex)
    {
        _hwnd = hwnd;
        _dx   = new DxCapture(monitorIndex);

        // Get monitor origin (virtual screen coords) to convert window bounds.
        var hmon = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
        var mi   = new MONITORINFO { cbSize = (uint)Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfo(hmon, ref mi))
            throw new InvalidOperationException("GetMonitorInfo failed.");

        _monLeft = mi.rcMonitor.Left;
        _monTop  = mi.rcMonitor.Top;

        // Initialize Width/Height from the current window rect.
        RefreshWindowBounds(out _, out _, out _, out _);
    }

    // ── ICapture ───────────────────────────────────────────────────────────────

    /// <summary>
    /// Capture the full monitor, then crop to the current window bounds.
    /// Returns <c>true</c> when a new frame is available.
    /// </summary>
    public bool TryCapture(int timeoutMs = 50)
    {
        if (!_dx.TryCapture(timeoutMs)) return false;

        var fullBgra = _dx.GetLatestBgra();
        if (fullBgra is null) return false;

        // Re-read window bounds each frame so we follow window moves/resizes.
        RefreshWindowBounds(out int relX, out int relY, out int winW, out int winH);

        // Clamp to monitor surface so we never read out-of-bounds.
        int maxX = Math.Min(relX + winW, _dx.Width);
        int maxY = Math.Min(relY + winH, _dx.Height);
        int safeW = Math.Max(0, maxX - Math.Max(0, relX));
        int safeH = Math.Max(0, maxY - Math.Max(0, relY));
        int safeX = Math.Max(0, relX);
        int safeY = Math.Max(0, relY);

        if (safeW <= 0 || safeH <= 0) return false;

        int fullStride = _dx.Width  * 4;
        int winStride  = safeW      * 4;

        if (_bgraBuffer is null || _bgraBuffer.Length != winStride * safeH)
            _bgraBuffer = new byte[winStride * safeH];

        for (int row = 0; row < safeH; row++)
        {
            int srcOffset = (safeY + row) * fullStride + safeX * 4;
            int dstOffset = row * winStride;
            Buffer.BlockCopy(fullBgra, srcOffset, _bgraBuffer, dstOffset, winStride);
        }

        Width  = safeW;
        Height = safeH;
        return true;
    }

    public byte[]? GetLatestJpeg(int quality = 75)
    {
        if (_bgraBuffer is null || Width <= 0 || Height <= 0) return null;
        return DxCapture.BgraToJpeg(_bgraBuffer, Width, Height, quality);
    }

    public byte[]? GetLatestBgra() => _bgraBuffer;

    // ── Helpers ────────────────────────────────────────────────────────────────

    /// <summary>
    /// Reads the accurate window rect (DWM, no shadow) and converts it to
    /// coordinates relative to the monitor's top-left corner.
    /// Also updates <see cref="Width"/> and <see cref="Height"/>.
    /// </summary>
    private void RefreshWindowBounds(out int relX, out int relY, out int w, out int h)
    {
        // DWMWA_EXTENDED_FRAME_BOUNDS (9) gives the rect without the invisible
        // DWM shadow padding that GetWindowRect includes.
        var rect = new RECT();
        DwmGetWindowAttribute(_hwnd, DWMWA_EXTENDED_FRAME_BOUNDS,
                              ref rect, Marshal.SizeOf<RECT>());

        relX = rect.Left - _monLeft;
        relY = rect.Top  - _monTop;
        w    = rect.Right  - rect.Left;
        h    = rect.Bottom - rect.Top;

        Width      = w;
        Height     = h;
        ScreenLeft = rect.Left;   // absolute virtual-desktop coords
        ScreenTop  = rect.Top;
    }

    private static IntPtr? FindWindowByTitle(string partialTitle)
    {
        IntPtr? found = null;
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd)) return true;
            int len = GetWindowTextLength(hwnd);
            if (len == 0) return true;
            var sb = new System.Text.StringBuilder(len + 1);
            GetWindowText(hwnd, sb, sb.Capacity);
            if (sb.ToString().Contains(partialTitle, StringComparison.OrdinalIgnoreCase))
            {
                found = hwnd;
                return false;   // stop enumeration
            }
            return true;
        }, IntPtr.Zero);
        return found;
    }

    // ── Disposal ───────────────────────────────────────────────────────────────

    public void Dispose() => _dx.Dispose();

    // ── P/Invoke ───────────────────────────────────────────────────────────────

    private const uint MONITOR_DEFAULTTONEAREST = 2;
    private const int  DWMWA_EXTENDED_FRAME_BOUNDS = 9;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public uint cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern int  GetWindowTextLength(IntPtr hWnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, System.Text.StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute,
                                                    ref RECT pvAttribute, int cbAttribute);
}
