using System.Net;
using System.Text;
using System.Text.Json;
using SpawnDev.AI.Server;
using SpawnDev.Hive;
using SpawnDev.Hive.Planning;
using SpawnDev.Swarm.Transport;

namespace SpawnDev.AI.Hive;

/// <summary>One peer a <see cref="HiveChatRouter"/> tried for a request, and what happened.</summary>
/// <param name="Peer">The peer's name.</param>
/// <param name="Outcome">"409 model_not_assigned", "503 draining", "404", or "channel closed (Swarm session closed: PeerUnresponsive)" and so on.</param>
public sealed record HivePeerAttempt(string Peer, string Outcome)
{
    /// <inheritdoc/>
    public override string ToString() => $"{Peer}: {Outcome}";
}

/// <summary>No peer of the <see cref="HiveChatRouter"/> is left to serve a request: every one refused it, or its session closed. Never a hang.</summary>
public sealed class HiveNoPeerException(string message, IReadOnlyList<HivePeerAttempt> attempts, Exception? inner = null) : IOException(message, inner)
{
    /// <summary>Every peer tried, in order, and why it did not serve the request.</summary>
    public IReadOnlyList<HivePeerAttempt> Attempts { get; } = attempts;
}

/// <summary>A request's peer closed under it and the router is about to resend it to another peer (raised before the next peer is chosen).</summary>
/// <param name="Model">The model.</param>
/// <param name="From">The peer whose session closed.</param>
/// <param name="Reason">The close (HiveChannelClosedException's message, which carries Swarm's close reason).</param>
/// <param name="DeliveredChars">Text the caller had received from the stream before the close (0 for a non-streamed request); the next peer resumes after it.</param>
public sealed record HiveFailover(string Model, HiveChatPeer From, string Reason, int DeliveredChars);

/// <summary>A serving peer of a <see cref="HiveChatRouter"/>: a name and the <see cref="HiveAiClient"/> of its session.</summary>
public sealed class HiveChatPeer
{
    internal HiveChatPeer(string name, HiveAiClient client) { Name = name; Client = client; }

    /// <summary>The name (diagnostics and <see cref="HivePeerAttempt"/>).</summary>
    public string Name { get; }

    /// <summary>The peer's client (its session's <see cref="HiveSwarmBinding.Client"/>).</summary>
    public HiveAiClient Client { get; }

    /// <summary>Its session closed: the router never picks it again.</summary>
    public bool IsClosed => Client.IsClosed;

    /// <inheritdoc/>
    public override string ToString() => Name;
}

/// <summary>
/// The client side of the hive's chat routing (SpawnDev.Hive PLAN-Hive.md, Router): several serving peers (one <see cref="HiveAiClient"/> per peer
/// session), a pick per request, and FAILOVER when the chosen peer's session closes mid-request.
/// Two modes: STATIC (<see cref="HiveChatRouter()"/>, peers added with <see cref="Add"/>) and HIVE (the constructor that takes a <see cref="HiveNode"/>), whose
/// peer for each request comes from SpawnDev.Hive's placement (below). Static mode:
/// <list type="bullet">
/// <item>Pick: the first peer, in the order added, whose session is open and that does not refuse the model (409 model_not_assigned, 503 draining,
/// 404 unknown model). A refusal moves on to the next peer and the refusing peer is not tried again for that request. (The planner comes later.)</item>
/// <item>Failover: the peer's session closed while the request was in flight (<see cref="HiveChannelClosedException"/>: RemoteClosed, ConnectionLost,
/// PeerUnresponsive, ...). A non-streamed request is resent as it was to the next peer. A streamed one (<see cref="ChatStreamAsync"/>) is resent with
/// the text the caller already received as a trailing assistant message and <c>resume_final_message</c> (<see cref="AiChatRequest.ResumeFinalMessage"/>):
/// the next peer continues that message token for token, and its deltas are spliced onto what the caller has, so the caller sees ONE stream with no
/// restart and no repeated text.</item>
/// <item>No peer left: <see cref="HiveNoPeerException"/> naming every peer tried and why.</item>
/// </list>
/// Hive mode (SpawnDev.Hive PLAN-Hive, Router; findings D and E): the request's skill (<c>skillFor(model, adapter)</c>, e.g.
/// <see cref="SpawnDevAiHiveHost.SkillAsync(ModelRegistry, string, AdapterRef?, CancellationToken)"/>) is routed by
/// <see cref="HiveNode.PickAsync(HiveSkill, double, Guid, IReadOnlyCollection{string}?, CancellationToken)"/> with ONE request id for every attempt (demand counts it once).
/// <list type="bullet">
/// <item>The route's session is served through the client bound to it (<see cref="Bind"/>); a null session (the placement chose THIS member) is served
/// in process through the local router (<see cref="HiveLoopback"/>), with the same streaming, cancel and resume.</item>
/// <item>A refusal (409 model_not_assigned, 503 draining, 404) is a stale placement: <see cref="HiveNode.ReportStale"/> tells the coordinator, and the
/// next pick skips that peer only until a NEWER placement arrives (it may be loading the skill again), so a refusing peer is never excluded for good.</item>
/// <item>A session that closed under the request is the only exclusion (that request never goes back to it), and the request fails over as in static
/// mode: resent, or resumed from the delivered text. With no other peer placed, the pick waits for the coordinator to place the skill again.</item>
/// <item>No peer within <see cref="MaxAttempts"/> tries, or no placement within the node's PickTimeout: <see cref="HiveNoPeerException"/>.</item>
/// </list>
/// </summary>
/// <remarks>
/// <para>
/// Cancelling the token follows <see cref="HiveAiClient"/>'s contract while a peer holds the request: Cancel reaches it, it ends the response with what it
/// produced, and the call completes normally (a stream's done reason "stop"). A cancel that lands when no live peer holds the request (the peer's session
/// closed; the router is between peers) throws <see cref="OperationCanceledException"/> and nothing is resent. A cancel while the chosen peer is dead but not
/// yet detected as such completes when its session closes (Swarm's heartbeat: about 3-4 s on desktop), bounded by <see cref="HiveAiClient.CancelGrace"/>.
/// </para>
/// <para>
/// The splice's limits are the resume's (<see cref="AiChatRequest.ResumeFinalMessage"/>): the delivered text is re-tokenized on the next peer, so the
/// continuation equals the uninterrupted generation when that text's tokenization is the one the model produced; text a peer generated but had not yet
/// sent (held back for a possible stop string, a half UTF-8 sequence) is generated again by the next peer, never lost or doubled. A stop string that would
/// have spanned the splice is not seen; a sampled (non-greedy) stream continues validly but not identically.
/// </para>
/// </remarks>
public sealed class HiveChatRouter
{
    private readonly object _lock = new();
    private readonly List<HiveChatPeer> _peers = new();
    private readonly HiveNode? _node;
    private readonly Func<string, AdapterRef?, CancellationToken, Task<HiveSkill>>? _skillFor;
    private readonly HiveChatPeer? _local;
    private readonly Dictionary<SwarmSession, HiveChatPeer> _bySession = new(ReferenceEqualityComparer.Instance);

    /// <summary>A static-mode router: the peers are the ones <see cref="Add"/>ed, tried in that order.</summary>
    public HiveChatRouter() { }

    /// <summary>
    /// A hive-mode router: each request's peer is <paramref name="node"/>'s pick for the request's skill (<paramref name="skillFor"/> maps the chat request's
    /// model and its <c>adapter</c> field, null when it has none, to the skill whose key is the assignment id the hosts report). Bind every session the node is
    /// attached to (<see cref="Bind"/>). <paramref name="local"/>: this member's own router, which serves what the placement gives to THIS member; null for a
    /// member that hosts nothing (it is never placed on).
    /// </summary>
    public HiveChatRouter(HiveNode node, Func<string, AdapterRef?, CancellationToken, Task<HiveSkill>> skillFor, AiApiRouter? local = null)
    {
        _node = node ?? throw new ArgumentNullException(nameof(node));
        _skillFor = skillFor ?? throw new ArgumentNullException(nameof(skillFor));
        if (local != null) _local = new HiveChatPeer("self", new HiveLoopback(local).Client);
    }

    /// <summary>
    /// A hive-mode router whose local server is behind <paramref name="local"/> (the browser hive member: the SharedWorker through <see cref="AiWorkerClient"/>):
    /// what the placement gives to THIS member is served there, its frames relayed (<see cref="HiveLoopback(IAiFrameChannel)"/>). Otherwise as the other constructor.
    /// </summary>
    public HiveChatRouter(HiveNode node, Func<string, AdapterRef?, CancellationToken, Task<HiveSkill>> skillFor, IAiFrameChannel local)
    {
        _node = node ?? throw new ArgumentNullException(nameof(node));
        _skillFor = skillFor ?? throw new ArgumentNullException(nameof(skillFor));
        _local = new HiveChatPeer("self", new HiveLoopback(local ?? throw new ArgumentNullException(nameof(local))).Client);
    }

    /// <summary>Hive mode: the node the peers come from (null in static mode).</summary>
    public HiveNode? Node => _node;

    /// <summary>Hive mode: this member's own peer (the in-process router), or null.</summary>
    public HiveChatPeer? Local => _local;

    /// <summary>Hive mode: the seconds a request is expected to take, for the pick and the coordinator's demand, until peers report measured times. Default 2.</summary>
    public double ExpectedSecondsPerRequest { get; set; } = 2.0;

    /// <summary>Hive mode: the most tries one request makes (each refusal or closed session is one) before <see cref="HiveNoPeerException"/>. Default 16.</summary>
    public int MaxAttempts { get; set; } = 16;

    /// <summary>
    /// Hive mode: the client of <paramref name="binding"/>'s session (<see cref="HiveSwarmBinding.Connect"/> or <see cref="HiveSwarmBinding.ServeAndConnect"/>) serves
    /// the requests a pick routes to that session. Bind each session the node is attached to; one that closes is forgotten.
    /// </summary>
    public HiveChatPeer Bind(HiveSwarmBinding binding, string? name = null)
    {
        if (_node == null) throw new InvalidOperationException("Bind is for a hive-mode router (constructed with a HiveNode); a static router takes peers with Add.");
        ArgumentNullException.ThrowIfNull(binding);
        var client = binding.Client ?? throw new ArgumentException("the binding does not connect (HiveSwarmBinding.Serve): bind one made with Connect or ServeAndConnect", nameof(binding));
        var session = binding.Session;
        var peer = new HiveChatPeer(name ?? Convert.ToHexString(session.PeerDevicePublicKey)[..8].ToLowerInvariant(), client);
        lock (_lock) _bySession[session] = peer;
        _ = session.Closed.ContinueWith(_ => { lock (_lock) if (_bySession.TryGetValue(session, out var p) && ReferenceEquals(p, peer)) _bySession.Remove(session); },
            CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        return peer;
    }

    /// <summary>Resend a request whose peer's session closed (default true). False is the red-check: the request fails with that <see cref="HiveChannelClosedException"/>.</summary>
    public bool Failover { get; set; } = true;

    /// <summary>Raised when a peer's session closed under a request and the router is about to pick the next peer (synchronously, before the pick).</summary>
    public event Action<HiveFailover>? FailingOver;

    /// <summary>Raised when a request is sent to a peer: (peer, model, resumed text length; 0 for a fresh request).</summary>
    public event Action<HiveChatPeer, string, int>? Sending;

    /// <summary>The peers, in pick order.</summary>
    public IReadOnlyList<HiveChatPeer> Peers { get { lock (_lock) return _peers.ToList(); } }

    /// <summary>Adds a serving peer (last in pick order).</summary>
    public HiveChatPeer Add(string name, HiveAiClient client)
    {
        var p = new HiveChatPeer(name ?? throw new ArgumentNullException(nameof(name)), client ?? throw new ArgumentNullException(nameof(client)));
        lock (_lock) _peers.Add(p);
        return p;
    }

    /// <summary>Removes a peer (its in-flight requests are not affected).</summary>
    public bool Remove(HiveChatPeer peer) { lock (_lock) return _peers.Remove(peer); }

    /// <summary>
    /// A non-streamed request on any chat route (<c>/api/chat</c> with stream false, <c>/v1/chat/completions</c>, <c>/v1/messages</c>), its model read from
    /// the body's <c>model</c>. Refusals move on to the next peer; a peer whose session closes under it gets the same request resent to the next one. The
    /// response is the serving peer's (any other status, a 400 or a 500, is that peer's answer and is returned).
    /// </summary>
    /// <exception cref="HiveNoPeerException">Every peer refused or was closed.</exception>
    public async Task<HiveAiResponse> SendAsync(string method, string path, string bodyJson, CancellationToken ct = default)
    {
        string model;
        AdapterRef? adapter;
        using (var doc = JsonDocument.Parse(bodyJson))
        {
            model = doc.RootElement.TryGetProperty("model", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() ?? "" : "";
            adapter = ReadAdapter(doc.RootElement);
        }
        var body = Encoding.UTF8.GetBytes(bodyJson);
        if (_node != null) return await HiveSendAsync(method, path, body, model, adapter, ct).ConfigureAwait(false);
        var tried = new HashSet<HiveChatPeer>();
        var attempts = new List<HivePeerAttempt>();
        while (true)
        {
            var peer = Next(tried, attempts, model, $"{method} {path}", ct, delivered: 0);
            Sending?.Invoke(peer, model, 0);
            HiveAiResponse r;
            try { r = await peer.Client.SendUtf8Async(method, path, body, null, ct).ConfigureAwait(false); }
            catch (HiveChannelClosedException ex)
            {
                attempts.Add(new HivePeerAttempt(peer.Name, $"channel closed ({ex.Message})"));
                OnClosed(peer, model, ex, 0, ct);
                continue;
            }
            if (Refusal(r.Status, r.Body) is { } refused) { attempts.Add(new HivePeerAttempt(peer.Name, refused)); continue; }
            return r;
        }
    }

    /// <summary>
    /// Streams a chat completion (POST /api/chat, NDJSON) from the first peer that serves <paramref name="model"/>, failing over when its session closes:
    /// the next peer resumes the text already delivered (<c>resume_final_message</c>), and its deltas continue <paramref name="onDelta"/>'s stream.
    /// <paramref name="onUsage"/> is the final peer's report, which for a resumed stream counts the whole message (resumed plus new tokens).
    /// </summary>
    /// <returns>The done reason.</returns>
    /// <exception cref="HiveNoPeerException">Every peer refused or was closed (the message says how much text had been delivered).</exception>
    public async Task<string> ChatStreamAsync(string model, IReadOnlyList<AiChatMessage> messages, AiGenerationOptions? options = null,
        Action<string>? onDelta = null, IReadOnlyList<string>? toolsJson = null, CancellationToken ct = default, Action<AiChatUsage>? onUsage = null)
    {
        if (_node != null) return await HiveChatStreamAsync(model, messages, options, onDelta, toolsJson, ct, onUsage).ConfigureAwait(false);
        var delivered = new StringBuilder();
        var tried = new HashSet<HiveChatPeer>();
        var attempts = new List<HivePeerAttempt>();
        while (true)
        {
            var peer = Next(tried, attempts, model, "POST /api/chat (stream)", ct, delivered.Length);
            bool resume = delivered.Length > 0;
            // The prompt plus what the caller has: the next peer continues that assistant message rather than answering after it.
            var send = resume ? new List<AiChatMessage>(messages) { new AiChatMessage("assistant", delivered.ToString()) } : messages;
            Sending?.Invoke(peer, model, resume ? delivered.Length : 0);
            try
            {
                // Runs on the channel's receive path, in FrameSeq order; no delta arrives after the call failed (HiveAiClient completes it under its lock).
                return await peer.Client.ChatStreamAsync(model, send, resume, options, d => { delivered.Append(d); onDelta?.Invoke(d); }, toolsJson, ct, onUsage)
                    .ConfigureAwait(false);
            }
            catch (HiveChannelClosedException ex)
            {
                attempts.Add(new HivePeerAttempt(peer.Name, $"channel closed after {delivered.Length} delivered chars ({ex.Message})"));
                OnClosed(peer, model, ex, delivered.Length, ct);
            }
            catch (HttpRequestException ex) when (ex.StatusCode is { } status && Refusal((int)status, ex.Message) is { } refused)
            {
                attempts.Add(new HivePeerAttempt(peer.Name, refused));
            }
        }
    }

    // A session closed under a request: stop if the caller cancelled or failover is off, else tell the listeners and go on to the next peer.
    private void OnClosed(HiveChatPeer peer, string model, HiveChannelClosedException ex, int delivered, CancellationToken ct)
    {
        if (ct.IsCancellationRequested) throw new OperationCanceledException($"cancelled; {peer.Name}'s session closed under the request ({ex.Message})", ex, ct);
        if (!Failover) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(ex);
        FailingOver?.Invoke(new HiveFailover(model, peer, ex.Message, delivered));
    }

    // The next open peer not yet tried for this request, or HiveNoPeerException. Closed peers it passes are recorded once.
    private HiveChatPeer Next(HashSet<HiveChatPeer> tried, List<HivePeerAttempt> attempts, string model, string what, CancellationToken ct, int delivered)
    {
        ct.ThrowIfCancellationRequested();
        foreach (var p in Peers)
        {
            if (!tried.Add(p)) continue;
            if (p.IsClosed) { attempts.Add(new HivePeerAttempt(p.Name, "session closed before the request")); continue; }
            return p;
        }
        string tail = delivered > 0 ? $" ({delivered} chars of the stream had been delivered)" : "";
        throw new HiveNoPeerException(attempts.Count == 0
            ? $"no hive peer to serve {what} for model '{model}': the router has no peers{tail}"
            : $"no hive peer left to serve {what} for model '{model}'{tail}: {string.Join("; ", attempts)}", attempts);
    }

    // ------------------------------------------------------------------------------------------------ hive mode

    private async Task<HiveAiResponse> HiveSendAsync(string method, string path, byte[] body, string model, AdapterRef? adapter, CancellationToken ct)
    {
        var skill = await _skillFor!(model, adapter, ct).ConfigureAwait(false);
        var requestId = Guid.NewGuid();
        var exclude = new List<string>();
        var attempts = new List<HivePeerAttempt>();
        string what = $"{method} {path}";
        while (true)
        {
            var (route, peer) = await PickAsync(skill, requestId, exclude, attempts, model, what, 0, ct).ConfigureAwait(false);
            using (route)
            {
                Sending?.Invoke(peer, model, 0);
                HiveAiResponse r;
                try { r = await peer.Client.SendUtf8Async(method, path, body, null, ct).ConfigureAwait(false); }
                catch (HiveChannelClosedException ex)
                {
                    attempts.Add(new HivePeerAttempt(peer.Name, $"channel closed ({ex.Message})"));
                    exclude.Add(route.PeerId);
                    OnClosed(peer, model, ex, 0, ct);
                    continue;
                }
                if (Refusal(r.Status, r.Body) is { } refused)
                {
                    attempts.Add(new HivePeerAttempt(peer.Name, refused));
                    _node!.ReportStale(route.PeerId, skill.Key);
                    continue;
                }
                return r;
            }
        }
    }

    private async Task<string> HiveChatStreamAsync(string model, IReadOnlyList<AiChatMessage> messages, AiGenerationOptions? options, Action<string>? onDelta,
        IReadOnlyList<string>? toolsJson, CancellationToken ct, Action<AiChatUsage>? onUsage)
    {
        var skill = await _skillFor!(model, null, ct).ConfigureAwait(false);
        var requestId = Guid.NewGuid();
        var delivered = new StringBuilder();
        var exclude = new List<string>();
        var attempts = new List<HivePeerAttempt>();
        while (true)
        {
            var (route, peer) = await PickAsync(skill, requestId, exclude, attempts, model, "POST /api/chat (stream)", delivered.Length, ct).ConfigureAwait(false);
            using (route)
            {
                bool resume = delivered.Length > 0;
                // The prompt plus what the caller has: the next peer continues that assistant message rather than answering after it.
                var send = resume ? new List<AiChatMessage>(messages) { new AiChatMessage("assistant", delivered.ToString()) } : messages;
                Sending?.Invoke(peer, model, resume ? delivered.Length : 0);
                try
                {
                    return await peer.Client.ChatStreamAsync(model, send, resume, options, d => { delivered.Append(d); onDelta?.Invoke(d); }, toolsJson, ct, onUsage)
                        .ConfigureAwait(false);
                }
                catch (HiveChannelClosedException ex)
                {
                    attempts.Add(new HivePeerAttempt(peer.Name, $"channel closed after {delivered.Length} delivered chars ({ex.Message})"));
                    exclude.Add(route.PeerId);
                    OnClosed(peer, model, ex, delivered.Length, ct);
                }
                catch (HttpRequestException ex) when (ex.StatusCode is { } status && Refusal((int)status, ex.Message) is { } refused)
                {
                    attempts.Add(new HivePeerAttempt(peer.Name, refused));
                    _node!.ReportStale(route.PeerId, skill.Key);
                }
            }
        }
    }

    // One pick: the node's route and the client that serves it. A closed session costs a try and is excluded; an open session that was never bound is
    // the caller's wiring error.
    private async Task<(HiveRoute Route, HiveChatPeer Peer)> PickAsync(HiveSkill skill, Guid requestId, List<string> exclude, List<HivePeerAttempt> attempts,
        string model, string what, int delivered, CancellationToken ct)
    {
        string tail = delivered > 0 ? $" ({delivered} chars of the stream had been delivered)" : "";
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (attempts.Count >= MaxAttempts)
                throw new HiveNoPeerException($"no hive peer served {what} for model '{model}' (skill '{skill.Key}') within {MaxAttempts} tries{tail}: {string.Join("; ", attempts)}", attempts);
            HiveRoute route;
            try { route = await _node!.PickAsync(skill, ExpectedSecondsPerRequest, requestId, exclude, ct).ConfigureAwait(false); }
            catch (TimeoutException ex)
            {
                throw new HiveNoPeerException($"no hive peer is placed for {what} for model '{model}' (skill '{skill.Key}'){tail}: {ex.Message}" +
                    (attempts.Count > 0 ? $" Tried: {string.Join("; ", attempts)}" : ""), attempts, ex);
            }
            if (route.Session == null)
            {
                if (_local != null) return (route, _local);
                route.Dispose();
                throw new InvalidOperationException($"the hive placed skill '{skill.Key}' on this member, but this router has no local router to serve it (pass one to the constructor)");
            }
            HiveChatPeer? peer;
            lock (_lock) _bySession.TryGetValue(route.Session, out peer);
            if (peer != null && !peer.IsClosed) return (route, peer);
            route.Dispose();
            string shortId = route.PeerId[..Math.Min(8, route.PeerId.Length)];
            if (peer == null && !route.Session.Closed.IsCompleted)
                throw new InvalidOperationException($"the hive routed skill '{skill.Key}' to session {shortId}, which this router has no client for (Bind its HiveSwarmBinding)");
            attempts.Add(new HivePeerAttempt(peer?.Name ?? shortId, "session closed before the request"));
            exclude.Add(route.PeerId);
        }
    }

    // The chat body's optional "adapter" field, read as the server reads it (AiApiRouter.ReadChatAdapter): a name or path string, or { name | path, strength }.
    // A malformed one maps to no adapter here and is left to the serving peer, which answers 400.
    private static AdapterRef? ReadAdapter(JsonElement req)
    {
        if (req.ValueKind != JsonValueKind.Object || !req.TryGetProperty("adapter", out var a)) return null;
        if (a.ValueKind == JsonValueKind.String) return a.GetString() is { Length: > 0 } s ? new AdapterRef(s) : null;
        if (a.ValueKind != JsonValueKind.Object) return null;
        string? name = a.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString()
            : a.TryGetProperty("path", out var pth) && pth.ValueKind == JsonValueKind.String ? pth.GetString() : null;
        if (string.IsNullOrWhiteSpace(name)) return null;
        float strength = a.TryGetProperty("strength", out var st) && st.ValueKind == JsonValueKind.Number && st.TryGetSingle(out var f) && float.IsFinite(f) ? f : 1f;
        return new AdapterRef(name, strength);
    }

    // 409 model_not_assigned (or model_room: not enough memory there), 503 draining and 404 (a model this peer does not know) are refusals: another peer may serve it. Anything else is the answer.
    private static string? Refusal(int status, string? body) => status switch
    {
        409 => body?.Contains(AiRequestException.NoRoom) == true ? "409 model_room" : "409 model_not_assigned",
        503 => "503 draining",
        404 => "404 " + (body is { Length: > 120 } ? body[..120] : body),
        _ => null,
    };
}
