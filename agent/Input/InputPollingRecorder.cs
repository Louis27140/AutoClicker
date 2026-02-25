using System.Diagnostics;
using System.Runtime.InteropServices;
using MHWilds.Agent.Protocol;

namespace MHWilds.Agent.Input;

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

    private volatile bool _enabled;
    private volatile bool _needsBaseline;

    private readonly bool[] _prevKeys = new bool[WatchedKeys.Length];
    private readonly bool[] _prevMouse = new bool[WatchedMouseButtons.Length];

    private readonly Dictionary<int, double> _keyDownAt = [];
    private readonly Dictionary<int, double> _mouseDownAt = [];
    private readonly Dictionary<int, (double X, double Y)> _mouseDownPos = [];

    public event Action<UserInputEvent>? OnInput;

    public bool IsEnabled => _enabled;

    public InputPollingRecorder(Func<CaptureRegion> regionProvider, int killVKey)
    {
        _regionProvider = regionProvider;
        _killVKey = killVKey;
        Baseline(resetHeld: true);
        _loopTask = Task.Run(() => PollLoopAsync(_cts.Token), _cts.Token);
    }

    public void SetTeachMode(bool enabled, string _state = "")
    {
        _enabled = enabled;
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

                if (_enabled)
                {
                    ProcessMouse();
                    ProcessKeys();
                }
                else
                {
                    Baseline(resetHeld: true);
                }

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

    private void Baseline(bool resetHeld)
    {
        for (int i = 0; i < WatchedKeys.Length; i++)
            _prevKeys[i] = IsVkDown(WatchedKeys[i]);

        for (int i = 0; i < WatchedMouseButtons.Length; i++)
            _prevMouse[i] = IsVkDown(WatchedMouseButtons[i].VKey);

        if (resetHeld)
        {
            _keyDownAt.Clear();
            _mouseDownAt.Clear();
            _mouseDownPos.Clear();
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
