using System.ComponentModel;
using System.Runtime.InteropServices;

namespace AutoClicker.Agent.Input;

/// <summary>
/// Sends mouse and keyboard events via the Win32 SendInput API.
///
/// Mouse coordinates received from the service are *normalised* [0.0-1.0]
/// relative to the captured monitor. They are converted to screen-pixel
/// coordinates and applied with SetCursorPos before button/wheel input.
///
/// Thread-safe: SendInput is synchronous and can be called from any thread.
/// </summary>
public sealed class Win32Input
{
    // Live region provider: called on every click so moves/resizes are always current.
    private readonly Func<(int Left, int Top, int Width, int Height)> _region;
    private readonly int _moveToClickDelayMs;
    private readonly int _minClickHoldMs;
    private readonly int _minKeyHoldMs;
    private readonly int _offsetX;
    private readonly int _offsetY;

    /// <param name="regionProvider">
    /// Called on every click to get the current capture bounds (Left, Top, Width, Height)
    /// in virtual-desktop physical pixels.  Using a live provider means window moves
    /// and resizes are always reflected without recreating Win32Input.
    /// </param>
    public Win32Input(
        Func<(int Left, int Top, int Width, int Height)> regionProvider,
        int moveToClickDelayMs = 0,
        int minClickHoldMs = 50,
        int minKeyHoldMs = 50,
        int offsetX = 0,
        int offsetY = 0)
    {
        _region = regionProvider;
        _moveToClickDelayMs = Math.Clamp(moveToClickDelayMs, 0, 250);
        _minClickHoldMs = Math.Clamp(minClickHoldMs, 0, 500);
        _minKeyHoldMs = Math.Clamp(minKeyHoldMs, 0, 500);
        _offsetX = Math.Clamp(offsetX, -500, 500);
        _offsetY = Math.Clamp(offsetY, -500, 500);
    }

    // -- Public API -------------------------------------------------------------

    /// <summary>Move mouse to normalised position without clicking.</summary>
    public void MoveMouse(double normX, double normY) =>
        MoveMouseToScreen(ToScreenX(normX), ToScreenY(normY));

    /// <summary>Click at normalised position. button: "left" | "right" | "middle".</summary>
    public void Click(double normX, double normY, string button = "left", double holdSec = 0.05)
    {
        int x = ToScreenX(normX);
        int y = ToScreenY(normY);
        MoveMouseToScreen(x, y);
        if (_moveToClickDelayMs > 0)
            Thread.Sleep(_moveToClickDelayMs);

        var (down, up) = button.ToLower() switch
        {
            "right"  => (MOUSEEVENTF_RIGHTDOWN,  MOUSEEVENTF_RIGHTUP),
            "middle" => (MOUSEEVENTF_MIDDLEDOWN, MOUSEEVENTF_MIDDLEUP),
            _        => (MOUSEEVENTF_LEFTDOWN,   MOUSEEVENTF_LEFTUP),
        };

        SendMouseButton(down);
        var hold = Math.Max(holdSec, _minClickHoldMs / 1000.0);
        if (hold > 0) Thread.Sleep(TimeSpan.FromSeconds(hold));
        SendMouseButton(up);
    }

    /// <summary>Scroll wheel. delta > 0 = up/forward, delta < 0 = down/back.</summary>
    public void Scroll(double normX, double normY, int delta)
    {
        MoveMouseToScreen(ToScreenX(normX), ToScreenY(normY));
        SendMouseWheel(delta);
    }

    /// <summary>Press and release a key. key = character or VK name, e.g. "f", "escape", "space".</summary>
    public void KeyPress(string key, double holdSec = 0.05)
    {
        ushort vk = ResolveVKey(key);
        SendKey(vk, down: true);
        var hold = Math.Max(holdSec, _minKeyHoldMs / 1000.0);
        if (hold > 0) Thread.Sleep(TimeSpan.FromSeconds(hold));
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

    // -- Coordinate helpers -----------------------------------------------------

    private int ToScreenX(double normX)
    {
        var (left, _, width, _) = _region();
        if (width <= 0)
            return 0;

        double clamped = Math.Clamp(normX, 0.0, 1.0);
        return left + (int)Math.Round(clamped * Math.Max(0, width - 1)) + _offsetX;
    }

    private int ToScreenY(double normY)
    {
        var (_, top, _, height) = _region();
        if (height <= 0)
            return 0;

        double clamped = Math.Clamp(normY, 0.0, 1.0);
        return top + (int)Math.Round(clamped * Math.Max(0, height - 1)) + _offsetY;
    }

    // -- SendInput wrappers -----------------------------------------------------

    private static void MoveMouseToScreen(int x, int y)
    {
        if (SetCursorPos(x, y))
            return;

        int err = Marshal.GetLastWin32Error();
        throw new Win32Exception(err, $"SetCursorPos failed (error {err}).");
    }

    private static void SendMouseButton(uint flags)
    {
        var input = MouseInput(0, 0, flags);
        SendInputOrThrow(input);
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
        SendInputOrThrow(input);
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
        SendInputOrThrow(input);
    }

    private static INPUT MouseInput(int x, int y, uint flags) => new()
    {
        type = INPUT_MOUSE,
        U = new InputUnion
        {
            mi = new MOUSEINPUT { dx = x, dy = y, dwFlags = flags }
        }
    };

    private static void SendInputOrThrow(INPUT input)
    {
        uint sent = SendInput(1, [input], Marshal.SizeOf<INPUT>());
        if (sent == 1) return;

        int err = Marshal.GetLastWin32Error();
        throw new Win32Exception(err, $"SendInput failed (error {err}).");
    }

    // -- VKey resolution --------------------------------------------------------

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

    // -- P/Invoke ---------------------------------------------------------------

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
    private const int  KEYEVENTF_KEYUP         = 0x0002;
    private const int  KEYEVENTF_SCANCODE      = 0x0008;
    private const int  KEYEVENTF_EXTENDEDKEY   = 0x0001;
    private const int  WHEEL_DELTA             = 120;
    private const uint MAPVK_VK_TO_VSC         = 0;

    [DllImport("user32.dll", SetLastError = true)] private static extern uint  SendInput(uint n, INPUT[] inputs, int size);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool   SetCursorPos(int X, int Y);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int vKey);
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
