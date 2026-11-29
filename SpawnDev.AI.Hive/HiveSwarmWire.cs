using System.Buffers.Binary;
using System.Text;
using SpawnDev.Swarm.Transport;

namespace SpawnDev.AI.Hive;

/// <summary>A hive payload that is not a valid encoding: truncated, a wrong field length, invalid UTF-8, or trailing bytes.</summary>
public sealed class HiveWireFormatException(string message) : FormatException(message);

/// <summary>
/// The hive's application messages on a SpawnDev.Swarm session and their payloads (agreed with SpawnDev.Swarm, 2026-11-29). Every type needs
/// the sender to hold at least <c>SwarmRole.Worker</c>.
/// </summary>
/// <remarks>
/// <para>
/// Payloads use Swarm's canonical layout (<c>SpawnDev.Swarm.Canonical</c>): integers little-endian at a fixed width, byte strings and UTF-8
/// strings prefixed with their u32 byte length, nothing after the last field. No domain tag: these are not signed structures, the envelope's
/// Type names them.
/// </para>
/// <list type="table">
/// <item><term>0x100 Request (Control)</term><description><c>Bytes(RequestId, 16) | String(Method) | String(Path) | Bytes(Body)</c></description></item>
/// <item><term>0x101 Frame (Control; Bulk above <see cref="BulkThresholdBytes"/>)</term><description><c>Bytes(RequestId, 16) | U32(FrameSeq) | Bytes(Frame)</c>, Frame = UTF-8 of <see cref="AiWireFrame.ToUtf8"/></description></item>
/// <item><term>0x102 Cancel (Control)</term><description><c>Bytes(RequestId, 16)</c></description></item>
/// <item><term>0x103 Window</term><description>reserved (<see cref="HiveAiWindow"/>), not built, not registered</description></item>
/// </list>
/// <para>
/// The bytes are written straight into one exact-size buffer and read as slices of the received payload, not through <c>CanonicalWriter</c>
/// (a MemoryStream, then ToArray: two more copies of every frame) or <c>CanonicalReader.Bytes</c> (a copy per field). <c>hive-swarm-unit</c>
/// checks every encoding byte for byte against <c>CanonicalWriter</c> and every decoding against <c>CanonicalReader</c>, so the layout is
/// Swarm's, not a lookalike.
/// </para>
/// </remarks>
public static class HiveSwarmWire
{
    /// <summary>Request { RequestId, Method, Path, Body }, client to peer, on Control.</summary>
    public const ushort RequestType = 0x100;

    /// <summary>Frame { RequestId, FrameSeq, Frame }, peer to client, on Control, or on Bulk when the encoded payload is over <see cref="BulkThresholdBytes"/>.</summary>
    public const ushort FrameType = 0x101;

    /// <summary>Cancel { RequestId }, client to peer, on Control.</summary>
    public const ushort CancelType = 0x102;

    /// <summary>RESERVED: Window { RequestId, Credit } (<see cref="HiveAiWindow"/>). Not built; no handler is registered for it.</summary>
    public const ushort WindowType = 0x103;

    /// <summary>A Frame whose encoded payload is larger than this goes on Bulk, so a big frame never holds a Cancel or a small frame behind it.</summary>
    public const int BulkThresholdBytes = 16 * 1024;

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>The channel a Frame payload of <paramref name="encodedBytes"/> travels on.</summary>
    public static SwarmChannelKind ChannelFor(int encodedBytes) => encodedBytes > BulkThresholdBytes ? SwarmChannelKind.Bulk : SwarmChannelKind.Control;

    /// <summary>Encodes a Request payload.</summary>
    public static byte[] EncodeRequest(HiveAiRequest request)
    {
        int method = StrictUtf8.GetByteCount(request.Method), path = StrictUtf8.GetByteCount(request.Path);
        var buf = new byte[4 + HiveAiWire.RequestIdBytes + 4 + method + 4 + path + 4 + request.Body.Length];
        int pos = WriteId(buf, request.RequestId);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(pos), (uint)method); pos += 4;
        pos += StrictUtf8.GetBytes(request.Method, buf.AsSpan(pos));
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(pos), (uint)path); pos += 4;
        pos += StrictUtf8.GetBytes(request.Path, buf.AsSpan(pos));
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(pos), (uint)request.Body.Length); pos += 4;
        request.Body.Span.CopyTo(buf.AsSpan(pos));
        return buf;
    }

    /// <summary>
    /// Encodes a Frame payload. The frame is copied once, into the payload (Swarm's <c>SendAsync</c> takes one contiguous payload; it then
    /// builds its envelope around it).
    /// </summary>
    public static byte[] EncodeFrame(Guid requestId, uint frameSeq, ReadOnlySpan<byte> frame)
    {
        var buf = new byte[4 + HiveAiWire.RequestIdBytes + 4 + 4 + frame.Length];
        int pos = WriteId(buf, requestId);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(pos), frameSeq); pos += 4;
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(pos), (uint)frame.Length); pos += 4;
        frame.CopyTo(buf.AsSpan(pos));
        return buf;
    }

    /// <summary>Encodes a Cancel payload.</summary>
    public static byte[] EncodeCancel(Guid requestId)
    {
        var buf = new byte[4 + HiveAiWire.RequestIdBytes];
        WriteId(buf, requestId);
        return buf;
    }

    /// <summary>Decodes a Request payload. The Body is a slice of <paramref name="payload"/> (not copied).</summary>
    /// <exception cref="HiveWireFormatException">Not a valid Request payload.</exception>
    public static HiveAiRequest DecodeRequest(ReadOnlyMemory<byte> payload)
    {
        var s = payload.Span;
        int pos = 0;
        var id = ReadId(s, ref pos);
        string method = ReadString(s, ref pos, "Method");
        string path = ReadString(s, ref pos, "Path");
        var (bodyStart, bodyLength) = ReadBytes(s, ref pos, "Body");
        End(s, pos, "Request");
        return new HiveAiRequest(id, method, path, payload.Slice(bodyStart, bodyLength));
    }

    /// <summary>Decodes a Frame payload. The frame is a slice of <paramref name="payload"/> (not copied).</summary>
    /// <exception cref="HiveWireFormatException">Not a valid Frame payload.</exception>
    public static (Guid RequestId, uint FrameSeq, ReadOnlyMemory<byte> Frame) DecodeFrame(ReadOnlyMemory<byte> payload)
    {
        var s = payload.Span;
        int pos = 0;
        var id = ReadId(s, ref pos);
        if (s.Length - pos < 4) throw new HiveWireFormatException($"Frame: truncated at FrameSeq (offset {pos}, {s.Length - pos} bytes left)");
        uint seq = BinaryPrimitives.ReadUInt32LittleEndian(s[pos..]); pos += 4;
        var (start, length) = ReadBytes(s, ref pos, "Frame");
        End(s, pos, "Frame");
        return (id, seq, payload.Slice(start, length));
    }

    /// <summary>Decodes a Cancel payload.</summary>
    /// <exception cref="HiveWireFormatException">Not a valid Cancel payload.</exception>
    public static Guid DecodeCancel(ReadOnlySpan<byte> payload)
    {
        int pos = 0;
        var id = ReadId(payload, ref pos);
        End(payload, pos, "Cancel");
        return id;
    }

    /// <summary>
    /// Sends one Frame on <paramref name="session"/>: on Control, or on Bulk when the encoded payload is over <see cref="BulkThresholdBytes"/>.
    /// Completes when Swarm has taken it under its flow control (Swarm's <c>SendAsync</c> waits while the channel's buffered amount is high).
    /// </summary>
    /// <returns>The channel it went on.</returns>
    public static async Task<SwarmChannelKind> SendFrameAsync(SwarmSession session, Guid requestId, uint frameSeq, ReadOnlyMemory<byte> frame, CancellationToken ct = default)
    {
        var payload = EncodeFrame(requestId, frameSeq, frame.Span);
        var channel = ChannelFor(payload.Length);
        await session.SendAsync(FrameType, payload, channel, ct).ConfigureAwait(false);
        return channel;
    }

    private static int WriteId(Span<byte> buf, Guid id)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(buf, HiveAiWire.RequestIdBytes);
        HiveAiWire.WriteRequestId(id, buf.Slice(4, HiveAiWire.RequestIdBytes));
        return 4 + HiveAiWire.RequestIdBytes;
    }

    private static Guid ReadId(ReadOnlySpan<byte> s, ref int pos)
    {
        var (start, length) = ReadBytes(s, ref pos, "RequestId");
        if (length != HiveAiWire.RequestIdBytes) throw new HiveWireFormatException($"RequestId is {length} bytes, expected {HiveAiWire.RequestIdBytes}");
        return HiveAiWire.ReadRequestId(s.Slice(start, length));
    }

    private static (int Start, int Length) ReadBytes(ReadOnlySpan<byte> s, ref int pos, string field)
    {
        if (s.Length - pos < 4) throw new HiveWireFormatException($"{field}: truncated at its length (offset {pos}, {s.Length - pos} bytes left)");
        uint len = BinaryPrimitives.ReadUInt32LittleEndian(s[pos..]);
        pos += 4;
        if (len > (uint)(s.Length - pos)) throw new HiveWireFormatException($"{field}: length {len} at offset {pos - 4}, only {s.Length - pos} bytes left");
        int start = pos;
        pos += (int)len;
        return (start, (int)len);
    }

    private static string ReadString(ReadOnlySpan<byte> s, ref int pos, string field)
    {
        var (start, length) = ReadBytes(s, ref pos, field);
        try { return StrictUtf8.GetString(s.Slice(start, length)); }
        catch (DecoderFallbackException) { throw new HiveWireFormatException($"{field}: invalid UTF-8"); }
    }

    private static void End(ReadOnlySpan<byte> s, int pos, string what)
    {
        if (pos != s.Length) throw new HiveWireFormatException($"{what}: {s.Length - pos} trailing bytes");
    }
}
