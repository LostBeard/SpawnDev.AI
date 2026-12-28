using SpawnDev.AI.Server;
using SpawnDev.Swarm.Registry;
using SpawnDev.Swarm.Transport;

namespace SpawnDev.AI.Hive;

/// <summary>One Frame message as the binding saw it (diagnostics and gates). <see cref="Frame"/> is the AiWireFrame UTF-8, not copied.</summary>
/// <param name="RequestId">The request.</param>
/// <param name="FrameSeq">The frame's sequence number within the request.</param>
/// <param name="Channel">The Swarm channel it travelled on.</param>
/// <param name="PayloadBytes">The encoded Frame payload's size (what decided the channel).</param>
/// <param name="Frame">The frame bytes.</param>
public readonly record struct HiveSwarmFrame(Guid RequestId, uint FrameSeq, SwarmChannelKind Channel, int PayloadBytes, ReadOnlyMemory<byte> Frame);

/// <summary>
/// Binds SpawnDev.AI's hive transport to an authenticated <see cref="SwarmSession"/> (the message types and payloads are
/// <see cref="HiveSwarmWire"/>'s):
/// <list type="bullet">
/// <item>Serve: registers Request (0x100) and Cancel (0x102); each Request is served by a <see cref="HiveAiServerHost"/> over the router, its
/// frames go out as Frame (0x101) through <see cref="SwarmSession.SendAsync"/> (Control, or Bulk over <see cref="HiveSwarmWire.BulkThresholdBytes"/>),
/// a Cancel trips that request's Aborted, and the session closing closes the host.</item>
/// <item>Connect: a <see cref="HiveAiClient"/> whose requests and cancels go out as 0x100 / 0x102 on Control (a large request on Bulk, and then the cancels there, too) and whose frames come in from 0x101
/// (both channels); the session closing fails every in-flight call with <see cref="HiveChannelClosedException"/> carrying Swarm's close reason.</item>
/// </list>
/// Create the binding BEFORE <see cref="SwarmSession.Start"/>: Swarm takes registrations and range reservations only before it starts, and
/// a binding created on a started session throws <see cref="InvalidOperationException"/>. Every binding reserves SpawnDev.AI's type range
/// (<see cref="HiveSwarmWire.Reserve"/>, 0x100-0x1FF), so a message type a newer peer adds there is dropped and counted
/// (<see cref="SwarmSession.IgnoredMessages"/>) instead of closing the session. One session may serve and connect at once
/// (<see cref="ServeAndConnect"/>): each side then registers all three types.
/// </summary>
/// <remarks>
/// <para>
/// Swarm runs each channel's handlers one at a time and awaits them, so no handler here waits for anything: a Request is handed to the host
/// (which registers it and returns, so a Cancel behind it on Control is handled at once), and a Frame is delivered to the client synchronously.
/// A handler that threw would stop that channel's dispatch loop for good while the session stayed open, so every handler catches; a payload
/// that does not decode, or a Request id already in flight, is a protocol violation: <see cref="ProtocolError"/> is set and the session closed.
/// </para>
/// <para>
/// Flow control (Swarm 0.1.0-local.4+): per-channel session credit. A frame's credit returns only after its handler returns
/// (<see cref="SwarmSession.ReceiveWindowFrames"/>), so a client whose frame callbacks are slow makes the peer's <c>SendAsync</c> wait, the
/// transport's send await it, and the generator stop at its next write: real backpressure, browser included. It is per CHANNEL, not per
/// request: one slow request holds up the others on its channel. The reserved Window message (<see cref="HiveSwarmWire.WindowType"/>) is
/// for per-request windows if that ever matters.
/// </para>
/// </remarks>
public sealed class HiveSwarmBinding
{
    private int _closed;
    private long _sentControl, _sentBulk, _received, _bulkRequests;

    private HiveSwarmBinding(SwarmSession session, HiveAiServe? serve, bool connect)
    {
        Session = session;
        // Forward compatibility (Swarm 0.2.5): a type a newer peer added in 0x100-0x1FF is dropped and counted (IgnoredMessages), not a session
        // close. First, so a binding attached to a session that already started fails here with HiveSwarmWire.Reserve's explanation, before
        // any registration (Swarm takes reservations and registrations only before Start).
        HiveSwarmWire.Reserve(session);
        if (serve != null)
        {
            Host = new HiveAiServerHost(serve, SendFrameAsync);
            session.Register(HiveSwarmWire.RequestType, SwarmRole.Worker, OnRequest);
            session.Register(HiveSwarmWire.CancelType, SwarmRole.Worker, OnCancel);
        }
        if (connect)
        {
            Client = new HiveAiClient(SendRequestAsync, SendCancelAsync);
            session.Register(HiveSwarmWire.FrameType, SwarmRole.Worker, OnFrame);
        }
        _ = session.Closed.ContinueWith(t => OnSessionClosed(t.Result), CancellationToken.None,
            TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);
    }

    /// <summary>Serve this session's requests with <paramref name="router"/> (the peer is a hive client). Call before <see cref="SwarmSession.Start"/> (else <see cref="InvalidOperationException"/>).</summary>
    public static HiveSwarmBinding Serve(SwarmSession session, AiApiRouter router) => new(session, HiveAiServerHost.RouterServe(router ?? throw new ArgumentNullException(nameof(router))), connect: false);

    /// <summary>
    /// Serve this session's requests with the server behind <paramref name="server"/>, its answer frames relayed as they come (the browser hive member: the
    /// SharedWorker's handlers through <see cref="AiWorkerClient"/>; <see cref="AiFrameRelay"/>). Call before <see cref="SwarmSession.Start"/>.
    /// </summary>
    public static HiveSwarmBinding Serve(SwarmSession session, IAiFrameChannel server) => new(session, HiveAiServerHost.ChannelServe(server ?? throw new ArgumentNullException(nameof(server))), connect: false);

    /// <summary>Call the peer's server over this session (<see cref="Client"/>). Call before <see cref="SwarmSession.Start"/> (else <see cref="InvalidOperationException"/>).</summary>
    public static HiveSwarmBinding Connect(SwarmSession session) => new(session, null, connect: true);

    /// <summary>Both: serve the peer's requests and call the peer's server on one session. Call before <see cref="SwarmSession.Start"/> (else <see cref="InvalidOperationException"/>).</summary>
    public static HiveSwarmBinding ServeAndConnect(SwarmSession session, AiApiRouter router) => new(session, HiveAiServerHost.RouterServe(router ?? throw new ArgumentNullException(nameof(router))), connect: true);

    /// <summary>Both, serving with the server behind <paramref name="server"/> (see <see cref="Serve(SwarmSession, IAiFrameChannel)"/>). Call before <see cref="SwarmSession.Start"/>.</summary>
    public static HiveSwarmBinding ServeAndConnect(SwarmSession session, IAiFrameChannel server) => new(session, HiveAiServerHost.ChannelServe(server ?? throw new ArgumentNullException(nameof(server))), connect: true);

    /// <summary>The session.</summary>
    public SwarmSession Session { get; }

    /// <summary>The serving half (null when the binding only connects).</summary>
    public HiveAiServerHost? Host { get; }

    /// <summary>The calling half (null when the binding only serves).</summary>
    public HiveAiClient? Client { get; }

    /// <summary>The protocol violation that made this side close the session, else null.</summary>
    public string? ProtocolError { get; private set; }

    /// <summary>The text the in-flight calls were failed with once the session closed ("Swarm session closed: &lt;reason&gt;"), else null.</summary>
    public string? CloseReason { get; private set; }

    /// <summary>Frames this side sent on Control.</summary>
    public long FramesSentControl => Interlocked.Read(ref _sentControl);

    /// <summary>Frames this side sent on Bulk.</summary>
    public long FramesSentBulk => Interlocked.Read(ref _sentBulk);

    /// <summary>Frames this side received.</summary>
    public long FramesReceived => Interlocked.Read(ref _received);

    /// <summary>Raised after each Frame was handed to Swarm (on the serving task).</summary>
    public event Action<HiveSwarmFrame>? FrameSent;

    /// <summary>Raised for each Frame received, before the client gets it (on the channel's dispatch loop; keep it short).</summary>
    public event Action<HiveSwarmFrame>? FrameReceived;

    /// <summary>Raised for each Request received, before it is served (on the Control dispatch loop; keep it short).</summary>
    public event Action<HiveAiRequest>? RequestReceived;

    // ------------------------------------------------------------------ serve

    private async Task SendFrameAsync(Guid requestId, uint frameSeq, ReadOnlyMemory<byte> frame, CancellationToken ct)
    {
        var payload = HiveSwarmWire.EncodeFrame(requestId, frameSeq, frame.Span);
        var channel = HiveSwarmWire.ChannelFor(payload.Length);
        await Session.SendAsync(HiveSwarmWire.FrameType, payload, channel, ct).ConfigureAwait(false);
        Interlocked.Increment(ref channel == SwarmChannelKind.Bulk ? ref _sentBulk : ref _sentControl);
        FrameSent?.Invoke(new HiveSwarmFrame(requestId, frameSeq, channel, payload.Length, frame));
    }

    private Task OnRequest(SwarmMessage m)
    {
        try
        {
            var request = HiveSwarmWire.DecodeRequest(m.Payload);
            RequestReceived?.Invoke(request);
            // Returns once the request is registered (HiveAiServerHost yields there), so the Cancel that may follow on Control finds it.
            _ = ObserveServingAsync(Host!.ServeAsync(request), request);
        }
        catch (Exception ex) { Violation($"a Request (Swarm seq {m.Seq}) could not be served: {ex.GetType().Name}: {ex.Message}"); }
        return Task.CompletedTask;
    }

    private async Task ObserveServingAsync(Task serving, HiveAiRequest request)
    {
        try { await serving.ConfigureAwait(false); }
        catch (InvalidOperationException) when (Host!.IsClosed) { /* the session closed under it: nothing to answer */ }
        catch (Exception ex) { Violation($"{request.Method} {request.Path} (request {request.RequestId}): {ex.Message}"); }
    }

    private Task OnCancel(SwarmMessage m)
    {
        try { Host!.Cancel(HiveSwarmWire.DecodeCancel(m.Payload)); }
        catch (Exception ex) { Violation($"a Cancel (Swarm seq {m.Seq}) is malformed: {ex.Message}"); }
        return Task.CompletedTask;
    }

    // ------------------------------------------------------------------ connect

    private async Task SendRequestAsync(HiveAiRequest request, CancellationToken ct)
    {
        var payload = HiveSwarmWire.EncodeRequest(request);
        // The peer would close the session over it, and with that end everybody's requests.
        if (payload.Length > Session.MaxMessageBytes) throw new NotSupportedException($"the request has {payload.Length / 1048576.0:F0} MB, and one message of the hive holds {Session.MaxMessageBytes >> 20}: "
            + "make its pictures smaller, or name those that were sent before by their ids");
        // A request with pictures is large, and nothing small may wait behind it (nor a hive's own messages). The peer takes a request from either channel.
        var channel = HiveSwarmWire.ChannelFor(payload.Length);
        if (channel == SwarmChannelKind.Bulk) Interlocked.Increment(ref _bulkRequests);
        try { await Session.SendAsync(HiveSwarmWire.RequestType, payload, channel, ct).ConfigureAwait(false); }
        catch (InvalidOperationException ex) when (Session.Closed.IsCompleted)
        {
            // Swarm refuses a send on a closed session before its Closed continuation has reached the client: close it here, same reason.
            OnSessionClosed(Session.Closed.Result);
            throw new HiveChannelClosedException($"the hive channel is closed ({CloseReason}); {request.Method} {request.Path} was not sent", ex);
        }
    }

    /// <summary>Requests this side sent on Bulk.</summary>
    public long RequestsSentBulk => Interlocked.Read(ref _bulkRequests);

    // On Control it can arrive before a large request that is still under way on Bulk, and would then stop nothing: so it follows it there as well. The peer ignores a cancel whose request it does not have.
    private async Task SendCancelAsync(Guid requestId)
    {
        await Session.SendAsync(HiveSwarmWire.CancelType, HiveSwarmWire.EncodeCancel(requestId), SwarmChannelKind.Control).ConfigureAwait(false);
        if (RequestsSentBulk > 0) await Session.SendAsync(HiveSwarmWire.CancelType, HiveSwarmWire.EncodeCancel(requestId), SwarmChannelKind.Bulk).ConfigureAwait(false);
    }

    private Task OnFrame(SwarmMessage m)
    {
        try
        {
            var (id, seq, frame) = HiveSwarmWire.DecodeFrame(m.Payload);
            Interlocked.Increment(ref _received);
            FrameReceived?.Invoke(new HiveSwarmFrame(id, seq, m.Channel, m.Payload.Length, frame));
            Client!.OnFrame(id, seq, frame.Span);
        }
        catch (Exception ex) { Violation($"a Frame (Swarm seq {m.Seq} on {m.Channel}) could not be delivered: {ex.GetType().Name}: {ex.Message}"); }
        return Task.CompletedTask;
    }

    // ------------------------------------------------------------------ lifetime

    private void Violation(string what)
    {
        if (ProtocolError == null) ProtocolError = what;
        Session.Close();
    }

    private void OnSessionClosed(SwarmCloseReason reason)
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        CloseReason = ProtocolError == null ? $"Swarm session closed: {reason}" : $"Swarm session closed: {reason}, protocol error: {ProtocolError}";
        Host?.Close();
        Client?.OnChannelClosed(CloseReason);
    }
}
