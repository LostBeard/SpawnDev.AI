using System.Buffers.Binary;
using System.Text;
using SpawnDev.Swarm.Canonical;
using SpawnDev.Swarm.Transport;

namespace SpawnDev.AI.Hive;

/// <summary>A hive payload that is not a valid encoding: truncated, a wrong field length, invalid UTF-8, a malformed extension list, or bytes after it.</summary>
public sealed class HiveWireFormatException(string message) : FormatException(message);

/// <summary>
/// The hive's application messages on a SpawnDev.Swarm session and their payloads (agreed with SpawnDev.Swarm, 2026-11-29; forward compatible since
/// Swarm 0.2.5, 2026-11-30). Every type needs the sender to hold at least <c>SwarmRole.Worker</c>.
/// </summary>
/// <remarks>
/// <para>
/// Payloads use Swarm's canonical layout (<c>SpawnDev.Swarm.Canonical</c>): integers little-endian at a fixed width, byte strings and UTF-8
/// strings prefixed with their u32 byte length. No domain tag: these are not signed structures, the envelope's Type names them.
/// </para>
/// <list type="table">
/// <item><term>0x100 Request (Control; Bulk above <see cref="BulkThresholdBytes"/>)</term><description><c>Bytes(RequestId, 16) | String(Method) | String(Path) | Bytes(Body) | Extensions</c></description></item>
/// <item><term>0x101 Frame (Control; Bulk above <see cref="BulkThresholdBytes"/>)</term><description><c>Bytes(RequestId, 16) | U32(FrameSeq) | Bytes(Frame) | Extensions</c>, Frame = UTF-8 of <see cref="AiWireFrame.ToUtf8"/></description></item>
/// <item><term>0x102 Cancel (Control; also Bulk once a Request went there)</term><description><c>Bytes(RequestId, 16) | Extensions</c></description></item>
/// <item><term>0x103 Window</term><description>reserved (<see cref="HiveAiWindow"/>), not built, not registered</description></item>
/// </list>
/// <para>
/// FORWARD COMPATIBILITY (a one-time whole-hive break, agreed with Swarm/Hive, 2026-11-30: a peer before it cannot talk to one after it).
/// Every message ENDS with Swarm's extension list (<c>CanonicalWriter.Extensions</c>): <c>U32(count)</c>, then per entry <c>U16(tag) | Bytes(value)</c>,
/// tags strictly ascending, at most <see cref="MaxExtensionCount"/> entries and <see cref="MaxExtensionBytes"/> value bytes. A sender with nothing
/// to add writes an empty list (4 zero bytes). A new field is a new TAG, never a new trailing field: a receiver skips the tags it does not know,
/// so an older peer keeps working. Nothing may follow the list (that is still a format error, as is a malformed list). A new MESSAGE TYPE goes in
/// 0x100-0x1FF, which every <see cref="HiveSwarmBinding"/> reserves (<see cref="Reserve"/>): an older peer drops a type it has no handler for
/// there instead of closing the session.
/// </para>
/// <para>
/// The bytes are written straight into one exact-size buffer and read as slices of the received payload, not through <c>CanonicalWriter</c>
/// (a MemoryStream, then ToArray: two more copies of every frame) or <c>CanonicalReader.Bytes</c> (a copy per field). A non-empty extension
/// list is read by Swarm's own <c>CanonicalReader.Extensions</c> (its values are slices too), so its rules are Swarm's. <c>hive-swarm-unit</c>
/// checks every encoding byte for byte against <c>CanonicalWriter</c> and every decoding against <c>CanonicalReader</c>, so the layout is
/// Swarm's, not a lookalike.
/// </para>
/// </remarks>
public static class HiveSwarmWire
{
    /// <summary>Request { RequestId, Method, Path, Body, Extensions }, client to peer, on Control.</summary>
    public const ushort RequestType = 0x100;

    /// <summary>Frame { RequestId, FrameSeq, Frame, Extensions }, peer to client, on Control, or on Bulk when the encoded payload is over <see cref="BulkThresholdBytes"/>.</summary>
    public const ushort FrameType = 0x101;

    /// <summary>Cancel { RequestId, Extensions }, client to peer, on Control.</summary>
    public const ushort CancelType = 0x102;

    /// <summary>RESERVED: Window { RequestId, Credit } (<see cref="HiveAiWindow"/>). Not built; no handler is registered for it.</summary>
    public const ushort WindowType = 0x103;

    /// <summary>The first type of SpawnDev.AI's range on a Swarm session (Swarm's allocation: SpawnDev.AI 0x100-0x1FF, SpawnGen 0x200-0x2FF, SpawnDev.Hive 0x400-0x4FF).</summary>
    public const ushort FirstReservedType = 0x100;

    /// <summary>The last type of SpawnDev.AI's range (see <see cref="FirstReservedType"/>).</summary>
    public const ushort LastReservedType = 0x1FF;

    /// <summary>The most entries one message's extension list may carry (Swarm's default, <c>CanonicalExtension.DefaultMaxCount</c>).</summary>
    public const int MaxExtensionCount = CanonicalExtension.DefaultMaxCount;

    /// <summary>The most value bytes one message's extension list may carry (Swarm's default, <c>CanonicalExtension.DefaultMaxBytes</c>).</summary>
    public const int MaxExtensionBytes = CanonicalExtension.DefaultMaxBytes;

    /// <summary>A Frame whose encoded payload is larger than this goes on Bulk, so a big frame never holds a Cancel or a small frame behind it.</summary>
    public const int BulkThresholdBytes = 16 * 1024;

    // The extension tags this version KNOWS, per message (none yet). Adding a field is one tag: a const here, a `case` in that message's decoder
    // (and an entry its encoder's caller passes). Tags are per message type, so Request, Frame and Cancel may each reuse 1, 2, ...

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>
    /// Reserves SpawnDev.AI's range (<see cref="FirstReservedType"/>-<see cref="LastReservedType"/>) on <paramref name="session"/>, so a message type
    /// a newer peer added there is dropped and counted (<see cref="SwarmSession.IgnoredMessages"/>) instead of closing the session. Every
    /// <see cref="HiveSwarmBinding"/> does this; a peer that registers hive handlers by hand must call it too. Before <see cref="SwarmSession.Start"/>.
    /// </summary>
    /// <exception cref="InvalidOperationException">The session has already started (Swarm takes reservations, like registrations, only before Start).</exception>
    public static void Reserve(SwarmSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        try { session.ReserveRange(FirstReservedType, LastReservedType); }
        catch (InvalidOperationException ex)
        {
            throw new InvalidOperationException("SpawnDev.AI's hive types (0x100-0x1FF) must be reserved, and its handlers registered, before SwarmSession.Start: " +
                "create the HiveSwarmBinding (or call HiveSwarmWire.Reserve) on a session that has not started yet.", ex);
        }
    }

    /// <summary>The channel a Frame payload of <paramref name="encodedBytes"/> travels on.</summary>
    public static SwarmChannelKind ChannelFor(int encodedBytes) => encodedBytes > BulkThresholdBytes ? SwarmChannelKind.Bulk : SwarmChannelKind.Control;

    /// <summary>Encodes a Request payload.</summary>
    /// <param name="request">The request.</param>
    /// <param name="extensions">The extension list (null: empty). Tags strictly ascending, within <see cref="MaxExtensionCount"/> / <see cref="MaxExtensionBytes"/>.</param>
    public static byte[] EncodeRequest(HiveAiRequest request, IReadOnlyList<CanonicalExtension>? extensions = null)
    {
        int method = StrictUtf8.GetByteCount(request.Method), path = StrictUtf8.GetByteCount(request.Path);
        var buf = new byte[4 + HiveAiWire.RequestIdBytes + 4 + method + 4 + path + 4 + request.Body.Length + ExtensionsSize(extensions)];
        int pos = WriteId(buf, request.RequestId);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(pos), (uint)method); pos += 4;
        pos += StrictUtf8.GetBytes(request.Method, buf.AsSpan(pos));
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(pos), (uint)path); pos += 4;
        pos += StrictUtf8.GetBytes(request.Path, buf.AsSpan(pos));
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(pos), (uint)request.Body.Length); pos += 4;
        request.Body.Span.CopyTo(buf.AsSpan(pos)); pos += request.Body.Length;
        WriteExtensions(buf.AsSpan(pos), extensions);
        return buf;
    }

    /// <summary>
    /// Encodes a Frame payload. The frame is copied once, into the payload (Swarm's <c>SendAsync</c> takes one contiguous payload; it then
    /// builds its envelope around it).
    /// </summary>
    /// <param name="requestId">The request.</param>
    /// <param name="frameSeq">The frame's sequence number within the request.</param>
    /// <param name="frame">The AiWireFrame UTF-8.</param>
    /// <param name="extensions">The extension list (null: empty). Tags strictly ascending, within <see cref="MaxExtensionCount"/> / <see cref="MaxExtensionBytes"/>.</param>
    public static byte[] EncodeFrame(Guid requestId, uint frameSeq, ReadOnlySpan<byte> frame, IReadOnlyList<CanonicalExtension>? extensions = null)
    {
        var buf = new byte[4 + HiveAiWire.RequestIdBytes + 4 + 4 + frame.Length + ExtensionsSize(extensions)];
        int pos = WriteId(buf, requestId);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(pos), frameSeq); pos += 4;
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(pos), (uint)frame.Length); pos += 4;
        frame.CopyTo(buf.AsSpan(pos)); pos += frame.Length;
        WriteExtensions(buf.AsSpan(pos), extensions);
        return buf;
    }

    /// <summary>Encodes a Cancel payload.</summary>
    /// <param name="requestId">The request.</param>
    /// <param name="extensions">The extension list (null: empty). Tags strictly ascending, within <see cref="MaxExtensionCount"/> / <see cref="MaxExtensionBytes"/>.</param>
    public static byte[] EncodeCancel(Guid requestId, IReadOnlyList<CanonicalExtension>? extensions = null)
    {
        var buf = new byte[4 + HiveAiWire.RequestIdBytes + ExtensionsSize(extensions)];
        int pos = WriteId(buf, requestId);
        WriteExtensions(buf.AsSpan(pos), extensions);
        return buf;
    }

    /// <summary>Decodes a Request payload. The Body is a slice of <paramref name="payload"/> (not copied). Unknown extension tags are skipped.</summary>
    /// <exception cref="HiveWireFormatException">Not a valid Request payload.</exception>
    public static HiveAiRequest DecodeRequest(ReadOnlyMemory<byte> payload)
    {
        var s = payload.Span;
        int pos = 0;
        var id = ReadId(s, ref pos);
        string method = ReadString(s, ref pos, "Method");
        string path = ReadString(s, ref pos, "Path");
        var (bodyStart, bodyLength) = ReadBytes(s, ref pos, "Body");
        var extensions = ReadExtensions(payload, pos, "Request");
        for (int i = 0; i < extensions.Count; i++)
        {
            switch (extensions[i].Tag)
            {
                // A Request field added later: `case RequestXxxTag: xxx = ...; break;`
                default: break;   // unknown to this version: skipped (forward compatibility)
            }
        }
        return new HiveAiRequest(id, method, path, payload.Slice(bodyStart, bodyLength));
    }

    /// <summary>Decodes a Frame payload. The frame is a slice of <paramref name="payload"/> (not copied). Unknown extension tags are skipped.</summary>
    /// <exception cref="HiveWireFormatException">Not a valid Frame payload.</exception>
    public static (Guid RequestId, uint FrameSeq, ReadOnlyMemory<byte> Frame) DecodeFrame(ReadOnlyMemory<byte> payload)
    {
        var s = payload.Span;
        int pos = 0;
        var id = ReadId(s, ref pos);
        if (s.Length - pos < 4) throw new HiveWireFormatException($"Frame: truncated at FrameSeq (offset {pos}, {s.Length - pos} bytes left)");
        uint seq = BinaryPrimitives.ReadUInt32LittleEndian(s[pos..]); pos += 4;
        var (start, length) = ReadBytes(s, ref pos, "Frame");
        var extensions = ReadExtensions(payload, pos, "Frame");
        for (int i = 0; i < extensions.Count; i++)
        {
            switch (extensions[i].Tag)
            {
                // A Frame field added later: `case FrameXxxTag: xxx = ...; break;`
                default: break;   // unknown to this version: skipped (forward compatibility)
            }
        }
        return (id, seq, payload.Slice(start, length));
    }

    /// <summary>Decodes a Cancel payload. Unknown extension tags are skipped.</summary>
    /// <exception cref="HiveWireFormatException">Not a valid Cancel payload.</exception>
    public static Guid DecodeCancel(ReadOnlyMemory<byte> payload)
    {
        int pos = 0;
        var id = ReadId(payload.Span, ref pos);
        var extensions = ReadExtensions(payload, pos, "Cancel");
        for (int i = 0; i < extensions.Count; i++)
        {
            switch (extensions[i].Tag)
            {
                // A Cancel field added later: `case CancelXxxTag: xxx = ...; break;`
                default: break;   // unknown to this version: skipped (forward compatibility)
            }
        }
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

    /// <summary>The encoded size of an extension list, checked by <c>CanonicalWriter.Extensions</c>'s rules (and with its ArgumentException).</summary>
    private static int ExtensionsSize(IReadOnlyList<CanonicalExtension>? extensions)
    {
        if (extensions == null) return 4;
        if (extensions.Count > MaxExtensionCount) throw new ArgumentException($"{extensions.Count} extensions exceed the limit of {MaxExtensionCount}.", nameof(extensions));
        long total = 0;
        for (int i = 0; i < extensions.Count; i++)
        {
            if (i > 0 && extensions[i].Tag <= extensions[i - 1].Tag) throw new ArgumentException("Extension tags must be strictly ascending.", nameof(extensions));
            total += extensions[i].Value.Length;
        }
        if (total > MaxExtensionBytes) throw new ArgumentException($"{total} extension bytes exceed the limit of {MaxExtensionBytes}.", nameof(extensions));
        return 4 + extensions.Count * (2 + 4) + (int)total;
    }

    /// <summary>Writes an extension list already checked by <see cref="ExtensionsSize"/> into exactly the space it measured.</summary>
    private static void WriteExtensions(Span<byte> dest, IReadOnlyList<CanonicalExtension>? extensions)
    {
        int count = extensions?.Count ?? 0;
        BinaryPrimitives.WriteUInt32LittleEndian(dest, (uint)count);
        int pos = 4;
        for (int i = 0; i < count; i++)
        {
            var e = extensions![i];
            BinaryPrimitives.WriteUInt16LittleEndian(dest[pos..], e.Tag); pos += 2;
            BinaryPrimitives.WriteUInt32LittleEndian(dest[pos..], (uint)e.Value.Length); pos += 4;
            e.Value.Span.CopyTo(dest[pos..]); pos += e.Value.Length;
        }
    }

    /// <summary>
    /// Reads the extension list that ends every hive message, starting at <paramref name="pos"/>, and requires the payload to end with it.
    /// Values are slices of <paramref name="payload"/>. The empty list (every message today) is read here with no allocation; a non-empty one
    /// by Swarm's <c>CanonicalReader.Extensions</c>, so its rules (strictly ascending tags, the count and byte bounds) are Swarm's exactly.
    /// </summary>
    private static IReadOnlyList<CanonicalExtension> ReadExtensions(ReadOnlyMemory<byte> payload, int pos, string what)
    {
        var s = payload.Span;
        if (s.Length - pos == 4 && BinaryPrimitives.ReadUInt32LittleEndian(s[pos..]) == 0) return Array.Empty<CanonicalExtension>();
        var reader = new CanonicalReader(payload[pos..]);
        try
        {
            var list = reader.Extensions(MaxExtensionCount, MaxExtensionBytes);
            reader.End();
            return list;
        }
        catch (CanonicalFormatException ex) { throw new HiveWireFormatException($"{what}.Extensions (offset {pos}): {ex.Message}"); }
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
}
