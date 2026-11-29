using System.Globalization;
using SpawnDev.ILGPU.ML;
using SpawnDev.ILGPU.ML.Training;

namespace SpawnDev.AI.Server;

/// <summary>A LoRA adapter of a <see cref="ModelRef"/>: an adapter registered by name (<see cref="ModelRegistry.RegisterAdapter"/>) or a PEFT directory path, and its strength.</summary>
/// <param name="NameOrPath">A name given to <see cref="ModelRegistry.RegisterAdapter"/>, else a PEFT adapter directory (<c>adapter_model.safetensors</c> + <c>adapter_config.json</c>).</param>
/// <param name="Strength">How strongly it applies (SpawnDev.ILGPU.ML <c>LoraAdapterSet.Strength</c>: 1 = as trained, 0 = not at all), fixed at load.</param>
public sealed record AdapterRef(string NameOrPath, float Strength = 1f);

/// <summary>
/// One hive assignment: a model the provider serves (a name or tag it resolves) and its adapters. (base, adapter, strength) is one assignment and one
/// residency key: a strength is fixed at load (a captured decode graph replays the scale), so another strength is another model.
/// </summary>
public sealed record ModelRef(string Model, IReadOnlyList<AdapterRef>? Adapters = null);

/// <summary>Where a directive's load is: <c>waiting</c> (for the decode gate), <c>loading</c>, <c>ready</c>.</summary>
public sealed record AiLoadProgress(string Model, string Stage, double Fraction);

/// <summary>An assignment as <see cref="ModelRegistry.GetState"/> reports it.</summary>
public sealed record AiHiveAssignment(string Id, string Model, IReadOnlyList<AdapterRef> Adapters, bool Pinned, bool Resident, long Bytes, int Leases);

/// <summary>A chat model on the device (<see cref="ModelResidency.Resident"/>, this registry's keys).</summary>
public sealed record AiHiveResidentModel(string Id, long Bytes, int Leases);

/// <summary>
/// What the hive planner reads: the mode, assigned and resident models with their bytes and leases, the queue (requests waiting on the decode gate),
/// the requests in flight, whether the registry is draining or drained, and the residency budget.
/// </summary>
public sealed record AiHiveState(
    ResidencyMode Mode,
    IReadOnlyList<AiHiveAssignment> Assigned,
    IReadOnlyList<AiHiveResidentModel> Resident,
    long ResidentBytes,
    int QueueDepth,
    int Active,
    bool Draining,
    bool Drained,
    long? BudgetBytes,
    long ReserveBytes,
    long? FreeBytes);

/// <summary>
/// A Managed-mode request for a model that is not assigned to this server, or is assigned and not resident (evicted, still loading, unloading).
/// Nothing was loaded. The router answers 409 <c>{ error: "model_not_assigned", model, assigned }</c> so a hive router tries another peer.
/// </summary>
public sealed class ModelNotAssignedException(string model, IReadOnlyList<string> assigned)
    : Exception($"Model '{model}' is not assigned to this server (assigned: {(assigned.Count == 0 ? "none" : string.Join(", ", assigned))}).")
{
    /// <summary>The model the request asked for.</summary>
    public string Model { get; } = model;
    /// <summary>The assignment ids this server holds (model, or model + adapter @ strength).</summary>
    public IReadOnlyList<string> Assigned { get; } = assigned;
}

/// <summary>A request that arrived while the registry drains (<see cref="ModelRegistry.DrainAsync"/>). The router answers 503 with Retry-After.</summary>
public sealed class ModelDrainingException(int retryAfterSeconds)
    : Exception($"This server is draining: it takes no new requests (retry after {retryAfterSeconds} s, or on another peer).")
{
    /// <summary>Seconds a client should wait before trying this server again.</summary>
    public int RetryAfterSeconds { get; } = retryAfterSeconds;
}

// The hive directives (SpawnDev.Hive M1, Plans/hive-m1-managed-residency.md): Managed mode, Load / Pin / Unpin / Unload / Drain, the state. Built on
// SpawnDev.ILGPU.ML's ModelResidency, not a second system: Pin = hold a lease, Unpin = dispose it, Unload = ReleaseAsync (a model in use drops when its
// last lease ends), Drain = refuse new requests and let the in-flight ones end.
public sealed partial class ModelRegistry
{
    private sealed class Assignment(string key, string id, string canonical, ModelRef model)
    {
        public readonly string Key = key, Id = id, Canonical = canonical;
        public readonly ModelRef Model = model;
        public ModelLease<LoadedModel>? Pin;
    }

    private ResidencyMode _mode;
    private readonly Dictionary<string, Assignment> _assigned = new(StringComparer.Ordinal);    // by key; lock(_assigned)
    private readonly Dictionary<string, LoraAdapterSet> _namedAdapters = new(StringComparer.Ordinal);
    private readonly object _drainLock = new();
    private int _active;                          // requests between AcquireAsync and their lease end (queued ones included)
    private bool _draining;
    private TaskCompletionSource? _drained;

    /// <summary>
    /// Who decides the resident chat models. <see cref="ResidencyMode.OnDemand"/> (the default): the request's model field, one model resident.
    /// Set it at construction; at run time use <see cref="SetModeAsync"/>, which releases the other mode's models.
    /// </summary>
    public ResidencyMode Mode { get => _mode; init => _mode = value; }

    /// <summary>The Retry-After a request refused while draining is told (seconds, default 10).</summary>
    public int DrainRetryAfterSeconds { get; set; } = 10;

    /// <summary>
    /// Switch modes between requests. Leaving OnDemand releases its one model; leaving Managed unpins and releases every assignment (a model in use drops
    /// when its request ends). A model of one mode never serves the other: an OnDemand model can carry an adapter swapped in under the base model's key.
    /// </summary>
    public async Task SetModeAsync(ResidencyMode mode, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (mode == _mode) return;
            if (_mode == ResidencyMode.OnDemand)
            {
                if (_slotKey != null) await _residency.ReleaseAsync(_slotKey).ConfigureAwait(false);
                _slotKey = null;
            }
            else await ReleaseAllAssignmentsAsync().ConfigureAwait(false);
            _mode = mode;
            Interlocked.Increment(ref _loadGeneration);
        }
        finally { _gate.Release(); }
    }

    /// <summary>Name an adapter for <see cref="AdapterRef.NameOrPath"/> (the browser has no adapter directories; a hive peer gets adapters by name). Its own Strength is replaced by the ref's.</summary>
    public void RegisterAdapter(string name, LoraAdapterSet adapter)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(adapter);
        lock (_namedAdapters) _namedAdapters[name] = adapter;
    }

    /// <summary>
    /// Assign <paramref name="model"/> to this server and load it (Managed mode). Waits for the decode gate (a load runs between generations, as an OnDemand
    /// swap does), makes room through the residency with the expected bytes (the size measured at its last load, else GGUF file size + KV cache), and returns
    /// the assignment id. The model stays resident while there is room; <see cref="PinAsync"/> keeps it there under pressure. Loading an assigned model again
    /// is a no-op when it is resident.
    /// </summary>
    public Task<string> LoadAsync(ModelRef model, IProgress<AiLoadProgress>? progress = null, CancellationToken ct = default)
        => LoadCoreAsync(model, pin: false, progress, ct);

    /// <summary>Hold a lease on <paramref name="model"/> so the residency never drops it (loads and assigns it first if needed). Pinning twice is one pin.</summary>
    public Task PinAsync(ModelRef model, CancellationToken ct = default) => LoadCoreAsync(model, pin: true, null, ct);

    /// <summary>Dispose the pin's lease: the model stays assigned and resident, and can be dropped for room again. Returns false when it was not pinned.</summary>
    public async Task<bool> UnpinAsync(ModelRef model, CancellationToken ct = default)
    {
        var (key, _, _) = await ResolveRefAsync(model, ct).ConfigureAwait(false);
        ModelLease<LoadedModel>? pin = null;
        lock (_assigned) if (_assigned.TryGetValue(key, out var a)) { pin = a.Pin; a.Pin = null; }
        if (pin == null) return false;
        await pin.DisposeAsync().ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Take <paramref name="model"/> off this server: the next request for it is refused, its pin is dropped, and the residency releases it (now when idle,
    /// else when the request using it ends). Does not wait for the decode gate, so a running generation finishes. Returns false when it was not assigned.
    /// </summary>
    public async Task<bool> UnloadAsync(ModelRef model, CancellationToken ct = default)
    {
        var (key, _, _) = await ResolveRefAsync(model, ct).ConfigureAwait(false);
        Assignment? a;
        lock (_assigned) _assigned.Remove(key, out a);
        if (a == null) return false;
        await ReleaseAssignmentAsync(a).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Stop taking requests (each new one gets <see cref="ModelDrainingException"/>: 503 with Retry-After) and wait until the ones already in flight or
    /// queued on the decode gate have finished. Models stay as they are; <see cref="GetState"/> then reports Drained. <see cref="Resume"/> takes requests again.
    /// </summary>
    public Task DrainAsync(CancellationToken ct = default)
    {
        Task drained;
        lock (_drainLock)
        {
            _draining = true;
            _drained ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (_active == 0) _drained.TrySetResult();
            drained = _drained.Task;
        }
        return drained.WaitAsync(ct);
    }

    /// <summary>Take requests again after <see cref="DrainAsync"/>.</summary>
    public void Resume()
    {
        lock (_drainLock) { _draining = false; _drained = null; }
    }

    /// <summary>The planner's view: see <see cref="AiHiveState"/>.</summary>
    public AiHiveState GetState()
    {
        var resident = _residency.Resident.Where(r => r.Key.StartsWith(KeyPrefix, StringComparison.Ordinal))
            .Select(r => new AiHiveResidentModel(r.Key[KeyPrefix.Length..], r.Bytes, r.Leases)).ToList();
        List<AiHiveAssignment> assigned;
        lock (_assigned)
            assigned = _assigned.Values.Select(a =>
            {
                var r = resident.FirstOrDefault(m => m.Id == a.Id);
                return new AiHiveAssignment(a.Id, a.Canonical, a.Model.Adapters ?? Array.Empty<AdapterRef>(), a.Pin != null, r != null, r?.Bytes ?? 0, r?.Leases ?? 0);
            }).ToList();
        bool draining; int active;
        lock (_drainLock) { draining = _draining; active = _active; }
        return new AiHiveState(_mode, assigned, resident, resident.Sum(r => r.Bytes), Volatile.Read(ref _waiting), active, draining, draining && active == 0,
            _residency.BudgetBytes, _residency.ReserveBytes, _accelerator.TryGetFreeMemory(out long free) ? free : null);
    }

    /// <summary>
    /// Throw now what a chat request for <paramref name="modelName"/> would throw at its acquire: <see cref="ModelDrainingException"/> while draining,
    /// <see cref="ModelNotAssignedException"/> in Managed mode for a model that is not assigned or not resident. A model the provider does not know passes
    /// (the route answers 404). For routes that start a stream before they acquire: the refusal goes out as a status, not an in-stream error.
    /// </summary>
    public async Task CheckServableAsync(string modelName, CancellationToken ct = default)
    {
        lock (_drainLock) if (_draining) throw new ModelDrainingException(DrainRetryAfterSeconds);
        if (_mode != ResidencyMode.Managed) return;
        var canonical = await _provider.ResolveAsync(modelName, ct).ConfigureAwait(false);
        if (canonical == null) return;
        var a = FindAssignment(canonical);
        if (a == null || !_residency.Resident.Any(r => r.Key == a.Key)) throw new ModelNotAssignedException(modelName, AssignedIds());
    }

    // ---------------------------------------------------------------------------------------------------------------- requests

    // Every AcquireAsync: refused while draining, else counted until its lease ends (DrainAsync waits for the count to reach 0).
    private void BeginRequest()
    {
        lock (_drainLock)
        {
            if (_draining) throw new ModelDrainingException(DrainRetryAfterSeconds);
            _active++;
        }
    }

    private void EndRequest()
    {
        lock (_drainLock) if (--_active == 0) _drained?.TrySetResult();
    }

    // Managed: the lease first (never a load: TryAcquireResident), then the decode gate. A queued request holds its lease, so its model is not dropped
    // under it; an Unload while it waits lets it finish and drops the model after it.
    private async Task<Lease> AcquireAssignedAsync(string modelName, CancellationToken ct)
    {
        var canonical = await _provider.ResolveAsync(modelName, ct).ConfigureAwait(false);
        var a = canonical == null ? null : FindAssignment(canonical);
        var lease = a == null ? null : _residency.TryAcquireResident<LoadedModel>(a.Key, a.Key);
        if (lease == null) throw new ModelNotAssignedException(modelName, AssignedIds());
        try { await WaitGateAsync(ct).ConfigureAwait(false); }
        catch { await lease.DisposeAsync().ConfigureAwait(false); throw; }
        return new Lease(this, lease);
    }

    // The request's model field selects among the assignments of that base model: the base one when it is assigned, else the first assigned with
    // adapters. (The plan's optional request `adapter` field, to pick or check one, is not implemented yet.)
    private Assignment? FindAssignment(string canonical)
    {
        lock (_assigned)
        {
            Assignment? first = null;
            foreach (var a in _assigned.Values)
            {
                if (!string.Equals(a.Canonical, canonical, StringComparison.OrdinalIgnoreCase)) continue;
                if (a.Model.Adapters is not { Count: > 0 }) return a;
                first ??= a;
            }
            return first;
        }
    }

    private IReadOnlyList<string> AssignedIds()
    {
        lock (_assigned) return _assigned.Values.Select(a => a.Id).ToList();
    }

    // ---------------------------------------------------------------------------------------------------------------- directives

    private void RequireManaged()
    {
        if (_mode != ResidencyMode.Managed)
            throw new InvalidOperationException("Hive directives need ResidencyMode.Managed (SetModeAsync): in OnDemand mode the request's model field decides what is resident.");
    }

    // The key, id and canonical name of a ModelRef (no adapter is read): chat:<canonical>[+<adapter>@<strength>].
    private async Task<(string Key, string Id, string Canonical)> ResolveRefAsync(ModelRef model, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(model);
        var canonical = await _provider.ResolveAsync(model.Model, ct).ConfigureAwait(false)
            ?? throw new FileNotFoundException($"Model '{model.Model}' is not available from this provider.");
        var adapters = model.Adapters ?? Array.Empty<AdapterRef>();
        if (adapters.Count > 1) throw new NotSupportedException("One LoRA adapter per model (SpawnDev.ILGPU.ML LoraAdapterSet); merge the adapters into one.");
        string id = canonical;
        if (adapters.Count == 1)
        {
            var ad = adapters[0];
            if (!float.IsFinite(ad.Strength)) throw new ArgumentOutOfRangeException(nameof(model), ad.Strength, "LoRA strength must be a finite number.");
            id += "+" + AdapterId(ad.NameOrPath) + "@" + ad.Strength.ToString("R", CultureInfo.InvariantCulture);
        }
        return (KeyPrefix + id, id, canonical);
    }

    private string AdapterId(string nameOrPath)
    {
        ArgumentException.ThrowIfNullOrEmpty(nameOrPath);
        lock (_namedAdapters) if (_namedAdapters.ContainsKey(nameOrPath)) return nameOrPath;
        return Path.GetFullPath(nameOrPath);
    }

    // The adapter set (Strength applied) and its label, read when the model loads.
    private (LoraAdapterSet? Set, string? Label) ReadAdapter(ModelRef model)
    {
        if (model.Adapters is not { Count: 1 } list) return (null, null);
        var ad = list[0];
        LoraAdapterSet? named;
        lock (_namedAdapters) _namedAdapters.TryGetValue(ad.NameOrPath, out named);
        if (named != null) return (named with { Strength = ad.Strength }, ad.NameOrPath);
        string dir = Path.GetFullPath(ad.NameOrPath);
        if (!Directory.Exists(dir)) throw new FileNotFoundException($"Adapter '{ad.NameOrPath}' is neither a registered adapter name nor a PEFT adapter directory.");
        return (LoadPeftDirectory(dir) with { Strength = ad.Strength }, Path.GetFileName(Path.TrimEndingDirectorySeparator(dir)));
    }

    private async Task<string> LoadCoreAsync(ModelRef model, bool pin, IProgress<AiLoadProgress>? progress, CancellationToken ct)
    {
        RequireManaged();
        var (key, id, canonical) = await ResolveRefAsync(model, ct).ConfigureAwait(false);
        bool added;
        Assignment a;
        lock (_assigned)
        {
            added = !_assigned.TryGetValue(key, out var existing);
            a = existing ?? (_assigned[key] = new Assignment(key, id, canonical, model));
        }
        try
        {
            progress?.Report(new AiLoadProgress(id, "waiting", 0));
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                progress?.Report(new AiLoadProgress(id, "loading", 0));
                var lease = await _residency.AcquireAsync(key, () =>
                {
                    var (set, label) = ReadAdapter(model);
                    return LoadModelAsync(canonical, set, label, ct);
                }, await ExpectedBytesAsync(key, canonical, ct).ConfigureAwait(false), key).ConfigureAwait(false);
                bool kept = false;
                if (pin) lock (_assigned) if (a.Pin == null && _assigned.TryGetValue(key, out var still) && ReferenceEquals(still, a)) { a.Pin = lease; kept = true; }
                if (!kept) await lease.DisposeAsync().ConfigureAwait(false);
                progress?.Report(new AiLoadProgress(id, "ready", 1));
            }
            finally { _gate.Release(); }
            return id;
        }
        catch
        {
            if (added) lock (_assigned) if (_assigned.TryGetValue(key, out var mine) && ReferenceEquals(mine, a)) _assigned.Remove(key);
            throw;
        }
    }

    private async Task ReleaseAssignmentAsync(Assignment a)
    {
        ModelLease<LoadedModel>? pin;
        lock (_assigned) { pin = a.Pin; a.Pin = null; }
        if (pin != null) await pin.DisposeAsync().ConfigureAwait(false);
        await _residency.ReleaseAsync(a.Key).ConfigureAwait(false);
    }

    private async Task ReleaseAllAssignmentsAsync()
    {
        List<Assignment> all;
        lock (_assigned) { all = _assigned.Values.ToList(); _assigned.Clear(); }
        foreach (var a in all) await ReleaseAssignmentAsync(a).ConfigureAwait(false);
    }
}
