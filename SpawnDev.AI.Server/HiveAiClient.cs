using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;

namespace SpawnDev.AI.Server;

/// <summary>The hive channel closed while a request was in flight, or a request was sent on a closed channel.</summary>
public sealed class HiveChannelClosedException(string message, Exception? inner = null) : IOException(message, inner);

/// <summary>A peer broke the frame protocol for one request: a duplicate FrameSeq, a gap past <see cref="HiveAiClient.MaxReorderWindow"/>, or an unreadable frame.</summary>
public sealed class HiveProtocolException(string message, Exception? inner = null) : IOException(message, inner);

/// <summary>One reassembled hive response.</summary>
public sealed class HiveAiResponse
{
    /// <summary>The request's id.</summary>
    public required Guid RequestId { get; init; }
    /// <summary>The terminal json / text / error frame's status; 200 for a stream (ended by "end").</summary>
    public required int Status { get; init; }
    /// <summary>The response headers the server wrote (the "h" field; a 503's Retry-After), case-insensitive; empty when none.</summary>
    public required IReadOnlyDictionary<string, string> Headers { get; init; }
    /// <summary>"sse" | "ndjson" for a stream, else null.</summary>
    public string? StreamKind { get; init; }
    /// <summary>The frame that ended the response.</summary>
    public required AiWireFrame Terminal { get; init; }
    /// <summary>Every frame in FrameSeq order, terminal included (empty when the call took an onFrame callback instead).</summary>
    public required IReadOnlyList<AiWireFrame> Frames { get; init; }
    /// <summary>The caller cancelled; the peer ended the request early (what it produced is still here).</summary>
    public bool Cancelled { get; init; }
    /// <summary>The terminal frame's payload (json / text / error message); null for a stream.</summary>
    public string? Body => Terminal.T == "end" ? null : Terminal.Data;
}

/// <summary>
/// The client half of a hive peer channel (SpawnDev.Hive / SpawnDev.Swarm): sends a <see cref="HiveAiRequest"/> through an abstract send, takes the
/// peer's frames from the channel (<see cref="OnFrame"/>), puts them back in FrameSeq order, and offers the calls the UI makes on
/// <see cref="AiWorkerClient"/> (<see cref="SendAsync(string, string, string?, CancellationToken)"/>, <see cref="RequestJsonAsync"/>, <see cref="ChatStreamAsync"/>) over it.
/// </summary>
/// <remarks>
/// <para>
/// Frames may arrive out of order (Swarm carries them on two channels, control and bulk). Each request keeps a reorder buffer: a frame ahead of the
/// next expected FrameSeq waits there, at most <see cref="MaxReorderWindow"/> ahead; the in-order run is delivered as soon as it is complete. A
/// duplicate FrameSeq or a frame past the window fails that request with <see cref="HiveProtocolException"/> (and Cancels it on the peer).
/// </para>
/// <para>
/// Backpressure: <see cref="OnFrame"/> delivers synchronously, so the caller's frame / delta callback runs on the channel's receive path. A slow
/// consumer holds the receive loop, the channel's flow control stops taking frames, the peer's send does not complete, and the peer's
/// <see cref="HiveAiServerTransport"/> (which awaits every send) stops the generator at its next write. Keep callbacks short or hand off.
/// </para>
/// <para>
/// Cancelling a call's token sends Cancel and keeps reading: the peer's generator stops and ends the response with what it produced (the
/// <see cref="AiWorkerClient.ChatStreamAsync"/> contract: no throw, the deltas stay valid). A peer that has not ended it within
/// <see cref="CancelGrace"/> fails the call with <see cref="OperationCanceledException"/>. <see cref="OnChannelClosed"/> fails every in-flight
/// call with <see cref="HiveChannelClosedException"/>.
/// </para>
/// </remarks>
public sealed class HiveAiClient
{
    private static readonly JsonSerializerOptions J = new(JsonSerializerDefaults.Web);
    private readonly Func<HiveAiRequest, CancellationToken, Task> _sendRequest;
    private readonly Func<Guid, Task> _sendCancel;
    private readonly ConcurrentDictionary<Guid, Pending> _pending = new();
    private volatile string? _closedReason;
    private long _dropped;

    /// <param name="sendRequest">Sends a Request to the peer (flow controlled; the token is the caller's).</param>
    /// <param name="sendCancel">Sends Cancel { RequestId } to the peer.</param>
    public HiveAiClient(Func<HiveAiRequest, CancellationToken, Task> sendRequest, Func<Guid, Task> sendCancel)
    {
        _sendRequest = sendRequest;
        _sendCancel = sendCancel;
    }

    /// <summary>
    /// Put frames back in FrameSeq order (default true). False delivers them in arrival order with no checks: the red-check that proves the
    /// reordering is what makes an out-of-order channel give the right answer. Never turn it off otherwise.
    /// </summary>
    public bool Reorder { get; set; } = true;

    /// <summary>How far ahead of the next expected FrameSeq a frame may arrive (default 1024); past it the request fails as a protocol error.</summary>
    public int MaxReorderWindow { get; set; } = 1024;

    /// <summary>How long a cancelled call waits for the peer to end the request before it fails with <see cref="OperationCanceledException"/> (default 30 s).</summary>
    public TimeSpan CancelGrace { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Calls waiting for their terminal frame.</summary>
    public int InFlight => _pending.Count;

    /// <summary>Frames that arrived for no in-flight request (late frames after a terminal or a failure) and were dropped.</summary>
    public long DroppedFrames => Interlocked.Read(ref _dropped);

    /// <summary>The channel reported closed (<see cref="OnChannelClosed"/>); every later call fails.</summary>
    public bool IsClosed => _closedReason != null;

    /// <summary>
    /// The channel delivers one frame. Thread safe (each of the channel's receive loops may call it); delivery to the call's callbacks is in
    /// FrameSeq order and on the calling thread. <paramref name="frame"/> is parsed before this returns and not kept.
    /// </summary>
    public void OnFrame(Guid requestId, uint frameSeq, ReadOnlySpan<byte> frame)
    {
        if (!_pending.TryGetValue(requestId, out var p)) { Interlocked.Increment(ref _dropped); return; }
        AiWireFrame f;
        try { f = AiWireFrame.FromUtf8(frame); }
        catch (Exception ex)
        {
            lock (p.Gate) if (!p.Completed)
                Fail(p, new HiveProtocolException($"frame {frameSeq} of {p.Describe()} is not an AiWireFrame: {ex.Message}", ex), cancelPeer: true);
            return;
        }
        lock (p.Gate)
        {
            if (p.Completed) { Interlocked.Increment(ref _dropped); return; }
            if (!Reorder) { Deliver(p, f); return; }
            if (frameSeq < p.Next || (p.Held?.ContainsKey(frameSeq) ?? false))
            {
                Fail(p, new HiveProtocolException($"duplicate frame {frameSeq} of {p.Describe()} (frames below {p.Next} were delivered)"), cancelPeer: true);
                return;
            }
            if (frameSeq - p.Next >= (uint)Math.Max(1, MaxReorderWindow))
            {
                Fail(p, new HiveProtocolException($"frame {frameSeq} of {p.Describe()} arrived {frameSeq - p.Next} ahead of the next expected frame {p.Next}, "
                    + $"past the reorder window of {MaxReorderWindow}"), cancelPeer: true);
                return;
            }
            if (frameSeq != p.Next) { (p.Held ??= new())[frameSeq] = f; return; }
            Deliver(p, f);
            p.Next++;
            while (!p.Completed && p.Held != null && p.Held.Remove(p.Next, out var held))
            {
                Deliver(p, held);
                p.Next++;
            }
        }
    }

    /// <summary>The channel closed: every in-flight call fails with <see cref="HiveChannelClosedException"/>, and every later call too.</summary>
    public void OnChannelClosed(string? reason = null)
    {
        _closedReason ??= string.IsNullOrEmpty(reason) ? "closed" : reason;
        foreach (var p in _pending.Values)
            lock (p.Gate) if (!p.Completed)
                Fail(p, new HiveChannelClosedException($"the hive channel closed ({_closedReason}) while {p.Describe()} was in flight; {p.Delivered} frames had been delivered"),
                    cancelPeer: false);
    }

    /// <summary>Send one request and wait for its terminal frame; the response keeps every frame in order.</summary>
    public Task<HiveAiResponse> SendAsync(string method, string path, string? bodyJson = null, CancellationToken ct = default)
        => SendCoreAsync(method, path, ToUtf8(bodyJson), null, ct);

    /// <summary>Send one request; <paramref name="onFrame"/> gets every frame in FrameSeq order as it completes (the response's Frames stay empty).</summary>
    public Task<HiveAiResponse> SendAsync(string method, string path, string? bodyJson, Action<AiWireFrame> onFrame, CancellationToken ct = default)
        => SendCoreAsync(method, path, ToUtf8(bodyJson), onFrame ?? throw new ArgumentNullException(nameof(onFrame)), ct);

    /// <summary><see cref="SendAsync(string, string, string?, Action{AiWireFrame}, CancellationToken)"/> with a body already in UTF-8 (no string); onFrame null keeps the frames.</summary>
    public Task<HiveAiResponse> SendUtf8Async(string method, string path, ReadOnlyMemory<byte> body, Action<AiWireFrame>? onFrame = null, CancellationToken ct = default)
        => SendCoreAsync(method, path, body, onFrame, ct);

    /// <summary>Buffered JSON request: returns the response body, throws <see cref="HttpRequestException"/> (with the status) on a non-2xx status.</summary>
    public async Task<string> RequestJsonAsync(string method, string path, string? bodyJson = null, CancellationToken ct = default)
    {
        var r = await SendAsync(method, path, bodyJson, ct).ConfigureAwait(false);
        if (r.Status is not (>= 200 and < 300))
            throw new HttpRequestException($"{method} {path} -> {r.Status}: {r.Body}", null, (HttpStatusCode)r.Status);
        return r.Body ?? "";
    }

    /// <summary>
    /// Streams a chat completion (POST /api/chat) from the peer, exactly as <see cref="AiWorkerClient.ChatStreamAsync"/> does from the worker (the
    /// body and the frame reading are shared, <c>AiChatWire</c>). Returns the done reason; the text arrives through <paramref name="onDelta"/>.
    /// </summary>
    /// <param name="model">The model.</param>
    /// <param name="messages">The conversation.</param>
    /// <param name="options">Sampling and length.</param>
    /// <param name="onDelta">Each text delta, in order.</param>
    /// <param name="toolsJson">Tool definitions (turns token streaming off, see the worker client).</param>
    /// <param name="ct">Sends Cancel to the peer; the call then completes normally with what was produced (done reason "stop"), it does not throw.</param>
    /// <param name="onUsage">The final frame's token counts and timings.</param>
    public Task<string> ChatStreamAsync(string model, IReadOnlyList<AiChatMessage> messages,
        AiGenerationOptions? options = null, Action<string>? onDelta = null,
        IReadOnlyList<string>? toolsJson = null, CancellationToken ct = default, Action<AiChatUsage>? onUsage = null)
        => ChatStreamAsync(model, messages, resumeFinalMessage: false, options, onDelta, toolsJson, ct, onUsage);

    /// <summary>
    /// <see cref="ChatStreamAsync(string, IReadOnlyList{AiChatMessage}, AiGenerationOptions?, Action{string}?, IReadOnlyList{string}?, CancellationToken, Action{AiChatUsage}?)"/>
    /// with <paramref name="resumeFinalMessage"/>: true sends <c>resume_final_message</c> (<see cref="AiChatRequest.ResumeFinalMessage"/>), so the peer
    /// continues the trailing assistant message of <paramref name="messages"/> (output an interrupted request already produced) and the deltas are only
    /// the continuation. A refusal (409 model_not_assigned, 503 draining, 404, 400), before the stream or as an error event in it, throws
    /// <see cref="HttpRequestException"/> with that status.
    /// </summary>
    public async Task<string> ChatStreamAsync(string model, IReadOnlyList<AiChatMessage> messages, bool resumeFinalMessage,
        AiGenerationOptions? options = null, Action<string>? onDelta = null,
        IReadOnlyList<string>? toolsJson = null, CancellationToken ct = default, Action<AiChatUsage>? onUsage = null)
    {
        options ??= new AiGenerationOptions();
        var body = JsonSerializer.SerializeToUtf8Bytes(AiChatWire.ChatRequest(model, messages, options, toolsJson, resumeFinalMessage), J);
        var reader = new AiChatStreamReader(onDelta, onUsage);
        await SendCoreAsync("POST", "/api/chat", body, reader.OnFrame, ct).ConfigureAwait(false);
        if (reader.Error != null) throw new AiRequestException("/api/chat", reader.ErrorBody, reader.ErrorStatus);
        return reader.DoneReason;
    }

    /// <summary>
    /// While the user still types: reads the chat, so that its question waits for its own words only. Call it when the user goes on with an old chat, and when a picture is attached (again with all of them when another one is): it is looked
    /// at, too. A model that has too little room for the chat gets more now, not with the question. The question itself can be sent at any time: it goes on behind what is being read. Another message goes first and stops this.
    /// </summary>
    /// <param name="model">The model.</param>
    /// <param name="messages">The chat as the question will send it. A picture is in the last message, whose text can be empty. A chat that is opened again: its messages.</param>
    /// <param name="options">As the question will have them.</param>
    /// <param name="toolsJson">As the question will have them: they stand in front of the chat.</param>
    /// <param name="think">As the question will have it.</param>
    /// <param name="ct">Stops it, for example when the picture is taken away again. It does not throw then.</param>
    /// <exception cref="AiRequestException">The model cannot see, or a picture cannot be read.</exception>
    public async Task<AiReadAhead> ReadAheadAsync(string model, IReadOnlyList<AiChatMessage> messages, AiGenerationOptions? options = null, IReadOnlyList<string>? toolsJson = null, bool? think = null, AiLongPrompt longPrompt = AiLongPrompt.DropOldest, CancellationToken ct = default)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(AiChatWire.ChatRequest(model, messages, options ?? new(), toolsJson, think: think, longPrompt: longPrompt, ahead: true), J);
        var r = await SendCoreAsync("POST", "/api/chat", body, null, ct).ConfigureAwait(false);
        if (r.Status is not (>= 200 and < 300)) throw new AiRequestException("/api/chat", r.Body, r.Status);
        return AiChatWire.ReadAhead(r.Body);
    }

    private async Task<HiveAiResponse> SendCoreAsync(string method, string path, ReadOnlyMemory<byte> body, Action<AiWireFrame>? onFrame, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ThrowIfClosed(method, path);
        var p = new Pending(Guid.NewGuid(), method, path, onFrame);
        _pending[p.Id] = p;
        // A close that raced the registration: OnChannelClosed may have swept before this request was in the table.
        if (IsClosed)
        {
            lock (p.Gate) { p.Completed = true; _pending.TryRemove(p.Id, out _); }
            throw ClosedException(method, path);
        }
        try
        {
            await _sendRequest(new HiveAiRequest(p.Id, method, path, body), ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            lock (p.Gate) if (!p.Completed) { p.Completed = true; _pending.TryRemove(p.Id, out _); }
            if (IsClosed && ex is not HiveChannelClosedException) throw ClosedException(method, path, ex);
            throw;
        }
        using var reg = ct.CanBeCanceled ? ct.Register(() => OnCallerCancelled(p)) : default;
        return await p.Done.Task.ConfigureAwait(false);
    }

    private void OnCallerCancelled(Pending p)
    {
        lock (p.Gate)
        {
            if (p.Completed || p.Cancelled) return;
            p.Cancelled = true;
        }
        FireCancel(p.Id);
        _ = GraceAsync(p);
    }

    private async Task GraceAsync(Pending p)
    {
        try { await p.Done.Task.WaitAsync(CancelGrace).ConfigureAwait(false); }
        catch (TimeoutException)
        {
            lock (p.Gate) if (!p.Completed)
                Fail(p, new OperationCanceledException($"{p.Describe()} was cancelled and the peer did not end it within {CancelGrace.TotalSeconds:F0} s"), cancelPeer: false);
        }
        catch { /* the call's own failure, observed by its caller */ }
    }

    // Under p.Gate.
    private void Deliver(Pending p, AiWireFrame f)
    {
        p.Delivered++;
        if (f.T == "start") p.Kind = f.Kind;
        p.Frames?.Add(f);
        try { p.OnFrame?.Invoke(f); }
        catch (Exception ex) { Fail(p, ex, cancelPeer: true); return; }
        if (!HiveAiWire.IsTerminal(f)) return;
        p.Completed = true;
        _pending.TryRemove(p.Id, out _);
        p.Done.TrySetResult(new HiveAiResponse
        {
            RequestId = p.Id,
            Status = f.T == "end" ? 200 : f.Status,
            Headers = f.Headers is { } h ? new Dictionary<string, string>(h, StringComparer.OrdinalIgnoreCase) : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            StreamKind = p.Kind,
            Terminal = f,
            Frames = (IReadOnlyList<AiWireFrame>?)p.Frames ?? Array.Empty<AiWireFrame>(),
            Cancelled = p.Cancelled,
        });
    }

    // Under p.Gate.
    private void Fail(Pending p, Exception ex, bool cancelPeer)
    {
        p.Completed = true;
        _pending.TryRemove(p.Id, out _);
        p.Done.TrySetException(ex);
        if (cancelPeer) FireCancel(p.Id);
    }

    private void FireCancel(Guid id)
    {
        try
        {
            _sendCancel(id).ContinueWith(static t => _ = t.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
        catch { /* a Cancel that cannot be sent: the channel is gone, and so is the request on the peer */ }
    }

    private void ThrowIfClosed(string method, string path)
    {
        if (IsClosed) throw ClosedException(method, path);
    }

    private HiveChannelClosedException ClosedException(string method, string path, Exception? inner = null)
        => new($"the hive channel is closed ({_closedReason}); {method} {path} was not sent", inner);

    private static ReadOnlyMemory<byte> ToUtf8(string? json) => string.IsNullOrWhiteSpace(json) ? default : System.Text.Encoding.UTF8.GetBytes(json);

    private sealed class Pending(Guid id, string method, string path, Action<AiWireFrame>? onFrame)
    {
        public readonly Guid Id = id;
        public readonly string Method = method;
        public readonly string Path = path;
        public readonly Action<AiWireFrame>? OnFrame = onFrame;
        public readonly List<AiWireFrame>? Frames = onFrame == null ? new() : null;
        public readonly object Gate = new();
        public readonly TaskCompletionSource<HiveAiResponse> Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public uint Next;
        public Dictionary<uint, AiWireFrame>? Held;
        public bool Completed;
        public bool Cancelled;
        public int Delivered;
        public string? Kind;
        public string Describe() => $"{Method} {Path} (request {Id})";
    }
}
