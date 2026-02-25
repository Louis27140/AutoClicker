using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using MHWilds.Agent.Config;
using MHWilds.Agent.Protocol;

namespace MHWilds.Agent.Transport;

/// <summary>
/// Async WebSocket client with automatic reconnection (exponential back-off).
///
/// Lifecycle:
///   1. Call <see cref="ConnectAsync"/> once.
///   2. Call <see cref="SendFrameAsync"/> from the capture loop.
///   3. Listen to <see cref="OnCommand"/> for incoming action commands.
///   4. Dispose to close gracefully.
/// </summary>
public sealed class WsClient : IAsyncDisposable
{
    private readonly AgentSettings           _cfg;
    private readonly CancellationTokenSource _cts = new();

    // Protected by _wsLock — accessed from both send loop and receive loop.
    private ClientWebSocket? _ws;
    private readonly SemaphoreSlim _wsLock = new(1, 1);
    private readonly SemaphoreSlim _sendLock = new(1, 1);

    // Dedicated channel for executing actions without blocking ReceiveAsync.
    // Use an unbounded queue to avoid silently dropping clicks under bursty traffic.
    private readonly System.Threading.Channels.Channel<ActionCommand> _actionChannel =
        System.Threading.Channels.Channel.CreateUnbounded<ActionCommand>(
            new System.Threading.Channels.UnboundedChannelOptions
            {
                SingleReader = true,
                SingleWriter = true,
                AllowSynchronousContinuations = false,
            });
    private int _pendingActionCount;

    /// <summary>Fired on a dedicated dispatch thread when a command arrives.</summary>
    public event Action<ActionCommand>? OnCommand;
    public event Action<TeachModeCommand>? OnTeachMode;

    /// <summary>
    /// Fired on the dispatch thread when all pending actions have been executed
    /// (i.e. <see cref="PendingActionCount"/> drops to zero).
    /// Subscribe to trigger an on-demand frame capture.
    /// </summary>
    public event Action? OnFrameNeeded;
    public int PendingActionCount => System.Threading.Volatile.Read(ref _pendingActionCount);

    public WsClient(AgentSettings cfg) => _cfg = cfg;

    // ── Connection ─────────────────────────────────────────────────────────────

    /// <summary>
    /// Connect (with retry) then start the background receive and dispatch loops.
    /// </summary>
    public async Task ConnectAsync(CancellationToken ct = default)
    {
        await ConnectWithRetryAsync(ct);
        _ = Task.Run(() => ReceiveLoopAsync(_cts.Token), _cts.Token);
        _ = Task.Run(() => DispatchLoopAsync(_cts.Token), _cts.Token);
    }

    private async Task ConnectWithRetryAsync(CancellationToken ct)
    {
        await _wsLock.WaitAsync(ct);
        try
        {
            int attempt = 0;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    _ws?.Dispose();
                    _ws = new ClientWebSocket();
                    await _ws.ConnectAsync(new Uri(_cfg.WsUrl), ct);
                    Console.WriteLine($"[WsClient] Connected to {_cfg.WsUrl}");
                    return;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    attempt++;
                    if (attempt >= _cfg.ReconnectMaxTries)
                        throw new InvalidOperationException($"Could not connect after {attempt} attempts.", ex);

                    double delay = _cfg.ReconnectDelaySec * Math.Pow(1.5, attempt - 1);
                    Console.Error.WriteLine($"[WsClient] Connect failed ({ex.Message}). Retry {attempt}/{_cfg.ReconnectMaxTries} in {delay:F1}s…");
                    await Task.Delay(TimeSpan.FromSeconds(delay), ct);
                }
            }
        }
        finally
        {
            _wsLock.Release();
        }
    }

    // ── Send ───────────────────────────────────────────────────────────────────

    /// <summary>
    /// Send a captured JPEG frame to the service.
    /// Silently reconnects if the connection was dropped.
    /// </summary>
    public async Task SendFrameAsync(byte[] jpeg, FrameHeader header, CancellationToken ct = default)
    {
        // Check state without holding the lock (fast path).
        if (_ws?.State != WebSocketState.Open)
            await ConnectWithRetryAsync(ct);

        var payload = Proto.EncodeFrame(header, jpeg);
        using var timeout = new CancellationTokenSource(_cfg.SendTimeoutMs);
        using var linked  = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);

        try
        {
            await _sendLock.WaitAsync(linked.Token);
            try
            {
                await _ws!.SendAsync(payload, WebSocketMessageType.Binary, endOfMessage: true, linked.Token);
            }
            finally
            {
                _sendLock.Release();
            }
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            Console.Error.WriteLine("[WsClient] Send timed out — dropping frame.");
        }
    }

    public async Task SendEventAsync(UserInputEvent evt, CancellationToken ct = default)
    {
        if (_ws?.State != WebSocketState.Open)
            return;

        var payload = Encoding.UTF8.GetBytes(Proto.EncodeText(evt));
        using var timeout = new CancellationTokenSource(_cfg.SendTimeoutMs);
        using var linked  = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);

        try
        {
            await _sendLock.WaitAsync(linked.Token);
            try
            {
                await _ws!.SendAsync(payload, WebSocketMessageType.Text, endOfMessage: true, linked.Token);
            }
            finally
            {
                _sendLock.Release();
            }
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            Console.Error.WriteLine("[WsClient] Event send timed out — dropping input event.");
        }
        catch (OperationCanceledException)
        {
            // Shutdown / caller cancellation.
        }
        catch (WebSocketException)
        {
            // Reconnect is handled by the receive loop / next frame send.
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[WsClient] Event send failed: {ex.Message}");
        }
    }

    // ── Receive loop ───────────────────────────────────────────────────────────

    private async Task ReceiveLoopAsync(CancellationToken ct)
    {
        // Accumulate WebSocket message segments (messages can be fragmented).
        using var msgBuf = new MemoryStream(64 * 1024);
        var segBuf = new byte[64 * 1024];

        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (_ws?.State != WebSocketState.Open)
                {
                    await Task.Delay(500, ct);
                    continue;
                }

                // Accumulate segments until EndOfMessage.
                msgBuf.SetLength(0);
                WebSocketReceiveResult result;
                do
                {
                    result = await _ws.ReceiveAsync(segBuf, ct);
                    if (result.Count > 0)
                        msgBuf.Write(segBuf, 0, result.Count);
                }
                while (!result.EndOfMessage);

                // Server closed the connection cleanly — reconnect and continue.
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    Console.WriteLine(
                        $"[WsClient] Server closed connection ({result.CloseStatus}: {result.CloseStatusDescription}) — reconnecting…");
                    await Task.Delay(TimeSpan.FromSeconds(_cfg.ReconnectDelaySec), ct);
                    try { await ConnectWithRetryAsync(ct); } catch { /* retry next iteration */ }
                    continue;
                }

                if (result.MessageType != WebSocketMessageType.Text) continue;

                var json = Encoding.UTF8.GetString(msgBuf.GetBuffer(), 0, (int)msgBuf.Length);
                string? msgType;
                try
                {
                    msgType = Proto.DecodeMessageType(json);
                }
                catch (JsonException ex)
                {
                    var sample = json.Length > 240 ? json[..240] + "…" : json;
                    Console.Error.WriteLine($"[WsClient] Invalid JSON message from service: {ex.Message}");
                    Console.Error.WriteLine($"[WsClient] Payload: {sample}");
                    continue;
                }
                switch (msgType)
                {
                    case "action":
                    {
                        var cmd = Proto.DecodeCommand(json);
                        if (cmd is not null && cmd.Type == "action")
                        {
                            await _actionChannel.Writer.WriteAsync(cmd, ct);
                            System.Threading.Interlocked.Increment(ref _pendingActionCount);
                        }
                        break;
                    }
                    case "teach_mode":
                    {
                        var teach = Proto.DecodeTeachMode(json);
                        if (teach is not null)
                        {
                            try { OnTeachMode?.Invoke(teach); }
                            catch (Exception ex)
                            {
                                Console.Error.WriteLine($"[WsClient] Teach-mode handler error: {ex.Message}");
                            }
                        }
                        break;
                    }
                    default:
                        break; // status/error/noop unknown messages are informational
                }
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[WsClient] Receive error: {ex.Message}. Reconnecting…");
                await Task.Delay(TimeSpan.FromSeconds(_cfg.ReconnectDelaySec), ct);
                try { await ConnectWithRetryAsync(ct); } catch { /* retry next iteration */ }
            }
        }
    }

    // ── Dispatch loop ──────────────────────────────────────────────────────────

    /// <summary>
    /// Executes action commands in a separate task so ReceiveAsync (and therefore
    /// WebSocket ping/pong) is never blocked by Thread.Sleep inside the handler.
    /// </summary>
    private async Task DispatchLoopAsync(CancellationToken ct)
    {
        await foreach (var cmd in _actionChannel.Reader.ReadAllAsync(ct))
        {
            try
            {
                OnCommand?.Invoke(cmd);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[WsClient] Dispatch error: {ex.Message}");
            }
            finally
            {
                if (System.Threading.Interlocked.Decrement(ref _pendingActionCount) == 0)
                {
                    try { OnFrameNeeded?.Invoke(); }
                    catch (Exception ex)
                    {
                        Console.Error.WriteLine($"[WsClient] OnFrameNeeded handler error: {ex.Message}");
                    }
                }
            }
        }
    }

    // ── Disposal ───────────────────────────────────────────────────────────────

    public async ValueTask DisposeAsync()
    {
        _actionChannel.Writer.TryComplete();
        await _cts.CancelAsync();
        if (_ws?.State == WebSocketState.Open)
            await _ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Agent shutting down", CancellationToken.None);
        _ws?.Dispose();
        _sendLock.Dispose();
        _wsLock.Dispose();
        _cts.Dispose();
    }
}
