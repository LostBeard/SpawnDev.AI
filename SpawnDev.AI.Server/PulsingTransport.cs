namespace SpawnDev.AI.Server;

/// <summary>
/// Writes a sign of life into a stream that has been silent for a while: reading a long prompt takes minutes on a weak chip, and tool markup is held back until it is
/// complete. MEASURED with Claude Code 2.1.357 (2026-12-23, stand-in servers): it gives up a silent stream after 300 s and asks again; with a ping every 10 s it waits
/// 610 s, and then gives up all the same (its API_TIMEOUT_MS changes neither). One write at a time: the sign comes from a timer, everything else from the generation.
/// </summary>
internal sealed class PulsingTransport : IAiServerTransport, IAsyncDisposable
{
    private readonly IAiServerTransport _inner;
    private readonly TimeSpan _every;
    private readonly Func<IAiServerTransport, Task> _sign;
    private readonly SemaphoreSlim _writing = new(1, 1);
    private readonly CancellationTokenSource _ended;
    private long _last;
    private bool _over;
    private Task _beating = Task.CompletedTask;
    private Task _late = Task.CompletedTask;

    /// <param name="every">How long a silence gets before a sign is written. Zero or less: never.</param>
    /// <param name="sign">Writes it, in the words of the protocol.</param>
    public PulsingTransport(IAiServerTransport inner, TimeSpan every, Func<IAiServerTransport, Task> sign)
    {
        (_inner, _every, _sign) = (inner, every, sign);
        _ended = CancellationTokenSource.CreateLinkedTokenSource(inner.Aborted);
    }

    public CancellationToken Aborted => _inner.Aborted;
    public Task WriteJsonAsync(int statusCode, object payload) => WriteAsync(() => _inner.WriteJsonAsync(statusCode, payload));
    public Task WriteJsonAsync(int statusCode, object payload, IReadOnlyDictionary<string, string> headers) => WriteAsync(() => _inner.WriteJsonAsync(statusCode, payload, headers));
    public Task WriteTextAsync(int statusCode, string text) => WriteAsync(() => _inner.WriteTextAsync(statusCode, text));
    public Task WriteEventAsync(string? eventName, object payload) => WriteAsync(() => _inner.WriteEventAsync(eventName, payload));
    public Task WriteRawAsync(string text) => WriteAsync(() => _inner.WriteRawAsync(text));

    public async Task StartEventStreamAsync(AiEventStreamKind kind)
    {
        await WriteAsync(() => _inner.StartEventStreamAsync(kind)).ConfigureAwait(false);
        if (_every > TimeSpan.Zero) _beating = BeatAsync();
    }

    /// <summary>
    /// Has the stream begin after this time if it has not by then: a model that loads for long, or a request before this one. A client sees no headers until then, and many give up. What is refused
    /// later is an event of the stream and no status any more.
    /// </summary>
    /// <param name="after">Zero or less: never by itself.</param>
    /// <param name="start">What begins the stream. It may be called by others too, and must then do so only once.</param>
    public void StartWithin(TimeSpan after, Func<Task> start)
    {
        if (after > TimeSpan.Zero) _late = LateAsync();
        async Task LateAsync()
        {
            try { await Task.Delay(after, _ended.Token).ConfigureAwait(false); await start().ConfigureAwait(false); }
            catch (Exception) { }   // the answer is over, or the client is gone: whoever writes next finds that out
        }
    }

    private async Task WriteAsync(Func<Task> write)
    {
        await _writing.WaitAsync().ConfigureAwait(false);
        try { await write().ConfigureAwait(false); }
        finally { _last = Environment.TickCount64; _writing.Release(); }
    }

    private async Task BeatAsync()
    {
        try
        {
            while (true)
            {
                var silent = TimeSpan.FromMilliseconds(Environment.TickCount64 - Volatile.Read(ref _last));
                if (silent < _every) { await Task.Delay(_every - silent, _ended.Token).ConfigureAwait(false); continue; }
                await WriteAsync(() => _ended.IsCancellationRequested ? Task.CompletedTask : _sign(_inner)).ConfigureAwait(false);
            }
        }
        catch (Exception) { }   // the stream has ended or the client is gone; the generation finds that out by its own next write
    }

    /// <summary>Ends the signs. Call it before the answer is over: nothing may follow the stream's last frame.</summary>
    public async ValueTask DisposeAsync()
    {
        if (_over) return;
        _over = true;
        await _ended.CancelAsync().ConfigureAwait(false);
        await _late.ConfigureAwait(false);      // first: it may begin the signs
        await _beating.ConfigureAwait(false);
        _ended.Dispose();
    }
}
