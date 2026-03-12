using System.Runtime.InteropServices;
using Nefarius.ViGEm.Client;
using Nefarius.ViGEm.Client.Targets;
using Nefarius.ViGEm.Client.Targets.Xbox360;

namespace AutoClicker.Agent.Input;

// ── XInput structs (P/Invoke) ─────────────────────────────────────────────────

[StructLayout(LayoutKind.Sequential)]
public struct XiState
{
    public uint      PacketNumber;
    public XiGamepad Gamepad;
}

[StructLayout(LayoutKind.Sequential)]
public struct XiGamepad
{
    public ushort Buttons;
    public byte   LeftTrigger;
    public byte   RightTrigger;
    public short  LeftThumbX;
    public short  LeftThumbY;
    public short  RightThumbX;
    public short  RightThumbY;
}

// Button bitmasks matching XInput constants (for recording via TryGetState)
public static class XiButtons
{
    public const ushort DPadUp        = 0x0001;
    public const ushort DPadDown      = 0x0002;
    public const ushort DPadLeft      = 0x0004;
    public const ushort DPadRight     = 0x0008;
    public const ushort Start         = 0x0010;
    public const ushort Back          = 0x0020;
    public const ushort LeftThumb     = 0x0040;
    public const ushort RightThumb    = 0x0080;
    public const ushort LeftShoulder  = 0x0100;
    public const ushort RightShoulder = 0x0200;
    public const ushort A             = 0x1000;
    public const ushort B             = 0x2000;
    public const ushort X             = 0x4000;
    public const ushort Y             = 0x8000;
}

/// <summary>
/// Xbox 360 controller support:
///   • Static <see cref="TryGetState"/> — reads a real controller via XInput
///     (used by <see cref="InputPollingRecorder"/> during teach mode, no driver needed).
///   • Instance methods <see cref="PressButton"/> / <see cref="SetAxis"/> — drive
///     a *virtual* Xbox 360 controller via the ViGEm Bus Driver so the game
///     receives the inputs during automation replay.
///
/// ViGEm Bus Driver installation is optional at runtime. If absent the constructor
/// logs a warning and <see cref="Available"/> is false; all replay methods are no-ops.
/// </summary>
public sealed class XInputGamepad : IDisposable
{
    private readonly ViGEmClient?        _client;
    private readonly IXbox360Controller? _pad;

    /// <summary>True when a ViGEm virtual controller was successfully created.</summary>
    public bool Available { get; }

    public XInputGamepad()
    {
        try
        {
            _client = new ViGEmClient();
            _pad    = _client.CreateXbox360Controller();
            _pad.Connect();
            _pad.AutoSubmitReport = true;
            _pad.ResetReport();
            _pad.SubmitReport();
            Available = true;
            Console.WriteLine("[Gamepad] Virtual Xbox 360 controller connected via ViGEm.");
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(
                $"[Gamepad] ViGEm Bus not available ({ex.Message}) — gamepad replay disabled.");
            Available = false;
        }
    }

    // ── Reading (static, no driver needed) ───────────────────────────────────

    /// <summary>
    /// Read the current state of a physical Xbox controller at <paramref name="playerIndex"/>
    /// (0–3).  Returns false if the controller is not connected.
    /// </summary>
    public static bool TryGetState(int playerIndex, out XiState state) =>
        XInputGetState(playerIndex, out state) == 0;

    // ── Replay ────────────────────────────────────────────────────────────────

    /// <summary>
    /// Press and release a named button on the virtual controller.
    /// <para>Names (case-insensitive): A B X Y LB RB LT RT Start Back LS RS
    /// DPad_Up DPad_Down DPad_Left DPad_Right.</para>
    /// </summary>
    public void PressButton(string button, double durationSec)
    {
        if (!Available) return;
        Console.WriteLine($"[Gamepad] Replay button={button} hold={durationSec:F3}s");
        if (!SetNamedButtonState(button, true)) return;
        Thread.Sleep(TimeSpan.FromSeconds(Math.Max(0.016, durationSec)));
        SetNamedButtonState(button, false);
    }

    public void ButtonDown(string button)
    {
        if (!Available) return;
        Console.WriteLine($"[Gamepad] Replay button_down={button}");
        SetNamedButtonState(button, true);
    }

    public void ButtonUp(string button)
    {
        if (!Available) return;
        Console.WriteLine($"[Gamepad] Replay button_up={button}");
        SetNamedButtonState(button, false);
    }

    /// <summary>
    /// Set an analog axis or trigger on the virtual controller.
    /// <para>Axis names (case-insensitive): LStickX LStickY RStickX RStickY LTrigger RTrigger.
    /// Value: sticks –1.0 to +1.0, triggers 0.0 to 1.0.</para>
    /// </summary>
    public void SetAxis(string axis, double value)
    {
        if (!Available) return;
        value = Math.Clamp(value, -1.0, 1.0);
        bool updated = true;

        switch (axis.ToLowerInvariant())
        {
            case "lstickx":  _pad!.SetAxisValue(Xbox360Axis.LeftThumbX,  ToShort(value)); break;
            case "lsticky":  _pad!.SetAxisValue(Xbox360Axis.LeftThumbY,  ToShort(value)); break;
            case "rstickx":  _pad!.SetAxisValue(Xbox360Axis.RightThumbX, ToShort(value)); break;
            case "rsticky":  _pad!.SetAxisValue(Xbox360Axis.RightThumbY, ToShort(value)); break;
            case "ltrigger": _pad!.SetSliderValue(Xbox360Slider.LeftTrigger,  ToByte(value)); break;
            case "rtrigger": _pad!.SetSliderValue(Xbox360Slider.RightTrigger, ToByte(value)); break;
            default:
                updated = false;
                Console.Error.WriteLine($"[Gamepad] Unknown axis: {axis}");
                break;
        }

        if (updated)
            _pad!.SubmitReport();
    }

    public void Dispose()
    {
        try { _pad?.Disconnect(); } catch { /* ignore */ }
        _client?.Dispose();
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private static Xbox360Button? ParseButton(string name) => name.ToUpperInvariant() switch
    {
        "A"          => Xbox360Button.A,
        "B"          => Xbox360Button.B,
        "X"          => Xbox360Button.X,
        "Y"          => Xbox360Button.Y,
        "LB"         => Xbox360Button.LeftShoulder,
        "RB"         => Xbox360Button.RightShoulder,
        "START"      => Xbox360Button.Start,
        "BACK"       => Xbox360Button.Back,
        "LS"         => Xbox360Button.LeftThumb,
        "RS"         => Xbox360Button.RightThumb,
        "DPAD_UP"    => Xbox360Button.Up,
        "DPAD_DOWN"  => Xbox360Button.Down,
        "DPAD_LEFT"  => Xbox360Button.Left,
        "DPAD_RIGHT" => Xbox360Button.Right,
        _            => null,
    };

    private bool SetNamedButtonState(string button, bool pressed)
    {
        if (!Available) return false;
        if (TrySetTriggerState(button, pressed)) return true;

        var btn = ParseButton(button);
        if (btn is null)
        {
            Console.Error.WriteLine($"[Gamepad] Unknown button: {button}");
            return false;
        }

        _pad!.SetButtonState(btn, pressed);
        _pad.SubmitReport();
        return true;
    }

    private bool TrySetTriggerState(string name, bool pressed)
    {
        if (!Available) return false;

        Xbox360Slider? slider = name.ToUpperInvariant() switch
        {
            // Backward-compat: old teach recordings may emit LT/RT as buttons.
            "LT" or "LTRIGGER" => Xbox360Slider.LeftTrigger,
            "RT" or "RTRIGGER" => Xbox360Slider.RightTrigger,
            _                  => (Xbox360Slider?)null,
        };

        if (slider is null) return false;

        _pad!.SetSliderValue(slider, pressed ? byte.MaxValue : (byte)0);
        _pad.SubmitReport();
        return true;
    }

    // Converts [-1, +1] → [short.MinValue, short.MaxValue]
    private static short ToShort(double v) =>
        v >= 0 ? (short)(v * short.MaxValue) : (short)(v * -short.MinValue);

    // Converts [0, 1] → [0, 255]  (clamps negatives to 0)
    private static byte ToByte(double v) => (byte)(Math.Clamp(v, 0.0, 1.0) * 255.0);

    // ── XInput P/Invoke ───────────────────────────────────────────────────────

    [DllImport("xinput1_4.dll", EntryPoint = "XInputGetState")]
    private static extern uint XInputGetState(int userIndex, out XiState pState);
}
