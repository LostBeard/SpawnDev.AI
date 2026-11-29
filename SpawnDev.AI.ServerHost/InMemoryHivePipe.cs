using System.Collections.Concurrent;
using System.Threading.Channels;
using SpawnDev.AI;
using SpawnDev.AI.Server;

/// <summary>
/// A real in-process byte channel between a <see cref="HiveAiClient"/> and a <see cref="HiveAiServerHost"/>, standing in for SpawnDev.Swarm's peer
/// channel until it plugs in. Nothing here is a mock of the system under test: the client, the host, the transport and the router are the production
/// classes, and every frame crosses as the UTF-8 bytes the transport serialized.
/// </summary>
/// <remarks>
/// <para>
/// Peer to client: frames go into one of two FIFO queues (the "control" and "bulk" channels). Each queue keeps its own order; with
/// <see cref="Shuffle"/> on, each frame is routed to a random queue and the delivery pump takes the head of a random non-empty queue, after letting up
/// to <see cref="HoldBack"/> frames gather, so frames arrive out of FrameSeq order across the two channels, as Swarm may deliver them.
/// </para>
/// <para>
/// Flow control: at most <c>capacity</c> frames are in the pipe. A send beyond that waits (<see cref="BlockedSends"/> counts them) until the pump
/// has delivered one, and the pump delivers by calling <see cref="HiveAiClient.OnFrame"/>, which runs the consumer's callbacks; so a slow consumer
/// stops the pump, the pipe fills, and the server's awaited send holds the generator.
/// </para>
/// <para>Client to peer: Request and Cancel go through one ordered queue, so a Cancel never overtakes its Request.</para>
/// </remarks>
internal sealed class InMemoryHivePipe : IAsyncDisposable
{
    private readonly object _lock = new();
    private readonly Queue<(Guid Id, uint Seq, ReadOnlyMemory<byte> Frame)>[] _queues = { new(), new() };
    private readonly SemaphoreSlim _capacity;
    private readonly SemaphoreSlim _available = new(0);
    private readonly CancellationTokenSource _closed = new();
    private readonly Channel<(HiveAiRequest? Request, Guid CancelId)> _up = Channel.CreateUnbounded<(HiveAiRequest?, Guid)>(new UnboundedChannelOptions { SingleReader = true });
    private readonly ConcurrentBag<Task> _serving = new();
    private readonly Dictionary<Guid, uint> _highestDelivered = new();
    private readonly Random _rng;
    private readonly Task _downPump;
    private readonly Task _upPump;
    private int _queued, _peakQueued, _blockedSends, _outOfOrder, _delivered;

    /// <param name="router">The router the peer serves with.</param>
    /// <param name="capacity">Frames the pipe holds before a send waits.</param>
    /// <param name="shuffle">Deliver out of order across the two channels.</param>
    /// <param name="seed">The shuffle's seed (a run is reproducible).</param>
    public InMemoryHivePipe(AiApiRouter router, int capacity = 16, bool shuffle = false, int seed = 1)
    {
        _capacity = new SemaphoreSlim(capacity, capacity);
        Capacity = capacity;
        Shuffle = shuffle;
        _rng = new Random(seed);
        Host = new HiveAiServerHost(router, SendFrameAsync);
        Client = new HiveAiClient(SendRequestAsync, SendCancelAsync);
        _downPump = Task.Run(DownPumpAsync);
        _upPump = Task.Run(UpPumpAsync);
    }

    /// <summary>The client end.</summary>
    public HiveAiClient Client { get; }

    /// <summary>The peer end.</summary>
    public HiveAiServerHost Host { get; }

    /// <summary>The pipe's frame capacity.</summary>
    public int Capacity { get; }

    /// <summary>Deliver out of order across the two channels.</summary>
    public bool Shuffle { get; }

    /// <summary>With <see cref="Shuffle"/>, how many frames the pump lets gather before it picks one (fewer once the sender goes quiet for <see cref="IdleMs"/>).</summary>
    public int HoldBack { get; init; } = 6;

    /// <summary>How long the shuffling pump waits for more frames before delivering what it holds.</summary>
    public int IdleMs { get; init; } = 15;

    /// <summary>False: requests reach no host (a unit check answers them itself through <see cref="SendFrameAsync"/>).</summary>
    public bool ServeRequests { get; init; } = true;

    /// <summary>Every frame the peer sent: (request, seq, bytes) - the bytes exactly as the transport handed them over.</summary>
    public ConcurrentQueue<(Guid Id, uint Seq, byte[] Frame)> SentFrames { get; } = new();

    /// <summary>Every request the client sent.</summary>
    public ConcurrentQueue<HiveAiRequest> SentRequests { get; } = new();

    /// <summary>Frames delivered with a FrameSeq below one already delivered for the same request.</summary>
    public int OutOfOrderDeliveries => Volatile.Read(ref _outOfOrder);

    /// <summary>Frames delivered.</summary>
    public int Delivered => Volatile.Read(ref _delivered);

    /// <summary>Sends that found the pipe full and waited.</summary>
    public int BlockedSends => Volatile.Read(ref _blockedSends);

    /// <summary>The most frames the pipe held at once.</summary>
    public int PeakQueued => Volatile.Read(ref _peakQueued);

    /// <summary>The pipe was closed.</summary>
    public bool IsClosed => _closed.IsCancellationRequested;

    /// <summary>Close the channel: queued frames are dropped, sends fail, the host trips every request's Aborted, the client fails its in-flight calls.</summary>
    public void Close(string reason)
    {
        if (_closed.IsCancellationRequested) return;
        _closed.Cancel();
        lock (_lock) { foreach (var q in _queues) q.Clear(); _queued = 0; }
        _up.Writer.TryComplete();
        Host.Close();
        Client.OnChannelClosed(reason);
    }

    /// <summary>The peer-to-client frame send (the host's send; a unit check also writes a transport straight into it).</summary>
    internal async Task SendFrameAsync(Guid id, uint seq, ReadOnlyMemory<byte> frame, CancellationToken ct)
    {
        if (_closed.IsCancellationRequested) throw new IOException("the in-memory hive pipe is closed");
        if (_capacity.CurrentCount == 0) Interlocked.Increment(ref _blockedSends);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _closed.Token);
        try { await _capacity.WaitAsync(linked.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (_closed.IsCancellationRequested) { throw new IOException("the in-memory hive pipe closed while a frame waited for room"); }
        // The transport gives a fresh array per frame, so the pipe holds the very bytes it was handed (no copy); the tap keeps a reference too.
        byte[] bytes = System.Runtime.InteropServices.MemoryMarshal.TryGetArray(frame, out var seg) && seg.Offset == 0 && seg.Count == seg.Array!.Length
            ? seg.Array : frame.ToArray();
        SentFrames.Enqueue((id, seq, bytes));
        lock (_lock)
        {
            if (_closed.IsCancellationRequested) { _capacity.Release(); throw new IOException("the in-memory hive pipe is closed"); }
            _queues[Shuffle ? _rng.Next(2) : 0].Enqueue((id, seq, bytes));
            _queued++;
            if (_queued > _peakQueued) _peakQueued = _queued;
        }
        _available.Release();
    }

    private async Task DownPumpAsync()
    {
        var ct = _closed.Token;
        int known = 0;
        try
        {
            while (true)
            {
                if (known == 0) { await _available.WaitAsync(ct).ConfigureAwait(false); known = 1; }
                if (Shuffle)
                    while (known < HoldBack && await _available.WaitAsync(IdleMs, ct).ConfigureAwait(false)) known++;
                (Guid Id, uint Seq, ReadOnlyMemory<byte> Frame) item;
                lock (_lock)
                {
                    if (_queued == 0) { known = 0; continue; }   // dropped by Close
                    int q = !Shuffle ? 0
                        : _queues[0].Count == 0 ? 1
                        : _queues[1].Count == 0 ? 0
                        : _rng.Next(2);
                    item = _queues[q].Dequeue();
                    _queued--;
                }
                known--;
                if (_highestDelivered.TryGetValue(item.Id, out var hi) && item.Seq < hi) Interlocked.Increment(ref _outOfOrder);
                if (!_highestDelivered.TryGetValue(item.Id, out hi) || item.Seq > hi) _highestDelivered[item.Id] = item.Seq;
                Interlocked.Increment(ref _delivered);
                try { Client.OnFrame(item.Id, item.Seq, item.Frame.Span); }
                catch (Exception ex) { Console.WriteLine($"  [pipe] OnFrame threw: {ex.GetType().Name}: {ex.Message}"); }
                _capacity.Release();
            }
        }
        catch (OperationCanceledException) { }
    }

    private Task SendRequestAsync(HiveAiRequest request, CancellationToken ct)
    {
        if (_closed.IsCancellationRequested || !_up.Writer.TryWrite((request, Guid.Empty))) throw new IOException("the in-memory hive pipe is closed");
        SentRequests.Enqueue(request);
        return Task.CompletedTask;
    }

    private Task SendCancelAsync(Guid id)
    {
        if (_closed.IsCancellationRequested || !_up.Writer.TryWrite((null, id))) throw new IOException("the in-memory hive pipe is closed");
        return Task.CompletedTask;
    }

    private async Task UpPumpAsync()
    {
        await foreach (var (request, cancelId) in _up.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            if (request != null) { if (ServeRequests) _serving.Add(Host.ServeAsync(request)); }   // registers the request before it awaits, so a later Cancel finds it
            else Host.Cancel(cancelId);
        }
    }

    public async ValueTask DisposeAsync()
    {
        Close("disposed");
        try { await Task.WhenAll(_serving.Append(_downPump).Append(_upPump)).WaitAsync(TimeSpan.FromSeconds(60)).ConfigureAwait(false); }
        catch (Exception ex) { Console.WriteLine($"  [pipe] dispose: {ex.GetType().Name}: {ex.Message}"); }
    }
}
