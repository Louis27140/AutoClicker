using System.Diagnostics;
using System.Runtime.InteropServices;
using AutoClicker.Agent.Protocol;

namespace AutoClicker.Agent.Input;

public readonly record struct CaptureRegion(int Left, int Top, int Width, int Height);

/// <summary>
/// Lightweight polling-based input recorder for teach mode.
/// Captures mouse clicks and keypresses, then emits wire-ready user_input events.
/// </summary>
public sealed class InputPollingRecorder : IDisposable
{
    private const int PollIntervalMs = 10;

    private readonly Func<CaptureRegion> _regionProvider;
    private readonly int _killVKey;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loopTask;
    private readonly Stopwatch _sw = Stopwatch.StartNew();

    private volatile bool _enabled = true;   // always poll; controls UI log
    private volatile bool _needsBaseline;

    // Teach mode is set on the UI thread but read on the polling thread — must be volatile.
    private volatile bool _isTeachMode;
    public bool IsTeachMode => _isTeachMode;

    private readonly bool[] _prevKeys = new bool[WatchedKeys.Length];
    private readonly bool[] _prevMouse = new bool[WatchedMouseButtons.Length];

    private readonly Dictionary<int, double> _keyDownAt = [];
    private readonly Dictionary<int, double> _mouseDownAt = [];
    private readonly Dictionary<int, (double X, double Y)> _mouseDownPos = [];

    // ── Gamepad ───────────────────────────────────────────────────────────────
    // Scan all 4 XInput slots: ViGEm may occupy slot 0, pushing the physical
    // controller to slot 1 (or higher).  Processing all slots ensures we always
    // capture real inputs regardless of which slot the physical device ends up in.
    private readonly XiState[] _prevXiStates = new XiState[4];

    // Analog stick sampling: emit only on significant change (≥ EmitThreshold)
    // or when stick returns to dead zone. Sampled every AxisSampleInterval polls.
    private const int    AxisSampleInterval = 5;     // 5 × 10 ms = 50 ms between samples
    private const double AxisDeadZone       = 0.15;  // below this magnitude → treated as 0
    private const double AxisEmitThreshold  = 0.10;  // min change to emit a new event
    private int    _axisTickCounter;
    private readonly Dictionary<string, double> _lastAxisValue = [];

    public event Action<UserInputEvent>? OnInput;

    public bool IsEnabled => _enabled;

    // ── Per-type enable/disable (toggled from the UI) ─────────────────────────
    public bool EnableKeyboard { get; set; } = true;
    public bool EnableMouse    { get; set; } = true;
    public bool EnableGamepad  { get; set; } = true;

    public InputPollingRecorder(Func<CaptureRegion> regionProvider, int killVKey)
    {
        _regionProvider = regionProvider;
        _killVKey = killVKey;
        Baseline(resetHeld: true);
        _loopTask = Task.Run(() => PollLoopAsync(_cts.Token), _cts.Token);
    }

    public void SetTeachMode(bool enabled, string _state = "")
    {
        _isTeachMode   = enabled;
        _needsBaseline = true;
    }

    private async Task PollLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (_needsBaseline)
                {
                    Baseline(resetHeld: true);
                    _needsBaseline = false;
                }

                if (EnableMouse)    ProcessMouse();
                if (EnableKeyboard) ProcessKeys();
                if (EnableGamepad)  ProcessGamepad();

                await Task.Delay(PollIntervalMs, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[Teach] Polling error: {ex.Message}");
                await Task.Delay(100, ct);
            }
        }
    }

    private void ProcessKeys()
    {
        var now = NowSec();

        for (int i = 0; i < WatchedKeys.Length; i++)
        {
            int vk = WatchedKeys[i];
            bool cur = IsVkDown(vk);
            bool prev = _prevKeys[i];

            if (cur && !prev)
            {
                if (vk != _killVKey)
                    _keyDownAt[vk] = now;
            }
            else if (!cur && prev)
            {
                if (vk != _killVKey &&
                    _keyDownAt.TryGetValue(vk, out var t0) &&
                    TryMapVKey(vk, out var keyName))
                {
                    Emit(new UserInputEvent
                    {
                        Action = "keypress",
                        Key = keyName,
                        Duration = Clamp(now - t0, 0.01, 5.0),
                        Timestamp = now,
                    });
                }
                _keyDownAt.Remove(vk);
            }

            _prevKeys[i] = cur;
        }
    }

    private void ProcessMouse()
    {
        var now = NowSec();

        for (int i = 0; i < WatchedMouseButtons.Length; i++)
        {
            var (vk, button) = WatchedMouseButtons[i];
            bool cur = IsVkDown(vk);
            bool prev = _prevMouse[i];

            if (cur && !prev)
            {
                _mouseDownAt[vk] = now;
                if (TryGetCursorNorm(out var x, out var y))
                    _mouseDownPos[vk] = (x, y);
                else
                    _mouseDownPos.Remove(vk);
            }
            else if (!cur && prev)
            {
                if (_mouseDownAt.TryGetValue(vk, out var t0) &&
                    _mouseDownPos.TryGetValue(vk, out var pos))
                {
                    Emit(new UserInputEvent
                    {
                        Action = "click",
                        Button = button,
                        X = pos.X,
                        Y = pos.Y,
                        Duration = Clamp(now - t0, 0.01, 2.0),
                        Timestamp = now,
                    });
                }

                _mouseDownAt.Remove(vk);
                _mouseDownPos.Remove(vk);
            }

            _prevMouse[i] = cur;
        }
    }

    private void ProcessGamepad()
    {
        var now = NowSec();

        // Advance the axis-sample tick counter once per poll (not per controller).
        _axisTickCounter++;
        bool doAxis = _axisTickCounter >= AxisSampleInterval;
        if (doAxis) _axisTickCounter = 0;

        // ── Scan all 4 XInput slots ────────────────────────────────────────────
        // ViGEm Bus may occupy slot 0 when the physical controller was connected
        // later, pushing it to slot 1 or higher.  Scanning all slots ensures the
        // physical device is always found.
        for (int idx = 0; idx < 4; idx++)
        {
            if (!XInputGamepad.TryGetState(idx, out var state)) continue;

            var prev = _prevXiStates[idx];

            // ── Digital buttons ─────────────────────────────────────────────────
            foreach (var (mask, name) in XiButtonDefs)
            {
                bool isCur   = (state.Gamepad.Buttons & mask) != 0;
                bool wasPrev = (prev.Gamepad.Buttons  & mask) != 0;

                if (isCur && !wasPrev)
                {
                    Emit(new UserInputEvent
                    {
                        Action    = "gamepad_button_down",
                        Key       = name,
                        Timestamp = now,
                    });
                }
                else if (!isCur && wasPrev)
                {
                    Emit(new UserInputEvent
                    {
                        Action    = "gamepad_button_up",
                        Key       = name,
                        Timestamp = now,
                    });
                }
            }

            // ── Analog triggers (treated as digital with threshold 127) ──────────

            // ── Analog sticks (sampled every AxisSampleInterval ticks) ───────────
            // Prefix the tracking key with the controller index so that the always-
            // zero ViGEm virtual controller does not trigger false "return to zero"
            // events after the physical controller has moved its sticks.
            if (doAxis)
            {
                string pfx = $"c{idx}_";
                ProcessAxis(pfx + "LStickX", "LStickX", NormShort(state.Gamepad.LeftThumbX),  now);
                ProcessAxis(pfx + "LStickY", "LStickY", NormShort(state.Gamepad.LeftThumbY),  now);
                ProcessAxis(pfx + "RStickX", "RStickX", NormShort(state.Gamepad.RightThumbX), now);
                ProcessAxis(pfx + "RStickY", "RStickY", NormShort(state.Gamepad.RightThumbY), now);
                ProcessAxis(pfx + "LTrigger", "LTrigger", NormByte(state.Gamepad.LeftTrigger),  now);
                ProcessAxis(pfx + "RTrigger", "RTrigger", NormByte(state.Gamepad.RightTrigger), now);
            }

            _prevXiStates[idx] = state;
        }
    }

    // trackingKey  — dict key used to detect changes (includes controller-index prefix)
    // emitKey      — the axis name sent in the UserInputEvent (e.g. "LStickX")
    private void ProcessAxis(string trackingKey, string emitKey, double raw, double now)
    {
        // Apply dead zone
        double value = Math.Abs(raw) < AxisDeadZone ? 0.0 : raw;

        if (!_lastAxisValue.TryGetValue(trackingKey, out var last)) last = 0.0;

        // Emit when value moves significantly OR when stick just returned to zero
        bool significantChange = Math.Abs(value - last) >= AxisEmitThreshold;
        bool returnedToZero    = value == 0.0 && last != 0.0;

        if (!significantChange && !returnedToZero) return;

        _lastAxisValue[trackingKey] = value;
        Emit(new UserInputEvent
        {
            Action    = "gamepad_axis",
            Key       = emitKey,
            X         = Math.Round(value, 3),
            Timestamp = now,
        });
    }

    // Maps a raw XInput short (-32768 … 32767) to [-1.0 … +1.0]
    private static double NormShort(short v) =>
        v >= 0 ? v / 32767.0 : v / 32768.0;

    private static double NormByte(byte v) => v / 255.0;

    private void Baseline(bool resetHeld)
    {
        for (int i = 0; i < WatchedKeys.Length; i++)
            _prevKeys[i] = IsVkDown(WatchedKeys[i]);

        for (int i = 0; i < WatchedMouseButtons.Length; i++)
            _prevMouse[i] = IsVkDown(WatchedMouseButtons[i].VKey);

        for (int i = 0; i < 4; i++)
            XInputGamepad.TryGetState(i, out _prevXiStates[i]);

        if (resetHeld)
        {
            _keyDownAt.Clear();
            _mouseDownAt.Clear();
            _mouseDownPos.Clear();
            _lastAxisValue.Clear();
            _axisTickCounter = 0;
        }
    }

    private bool TryGetCursorNorm(out double x, out double y)
    {
        x = 0;
        y = 0;

        if (!GetCursorPos(out var p))
            return false;

        var r = _regionProvider();
        if (r.Width <= 0 || r.Height <= 0)
            return false;

        if (p.X < r.Left || p.Y < r.Top || p.X >= r.Left + r.Width || p.Y >= r.Top + r.Height)
            return false;

        x = (p.X - r.Left) / (double)r.Width;
        y = (p.Y - r.Top) / (double)r.Height;
        x = Clamp(x, 0.0, 1.0);
        y = Clamp(y, 0.0, 1.0);
        return true;
    }

    private void Emit(UserInputEvent evt)
    {
        try
        {
            OnInput?.Invoke(evt);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[Teach] Input event handler error: {ex.Message}");
        }
    }

    private double NowSec() => _sw.Elapsed.TotalSeconds;

    public void Dispose()
    {
        _cts.Cancel();
        try { _loopTask.Wait(500); } catch { /* ignore */ }
        _cts.Dispose();
    }

    private static bool IsVkDown(int vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;

    private static bool TryMapVKey(int vk, out string key)
    {
        key = "";

        if (vk is >= 0x30 and <= 0x39) { key = ((char)vk).ToString().ToLowerInvariant(); return true; } // 0-9
        if (vk is >= 0x41 and <= 0x5A) { key = ((char)vk).ToString().ToLowerInvariant(); return true; } // A-Z

        if (NamedKeys.TryGetValue(vk, out var name))
        {
            key = name;
            return true;
        }

        return false;
    }

    private static double Clamp(double v, double min, double max)
    {
        if (v < min) return min;
        if (v > max) return max;
        return v;
    }

    private static readonly int[] WatchedKeys =
    [
        // Letters
        0x41, 0x42, 0x43, 0x44, 0x45, 0x46, 0x47, 0x48, 0x49, 0x4A, 0x4B, 0x4C, 0x4D,
        0x4E, 0x4F, 0x50, 0x51, 0x52, 0x53, 0x54, 0x55, 0x56, 0x57, 0x58, 0x59, 0x5A,
        // Digits
        0x30, 0x31, 0x32, 0x33, 0x34, 0x35, 0x36, 0x37, 0x38, 0x39,
        // Common controls
        0x1B, 0x0D, 0x20, 0x09, 0x08, 0x2E,
        0x10, 0x11, 0x12,
        // Arrows
        0x25, 0x26, 0x27, 0x28,
        // F1-F12
        0x70, 0x71, 0x72, 0x73, 0x74, 0x75, 0x76, 0x77, 0x78, 0x79, 0x7A, 0x7B,
    ];

    private static readonly (int VKey, string Button)[] WatchedMouseButtons =
    [
        (0x01, "left"),
        (0x02, "right"),
        (0x04, "middle"),
    ];

    // XInput button bitmask → name table (mirrors XiButtons constants)
    private static readonly (ushort Mask, string Name)[] XiButtonDefs =
    [
        (XiButtons.A,             "A"),
        (XiButtons.B,             "B"),
        (XiButtons.X,             "X"),
        (XiButtons.Y,             "Y"),
        (XiButtons.LeftShoulder,  "LB"),
        (XiButtons.RightShoulder, "RB"),
        (XiButtons.Start,         "Start"),
        (XiButtons.Back,          "Back"),
        (XiButtons.LeftThumb,     "LS"),
        (XiButtons.RightThumb,    "RS"),
        (XiButtons.DPadUp,        "DPad_Up"),
        (XiButtons.DPadDown,      "DPad_Down"),
        (XiButtons.DPadLeft,      "DPad_Left"),
        (XiButtons.DPadRight,     "DPad_Right"),
    ];

    private static readonly Dictionary<int, string> NamedKeys = new()
    {
        [0x1B] = "escape",
        [0x0D] = "enter",
        [0x20] = "space",
        [0x09] = "tab",
        [0x08] = "backspace",
        [0x2E] = "delete",
        [0x10] = "shift",
        [0x11] = "ctrl",
        [0x12] = "alt",
        [0x25] = "left",
        [0x26] = "up",
        [0x27] = "right",
        [0x28] = "down",
        [0x70] = "f1", [0x71] = "f2", [0x72] = "f3", [0x73] = "f4",
        [0x74] = "f5", [0x75] = "f6", [0x76] = "f7", [0x77] = "f8",
        [0x78] = "f9", [0x79] = "f10", [0x7A] = "f11", [0x7B] = "f12",
    };

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }
}
