using System.Runtime.InteropServices;

namespace MHWilds.Agent.Input;

/// <summary>
/// Sends mouse and keyboard events via the Win32 SendInput API.
///
/// Mouse coordinates received from the service are *normalised* [0.0–1.0]
/// relative to the captured monitor.  They are converted here to absolute
/// virtual-desktop coordinates (0–65535) so SendInput can target the right pixel.
///
/// Thread-safe: SendInput is synchronous and can be called from any thread.
/// </summary>
public sealed class Win32Input
{
    private readonly int _monitorLeft;
    private readonly int _monitorTop;
    private readonly int _monitorWidth;
    private readonly int _monitorHeight;
    private readonly int _moveToClickDelayMs;

    // Full virtual desktop dimensions — needed for MOUSEEVENTF_ABSOLUTE mapping.
    private static readonly int VDesktopWidth  = GetSystemMetrics(SM_CXVIRTUALSCREEN);
    private static readonly int VDesktopHeight = GetSystemMetrics(SM_CYVIRTUALSCREEN);
    private static readonly int VDesktopLeft   = GetSystemMetrics(SM_XVIRTUALSCREEN);
    private static readonly int VDesktopTop    = GetSystemMetrics(SM_YVIRTUALSCREEN);

    /// <param name="monitorLeft">Pixel X of the captured monitor's top-left corner in the virtual desktop.</param>
    /// <param name="monitorTop">Pixel Y of the captured monitor's top-left corner in the virtual desktop.</param>
    /// <param name="monitorWidth">Pixel width of the captured monitor.</param>
    /// <param name="monitorHeight">Pixel height of the captured monitor.</param>
    public Win32Input(
        int monitorLeft,
        int monitorTop,
        int monitorWidth,
        int monitorHeight,
        int moveToClickDelayMs = 0)
    {
        _monitorLeft   = monitorLeft;
        _monitorTop    = monitorTop;
        _monitorWidth  = monitorWidth;
        _monitorHeight = monitorHeight;
        _moveToClickDelayMs = Math.Clamp(moveToClickDelayMs, 0, 250);
    }

    // ── Public API ─────────────────────────────────────────────────────────────

    /// <summary>Move mouse to normalised position without clicking.</summary>
    public void MoveMouse(double normX, double normY) =>
        SendMouseMove(ToAbsX(normX), ToAbsY(normY));

    /// <summary>Click at normalised position. button: "left" | "right" | "middle".</summary>
    public void Click(double normX, double normY, string button = "left", double holdSec = 0.05)
    {
        int absX = ToAbsX(normX);
        int absY = ToAbsY(normY);
        SendMouseMove(absX, absY);
        if (_moveToClickDelayMs > 0)
            Thread.Sleep(_moveToClickDelayMs);

        var (down, up) = button.ToLower() switch
        {
            "right"  => (MOUSEEVENTF_RIGHTDOWN,  MOUSEEVENTF_RIGHTUP),
            "middle" => (MOUSEEVENTF_MIDDLEDOWN, MOUSEEVENTF_MIDDLEUP),
            _        => (MOUSEEVENTF_LEFTDOWN,   MOUSEEVENTF_LEFTUP),
        };

        SendMouseButton(absX, absY, down);
        if (holdSec > 0) Thread.Sleep(TimeSpan.FromSeconds(holdSec));
        SendMouseButton(absX, absY, up);
    }

    /// <summary>Scroll wheel. delta > 0 = up/forward, delta < 0 = down/back.</summary>
    public void Scroll(double normX, double normY, int delta)
    {
        SendMouseMove(ToAbsX(normX), ToAbsY(normY));
        SendMouseWheel(delta);
    }

    /// <summary>Press and release a key. key = character or VK name, e.g. "f", "escape", "space".</summary>
    public void KeyPress(string key, double holdSec = 0.05)
    {
        ushort vk = ResolveVKey(key);
        SendKey(vk, down: true);
        if (holdSec > 0) Thread.Sleep(TimeSpan.FromSeconds(holdSec));
        SendKey(vk, down: false);
    }

    public void KeyDown(string key) => SendKey(ResolveVKey(key), down: true);
    public void KeyUp(string key)   => SendKey(ResolveVKey(key), down: false);

    /// <summary>
    /// Non-blocking check whether the kill key is currently held down.
    /// Useful to poll in the main capture loop without a hook thread.
    /// </summary>
    public static bool IsKeyDown(int vKey) =>
        (GetAsyncKeyState(vKey) & 0x8000) != 0;

    // ── Coordinate helpers ─────────────────────────────────────────────────────

    private int ToAbsX(double normX)
    {
        double pixelX = _monitorLeft + normX * _monitorWidth - VDesktopLeft;
        return (int)(pixelX / VDesktopWidth * 65535.0);
    }

    private int ToAbsY(double normY)
    {
        double pixelY = _monitorTop + normY * _monitorHeight - VDesktopTop;
        return (int)(pixelY / VDesktopHeight * 65535.0);
    }

    // ── SendInput wrappers ─────────────────────────────────────────────────────

    private static void SendMouseMove(int absX, int absY)
    {
        var input = MouseInput(absX, absY, MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK);
        SendInput(1, [input], Marshal.SizeOf<INPUT>());
    }

    private static void SendMouseButton(int absX, int absY, uint flags)
    {
        var input = MouseInput(absX, absY, flags | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK);
        SendInput(1, [input], Marshal.SizeOf<INPUT>());
    }

    private static void SendMouseWheel(int delta)
    {
        var input = new INPUT
        {
            type = INPUT_MOUSE,
            U = new InputUnion
            {
                mi = new MOUSEINPUT { dwFlags = MOUSEEVENTF_WHEEL, mouseData = (uint)(delta * WHEEL_DELTA) }
            }
        };
        SendInput(1, [input], Marshal.SizeOf<INPUT>());
    }

    private static void SendKey(ushort vk, bool down)
    {
        // Many games ignore VK-based SendInput events but accept scan-code input.
        uint scan = MapVirtualKey(vk, MAPVK_VK_TO_VSC);
        bool useScan = scan != 0;
        uint flags = (uint)(down ? 0 : KEYEVENTF_KEYUP);
        if (useScan)
        {
            flags |= KEYEVENTF_SCANCODE;
            if (IsExtendedKey(vk))
                flags |= KEYEVENTF_EXTENDEDKEY;
        }

        var input = new INPUT
        {
            type = INPUT_KEYBOARD,
            U = new InputUnion
            {
                ki = new KEYBDINPUT
                {
                    wVk   = useScan ? (ushort)0 : vk,
                    wScan = useScan ? (ushort)scan : (ushort)0,
                    dwFlags = flags,
                }
            }
        };
        SendInput(1, [input], Marshal.SizeOf<INPUT>());
    }

    private static INPUT MouseInput(int x, int y, uint flags) => new()
    {
        type = INPUT_MOUSE,
        U = new InputUnion
        {
            mi = new MOUSEINPUT { dx = x, dy = y, dwFlags = flags }
        }
    };

    // ── VKey resolution ────────────────────────────────────────────────────────

    private static readonly Dictionary<string, ushort> NamedKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        ["escape"]    = 0x1B, ["esc"]      = 0x1B,
        ["enter"]     = 0x0D, ["return"]   = 0x0D,
        ["space"]     = 0x20,
        ["tab"]       = 0x09,
        ["backspace"] = 0x08,
        ["delete"]    = 0x2E, ["del"]      = 0x2E,
        ["shift"]     = 0x10, ["ctrl"]     = 0x11, ["alt"]     = 0x12,
        ["f1"]  = 0x70, ["f2"]  = 0x71, ["f3"]  = 0x72, ["f4"]  = 0x73,
        ["f5"]  = 0x74, ["f6"]  = 0x75, ["f7"]  = 0x76, ["f8"]  = 0x77,
        ["f9"]  = 0x78, ["f10"] = 0x79, ["f11"] = 0x7A, ["f12"] = 0x7B,
        ["left"] = 0x25, ["up"] = 0x26, ["right"] = 0x27, ["down"] = 0x28,
    };

    private static ushort ResolveVKey(string key)
    {
        if (NamedKeys.TryGetValue(key, out var vk)) return vk;
        if (key.Length == 1)
        {
            char ch = key[0];

            // Recorder emits lower-case letters / digits from VK codes.
            // Map them directly to VK values (layout-independent and no modifier bits).
            if (ch is >= 'a' and <= 'z') return (ushort)char.ToUpperInvariant(ch);
            if (ch is >= 'A' and <= 'Z') return (ushort)ch;
            if (ch is >= '0' and <= '9') return (ushort)ch;

            short mapped = VkKeyScan(ch);
            if (mapped == -1)
                throw new ArgumentException($"Unknown key: '{key}'");

            // VkKeyScan encodes modifier state in the high byte; SendInput expects
            // a plain VK code in the low byte.
            return (ushort)(mapped & 0xFF);
        }

        throw new ArgumentException($"Unknown key: '{key}'");
    }

    // ── P/Invoke ───────────────────────────────────────────────────────────────

    private const int  INPUT_MOUSE    = 0;
    private const int  INPUT_KEYBOARD = 1;
    private const uint MOUSEEVENTF_MOVE        = 0x0001;
    private const uint MOUSEEVENTF_LEFTDOWN    = 0x0002;
    private const uint MOUSEEVENTF_LEFTUP      = 0x0004;
    private const uint MOUSEEVENTF_RIGHTDOWN   = 0x0008;
    private const uint MOUSEEVENTF_RIGHTUP     = 0x0010;
    private const uint MOUSEEVENTF_MIDDLEDOWN  = 0x0020;
    private const uint MOUSEEVENTF_MIDDLEUP    = 0x0040;
    private const uint MOUSEEVENTF_WHEEL       = 0x0800;
    private const uint MOUSEEVENTF_ABSOLUTE    = 0x8000;
    private const uint MOUSEEVENTF_VIRTUALDESK = 0x4000;
    private const int  KEYEVENTF_KEYUP         = 0x0002;
    private const int  KEYEVENTF_SCANCODE      = 0x0008;
    private const int  KEYEVENTF_EXTENDEDKEY   = 0x0001;
    private const int  WHEEL_DELTA             = 120;
    private const uint MAPVK_VK_TO_VSC         = 0;
    private const int  SM_CXVIRTUALSCREEN      = 78;
    private const int  SM_CYVIRTUALSCREEN      = 79;
    private const int  SM_XVIRTUALSCREEN       = 76;
    private const int  SM_YVIRTUALSCREEN       = 77;

    [DllImport("user32.dll")] private static extern uint  SendInput(uint n, INPUT[] inputs, int size);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int vKey);
    [DllImport("user32.dll")] private static extern int   GetSystemMetrics(int index);
    [DllImport("user32.dll")] private static extern short VkKeyScan(char ch);
    [DllImport("user32.dll")] private static extern uint  MapVirtualKey(uint uCode, uint uMapType);

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT { public uint type; public InputUnion U; }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT   mi;
        [FieldOffset(0)] public KEYBDINPUT   ki;
        [FieldOffset(0)] public HARDWAREINPUT hi;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int  dx, dy;
        public uint mouseData, dwFlags, time;
        public nint dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk, wScan;
        public uint   dwFlags, time;
        public nint   dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HARDWAREINPUT { public uint uMsg; public ushort wParamL, wParamH; }

    private static bool IsExtendedKey(ushort vk) => vk is
        0x21 or // Page Up
        0x22 or // Page Down
        0x23 or // End
        0x24 or // Home
        0x25 or // Left
        0x26 or // Up
        0x27 or // Right
        0x28 or // Down
        0x2D or // Insert
        0x2E or // Delete
        0x5B or // Left Win
        0x5C;   // Right Win
}
