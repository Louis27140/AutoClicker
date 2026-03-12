using System.Diagnostics;
using System.Runtime.InteropServices;

namespace AutoClicker.Agent.Capture;

/// <summary>
/// Captures a specific application window via PrintWindow / DWM.
///
/// Unlike DXGI Desktop Duplication, PrintWindow asks the compositor to render
/// only the window's own surface — overlapping windows (e.g. the agent panel,
/// Discord, overlays) are excluded from the capture.
///
/// Usage:
///   using var cap = WindowCapture.FromTitle("Monster Hunter Wilds");
///   if (cap.TryCapture()) { var jpeg = cap.GetLatestJpeg(75); }
/// </summary>
public sealed class WindowCapture : ICapture
{
    private readonly IntPtr _hwnd;

    private byte[]? _bgraBuffer;   // last captured frame (BGRA, top-down)

    // Current window dimensions and position (refreshed each TryCapture)
    public int Width      { get; private set; }
    public int Height     { get; private set; }
    /// <summary>Window left edge in virtual-desktop pixels.</summary>
    public int ScreenLeft { get; private set; }
    /// <summary>Window top edge in virtual-desktop pixels.</summary>
    public int ScreenTop  { get; private set; }

    // ── GDI DIBSection resources ──────────────────────────────────────────────
    private IntPtr _hdc    = IntPtr.Zero;   // memory DC
    private IntPtr _hBmp   = IntPtr.Zero;   // DIB bitmap selected into _hdc
    private IntPtr _hOld   = IntPtr.Zero;   // original bitmap to restore on cleanup
    private IntPtr _dibPtr = IntPtr.Zero;   // pointer to DIB pixel bits (unmanaged)
    private int    _dibW;
    private int    _dibH;

    // ── Factory methods ────────────────────────────────────────────────────────

    /// <summary>Find a visible window whose title contains <paramref name="partialTitle"/>.</summary>
    public static WindowCapture FromTitle(string partialTitle, int monitorIndex = 0)
    {
        var hwnd = FindWindowByTitle(partialTitle)
            ?? throw new InvalidOperationException(
                $"No visible window found with title containing \"{partialTitle}\".");
        return new WindowCapture(hwnd);
    }

    /// <summary>Create a capture for a window with a known handle.</summary>
    public static WindowCapture FromHwnd(IntPtr hwnd, int monitorIndex = 0)
        => new(hwnd);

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
        return new WindowCapture(hwnd);
    }

    // ── Construction ───────────────────────────────────────────────────────────

    private WindowCapture(IntPtr hwnd)
    {
        _hwnd = hwnd;

        _hdc = CreateCompatibleDC(IntPtr.Zero);
        if (_hdc == IntPtr.Zero)
            throw new InvalidOperationException("CreateCompatibleDC failed.");

        // Initialise Width/Height so callers can read dimensions before the first capture.
        RefreshWindowBounds();
    }

    // ── ICapture ───────────────────────────────────────────────────────────────

    /// <summary>
    /// Renders the window's own DWM surface into the internal buffer via PrintWindow.
    /// Returns <c>true</c> when a frame is successfully captured.
    /// The <paramref name="timeoutMs"/> parameter is accepted for interface
    /// compatibility but is not used (PrintWindow renders synchronously).
    /// </summary>
    public bool TryCapture(int timeoutMs = 50)
    {
        RefreshWindowBounds();
        int w = Width, h = Height;
        if (w <= 0 || h <= 0) return false;

        // Recreate the DIBSection whenever the window is resized.
        if (w != _dibW || h != _dibH)
            RecreateDib(w, h);

        if (_hBmp == IntPtr.Zero || _dibPtr == IntPtr.Zero) return false;

        // Ask DWM to render the window surface directly into our memory DC.
        // PW_RENDERFULLCONTENT (0x2) uses the DWM shared surface, which works
        // for DX11/DX12 games in windowed / borderless-windowed mode.
        if (!PrintWindow(_hwnd, _hdc, PW_RENDERFULLCONTENT)) return false;

        // Copy pixel bits from the unmanaged DIB buffer to our managed array.
        int byteCount = w * h * 4;
        if (_bgraBuffer is null || _bgraBuffer.Length != byteCount)
            _bgraBuffer = new byte[byteCount];

        Marshal.Copy(_dibPtr, _bgraBuffer, 0, byteCount);
        return true;
    }

    public byte[]? GetLatestJpeg(int quality = 75)
    {
        if (_bgraBuffer is null || Width <= 0 || Height <= 0) return null;
        return DxCapture.BgraToJpeg(_bgraBuffer, Width, Height, quality);
    }

    public byte[]? GetLatestBgra() => _bgraBuffer;

    // ── GDI helpers ────────────────────────────────────────────────────────────

    private void RecreateDib(int w, int h)
    {
        // Deselect and delete the previous bitmap.
        if (_hBmp != IntPtr.Zero)
        {
            SelectObject(_hdc, _hOld);
            DeleteObject(_hBmp);
            _hBmp   = IntPtr.Zero;
            _hOld   = IntPtr.Zero;
            _dibPtr = IntPtr.Zero;
        }

        // 32 bpp top-down DIB (biHeight < 0 ⟹ row 0 = top of image).
        var bi = new BITMAPINFOHEADER
        {
            biSize        = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
            biWidth       = w,
            biHeight      = -h,
            biPlanes      = 1,
            biBitCount    = 32,
            biCompression = BI_RGB,
            biSizeImage   = (uint)(w * h * 4),
        };

        _hBmp = CreateDIBSection(_hdc, ref bi, DIB_RGB_COLORS, out _dibPtr, IntPtr.Zero, 0);
        if (_hBmp == IntPtr.Zero)
        {
            _dibPtr = IntPtr.Zero;
            return;
        }

        _hOld = SelectObject(_hdc, _hBmp);
        _dibW = w;
        _dibH = h;
    }

    private void RefreshWindowBounds()
    {
        // DWMWA_EXTENDED_FRAME_BOUNDS (9) gives the rect without the invisible
        // DWM shadow padding that GetWindowRect includes.
        var rect = new RECT();
        DwmGetWindowAttribute(_hwnd, DWMWA_EXTENDED_FRAME_BOUNDS,
                              ref rect, Marshal.SizeOf<RECT>());

        Width      = rect.Right  - rect.Left;
        Height     = rect.Bottom - rect.Top;
        ScreenLeft = rect.Left;
        ScreenTop  = rect.Top;
    }

    // ── Static helpers ─────────────────────────────────────────────────────────

    /// <summary>
    /// Returns all visible top-level windows with a non-empty title, together
    /// with their process name.  Useful for building a window-picker UI.
    /// </summary>
    public static IReadOnlyList<(IntPtr Hwnd, string Title, string ProcessName)>
        ListVisibleWindows()
    {
        var list = new List<(IntPtr, string, string)>();
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd)) return true;
            int len = GetWindowTextLength(hwnd);
            if (len == 0) return true;
            var sb = new System.Text.StringBuilder(len + 1);
            GetWindowText(hwnd, sb, sb.Capacity);
            string title = sb.ToString();

            string procName = "";
            try
            {
                GetWindowThreadProcessId(hwnd, out uint pid);
                using var p = Process.GetProcessById((int)pid);
                procName = p.ProcessName;
            }
            catch { /* process may have exited */ }

            list.Add((hwnd, title, procName));
            return true;
        }, IntPtr.Zero);
        return list;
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

    public void Dispose()
    {
        if (_hBmp != IntPtr.Zero)
        {
            SelectObject(_hdc, _hOld);
            DeleteObject(_hBmp);
            _hBmp = IntPtr.Zero;
        }
        if (_hdc != IntPtr.Zero)
        {
            DeleteDC(_hdc);
            _hdc = IntPtr.Zero;
        }
    }

    // ── P/Invoke ───────────────────────────────────────────────────────────────

    private const uint PW_RENDERFULLCONTENT    = 0x00000002;
    private const uint DIB_RGB_COLORS          = 0;
    private const uint BI_RGB                  = 0;
    private const int  DWMWA_EXTENDED_FRAME_BOUNDS = 9;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint   biSize;
        public int    biWidth;
        public int    biHeight;       // negative = top-down
        public ushort biPlanes;
        public ushort biBitCount;
        public uint   biCompression;
        public uint   biSizeImage;
        public int    biXPelsPerMeter;
        public int    biYPelsPerMeter;
        public uint   biClrUsed;
        public uint   biClrImportant;
    }

    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

    [DllImport("user32.dll")] private static extern bool   PrintWindow(IntPtr hwnd, IntPtr hdcBlt, uint nFlags);
    [DllImport("user32.dll")] private static extern bool   EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool   IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern int    GetWindowTextLength(IntPtr hWnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, System.Text.StringBuilder lpString, int nMaxCount);
    [DllImport("user32.dll")] private static extern uint   GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("gdi32.dll")]  private static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [DllImport("gdi32.dll")]  private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFOHEADER pbmi, uint usage, out IntPtr ppvBits, IntPtr hSection, uint offset);
    [DllImport("gdi32.dll")]  private static extern IntPtr SelectObject(IntPtr hdc, IntPtr h);
    [DllImport("gdi32.dll")]  private static extern bool   DeleteObject(IntPtr ho);
    [DllImport("gdi32.dll")]  private static extern bool   DeleteDC(IntPtr hdc);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute,
                                                    ref RECT pvAttribute, int cbAttribute);
}
