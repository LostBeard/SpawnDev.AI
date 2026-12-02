using System.Threading.Channels;

namespace SpawnDev.AI.Server;

/// <summary>
/// A request channel to an AI server that answers in <see cref="AiWireFrame"/>s, the shape of every non-HTTP host: the browser's worker
/// (<see cref="AiWorkerClient"/>, over the SharedWorker's MessagePort). The browser hive member reaches the worker's whole handler core
/// through it (SpawnDev.AI.Hive's SpawnDevAiWorkerHiveHost and the hive serving relay), and a test can stand in a fake.
/// </summary>
public interface IAiFrameChannel
{
    /// <summary>
    /// Route one request (the HTTP surface's method, path with an optional query, and JSON body). <paramref name="onFrame"/> receives every frame
    /// in order, synchronously; the call returns after the last one (the worker shape: every response ends with an "end" frame, after a single
    /// json / text / error frame too). <paramref name="ct"/> is the request's abort (a stream then ends early with its tail, as over HTTP).
    /// </summary>
    Task SendAsync(string method, string path, string? bodyJson, Action<AiWireFrame> onFrame, CancellationToken ct = default);
}

/// <summary>
/// Serves a request by sending it on an <see cref="IAiFrameChannel"/> and relaying every frame it answers with onto another frame transport
/// (<see cref="AiWireFrameTransport.RelayAsync"/>): the browser hive member serves a hive peer's request with the SharedWorker's handlers this
/// way, with no router of its own in the tab. The frames keep their order; each relay is awaited before the next (the transport's flow control),
/// and a relay that fails (the peer's channel closed) cancels the request on the channel.
/// </summary>
/// <remarks>
/// The channel delivers frames through a synchronous callback (the worker posts them as messages; nothing on that side can wait for the hive
/// channel's credit), so frames the hive channel has not taken yet wait in an unbounded queue here. For chat that is a few hundred bytes per
/// token; a slow hive reader therefore holds memory in the tab rather than pausing the worker's generator, which the SharedWorker's message
/// boundary cannot do.
/// </remarks>
public static class AiFrameRelay
{
    /// <summary>
    /// Sends <paramref name="method"/> <paramref name="path"/> with <paramref name="bodyJson"/> on <paramref name="channel"/> with <paramref name="t"/>'s
    /// Aborted as its abort, relays every answer frame onto <paramref name="t"/>, and ends <paramref name="t"/>'s response: a channel that failed
    /// before a terminal frame is an error frame (500, the exception's message), as <see cref="AiWireFrameTransport.ServeAsync"/> maps a router failure.
    /// </summary>
    /// <returns>Completes when the response is ended on <paramref name="t"/>.</returns>
    /// <exception cref="Exception">Only <paramref name="t"/>'s own emit failing (a closed peer channel): there is then nobody left to tell.</exception>
    public static async Task ServeAsync(IAiFrameChannel channel, AiWireFrameTransport t, string method, string path, string? bodyJson)
    {
        ArgumentNullException.ThrowIfNull(channel);
        ArgumentNullException.ThrowIfNull(t);
        var queue = Channel.CreateUnbounded<AiWireFrame>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(t.Aborted);
        var pump = PumpAsync(queue.Reader, t, cancel);
        Exception? channelFailure = null;
        try { await channel.SendAsync(method, path, bodyJson, f => queue.Writer.TryWrite(f), cancel.Token).ConfigureAwait(false); }
        catch (Exception ex) { channelFailure = ex; }
        queue.Writer.TryComplete();
        await pump.ConfigureAwait(false);   // rethrows the transport's own emit failure
        if (channelFailure != null && !t.Terminal && !t.Ended) await t.ErrorAsync(channelFailure).ConfigureAwait(false);
        await t.EndAsync().ConfigureAwait(false);
    }

    private static async Task PumpAsync(ChannelReader<AiWireFrame> frames, AiWireFrameTransport t, CancellationTokenSource cancel)
    {
        try
        {
            while (await frames.WaitToReadAsync().ConfigureAwait(false))
                while (frames.TryRead(out var f))
                    await t.RelayAsync(f).ConfigureAwait(false);
        }
        catch
        {
            // The peer's channel is gone: stop the request on the far side too, then report the failure to the caller.
            try { cancel.Cancel(); } catch (ObjectDisposedException) { }
            throw;
        }
    }
}
