using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MHWilds.Agent.Protocol;

// ── JSON serialisation options ─────────────────────────────────────────────────
// snake_case so Python service reads frame_id, not frameId.
public static class Proto
{
    public static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy        = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition      = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true,
    };

    // ── Wire encoding ──────────────────────────────────────────────────────────

    /// <summary>
    /// Pack a FrameHeader + JPEG bytes into a single binary WebSocket message:
    ///   [4 bytes big-endian: JSON header length] [JSON header] [JPEG bytes]
    /// </summary>
    public static byte[] EncodeFrame(FrameHeader header, byte[] jpeg)
    {
        var meta   = JsonSerializer.SerializeToUtf8Bytes(header, JsonOpts);
        var buf    = new byte[4 + meta.Length + jpeg.Length];
        BinaryPrimitives.WriteUInt32BigEndian(buf, (uint)meta.Length);
        meta.CopyTo(buf, 4);
        jpeg.CopyTo(buf, 4 + meta.Length);
        return buf;
    }

    /// <summary>Deserialise a JSON text frame from the service.</summary>
    public static ActionCommand? DecodeCommand(string json)
        => JsonSerializer.Deserialize<ActionCommand>(json, JsonOpts);

    public static TeachModeCommand? DecodeTeachMode(string json)
        => JsonSerializer.Deserialize<TeachModeCommand>(json, JsonOpts);

    public static string? DecodeMessageType(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.TryGetProperty("type", out var t) ? t.GetString() : null;
    }

    public static string EncodeText<T>(T msg)
        => JsonSerializer.Serialize(msg, JsonOpts);
}

// ── Message types ──────────────────────────────────────────────────────────────

public sealed record FrameHeader
{
    public string Type      { get; init; } = "frame";
    public double Timestamp { get; init; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
    public int    Width     { get; init; }
    public int    Height    { get; init; }
    public string Format    { get; init; } = "jpeg";
    public int    Quality   { get; init; } = 75;
    public long   FrameId   { get; init; }
}

public sealed record ActionCommand
{
    public string Type     { get; init; } = "action";
    public string Action   { get; init; } = "noop";

    /// <summary>Normalised horizontal position [0.0 – 1.0].</summary>
    public double X        { get; init; }

    /// <summary>Normalised vertical position [0.0 – 1.0].</summary>
    public double Y        { get; init; }

    public string Button   { get; init; } = "left";

    /// <summary>Key name in Windows VK notation, e.g. "f", "escape", "space".</summary>
    public string Key      { get; init; } = "";

    /// <summary>Hold duration in seconds.</summary>
    public double Duration { get; init; } = 0.05;

    /// <summary>Scroll wheel delta (positive = up / forward).</summary>
    public int    Dx       { get; init; }

    public long   FrameId  { get; init; }
}

public sealed record AckMessage
{
    public string Type      { get; init; } = "ack";
    public long   FrameId   { get; init; }
    public string Action    { get; init; } = "";
    public bool   Success   { get; init; } = true;
    public double Timestamp { get; init; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
}

public sealed record TeachModeCommand
{
    public string Type      { get; init; } = "teach_mode";
    public bool   Enabled   { get; init; }
    public string State     { get; init; } = "";
    public double Timestamp { get; init; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
}

public sealed record UserInputEvent
{
    public string Type      { get; init; } = "user_input";
    public string Action    { get; init; } = "noop";
    public double X         { get; init; }
    public double Y         { get; init; }
    public string Button    { get; init; } = "left";
    public string Key       { get; init; } = "";
    public double Duration  { get; init; } = 0.05;
    public int    Dx        { get; init; }
    public double Timestamp { get; init; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
}
