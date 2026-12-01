using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using ILGPU.Runtime;
using ILGPU.Runtime.Cuda;
using SpawnDev.AI.Server;
using SpawnDev.Hive;
using SpawnDev.Hive.Planning;
using SpawnDev.Hive.Wire;

namespace SpawnDev.AI.Hive;

/// <summary>What a <see cref="SpawnDevAiHiveHost"/> advertises beyond its registry's state (SpawnDev.Hive PLAN-Hive, M2 design, findings B and F).</summary>
public sealed class SpawnDevAiHiveHostOptions
{
    /// <summary>
    /// The physical device this host's models live on, stable per machine and accelerator, and the SAME for every hive host on that device (SpawnDev.AI chat and
    /// a SpawnGen image host on one GPU, in separate processes): the planner splits a device among the hosts that share its id (finding F). Supplied by the host
    /// app, because only it knows which hosts share a card. Recommended: <see cref="SpawnDevAiHiveHost.RecommendedDeviceId"/> (a hash of the OS machine id and
    /// the accelerator's identity, the PCI location on CUDA), which every process on the machine computes alike. Null (the default): this host is its own device
    /// and gets no SetBudget.
    /// </summary>
    public string? DeviceId { get; init; }

    /// <summary>
    /// The device memory the hive may plan with on this device, every host on it together (the advert's <c>DeviceTotalBytes</c>). Null (the default) = the
    /// accelerator's whole memory (<see cref="Accelerator.MemorySize"/>). Set it lower to keep part of the card out of the hive (the desktop, other apps); every
    /// host on the device should advertise the same figure.
    /// </summary>
    public long? DeviceTotalBytes { get; init; }

    /// <summary>
    /// The budget this host applies to its residency and advertises until the coordinator sends a share (SetBudget). Null (the default) = half of
    /// <see cref="DeviceTotalBytes"/>: never the whole card, so two hosts on one device that have not been given shares yet do not each plan with all of it.
    /// </summary>
    public long? InitialShareBytes { get; init; }

    /// <summary>The backend string the planner matches a skill's required backend against. Null = <c>AcceleratorType/Name</c> (e.g. <c>Cuda/NVIDIA GeForce RTX 4070</c>).</summary>
    public string? Backend { get; init; }

    /// <summary>Relative speed until telemetry exists (1 = a skill's expected seconds per request).</summary>
    public double SpeedFactor { get; init; } = 1.0;

    /// <summary>On mains power (preferred over battery on a tie). The host app knows; default true.</summary>
    public bool PluggedIn { get; init; } = true;
}

/// <summary>
/// SpawnDev.AI's hive host (SpawnDev.Hive <see cref="IHiveSkillHost"/>) over an in-process, Managed <see cref="ModelRegistry"/> (no HTTP hop): what a
/// <see cref="HiveNode"/> advertises for this peer and the directives its coordinator sends.
/// <list type="bullet">
/// <item>A skill is ONE model, fit mode Sum: its key is the assignment id (<see cref="AiHiveAssignment.Id"/>: model, or model + adapter @ strength; PLAN-Hive
/// finding E), and so is its one model's key. <see cref="SkillAsync(ModelRegistry, string, AdapterRef?, CancellationToken)"/> builds it; a Load maps the key back
/// with <see cref="ModelRegistry.ModelRefForAssignmentIdAsync"/>.</item>
/// <item>Load: <see cref="ModelRegistry.LoadAsync(ModelRef, IReadOnlyCollection{string}?, IProgress{AiLoadProgress}?, CancellationToken)"/> with the directive's
/// mayEvict (finding A; null = the residency's own least recently used choice), a room refusal answered Refused with what it would also need.</item>
/// <item>State: Resident assignments as Ready (bytes, requests in flight, last used, pinned), Loading ones as Loading (the skill's planned bytes), Failed ones in
/// FailedSkills; Cached; the budget; the PEER's total queue (finding B: one decode gate across every model); measured seconds per request per skill (the
/// engine's per-pass TotalMs EWMA); the device id, total and device-wide free memory (finding F).</item>
/// <item>SetBudget (finding F): <see cref="ModelRegistry.SetBudgetAsync"/>, trimming idle models to the share.</item>
/// <item><see cref="IHiveSkillHost.Changed"/> on a load starting, finishing or failing, an eviction (<see cref="ModelRegistry.ModelEvicted"/>), an unload, a
/// budget applied, a pin, unpin or drain: the node re-advertises at once.</item>
/// </list>
/// <see cref="IHiveSkillHost.CanServeLocally"/> stays false (the interface's default): a Sum host does not hold a model it was not given, so it would refuse.
/// </summary>
public sealed class SpawnDevAiHiveHost : IHiveSkillHost, IDisposable
{
    private readonly ModelRegistry _registry;
    private readonly Accelerator _accelerator;
    private readonly SpawnDevAiHiveHostOptions _o;
    private readonly ConcurrentDictionary<string, long> _plannedBytes = new(StringComparer.Ordinal);   // a skill model's bytes as the planner sized it (Loading entries)
    private readonly ConcurrentQueue<long> _budgetsApplied = new();

    private SpawnDevAiHiveHost(ModelRegistry registry, Accelerator accelerator, SpawnDevAiHiveHostOptions options)
    {
        _registry = registry;
        _accelerator = accelerator;
        _o = options;
        DeviceTotalBytes = options.DeviceTotalBytes ?? accelerator.MemorySize;
        Backend = options.Backend ?? $"{accelerator.AcceleratorType}/{accelerator.Name}";
        _registry.ModelEvicted += OnEvicted;
    }

    /// <summary>
    /// The host for <paramref name="registry"/> (which must be in <see cref="ResidencyMode.Managed"/>: the planner decides what it holds) on
    /// <paramref name="accelerator"/> (the registry's). Applies the initial share (<see cref="SpawnDevAiHiveHostOptions.InitialShareBytes"/>, default half the
    /// device) as the residency's budget before anything is advertised, so the budget the planner reads is the one the residency enforces.
    /// </summary>
    public static async Task<SpawnDevAiHiveHost> CreateAsync(ModelRegistry registry, Accelerator accelerator, SpawnDevAiHiveHostOptions? options = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(accelerator);
        if (registry.Mode != ResidencyMode.Managed)
            throw new InvalidOperationException("A hive host needs the registry in ResidencyMode.Managed (SetModeAsync): the planner's directives decide what it holds.");
        var host = new SpawnDevAiHiveHost(registry, accelerator, options ?? new SpawnDevAiHiveHostOptions());
        long share = host._o.InitialShareBytes ?? host.DeviceTotalBytes / 2;
        if (share <= 0) throw new ArgumentOutOfRangeException(nameof(options), share, "The initial share must be a positive number of bytes (the device total is unknown: set DeviceTotalBytes or InitialShareBytes).");
        await registry.SetBudgetAsync(share, ct).ConfigureAwait(false);
        return host;
    }

    /// <summary>The registry this host directs.</summary>
    public ModelRegistry Registry => _registry;

    /// <summary>The backend string it advertises.</summary>
    public string Backend { get; }

    /// <summary>The device memory it advertises (<see cref="SpawnDevAiHiveHostOptions.DeviceTotalBytes"/>, else the accelerator's).</summary>
    public long DeviceTotalBytes { get; }

    /// <summary>The device id it advertises (<see cref="SpawnDevAiHiveHostOptions.DeviceId"/>).</summary>
    public string? DeviceId => _o.DeviceId;

    /// <summary>Every budget a SetBudget directive applied, in order (diagnostics and gates).</summary>
    public IReadOnlyList<long> BudgetsApplied => _budgetsApplied.ToArray();

    /// <inheritdoc/>
    public event Action? Changed;

    /// <summary>One of the registry's chat models was dropped (<see cref="ModelRegistry.ModelEvicted"/>, forwarded): a consistency check against the planner's mayEvict.</summary>
    public event Action<AiHiveEviction>? Evicted;

    private void RaiseChanged() => Changed?.Invoke();

    private void OnEvicted(AiHiveEviction e)
    {
        Evicted?.Invoke(e);
        RaiseChanged();
    }

    /// <summary>
    /// Device-wide free memory, every process on the device counted, where the backend can say: CUDA's <c>cuMemGetInfo</c>
    /// (<see cref="CudaAccelerator.GetFreeMemory"/>, NOT clamped to this residency's budget). -1 elsewhere: OpenCL's AMD query and WebGPU answer within
    /// the budget at best, which is not the device.
    /// </summary>
    public long DeviceFreeBytes()
    {
        if (_accelerator is not CudaAccelerator cuda) return -1;
        try { return cuda.GetFreeMemory(); }
        catch (Exception) { return -1; }
    }

    /// <summary>
    /// The recommended <see cref="SpawnDevAiHiveHostOptions.DeviceId"/>: <c>dev-</c> + 16 hex digits of SHA-256 over the OS machine id (Windows:
    /// <c>HKLM\SOFTWARE\Microsoft\Cryptography\MachineGuid</c>; Linux: <c>/etc/machine-id</c>; else the machine name) and the accelerator's identity (its type
    /// and name, plus the PCI domain, bus and device on CUDA, so two identical cards differ). Every process on the machine that runs a host on that accelerator
    /// computes the same id, and it survives restarts. Not for the browser, where a page has neither: there the host app assigns one.
    /// </summary>
    public static string RecommendedDeviceId(Accelerator accelerator)
    {
        ArgumentNullException.ThrowIfNull(accelerator);
        string device = $"{accelerator.AcceleratorType}|{accelerator.Name}";
        if (accelerator is CudaAccelerator cuda) device += $"|pci {cuda.Device.PCIDomainId:x}:{cuda.Device.PCIBusId:x}:{cuda.Device.PCIDeviceId:x}";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(MachineId() + "|" + device));
        return "dev-" + Convert.ToHexString(hash, 0, 8).ToLowerInvariant();
    }

    private static string MachineId()
    {
        try
        {
            if (OperatingSystem.IsWindows() && Microsoft.Win32.Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Cryptography", "MachineGuid", null) is string guid && guid.Length > 0)
                return guid;
            if (OperatingSystem.IsLinux() && File.Exists("/etc/machine-id") && File.ReadAllText("/etc/machine-id").Trim() is { Length: > 0 } id) return id;
        }
        catch (Exception) { /* fall back to the machine name */ }
        return Environment.MachineName;
    }

    /// <summary>
    /// The hive skill of a chat model on <paramref name="registry"/>'s server: key and model key = the assignment id (<see cref="ModelRegistry.AssignmentIdAsync"/>),
    /// bytes = what a load of it makes room for (<see cref="ModelRegistry.CanFitAsync(ModelRef, CancellationToken)"/>: measured once it loaded here, else the
    /// provider's estimate), fit mode Sum. Nothing loads.
    /// </summary>
    public static async Task<HiveSkill> SkillAsync(ModelRegistry registry, string model, AdapterRef? adapter = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(registry);
        var mref = new ModelRef(model, adapter == null ? null : new[] { adapter });
        var fit = await registry.CanFitAsync(mref, ct).ConfigureAwait(false);
        return new HiveSkill(fit.Id, new[] { new HiveModel(fit.Id, fit.Bytes) }, HiveFitMode.Sum);
    }

    /// <summary><see cref="SkillAsync(ModelRegistry, string, AdapterRef?, CancellationToken)"/> on this host's registry.</summary>
    public Task<HiveSkill> SkillAsync(string model, AdapterRef? adapter = null, CancellationToken ct = default) => SkillAsync(_registry, model, adapter, ct);

    /// <inheritdoc/>
    public async Task<HiveHostState> GetStateAsync()
    {
        var st = await _registry.GetStateAsync().ConfigureAwait(false);
        // LastUsed on the node's monotonic clock (lower = older): the registry's UTC times are relative to the state's AtUtc.
        long nowMs = Environment.TickCount64;
        long ToMs(DateTime utc) => nowMs - (long)Math.Max(0, (st.AtUtc - utc).TotalMilliseconds);
        var assigned = st.Assigned.ToDictionary(a => a.Id, StringComparer.Ordinal);
        var resident = new List<HiveResidentModel>();
        foreach (var r in st.Resident)
        {
            bool pinned = assigned.TryGetValue(r.Id, out var a) && a.Pinned;
            // A pin is a lease too; the advert's Leases are the requests in flight (Managed mode leases a request before it queues).
            int requests = Math.Max(0, r.Leases - (pinned ? 1 : 0));
            resident.Add(new HiveResidentModel(r.Id, r.Bytes, HiveModelState.Ready, pinned, requests, ToMs(r.LastUsedUtc)));
        }
        foreach (var a in st.Assigned)
        {
            if (a.State != AiHiveAssignmentState.Loading || resident.Any(r => r.Key == a.Id)) continue;
            // Counted at the bytes the planner placed it with; a Load this host was not sent (a local LoadAsync) at what its load makes room for.
            long bytes = _plannedBytes.TryGetValue(a.Id, out var planned) ? planned
                : (await _registry.CanFitAsync(new ModelRef(a.Model, a.Adapters.Count > 0 ? a.Adapters : null)).ConfigureAwait(false)).Bytes;
            resident.Add(new HiveResidentModel(a.Id, bytes, HiveModelState.Loading, a.Pinned, 0, nowMs));
        }
        var measured = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var r in st.Resident)
            if (r.Telemetry.TotalMs is double ms && ms > 0) measured[r.Id] = ms / 1000.0;
        var failed = st.Assigned.Where(a => a.State == AiHiveAssignmentState.Failed).Select(a => a.Id).ToList();
        return new HiveHostState(Backend, st.BudgetBytes ?? DeviceTotalBytes, resident, st.Cached ?? Array.Empty<string>(),
            // Finding B: the PEER's queue, every model (one decode gate). Active counts every request from its acquire to its lease end, queued ones included.
            st.Active, measured, _o.SpeedFactor, _o.PluggedIn, failed,
            _o.DeviceId, DeviceTotalBytes, DeviceFreeBytes(), SupportsSetBudget: true);
    }

    /// <summary>
    /// Watch <paramref name="node"/>'s Load directives (call once, for the node this host serves): each one announces its models to the registry
    /// (<see cref="ModelRegistry.ExpectLoad"/>) the moment it is dispatched, so a request routed to this peer before the load has registered its assignment
    /// waits for the load instead of being refused 409. Needed with SpawnDev.Hive 0.2.6+: the node acknowledges a Load on receipt, BEFORE it calls
    /// <see cref="LoadAsync"/>, and the coordinator makes this peer routable for the skill on that acknowledgement; the registry only registers the assignment
    /// after resolving the model. <see cref="HiveNode.DirectiveReceived"/> runs in the directive's dispatch, before the acknowledgement is sent, so the request
    /// can never get ahead of it. <see cref="LoadAsync"/> ends each announcement (also when the load fails or never starts).
    /// </summary>
    public void Observe(HiveNode node)
    {
        ArgumentNullException.ThrowIfNull(node);
        node.DirectiveReceived += d =>
        {
            // HiveNode calls LoadAsync for every Load that carries its skill (which ends these); one without is Failed there and never reaches the host.
            if (d.Kind != HiveDirectiveKind.Load || d.Skill == null) return;
            foreach (var key in (d.Models ?? Array.Empty<string>()).Distinct(StringComparer.Ordinal)) _registry.ExpectLoad(key);
        };
    }

    /// <inheritdoc/>
    public async Task<HiveHostResult> LoadAsync(HiveSkill skill, IReadOnlyList<string> models, IReadOnlyList<string>? mayEvict, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        try { return await LoadCoreAsync(skill, models, mayEvict, progress, cancellationToken).ConfigureAwait(false); }
        finally
        {
            // The loads Observe announced have run (or will not): requests still waiting on an announcement look again (and are refused if nothing is assigned).
            foreach (var key in (models ?? Array.Empty<string>()).Distinct(StringComparer.Ordinal)) _registry.EndExpectedLoad(key);
        }
    }

    private async Task<HiveHostResult> LoadCoreAsync(HiveSkill skill, IReadOnlyList<string> models, IReadOnlyList<string>? mayEvict, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(skill);
        if (skill.FitMode != HiveFitMode.Sum)
            return new HiveHostResult(HiveAckStatus.Failed, $"SpawnDev.AI holds a skill's models resident together (fit mode Sum), not {skill.FitMode}");
        foreach (var m in skill.Models) _plannedBytes[m.Key] = m.Bytes;
        var keys = (models ?? Array.Empty<string>()).Distinct(StringComparer.Ordinal).ToList();
        bool reported = false;
        var adapter = new SyncProgress<AiLoadProgress>(p =>
        {
            // The first stage makes the assignment visible as Loading: the coordinator should see it at once (finding C).
            if (!reported) { reported = true; RaiseChanged(); }
            progress?.Report(p.Stage switch { "waiting" => 0, "ready" => 1, _ => 0.1 + 0.9 * Math.Clamp(p.Fraction, 0, 1) });
        });
        try
        {
            foreach (var key in keys)
            {
                ModelRef mref;
                try { mref = await _registry.ModelRefForAssignmentIdAsync(key, cancellationToken).ConfigureAwait(false); }
                catch (FormatException ex) { return new HiveHostResult(HiveAckStatus.Failed, ex.Message); }
                if (mayEvict == null) await _registry.LoadAsync(mref, adapter, cancellationToken).ConfigureAwait(false);
                else
                {
                    // Only the planner's victims that are still assignments here: one dropped meanwhile needs no room made, and the registry refuses an id it
                    // does not hold (a 400 for a mistyped id), which here would fail a load that has nothing to do with it.
                    var current = _registry.GetState().Assigned.Select(a => a.Id).ToHashSet(StringComparer.Ordinal);
                    await _registry.LoadAsync(mref, mayEvict.Where(current.Contains).ToList(), adapter, cancellationToken).ConfigureAwait(false);
                }
            }
            return new HiveHostResult(HiveAckStatus.Ready);
        }
        catch (ModelRoomRefusedException ex)
        {
            return new HiveHostResult(HiveAckStatus.Refused, ex.Message, ex.Needs.Select(n => n.Id).ToList());
        }
        catch (OperationCanceledException)
        {
            return new HiveHostResult(HiveAckStatus.Failed, "the load was cancelled");
        }
        catch (Exception ex)
        {
            return new HiveHostResult(HiveAckStatus.Failed, $"{ex.GetType().Name}: {ex.Message}");
        }
        finally { RaiseChanged(); }
    }

    /// <inheritdoc/>
    public async Task<HiveHostResult> UnloadAsync(string skillKey, IReadOnlyList<string> models)
    {
        try
        {
            foreach (var key in (models ?? Array.Empty<string>()).Distinct(StringComparer.Ordinal))
            {
                ModelRef mref;
                try { mref = await _registry.ModelRefForAssignmentIdAsync(key).ConfigureAwait(false); }
                catch (FormatException) { continue; }   // not a model this server could hold: nothing to unload
                await _registry.UnloadAsync(mref).ConfigureAwait(false);   // false = not assigned: already gone, which is what was asked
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
            await _registry.SetBudgetAsync(budgetBytes).ConfigureAwait(false);
            _budgetsApplied.Enqueue(budgetBytes);
            return new HiveHostResult(HiveAckStatus.Ready);
        }
        catch (Exception ex) { return new HiveHostResult(HiveAckStatus.Failed, $"{ex.GetType().Name}: {ex.Message}"); }
        finally { RaiseChanged(); }
    }

    /// <summary>Pins the skill's model (<see cref="ModelRegistry.PinAsync"/>: loads and assigns it first if needed): the residency never drops it, and the planner never evicts it.</summary>
    public async Task PinAsync(string skillKey, CancellationToken ct = default)
    {
        try { await _registry.PinAsync(await _registry.ModelRefForAssignmentIdAsync(skillKey, ct).ConfigureAwait(false), ct).ConfigureAwait(false); }
        finally { RaiseChanged(); }
    }

    /// <summary>Unpins the skill's model (<see cref="ModelRegistry.UnpinAsync"/>). False when it was not pinned.</summary>
    public async Task<bool> UnpinAsync(string skillKey, CancellationToken ct = default)
    {
        try { return await _registry.UnpinAsync(await _registry.ModelRefForAssignmentIdAsync(skillKey, ct).ConfigureAwait(false), ct).ConfigureAwait(false); }
        finally { RaiseChanged(); }
    }

    /// <summary>Drains the server (<see cref="ModelRegistry.DrainAsync"/>): new requests get 503, which a hive router reports as stale; completes when the running ones ended.</summary>
    public async Task DrainAsync(CancellationToken ct = default)
    {
        var drained = _registry.DrainAsync(ct);
        RaiseChanged();
        try { await drained.ConfigureAwait(false); }
        finally { RaiseChanged(); }
    }

    /// <summary>Takes requests again after <see cref="DrainAsync"/>.</summary>
    public void Resume()
    {
        _registry.Resume();
        RaiseChanged();
    }

    /// <summary>Stops forwarding the registry's evictions.</summary>
    public void Dispose() => _registry.ModelEvicted -= OnEvicted;

    // Reports on the caller's thread, in order (System.Progress posts to the thread pool, which could reorder "waiting" after "ready").
    private sealed class SyncProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
