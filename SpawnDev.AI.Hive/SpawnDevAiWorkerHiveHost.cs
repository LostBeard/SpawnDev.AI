using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using SpawnDev.AI.Server;
using SpawnDev.Hive;
using SpawnDev.Hive.Planning;
using SpawnDev.Hive.Wire;

namespace SpawnDev.AI.Hive;

/// <summary>One Load directive a <see cref="SpawnDevAiWorkerHiveHost"/> carried out: the skill, how long the worker took, and the answer.</summary>
public sealed record SpawnDevAiWorkerHiveLoad(string SkillKey, TimeSpan Took, HiveAckStatus Status, string? Reason);

/// <summary>What a <see cref="SpawnDevAiWorkerHiveHost"/> advertises beyond the worker's state.</summary>
public sealed class SpawnDevAiWorkerHiveHostOptions
{
    /// <summary>
    /// The device memory the hive may plan with on this browser's GPU (the advert's <c>DeviceTotalBytes</c>). REQUIRED: a page cannot read its GPU's memory
    /// (WebGPU reports limits, not a total), so the app says what it is willing to give the hive.
    /// </summary>
    public long DeviceTotalBytes { get; init; }

    /// <summary>The budget applied to the worker's residency and advertised until the coordinator sends a share (SetBudget). Null = half of <see cref="DeviceTotalBytes"/>.</summary>
    public long? InitialShareBytes { get; init; }

    /// <summary>The physical device's id, when the app knows other hosts share it (finding F). Null (the default): this host is its own device.</summary>
    public string? DeviceId { get; init; }

    /// <summary>The backend string the planner matches a skill's required backend against. Default <c>WebGPU/browser</c>.</summary>
    public string Backend { get; init; } = "WebGPU/browser";

    /// <summary>Relative speed until telemetry exists (1 = a skill's expected seconds per request).</summary>
    public double SpeedFactor { get; init; } = 1.0;

    /// <summary>On mains power (preferred over battery on a tie).</summary>
    public bool PluggedIn { get; init; } = true;

    /// <summary>
    /// How often the worker's state is read to see changes the host did not make (another tab's request moving the queue and the telemetry, an eviction
    /// by another kind's load in the worker): each change raises <see cref="IHiveSkillHost.Changed"/>. Default 1 s. The read is the in-memory state only
    /// (GET /ai/hive/state?cached=0, no cache walk).
    /// </summary>
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(1);
}

/// <summary>
/// SpawnDev.AI's hive host (SpawnDev.Hive <see cref="IHiveSkillHost"/>) for the BROWSER hive member: the leading tab joins the hive, and the compute stays in
/// the SharedWorker (<see cref="AiWorkerServer"/>: one model set and one GPU queue for every tab), reached through <see cref="IAiFrameChannel"/>
/// (<see cref="AiWorkerClient"/>) over its MessagePort. The sibling of <see cref="SpawnDevAiHiveHost"/>, which directs an in-process registry; the state
/// mapping and the directive answers are the same code (<see cref="HiveHostMapping"/>).
/// <list type="bullet">
/// <item>Directives go to the worker's /ai/hive routes: Load = POST /ai/hive/load <c>{ id, mayEvict }</c> (the planner's victims that are still assignments
/// there), 409 model_room = Refused with what it would also need; Unload = POST /ai/hive/unload <c>{ id }</c>; SetBudget = POST /ai/hive/budget.</item>
/// <item>A Load directive is announced to the worker the moment it is dispatched (<see cref="Observe"/>: POST /ai/hive/expect on the port, before the node
/// acknowledges it), so a request routed here in the gap waits for the load instead of a 409: the worker's port is FIFO.</item>
/// <item>State = GET /ai/hive/state, mapped as the desktop host maps it.</item>
/// <item><see cref="IHiveSkillHost.Changed"/> (Seven's contract: HiveNode re-advertises on it) after every directive, pin, drain and budget, and whenever the
/// worker's state changes under it: a poll (<see cref="SpawnDevAiWorkerHiveHostOptions.PollInterval"/>) compares what an advert is built from (assignments
/// and their states, resident models, bytes, leases, last use, completed passes and timing, budget, queue, draining) and raises it on any difference, so
/// a load, an eviction, a budget trim and every request's telemetry reach the coordinator. <see cref="Refresh"/> polls at once (after a served request).</item>
/// <item><see cref="IHiveSkillHost.CanServeLocally"/> answers SYNCHRONOUSLY from the last state read (the router calls it inside Pick, under its lock):
/// true when every model of the skill is assigned and resident in the worker and it is not draining. Never a MessagePort round trip.</item>
/// </list>
/// Creating the host switches the worker's registry to Managed mode (the planner decides what it holds) and applies the initial share as its budget.
/// </summary>
public sealed class SpawnDevAiWorkerHiveHost : IHiveSkillHost, IAsyncDisposable
{
    private static readonly JsonSerializerOptions J = new(JsonSerializerDefaults.Web);
    private readonly IAiFrameChannel _worker;
    private readonly SpawnDevAiWorkerHiveHostOptions _o;
    private readonly ConcurrentDictionary<string, long> _plannedBytes = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<long> _budgetsApplied = new();
    private readonly ConcurrentQueue<SpawnDevAiWorkerHiveLoad> _loads = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly object _lock = new();
    private readonly SemaphoreSlim _pollGate = new(1, 1);
    private AiHiveState? _state;
    private string? _signature;
    private Task? _pollLoop;
    private long _polls, _pollFailures, _changedRaised;

    private SpawnDevAiWorkerHiveHost(IAiFrameChannel worker, SpawnDevAiWorkerHiveHostOptions options)
    {
        _worker = worker;
        _o = options;
    }

    /// <summary>
    /// The host for the worker behind <paramref name="worker"/>: switches its registry to Managed mode, applies the initial share
    /// (<see cref="SpawnDevAiWorkerHiveHostOptions.InitialShareBytes"/>, default half the device) as its budget before anything is advertised, reads its
    /// state, and starts the change poll.
    /// </summary>
    public static async Task<SpawnDevAiWorkerHiveHost> CreateAsync(IAiFrameChannel worker, SpawnDevAiWorkerHiveHostOptions options, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(worker);
        ArgumentNullException.ThrowIfNull(options);
        if (options.DeviceTotalBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(options), options.DeviceTotalBytes, "DeviceTotalBytes is required for a browser host (a page cannot read its GPU's memory).");
        long share = options.InitialShareBytes ?? options.DeviceTotalBytes / 2;
        if (share <= 0) throw new ArgumentOutOfRangeException(nameof(options), share, "The initial share must be a positive number of bytes.");
        var host = new SpawnDevAiWorkerHiveHost(worker, options);
        (await host.CallAsync("POST", "/ai/hive/mode", new { mode = "managed" }, ct).ConfigureAwait(false)).ThrowUnlessOk("switching the worker to Managed mode");
        (await host.CallAsync("POST", "/ai/hive/budget", new { bytes = share }, ct).ConfigureAwait(false)).ThrowUnlessOk("applying the initial share");
        await host.PollAsync(ct).ConfigureAwait(false);
        host._pollLoop = host.PollLoopAsync();
        return host;
    }

    /// <summary>The backend string it advertises.</summary>
    public string Backend => _o.Backend;

    /// <summary>The device memory it advertises.</summary>
    public long DeviceTotalBytes => _o.DeviceTotalBytes;

    /// <summary>The device id it advertises.</summary>
    public string? DeviceId => _o.DeviceId;

    /// <summary>Every budget a SetBudget directive applied, in order (diagnostics and gates).</summary>
    public IReadOnlyList<long> BudgetsApplied => _budgetsApplied.ToArray();

    /// <summary>Every Load directive this host carried out, in order, with how long the worker took and the answer (diagnostics and gates).</summary>
    public IReadOnlyList<SpawnDevAiWorkerHiveLoad> Loads => _loads.ToArray();

    /// <summary>The worker's state as last read (a poll, a directive's answer or <see cref="GetStateAsync"/>), or null before the first read.</summary>
    public AiHiveState? LastState { get { lock (_lock) return _state; } }

    /// <summary>State reads by the poll so far, and how many failed (diagnostics).</summary>
    public (long Polls, long Failures) PollCounts => (Interlocked.Read(ref _polls), Interlocked.Read(ref _pollFailures));

    /// <summary>How many times <see cref="Changed"/> was raised (diagnostics and gates).</summary>
    public long ChangedRaised => Interlocked.Read(ref _changedRaised);

    /// <inheritdoc/>
    public event Action? Changed;

    /// <summary>Raised after each state read with the state (on the reading task): load progress for the directive in flight.</summary>
    private event Action<AiHiveState>? StateRead;

    private void RaiseChanged()
    {
        Interlocked.Increment(ref _changedRaised);
        Changed?.Invoke();
    }

    /// <summary>
    /// The hive skill of a chat model on the worker's server: key and model key = the assignment id, bytes = what a load of it makes room for
    /// (GET /ai/hive/canfit: measured once it loaded there, else the provider's estimate), fit mode Sum. Nothing loads.
    /// </summary>
    public static async Task<HiveSkill> SkillAsync(IAiFrameChannel worker, string model, AdapterRef? adapter = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(worker);
        return HiveHostMapping.SkillOf(await CanFitAsync(worker, HiveHostMapping.ModelRefOf(model, adapter), ct).ConfigureAwait(false));
    }

    /// <summary><see cref="SkillAsync(IAiFrameChannel, string, AdapterRef?, CancellationToken)"/> on this host's worker.</summary>
    public Task<HiveSkill> SkillAsync(string model, AdapterRef? adapter = null, CancellationToken ct = default) => SkillAsync(_worker, model, adapter, ct);

    private static async Task<AiHiveFit> CanFitAsync(IAiFrameChannel worker, ModelRef m, CancellationToken ct)
    {
        var q = new StringBuilder("/ai/hive/canfit?model=").Append(Uri.EscapeDataString(m.Model));
        if (m.Adapters is { Count: > 0 } a)
            q.Append("&adapter=").Append(Uri.EscapeDataString(a[0].NameOrPath)).Append("&strength=").Append(a[0].Strength.ToString("R", System.Globalization.CultureInfo.InvariantCulture));
        var r = await CallAsync(worker, "GET", q.ToString(), null, ct).ConfigureAwait(false);
        r.ThrowUnlessOk($"sizing {m.Model}");
        return JsonSerializer.Deserialize<AiHiveFit>(r.Data!, J) ?? throw new FormatException("GET /ai/hive/canfit answered null");
    }

    /// <inheritdoc/>
    public async Task<HiveHostState> GetStateAsync()
    {
        var r = await CallAsync("GET", "/ai/hive/state", null, _stop.Token).ConfigureAwait(false);
        r.ThrowUnlessOk("reading the worker's hive state");
        var st = ParseState(r.Data!);
        Remember(st, raise: false);   // the node is reading it now: no Changed for what it is about to advertise
        return await HiveHostMapping.ToHostStateAsync(st, Backend, DeviceTotalBytes, _o.DeviceId, _o.SpeedFactor, _o.PluggedIn, -1, _plannedBytes,
            async a => (await CanFitAsync(_worker, HiveHostMapping.ModelRefOf(a), _stop.Token).ConfigureAwait(false)).Bytes).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>From the last state read only (<see cref="LastState"/>): the router calls this inside its pick, under its lock. Never a MessagePort round trip.</remarks>
    public bool CanServeLocally(HiveSkill skill)
    {
        AiHiveState? st;
        lock (_lock) st = _state;
        return HiveHostMapping.Serves(st, skill);
    }

    /// <summary>
    /// Watch <paramref name="node"/>'s Load directives (call once, for the node this host serves): each one is announced to the worker (POST /ai/hive/expect)
    /// the moment it is dispatched, BEFORE the node acknowledges it, so a request routed here in the gap between the acknowledgement and the load registering
    /// its assignment waits instead of a 409 (as <see cref="SpawnDevAiHiveHost.Observe"/> does in process). The announcement and the later request travel the
    /// same worker port, in order. <see cref="LoadAsync"/> ends each announcement.
    /// </summary>
    public void Observe(HiveNode node)
    {
        ArgumentNullException.ThrowIfNull(node);
        node.DirectiveReceived += Announce;
    }

    /// <summary>
    /// What <see cref="Observe"/> does for each directive: a Load that carries its skill is announced to the worker (POST /ai/hive/expect with its models) on
    /// the calling thread, before this returns; its answer is not waited for (a failure only costs the wait). Anything else is ignored.
    /// </summary>
    public void Announce(HiveDirectiveMessage d)
    {
        ArgumentNullException.ThrowIfNull(d);
        if (d.Kind != HiveDirectiveKind.Load || d.Skill == null) return;
        var ids = (d.Models ?? Array.Empty<string>()).Distinct(StringComparer.Ordinal).ToArray();
        if (ids.Length == 0) return;
        _ = ExpectAsync(ids, end: false);
    }

    private async Task ExpectAsync(IReadOnlyList<string> ids, bool end)
    {
        try { await CallAsync("POST", "/ai/hive/expect", new { ids, end }, CancellationToken.None).ConfigureAwait(false); }
        catch (Exception ex) { Console.WriteLine($"[hive] announcing a load to the worker failed: {ex.Message}"); }
    }

    /// <inheritdoc/>
    public async Task<HiveHostResult> LoadAsync(HiveSkill skill, IReadOnlyList<string> models, IReadOnlyList<string>? mayEvict, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        var keys = (models ?? Array.Empty<string>()).Distinct(StringComparer.Ordinal).ToList();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        HiveHostResult? result = null;
        try { return result = await LoadCoreAsync(skill, keys, mayEvict, progress, cancellationToken).ConfigureAwait(false); }
        finally
        {
            _loads.Enqueue(new SpawnDevAiWorkerHiveLoad(skill?.Key ?? "", clock.Elapsed, result?.Status ?? HiveAckStatus.Failed, result?.Reason));
            // The loads Observe announced have run (or will not): requests still waiting on an announcement look again.
            if (keys.Count > 0) await ExpectAsync(keys, end: true).ConfigureAwait(false);
        }
    }

    private async Task<HiveHostResult> LoadCoreAsync(HiveSkill skill, List<string> keys, IReadOnlyList<string>? mayEvict, IProgress<double>? progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(skill);
        if (HiveHostMapping.RefuseFitMode(skill) is { } refused) return refused;
        foreach (var m in skill.Models) _plannedBytes[m.Key] = m.Bytes;
        // Progress: the worker's state names the assignment's stage while it loads (the load call itself answers only at the end).
        void OnState(AiHiveState st)
        {
            if (progress == null) return;
            foreach (var a in st.Assigned)
                if (keys.Contains(a.Id) && a.State == AiHiveAssignmentState.Loading && a.Progress != null) progress.Report(HiveHostMapping.LoadFraction(a.Progress));
        }
        StateRead += OnState;
        try
        {
            foreach (var key in keys)
            {
                IReadOnlyList<string>? allowed = null;
                if (mayEvict != null)
                {
                    // Only the planner's victims that are still assignments there: one dropped meanwhile needs no room made, and the route refuses an id
                    // it does not hold (a 400), which would fail a load that has nothing to do with it.
                    var now = await ReadStateAsync(cached: false, ct).ConfigureAwait(false);
                    var current = now.Assigned.Select(a => a.Id).ToHashSet(StringComparer.Ordinal);
                    allowed = mayEvict.Where(current.Contains).ToList();
                }
                object body = allowed == null ? new { id = key } : new { id = key, mayEvict = allowed };
                var r = await CallAsync("POST", "/ai/hive/load", body, ct).ConfigureAwait(false);
                Remember(r.State, raise: false);
                if (r.Status == 409 && r.Error == "model_room")
                    return new HiveHostResult(HiveAckStatus.Refused, r.Message ?? r.Data ?? "model_room", r.Needs);
                if (r.Status != 200) return new HiveHostResult(HiveAckStatus.Failed, $"{r.Status}: {r.Message ?? r.Data}");
            }
            progress?.Report(1);
            return new HiveHostResult(HiveAckStatus.Ready);
        }
        catch (OperationCanceledException) { return new HiveHostResult(HiveAckStatus.Failed, "the load was cancelled"); }
        catch (Exception ex) { return new HiveHostResult(HiveAckStatus.Failed, $"{ex.GetType().Name}: {ex.Message}"); }
        finally
        {
            StateRead -= OnState;
            RaiseChanged();
        }
    }

    /// <inheritdoc/>
    public async Task<HiveHostResult> UnloadAsync(string skillKey, IReadOnlyList<string> models)
    {
        try
        {
            foreach (var key in (models ?? Array.Empty<string>()).Distinct(StringComparer.Ordinal))
            {
                var r = await CallAsync("POST", "/ai/hive/unload", new { id = key }, _stop.Token).ConfigureAwait(false);
                Remember(r.State, raise: false);
                if (r.Status == 400 && r.Code == "not_an_assignment_id") continue;   // not a model this server could hold: nothing to unload
                if (r.Status != 200) return new HiveHostResult(HiveAckStatus.Failed, $"{r.Status}: {r.Message ?? r.Data}");
                _plannedBytes.TryRemove(key, out _);
            }
            return new HiveHostResult(HiveAckStatus.Ready);
        }
        catch (Exception ex) { return new HiveHostResult(HiveAckStatus.Failed, $"{ex.GetType().Name}: {ex.Message}"); }
        finally { RaiseChanged(); }
    }

    /// <inheritdoc/>
    public async Task<HiveHostResult> SetBudgetAsync(long budgetBytes)
    {
        try
        {
            var r = await CallAsync("POST", "/ai/hive/budget", new { bytes = budgetBytes }, _stop.Token).ConfigureAwait(false);
            Remember(r.State, raise: false);
            if (r.Status != 200) return new HiveHostResult(HiveAckStatus.Failed, $"{r.Status}: {r.Message ?? r.Data}");
            _budgetsApplied.Enqueue(budgetBytes);
            return new HiveHostResult(HiveAckStatus.Ready);
        }
        catch (Exception ex) { return new HiveHostResult(HiveAckStatus.Failed, $"{ex.GetType().Name}: {ex.Message}"); }
        finally { RaiseChanged(); }
    }

    /// <summary>Pins the skill's model in the worker (POST /ai/hive/pin: loads and assigns it first if needed): never dropped, never evicted by the planner.</summary>
    public Task PinAsync(string skillKey, CancellationToken ct = default) => DirectiveAsync("pin", new { id = skillKey }, ct);

    /// <summary>Unpins the skill's model in the worker (POST /ai/hive/unpin).</summary>
    public Task UnpinAsync(string skillKey, CancellationToken ct = default) => DirectiveAsync("unpin", new { id = skillKey }, ct);

    /// <summary>Drains the worker (POST /ai/hive/drain): new requests get 503; completes when the running ones ended.</summary>
    /// <remarks>The route answers once drained; the drain's start (Draining in the state) is seen by the change poll, which raises <see cref="Changed"/> then.</remarks>
    public Task DrainAsync(CancellationToken ct = default) => DirectiveAsync("drain", new { }, ct);

    /// <summary>Takes requests again after <see cref="DrainAsync"/> (POST /ai/hive/resume).</summary>
    public Task ResumeAsync(CancellationToken ct = default) => DirectiveAsync("resume", new { }, ct);

    private async Task DirectiveAsync(string directive, object body, CancellationToken ct)
    {
        try
        {
            var r = await CallAsync("POST", "/ai/hive/" + directive, body, ct).ConfigureAwait(false);
            Remember(r.State, raise: false);
            r.ThrowUnlessOk(directive);
        }
        finally { RaiseChanged(); }
    }

    /// <summary>Reads the worker's state now and raises <see cref="Changed"/> if it changed (a served request moved its telemetry). Never throws.</summary>
    public void Refresh() => _ = PollQuietAsync();

    // ------------------------------------------------------------------------------------------------ state polling

    private async Task PollLoopAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            try { await Task.Delay(_o.PollInterval, _stop.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            await PollQuietAsync().ConfigureAwait(false);
        }
    }

    private async Task PollQuietAsync()
    {
        try { await PollAsync(_stop.Token).ConfigureAwait(false); }
        catch (Exception) when (_stop.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (Interlocked.Increment(ref _pollFailures) <= 3) Console.WriteLine($"[hive] reading the worker's hive state failed: {ex.Message}");
        }
    }

    // One state read; Changed when what an advert is built from differs from the last read. One at a time (a Refresh during a poll waits for it).
    private async Task PollAsync(CancellationToken ct)
    {
        await _pollGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var st = await ReadStateAsync(cached: false, ct).ConfigureAwait(false);
            Interlocked.Increment(ref _polls);
            Remember(st, raise: true);
        }
        finally { _pollGate.Release(); }
    }

    private async Task<AiHiveState> ReadStateAsync(bool cached, CancellationToken ct)
    {
        var r = await CallAsync("GET", cached ? "/ai/hive/state" : "/ai/hive/state?cached=0", null, ct).ConfigureAwait(false);
        r.ThrowUnlessOk("reading the worker's hive state");
        var st = ParseState(r.Data!);
        StateRead?.Invoke(st);
        return st;
    }

    // Keeps the newest state for CanServeLocally; with raise, Changed when its signature moved. A state older than the one held is ignored.
    private void Remember(AiHiveState? st, bool raise)
    {
        if (st == null) return;
        string sig = Signature(st);
        bool changed;
        lock (_lock)
        {
            if (_state != null && st.AtUtc < _state.AtUtc) return;
            _state = st;
            changed = sig != _signature;
            _signature = sig;
        }
        if (changed && raise) RaiseChanged();
    }

    /// <summary>
    /// What an advert is built from, as one comparable string: mode, draining, budget, queue, assignments (id, state, pin), resident models (id, bytes,
    /// leases, last use, completed passes, TotalMs). Load progress is left out (it is not in the advert, and would re-advertise every poll of a load).
    /// </summary>
    internal static string Signature(AiHiveState st)
    {
        var sb = new StringBuilder();
        sb.Append(st.Mode).Append('|').Append(st.Draining).Append('|').Append(st.BudgetBytes).Append('|').Append(st.Active).Append('|').Append(st.QueueDepth).Append('|');
        foreach (var a in st.Assigned.OrderBy(a => a.Id, StringComparer.Ordinal)) sb.Append(a.Id).Append(':').Append(a.State).Append(':').Append(a.Pinned).Append(';');
        sb.Append('|');
        foreach (var r in st.Resident.OrderBy(r => r.Id, StringComparer.Ordinal))
            sb.Append(r.Id).Append(':').Append(r.Bytes).Append(':').Append(r.Leases).Append(':').Append(r.LastUsedUtc.Ticks).Append(':')
              .Append(r.Telemetry.Completed).Append(':').Append(r.Telemetry.TotalMs?.ToString("R", System.Globalization.CultureInfo.InvariantCulture)).Append(';');
        return sb.ToString();
    }

    // ------------------------------------------------------------------------------------------------ the worker calls

    private static AiHiveState ParseState(string json) => JsonSerializer.Deserialize<AiHiveState>(json, J) ?? throw new FormatException("the worker's hive state is null");

    private Task<WorkerAnswer> CallAsync(string method, string path, object? body, CancellationToken ct) => CallAsync(_worker, method, path, body, ct);

    private static async Task<WorkerAnswer> CallAsync(IAiFrameChannel worker, string method, string path, object? body, CancellationToken ct)
    {
        string? json = body == null ? null : JsonSerializer.Serialize(body, J);
        int status = 0;
        string? data = null;
        await worker.SendAsync(method, path, json, f =>
        {
            if (f.T is "json" or "text" or "error" && status == 0) { status = f.Status; data = f.Data; }
        }, ct).ConfigureAwait(false);
        return WorkerAnswer.From($"{method} {path}", status, data);
    }

    /// <summary>One answer of the worker's /ai/hive routes: status, body, and the fields the host reads from it.</summary>
    private sealed record WorkerAnswer(string What, int Status, string? Data, string? Error, string? Code, string? Message, IReadOnlyList<string>? Needs, AiHiveState? State)
    {
        public static WorkerAnswer From(string what, int status, string? data)
        {
            string? error = null, code = null, message = null;
            List<string>? needs = null;
            AiHiveState? state = null;
            if (data != null && data.Length > 0 && data[0] == '{')
            {
                try
                {
                    using var doc = JsonDocument.Parse(data);
                    var root = doc.RootElement;
                    if (root.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String) error = e.GetString();
                    if (root.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.String) code = c.GetString();
                    if (root.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String) message = m.GetString();
                    if (root.TryGetProperty("needs", out var n) && n.ValueKind == JsonValueKind.Array)
                        needs = n.EnumerateArray().Select(x => x.TryGetProperty("id", out var id) ? id.GetString() ?? "" : "").Where(x => x.Length > 0).ToList();
                    if (status == 200 && root.TryGetProperty("state", out var s) && s.ValueKind == JsonValueKind.Object) state = s.Deserialize<AiHiveState>(J);
                }
                catch (JsonException) { /* a body that is not the JSON the routes write: reported as is */ }
            }
            return new WorkerAnswer(what, status, data, error, code, message ?? (status != 200 ? error : null), needs, state);
        }

        public void ThrowUnlessOk(string doing)
        {
            if (Status != 200) throw new InvalidOperationException($"{doing}: {What} answered {Status}: {Message ?? Data}");
        }
    }

    /// <summary>Stops the change poll.</summary>
    public async ValueTask DisposeAsync()
    {
        if (_stop.IsCancellationRequested) return;
        _stop.Cancel();
        if (_pollLoop != null) { try { await _pollLoop.ConfigureAwait(false); } catch (Exception) { } }
    }
}
