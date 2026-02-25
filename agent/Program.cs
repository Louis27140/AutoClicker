// ┌──────────────────────────────────────────────────────────────────────────┐
// │  MHWilds.Agent  –  Windows screen-capture & input agent                  │
// │                                                                            │
// │  Flow:                                                                     │
// │    1. Capture desktop via DXGI Desktop Duplication (DX11/DX12 games)      │
// │    2. Compress frame to JPEG and send to the Python Docker service         │
// │    3. Receive ActionCommand from the service and execute it via Win32      │
// │    4. Poll kill key (F12 by default) and cancel cleanly on exit            │
// └──────────────────────────────────────────────────────────────────────────┘

using MHWilds.Agent.Capture;
using MHWilds.Agent.Config;
using MHWilds.Agent.Input;
using MHWilds.Agent.Protocol;
using MHWilds.Agent.Transport;
using System.Threading;

// ── Dotenv loader (if .env exists next to the executable) ─────────────────────
LoadDotEnv(".env");

var cfg = new AgentSettings();
var foregroundGuard = new ForegroundWindowGuard(cfg.TargetWindowTitle, cfg.TargetProcessName);

using var singleInstance = new Mutex(initiallyOwned: true, name: @"Local\MHWilds.Agent", createdNew: out var createdNew);
if (!createdNew)
{
    Console.Error.WriteLine("[Agent] Another MHWilds.Agent instance is already running. Stop it before starting a new one.");
    return;
}

Console.WriteLine("=== MHWilds Agent ===");
Console.WriteLine($"  Monitor  : {cfg.MonitorIndex}");
Console.WriteLine($"  FPS      : {cfg.TargetFps}");
Console.WriteLine($"  WS URL   : {cfg.WsUrl}");
Console.WriteLine($"  Kill key : VK 0x{cfg.KillVKey:X2}");
Console.WriteLine($"  Click lag: {cfg.MoveToClickDelayMs} ms (move→down)");
if (!string.IsNullOrEmpty(cfg.TargetWindowTitle))
    Console.WriteLine($"  Window   : \"{cfg.TargetWindowTitle}\" (title match)");
else if (!string.IsNullOrEmpty(cfg.TargetProcessName))
    Console.WriteLine($"  Window   : \"{cfg.TargetProcessName}\" (process name)");
else
    Console.WriteLine($"  Window   : full monitor {cfg.MonitorIndex}");
Console.WriteLine();
if (foregroundGuard.IsEnabled)
    Console.WriteLine("  Safety   : target window must be foreground to execute automation");

using var cts = new CancellationTokenSource();

// Ctrl+C → graceful shutdown
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

// ── Hardware init ──────────────────────────────────────────────────────────────
// Select capture backend: window-specific when a title/process is configured,
// full-monitor otherwise.
using ICapture capture = !string.IsNullOrEmpty(cfg.TargetWindowTitle)
    ? WindowCapture.FromTitle(cfg.TargetWindowTitle,   cfg.MonitorIndex)
    : !string.IsNullOrEmpty(cfg.TargetProcessName)
        ? WindowCapture.FromProcess(cfg.TargetProcessName, cfg.MonitorIndex)
        : new DxCapture(cfg.MonitorIndex);

var input = new Win32Input(
    monitorLeft  : capture.ScreenLeft,
    monitorTop   : capture.ScreenTop,
    monitorWidth : capture.Width,
    monitorHeight: capture.Height,
    moveToClickDelayMs: cfg.MoveToClickDelayMs);
using var teachRecorder = new InputPollingRecorder(
    regionProvider: () => new CaptureRegion(
        Left: capture.ScreenLeft,
        Top: capture.ScreenTop,
        Width: capture.Width,
        Height: capture.Height),
    killVKey: cfg.KillVKey);

Console.WriteLine($"Capture surface: {capture.Width}×{capture.Height}");

// ── WebSocket ──────────────────────────────────────────────────────────────────
await using var ws = new WsClient(cfg);

// Route incoming commands to the input controller.
ws.OnCommand += cmd => ExecuteCommand(cmd, input, cfg, foregroundGuard);
ws.OnTeachMode += cmd =>
{
    teachRecorder.SetTeachMode(cmd.Enabled, cmd.State);
    Console.WriteLine($"[Teach] {(cmd.Enabled ? "enabled" : "disabled")} state={cmd.State}");
};
teachRecorder.OnInput += evt =>
{
    if (!teachRecorder.IsEnabled) return;
    if (foregroundGuard.IsEnabled && !foregroundGuard.IsTargetForeground())
        return; // don't record Alt+Tab / desktop interactions into the flow
    Console.WriteLine(evt.Action switch
    {
        "click"    => $"[TeachCapture] click {evt.Button} x={evt.X:F3} y={evt.Y:F3} hold={evt.Duration:F2}s",
        "keypress" => $"[TeachCapture] key   {evt.Key} hold={evt.Duration:F2}s",
        "scroll"   => $"[TeachCapture] scroll dx={evt.Dx} x={evt.X:F3} y={evt.Y:F3}",
        _          => $"[TeachCapture] {evt.Action}"
    });
    _ = ws.SendEventAsync(evt, cts.Token);
};

await ws.ConnectAsync(cts.Token);

// ── Frame-on-demand signal ─────────────────────────────────────────────────────
// SemaphoreSlim(1,1): starts "released" so the first frame is sent immediately.
// TryRequestFrame() coalesces multiple signals into one pending capture.
var frameSignal = new SemaphoreSlim(1, 1);

void TryRequestFrame()
{
    try { frameSignal.Release(); }
    catch (SemaphoreFullException) { }  // already signalled — fine
}

// After all pending actions complete, wait for the UI to settle then signal.
ws.OnFrameNeeded += () =>
{
    _ = Task.Run(async () =>
    {
        try
        {
            await Task.Delay(cfg.PostActionDelayMs, cts.Token);
            TryRequestFrame();
        }
        catch (OperationCanceledException) { }
    });
};

// ── Main capture loop ──────────────────────────────────────────────────────────
var frameId           = 0L;
var heartbeatInterval = TimeSpan.FromSeconds(1.0 / Math.Max(1, cfg.HeartbeatFps));

Console.WriteLine($"Capture loop started (on-demand, heartbeat {cfg.HeartbeatFps} fps). Press kill key or Ctrl+C to stop.");

try
{
    while (!cts.Token.IsCancellationRequested)
    {
        // Wait for a frame request, or fire anyway after the heartbeat interval.
        await frameSignal.WaitAsync(heartbeatInterval, cts.Token);

        // ① Kill-switch poll
        if (Win32Input.IsKeyDown(cfg.KillVKey))
        {
            Console.WriteLine("[Agent] Kill key detected — stopping.");
            break;
        }

        // ② Window focus guard
        if (foregroundGuard.IsEnabled && !foregroundGuard.IsTargetForeground())
        {
            foregroundGuard.LogBlocked("waiting for focus (frames paused)");
            continue;
        }

        // ③ Capture
        bool got;
        try
        {
            got = capture.TryCapture(timeoutMs: 50);
        }
        catch (DxCaptureAccessLostException)
        {
            Console.Error.WriteLine("[Agent] DX session lost. Recreate DxCapture to continue.");
            break;
        }

        if (!got) continue;

        // ④ Skip if actions are still being executed (avoid flooding the service
        //    with a stale frame while a click animation is still in progress).
        if (ws.PendingActionCount > 0) continue;

        // ⑤ Compress and send
        var jpeg = capture.GetLatestJpeg(cfg.JpegQuality);
        if (jpeg is null) continue;

        var header = new FrameHeader
        {
            FrameId = ++frameId,
            Width   = capture.Width,
            Height  = capture.Height,
            Quality = cfg.JpegQuality,
        };
        await ws.SendFrameAsync(jpeg, header, cts.Token);
    }
}
catch (OperationCanceledException) { /* normal shutdown */ }

Console.WriteLine("[Agent] Shutdown complete.");

// ── Command dispatcher ─────────────────────────────────────────────────────────
static void ExecuteCommand(ActionCommand cmd, Win32Input input, AgentSettings cfg, ForegroundWindowGuard foregroundGuard)
{
    // Safety: ignore if shutting down (kill key was pressed)
    Console.WriteLine($"[Input] {cmd.Action} x={cmd.X:F3} y={cmd.Y:F3} key={cmd.Key}");

    bool isPassive = cmd.Action is "wait" or "noop";
    if (!isPassive && foregroundGuard.IsEnabled && !foregroundGuard.IsTargetForeground())
    {
        foregroundGuard.LogBlocked($"skipping '{cmd.Action}'");
        return;
    }

    switch (cmd.Action)
    {
        case "click":    input.Click(cmd.X, cmd.Y, cmd.Button, cmd.Duration); break;
        case "move":     input.MoveMouse(cmd.X, cmd.Y);                       break;
        case "keypress": input.KeyPress(cmd.Key, cmd.Duration);               break;
        case "key_down": input.KeyDown(cmd.Key);                              break;
        case "key_up":   input.KeyUp(cmd.Key);                                break;
        case "scroll":   input.Scroll(cmd.X, cmd.Y, cmd.Dx);                 break;
        case "wait":     Thread.Sleep(TimeSpan.FromSeconds(cmd.Duration));    break;
        case "noop":     /* intentional no-op */                              break;
        default:
            Console.Error.WriteLine($"[Input] Unknown action: {cmd.Action}");
            break;
    }
}

// ── Minimal .env loader ────────────────────────────────────────────────────────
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
