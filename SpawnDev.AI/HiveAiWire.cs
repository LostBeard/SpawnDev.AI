namespace SpawnDev.AI;

/// <summary>
/// One protocol request crossing a hive peer channel (client to peer), the shape agreed with SpawnDev.Swarm:
/// <c>{ RequestId (16 bytes), Method, Path, Body }</c>. The peer answers with frames <c>{ RequestId, FrameSeq, Frame }</c>, where
/// FrameSeq counts 0, 1, 2 ... per request and Frame is the UTF-8 of <see cref="AiWireFrame.ToUtf8"/>; the client may send
/// <c>Cancel { RequestId }</c> at any time. How these three are encoded on the wire is the channel's business (Swarm owns it).
/// </summary>
/// <param name="RequestId">The request's id, unique per channel; 16 bytes on the wire (<see cref="HiveAiWire.WriteRequestId"/>).</param>
/// <param name="Method">HTTP-style method ("GET", "POST").</param>
/// <param name="Path">Route path, exactly as the HTTP host gets it ("/api/chat").</param>
/// <param name="Body">UTF-8 JSON, the same body the HTTP host gets; empty = no body.</param>
public sealed record HiveAiRequest(Guid RequestId, string Method, string Path, ReadOnlyMemory<byte> Body);

/// <summary>
/// RESERVED, not built (agreed with SpawnDev.Swarm, 2026-11-29): a per-request window grant, client to peer. In v1 a slow
/// consumer backs up the whole bulk channel (HiveAiClient.OnFrame runs on the channel's receive path, which is how
/// backpressure reaches the generator), so one slow request delays the others on that channel. If that matters, the peer
/// stops sending a request's frames once it has used its credit, and the client grants more as it consumes them. The
/// message type is reserved so adding it later is not a wire break.
/// </summary>
public sealed record HiveAiWindow(Guid RequestId, uint Credit);

/// <summary>Helpers for the hive wire contract.</summary>
public static class HiveAiWire
{
    /// <summary>Size of a request id on the wire.</summary>
    public const int RequestIdBytes = 16;

    /// <summary>Write a request id's 16 bytes (little-endian Guid layout, as <see cref="Guid.TryWriteBytes(Span{byte})"/>).</summary>
    public static void WriteRequestId(Guid id, Span<byte> destination)
    {
        if (!id.TryWriteBytes(destination)) throw new ArgumentException($"a request id needs {RequestIdBytes} bytes", nameof(destination));
    }

    /// <summary>Read a request id from its 16 bytes.</summary>
    public static Guid ReadRequestId(ReadOnlySpan<byte> source) => source.Length == RequestIdBytes
        ? new Guid(source)
        : throw new ArgumentException($"a request id is {RequestIdBytes} bytes, got {source.Length}", nameof(source));

    /// <summary>
    /// True for a frame that ends its request: "end", or a single "json" / "text" / "error" frame. Nothing follows a terminal frame
    /// (the hive server sends no "end" after a single-frame response, and none after an "error").
    /// </summary>
    public static bool IsTerminal(AiWireFrame frame) => frame.T is "end" or "json" or "text" or "error";
}
