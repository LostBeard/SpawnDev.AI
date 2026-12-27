using System.Collections.Concurrent;

namespace SpawnDev.AI.Server;

/// <summary>
/// Sends one frame of a hive response: <paramref name="frameSeq"/> counts 0, 1, 2 ... per request and <paramref name="frame"/> is the UTF-8 of
/// <see cref="AiWireFrame.ToUtf8"/>, a fresh buffer per frame that the send may keep (no copy needed). The returned task completes when the
/// channel has taken the frame under its flow control; the transport awaits it before the next write, so a slow reader backs up into the generator.
/// </summary>
public delegate Task HiveFrameSend(uint frameSeq, ReadOnlyMemory<byte> frame, CancellationToken ct);

/// <summary>
/// <see cref="IAiServerTransport"/> over a hive peer channel (SpawnDev.Hive / SpawnDev.Swarm): each write is exactly one <see cref="AiWireFrame"/>
/// (the same mapping as the worker's <see cref="AiWorkerServer.FrameTransport"/>, both are <see cref="AiWireFrameTransport"/>), serialized to UTF-8
/// and AWAITED through the channel's send with the next FrameSeq. The terminal frame ends the response: "end" after a stream, or the single
/// json / text / error frame (<see cref="HiveAiWire.IsTerminal"/>); nothing is sent after it.
/// </summary>
/// <remarks>
/// ⚠️ The send is given <c>sendCancel</c> (the channel's lifetime), NOT <see cref="IAiServerTransport.Aborted"/>. After a Cancel the router still
/// writes the stream's tail (the generator returns what it produced, then the final done event and "end"), and the client waits for that terminal
/// frame; a send that honoured the already-cancelled Aborted would throw on the tail and leave the client waiting for a frame that never comes.
/// A closed channel fails its sends itself (and trips <c>sendCancel</c>).
/// </remarks>
public sealed class HiveAiServerTransport : AiWireFrameTransport
{
    private readonly HiveFrameSend _send;
    private readonly CancellationToken _sendCancel;
    private int _next;

    /// <param name="requestId">The request this transport answers (16 bytes on the wire).</param>
    /// <param name="send">The channel's frame send (flow controlled).</param>
    /// <param name="aborted">The request's Aborted: the host trips it on the client's Cancel or on channel close.</param>
    /// <param name="sendCancel">What the sends honour: the channel's lifetime (default none; the channel fails sends once closed).</param>
    public HiveAiServerTransport(Guid requestId, HiveFrameSend send, CancellationToken aborted, CancellationToken sendCancel = default)
        : base(aborted, endAfterTerminal: false)
    {
        RequestId = requestId;
        _send = send;
        _sendCancel = sendCancel;
    }

    /// <summary>The request this transport answers.</summary>
    public Guid RequestId { get; }

    /// <summary>Frames handed to the send so far (the next FrameSeq).</summary>
    public uint FramesSent => (uint)Volatile.Read(ref _next);

    /// <inheritdoc/>
    protected override Task EmitAsync(AiWireFrame frame)
    {
        uint seq = (uint)(Interlocked.Increment(ref _next) - 1);
        return _send(seq, frame.ToUtf8(), _sendCancel);
    }
}

/// <summary>What <see cref="HiveAiServerHost"/> did with one request (diagnostics and gates).</summary>
/// <param name="RequestId">The request.</param>
/// <param name="Method">Its method.</param>
/// <param name="Path">Its path.</param>
/// <param name="FramesSent">Frames handed to the channel.</param>
/// <param name="Cancelled">The client's Cancel tripped its Aborted.</param>
/// <param name="ChannelClosed">The channel closed while it was served.</param>
/// <param name="SendFailure">The channel's send failed (the response could not be finished), else null.</param>
public sealed record HiveAiServed(Guid RequestId, string Method, string Path, uint FramesSent, bool Cancelled, bool ChannelClosed, Exception? SendFailure)
{
    /// <summary><see cref="HiveAiServerHost.Allows"/> refused it: the peer got the 404 of an unknown route, and the server never saw it.</summary>
    public bool Refused { get; init; }
}

/// <summary>
/// What other members of a hive may ask of this one, unless the host decides otherwise (<see cref="HiveAiServerHost.Allows"/>): to answer chats and to make embeddings, which models it has, and what
/// an answer has made (<c>/ai/artifacts/{id}</c>). Not to download, add or delete models, to steer what is loaded, or to use its tools and voices.
/// </summary>
public static class HivePeerRoutes
{
    private static readonly HashSet<string> Known = new(StringComparer.Ordinal)
    {
        "GET /", "HEAD /", "GET /api/version", "GET /api/tags", "GET /v1/models", "GET /api/ps", "POST /api/show",
        "POST /api/chat", "POST /api/generate", "POST /v1/chat/completions", "POST /v1/completions", "POST /v1/responses", "POST /v1/messages", "POST /v1/messages/count_tokens",
        "POST /api/embed", "POST /api/embeddings", "POST /v1/embeddings",
    };

    /// <summary>Whether this request is one of them. The path is read as <see cref="AiApiRouter.TryHandleAsync"/> reads it.</summary>
    public static bool Allows(string method, string path)
    {
        int query = path.IndexOf('?');
        if (query >= 0) path = path[..query];
        path = path.TrimEnd('/');
        method = method.ToUpperInvariant();
        return Known.Contains($"{method} {(path.Length == 0 ? "/" : path)}") || method == "GET" && path.StartsWith("/ai/artifacts/", StringComparison.Ordinal);
    }
}

/// <summary>Serves one hive request onto its frame transport, to the terminal frame (<see cref="HiveAiServerHost"/>'s serving).</summary>
/// <param name="request">The request.</param>
/// <param name="t">Its transport (hive shape: the terminal frame ends the response).</param>
public delegate Task HiveAiServe(HiveAiRequest request, AiWireFrameTransport t);

/// <summary>
/// Serves a hive peer channel's requests: one host per channel. Each request gets a <see cref="HiveAiServerTransport"/> and is served either
/// by an <see cref="AiApiRouter"/> in this process, through the same serving and error mapping as the worker server
/// (<see cref="AiWireFrameTransport.ServeAsync"/>: an unknown route and a missing model are 404 json frames, any other failure an error frame),
/// or by an <see cref="IAiFrameChannel"/> whose frames are relayed (<see cref="AiFrameRelay"/>: the browser hive member, whose router lives in the
/// SharedWorker). <see cref="Cancel"/> trips one request's Aborted; <see cref="Close"/> (the channel went away) trips every request's.
/// </summary>
public sealed class HiveAiServerHost
{
    private readonly HiveAiServe _serve;
    private readonly Func<Guid, uint, ReadOnlyMemory<byte>, CancellationToken, Task> _send;
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _inFlight = new();
    private readonly CancellationTokenSource _closed = new();

    /// <param name="router">The protocol router (shared with every other transport of this server).</param>
    /// <param name="send">The channel's frame send: (requestId, frameSeq, frame UTF-8, ct); see <see cref="HiveFrameSend"/>.</param>
    public HiveAiServerHost(AiApiRouter router, Func<Guid, uint, ReadOnlyMemory<byte>, CancellationToken, Task> send)
        : this(RouterServe(router ?? throw new ArgumentNullException(nameof(router))), send) { }

    /// <param name="server">The server the requests go to, its answer frames relayed as they come (<see cref="AiFrameRelay.ServeAsync"/>):
    /// the browser's SharedWorker through <see cref="AiWorkerClient"/>.</param>
    /// <param name="send">The channel's frame send: (requestId, frameSeq, frame UTF-8, ct); see <see cref="HiveFrameSend"/>.</param>
    public HiveAiServerHost(IAiFrameChannel server, Func<Guid, uint, ReadOnlyMemory<byte>, CancellationToken, Task> send)
        : this(ChannelServe(server ?? throw new ArgumentNullException(nameof(server))), send) { }

    /// <param name="serve">Serves each request onto its transport.</param>
    /// <param name="send">The channel's frame send: (requestId, frameSeq, frame UTF-8, ct); see <see cref="HiveFrameSend"/>.</param>
    public HiveAiServerHost(HiveAiServe serve, Func<Guid, uint, ReadOnlyMemory<byte>, CancellationToken, Task> send)
    {
        _serve = serve ?? throw new ArgumentNullException(nameof(serve));
        _send = send ?? throw new ArgumentNullException(nameof(send));
    }

    /// <summary>Serving by a router in this process (<see cref="AiWireFrameTransport.ServeAsync"/>).</summary>
    public static HiveAiServe RouterServe(AiApiRouter router) => (request, t) => AiWireFrameTransport.ServeAsync(t, () => Task.FromResult(router),
        request.Method, request.Path, () => AiWireFrameTransport.ParseBody(request.Body));

    /// <summary>
    /// Serving by relaying another frame server's answer (<see cref="AiFrameRelay.ServeAsync"/>). The body is decoded from its UTF-8 to the string the
    /// channel takes (the worker's call marshals a string); an empty body is none.
    /// </summary>
    public static HiveAiServe ChannelServe(IAiFrameChannel server) => (request, t) => AiFrameRelay.ServeAsync(server, t, request.Method, request.Path,
        request.Body.IsEmpty ? null : System.Text.Encoding.UTF8.GetString(request.Body.Span));

    /// <summary>
    /// Whether the peer may ask this (method, path). A request that it refuses gets the 404 of an unknown route and never reaches the server; <see cref="Served"/> tells (<see cref="HiveAiServed.Refused"/>). <see cref="HivePeerRoutes.Allows"/> unless set.
    /// </summary>
    public Func<string, string, bool> Allows { get; set; } = HivePeerRoutes.Allows;

    /// <summary>Raised before each request is served (on the serving task, after it was registered): diagnostics and gates.</summary>
    public event Action<HiveAiRequest>? Serving;

    /// <summary>Carry response headers in the frames (default true); false is the red-check of the "h" field.</summary>
    public bool CarryHeaders { get; set; } = true;

    /// <summary>Raised after each request finished (on the serving task).</summary>
    public event Action<HiveAiServed>? Served;

    /// <summary>Requests being served now.</summary>
    public int InFlight => _inFlight.Count;

    /// <summary>The channel closed (<see cref="Close"/>).</summary>
    public bool IsClosed => _closed.IsCancellationRequested;

    /// <summary>
    /// Serve one request to its terminal frame. The request is registered, then this returns to the caller at once (the serving continues on the
    /// thread pool), so a Cancel delivered after the Request (in channel order) always finds it and the caller's receive loop is never held by
    /// the serving. Never throws for the request's own failures (they are frames); a send that failed is reported
    /// through <see cref="Served"/>.
    /// </summary>
    /// <exception cref="InvalidOperationException">The channel is closed, or the id is already in flight on it.</exception>
    public async Task ServeAsync(HiveAiRequest request)
    {
        if (_closed.IsCancellationRequested) throw new InvalidOperationException("the hive channel is closed");
        var cancel = new CancellationTokenSource();
        if (!_inFlight.TryAdd(request.RequestId, cancel))
        {
            cancel.Dispose();
            throw new InvalidOperationException($"request {request.RequestId} is already in flight on this channel");
        }
        // The caller is a channel's receive loop (Swarm's per-channel dispatch, the in-memory pipe's pump). Return to it now that the request
        // is registered. Without this yield the serving runs ON that loop until its first await that does not complete synchronously, and a
        // frame send the channel takes at once (Swarm below its high-water mark) completes synchronously: a Cancel queued behind this Request
        // would wait for it.
        await Task.Yield();
        using var aborted = CancellationTokenSource.CreateLinkedTokenSource(cancel.Token, _closed.Token);
        var t = new HiveAiServerTransport(request.RequestId, (seq, frame, ct) => _send(request.RequestId, seq, frame, ct), aborted.Token, _closed.Token)
        {
            CarryHeaders = CarryHeaders,
        };
        Exception? sendFailure = null;
        bool refused = false;
        try
        {
            Serving?.Invoke(request);
            if (Allows(request.Method, request.Path)) await _serve(request, t).ConfigureAwait(false);
            else
            {
                refused = true;
                await t.WriteJsonAsync(404, new { error = $"unknown route {request.Method} {request.Path}" }).ConfigureAwait(false);
                await t.EndAsync().ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            // Only the channel's own send failing gets here (both serves turn every request failure into a frame).
            sendFailure = ex;
        }
        finally
        {
            _inFlight.TryRemove(request.RequestId, out _);
            bool cancelled = cancel.IsCancellationRequested;
            cancel.Dispose();
            Served?.Invoke(new HiveAiServed(request.RequestId, request.Method, request.Path, t.FramesSent, cancelled, _closed.IsCancellationRequested, sendFailure) { Refused = refused });
        }
    }

    /// <summary>The client's Cancel: trips that request's Aborted. False when it is not in flight (already finished, or unknown).</summary>
    public bool Cancel(Guid requestId)
    {
        if (!_inFlight.TryGetValue(requestId, out var cts)) return false;
        try { cts.Cancel(); } catch (ObjectDisposedException) { return false; }
        return true;
    }

    /// <summary>The channel went away: trips every in-flight request's Aborted and refuses new ones.</summary>
    public void Close() => _closed.Cancel();
}
