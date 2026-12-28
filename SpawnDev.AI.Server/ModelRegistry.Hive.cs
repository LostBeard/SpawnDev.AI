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

/// <summary>
/// Where an assignment is (<see cref="AiHiveAssignment.State"/>), stated rather than inferred from <see cref="AiHiveAssignment.Resident"/> = false, so a coordinator that
/// reads the state (a new one after a term change included) never takes a load in progress for an empty slot. JSON: "Loading" / "Resident" / "Failed" / "Evicted".
/// </summary>
[System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter<AiHiveAssignmentState>))]
public enum AiHiveAssignmentState
{
    /// <summary>A Load or Pin directive for it is in progress (waiting for the decode gate, or loading): <see cref="AiHiveAssignment.Progress"/> is its latest stage. Its
    /// expected bytes are already counted against <see cref="AiHiveState.FreeBytes"/> once the residency reserved them (the "loading" stage).</summary>
    Loading,
    /// <summary>On the device and servable.</summary>
    Resident,
    /// <summary>Its last load failed (or was cancelled) and none is in progress: <see cref="AiHiveAssignment.Error"/> says why. Still assigned (requests get 409) until it is
    /// loaded again or unloaded.</summary>
    Failed,
    /// <summary>Assigned, loaded once, and no longer on the device (dropped for room, a budget trim, a released residency): requests get 409; Load brings it back.</summary>
    Evicted,
}

/// <summary>An assignment as <see cref="ModelRegistry.GetState"/> reports it.</summary>
/// <param name="Id">The assignment id: model, or model + adapter @ strength (the residency key without its <c>chat:</c> prefix).</param>
/// <param name="Model">The canonical model name (the provider's ResolveAsync).</param>
/// <param name="Adapters">Its adapters as the directive named them.</param>
/// <param name="Pinned">A pin lease holds it on the device.</param>
/// <param name="Resident">On the device now (<see cref="State"/> = Resident).</param>
/// <param name="Bytes">What it holds on the device (0 when not resident).</param>
/// <param name="Leases">Live leases on it (requests running or queued, plus a pin).</param>
/// <param name="State">Loading, Resident, Failed or Evicted.</param>
/// <param name="Progress">The latest stage of the load in progress (<c>waiting</c> for the decode gate, <c>loading</c>, <c>ready</c>), null when none is.</param>
/// <param name="Error">Why its last load failed (State = Failed), else null.</param>
public sealed record AiHiveAssignment(string Id, string Model, IReadOnlyList<AdapterRef> Adapters, bool Pinned, bool Resident, long Bytes, int Leases,
    AiHiveAssignmentState State, AiLoadProgress? Progress, string? Error);

/// <summary>A chat model on the device (<see cref="ModelResidency.Resident"/>, this registry's keys).</summary>
/// <param name="Id">The assignment id (model, or model + adapter @ strength); in OnDemand mode the model alone.</param>
/// <param name="Bytes">What it holds on the device (<see cref="LoadedModel.DeviceBytes"/> as the residency measured it).</param>
/// <param name="Leases">Live leases: a running or queued request each (Managed mode leases before the queue), plus a pin.</param>
/// <param name="QueueDepth">Requests for this model waiting on the decode gate now (the gate is shared by every model of the registry: <see cref="AiHiveState.QueueDepth"/> is the total).</param>
/// <param name="Telemetry">What serving it has measured since it loaded.</param>
/// <param name="LastUsedUtc">
/// When it was last used, by the residency's own least-recently-used clock (SpawnDev.ILGPU.ML <see cref="ResidentModel.LastUsedTimestamp"/>, the order it drops idle models
/// in): stamped when a lease is taken and when one ends, so a request moves it when it starts (Managed mode: when it is queued) and again when it completes. A Load or Pin
/// directive on the model takes a lease too and moves it the same way. Converted to UTC on this server's clock; compare it with <see cref="AiHiveState.AtUtc"/>, not with
/// another machine's clock.
/// </param>
public sealed record AiHiveResidentModel(string Id, long Bytes, int Leases, int QueueDepth, AiModelTelemetry Telemetry, DateTime LastUsedUtc);

/// <summary>
/// One of this registry's chat models dropped from the device (SpawnDev.ILGPU.ML <see cref="ModelResidency.Evicted"/>): <see cref="ModelRegistry.ModelEvicted"/> and
/// <see cref="AiHiveState.RecentEvictions"/>.
/// </summary>
/// <param name="Id">The dropped model's assignment id (model, or model + adapter @ strength; in OnDemand mode the model alone).</param>
/// <param name="Bytes">What it held on the device when it was dropped.</param>
/// <param name="Reason">Why: <c>MakeRoom</c> (another load needed the room, least recently used first), <c>Released</c> (an Unload, an OnDemand swap, a mode change, a
/// session-engine adapter change), <c>Trimmed</c> (the residency was trimmed under a lowered budget).</param>
/// <param name="For">For MakeRoom, what the room was made for: an assignment id when it was one of this registry's models, else the other kind's residency key as is
/// (an image pipeline sharing the residency); null otherwise.</param>
/// <param name="AtUtc">When it was dropped (this server's clock).</param>
public sealed record AiHiveEviction(string Id, long Bytes,
    [property: System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter<ModelEvictionReason>))] ModelEvictionReason Reason,
    string? For, DateTime AtUtc);

/// <summary>
/// The planner's per-model numbers, measured on this server since the model loaded (a reload, an eviction or an in-place adapter change starts them over).
/// Each rate is an exponentially weighted moving average (EWMA) with <see cref="SmoothingFactor"/> = 0.3: <c>avg += 0.3 * (sample - avg)</c>, the first sample
/// taken as is. A sample's weight falls to 0.7^n after n more passes (17 % after 5, 3 % after 10), so the average follows a real change (a longer context,
/// another model contending for the card) within a few requests without one outlier swinging it. The first completed pass after a load is the warm-up
/// (kernels compile and the decode graph is captured on first execution, not at load: the demo measured 22.9 s to a cold turn's first token, 2026-09-03,
/// see AiChatEngine.EnsureReadyAsync) and is counted in
/// <see cref="Completed"/> but not averaged. Null = no sample yet.
/// </summary>
/// <param name="Completed">Generation passes completed on this load (one per model call: a tool-calling turn counts each round; a cancelled pass is not counted).</param>
/// <param name="PrefillTokensPerSecond">The engine's prefill rate (SpawnDev.ILGPU.ML <c>GenerationStats.PrefillTokensPerSecond</c>, measured inside the GGUF engine): prompt
/// tokens prefilled (the prompt minus the reused KV prefix) per second of <see cref="TimeToFirstTokenMs"/>.</param>
/// <param name="DecodeTokensPerSecond">The engine's decode rate (<c>GenerationStats.DecodeTokensPerSecond</c>): (generated tokens - 1) per second from the first token to the
/// last, both as known on the host: the strict per-step decode rate.</param>
/// <param name="TimeToFirstTokenMs">The engine's time to first token (<c>GenerationStats.TimeToFirstTokenMs</c>): from the decoder call until the first token was known on the
/// host (the prefill and the first sampling step). The engine's clock alone: no chat template, no queue wait, no load.</param>
/// <param name="TimeToFirstDeltaMs">What a client waits once its request holds the model and the decode gate (queue wait and any load excluded) until the first text delta:
/// the chat template and tokenization, then the engine's <see cref="TimeToFirstTokenMs"/>, then any text the detokenizer held back (a partial UTF-8 character, a
/// possible stop string). Measured by the chat engine around the decoder call, so never less than the engine's number.</param>
/// <param name="TotalMs">The engine's whole pass (<c>GenerationStats.TotalMs</c>: from the decoder call until the last token was known on the host; prefill and decode,
/// no queue wait, no load): what one generation pass of this model costs on this server. A hive host reports it as the model's measured seconds per request (the planner's
/// estimated completion time, SpawnDev.Hive finding B).</param>
public sealed record AiModelTelemetry(int Completed, double? PrefillTokensPerSecond, double? DecodeTokensPerSecond, double? TimeToFirstTokenMs, double? TimeToFirstDeltaMs,
    double? TotalMs)
{
    /// <summary>The EWMA weight of the newest sample.</summary>
    public const double SmoothingFactor = 0.3;
}

/// <summary>
/// What the hive planner reads: the mode, assigned and resident models with their bytes and leases, the queue (requests waiting on the decode gate),
/// the requests in flight, whether the registry is draining or drained, and the residency budget.
/// </summary>
/// <param name="Mode">Who decides the resident chat models.</param>
/// <param name="Assigned">Managed mode's assignments (empty in OnDemand mode).</param>
/// <param name="Resident">The chat models on the device now, with their telemetry.</param>
/// <param name="ResidentBytes">What they hold on the device, summed.</param>
/// <param name="QueueDepth">Requests waiting on the decode gate, every model.</param>
/// <param name="Active">Requests between their acquire and their lease end (queued ones included).</param>
/// <param name="Draining">New requests are refused (503).</param>
/// <param name="Drained">Draining and nothing in flight.</param>
/// <param name="BudgetBytes">The residency's budget (<see cref="ModelResidency.BudgetBytes"/>), null = none set.</param>
/// <param name="ReserveBytes">Kept free beyond a model's own bytes (<see cref="ModelResidency.ReserveBytes"/>).</param>
/// <param name="FreeBytes">Free bytes as the residency places a model (<see cref="ModelFit.FreeBytes"/>: the device's answer within the budget, less the loads in flight);
/// null when the device cannot say and no budget is set (nothing limits a load then).</param>
/// <param name="ReclaimableBytes">Idle pool scratch the device would give back before dropping a model (<see cref="ModelFit.ReclaimableBytes"/>).</param>
/// <param name="DroppableBytes">Bytes of idle kept models (no lease, not pinned) the residency would drop for room, every kind sharing it (<see cref="ModelFit.DroppableBytes"/>).</param>
/// <param name="RecentEvictions">This registry's last <see cref="ModelRegistry.RecentEvictionCapacity"/> (32) chat-model drops, oldest first (<see cref="ModelRegistry.ModelEvicted"/>),
/// so a coordinator that polls the state sees them too.</param>
/// <param name="Cached">
/// The models this server can load without a download (the provider's <see cref="IAiModelProvider.ListCachedAsync"/>), as canonical names (what ResolveAsync returns,
/// what the loader loads). Null from <see cref="ModelRegistry.GetState"/>, which does not list them (a disk or browser-storage walk); filled by
/// <see cref="ModelRegistry.GetStateAsync"/> and GET /ai/hive/state.
/// </param>
/// <param name="AtUtc">When this state was taken (this server's clock): the reference for <see cref="AiHiveResidentModel.LastUsedUtc"/> and <see cref="AiHiveEviction.AtUtc"/>.</param>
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
    long? FreeBytes,
    long ReclaimableBytes,
    long DroppableBytes,
    IReadOnlyList<AiHiveEviction> RecentEvictions,
    IReadOnlyList<string>? Cached,
    DateTime AtUtc);

/// <summary>Where <see cref="AiHiveFit.Bytes"/> came from.</summary>
[System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter<AiHiveFitBytesSource>))]
public enum AiHiveFitBytesSource
{
    /// <summary>Measured: this residency key loaded before, and <see cref="ModelResidency.KnownSizes"/> holds the largest <see cref="LoadedModel.DeviceBytes"/> it was measured at (IDeviceSized).
    /// For a model that is not in memory only when that is more than the estimate.</summary>
    Measured,
    /// <summary>The provider's estimate (<see cref="IAiModelProvider.EstimateDeviceBytesAsync"/>: GGUF file size + KV cache at the registry's max sequence length), what a
    /// load makes room for unless the model was measured to be larger. It is the base model's: a LoRA adapter's own device bytes are not in it.</summary>
    Estimate,
    /// <summary>No size from the provider: <see cref="ModelResidency.UnknownSizeBytes"/>, which a load of unknown size makes room for.</summary>
    UnknownSizeBytes,
    /// <summary>No size from the provider and no UnknownSizeBytes: the largest size the residency has measured, which a load of unknown size makes room for.</summary>
    LargestKnown,
    /// <summary>Nothing to go by (0 bytes assumed): the residency would drop every idle model before such a load, so <see cref="AiHiveFit.Fits"/> says little.</summary>
    Unknown,
}

/// <summary>
/// Would a candidate model fit on this server now, before anything loads (<see cref="ModelRegistry.CanFitAsync"/>, GET /ai/hive/canfit): SpawnDev.ILGPU.ML's
/// <see cref="ModelResidency.CanFit"/> for the bytes the registry would make room for at that model's load, and where that number came from.
/// </summary>
/// <param name="Id">The assignment id the candidate would have (model, or model + adapter @ strength).</param>
/// <param name="Bytes">The bytes assumed for it (see <paramref name="BytesSource"/>).</param>
/// <param name="BytesSource">Where <paramref name="Bytes"/> came from.</param>
/// <param name="Resident">The candidate is already on the device under this id (the fit is then for a second copy's bytes, and nothing needs to load).</param>
/// <param name="Fits">It fits, counting the idle kept models that would be dropped for it (<see cref="ModelFit.Fits"/>).</param>
/// <param name="FitsWithoutDropping">It fits in what is free plus idle pool scratch, without dropping a model (<see cref="ModelFit.FitsWithoutDropping"/>).</param>
/// <param name="FreeBytes">Free bytes within the budget (<see cref="ModelFit.FreeBytes"/>; -1 = the device cannot say and no budget is set, which answers Fits).</param>
/// <param name="ReclaimableBytes">Idle pool scratch the device would give back first (<see cref="ModelFit.ReclaimableBytes"/>).</param>
/// <param name="DroppableBytes">Bytes of idle kept models that would be dropped, least recently used first (<see cref="ModelFit.DroppableBytes"/>; pinned and leased never count).</param>
public sealed record AiHiveFit(string Id, long Bytes, AiHiveFitBytesSource BytesSource, bool Resident, bool Fits, bool FitsWithoutDropping, long FreeBytes,
    long ReclaimableBytes, long DroppableBytes);

/// <summary>A model on the device by its assignment id (or, for a model that is not one of this registry's assignments, its residency key as is) and its bytes.</summary>
/// <param name="Id">The assignment id (model, or model + adapter @ strength); another kind's engine or model sharing the residency is reported by its residency key.</param>
/// <param name="Bytes">What it holds on the device.</param>
public sealed record AiHiveModelBytes(string Id, long Bytes);

/// <summary>
/// Would a candidate model fit on this server now when only the named assignments may be dropped for it (<see cref="ModelRegistry.CanFitAsync(ModelRef, IReadOnlyCollection{string}, CancellationToken)"/>,
/// GET /ai/hive/canfit with <c>mayEvict</c>): SpawnDev.ILGPU.ML's <see cref="ModelResidency.CanFit(long, Func{string, bool})"/> (<see cref="ModelDropPlan"/>), the plan a load with the
/// same <c>mayEvict</c> follows, for the bytes the registry would make room for.
/// </summary>
/// <param name="Id">The assignment id the candidate would have.</param>
/// <param name="Bytes">The bytes assumed for it (see <paramref name="BytesSource"/>).</param>
/// <param name="BytesSource">Where <paramref name="Bytes"/> came from.</param>
/// <param name="Resident">The candidate is already on the device under this id (a load is then a no-op; the plan is for a second copy's bytes).</param>
/// <param name="Fits">It fits after dropping <paramref name="Drops"/>.</param>
/// <param name="Drops">The allowed idle assignments that would be dropped, least recently used first, only as many as needed.</param>
/// <param name="Needs">When it does not fit: the other idle models that would also have to go, least recently used first (leased and pinned ones never go and are not listed).</param>
/// <param name="ShortBytes">Bytes still missing after every allowed drop (0 when it fits).</param>
/// <param name="FreeBytes">Free bytes within the budget (-1 = the device cannot say and no budget is set: nothing limits, it fits).</param>
/// <param name="ReclaimableBytes">Idle pool scratch the device would give back first.</param>
public sealed record AiHiveDropPlan(string Id, long Bytes, AiHiveFitBytesSource BytesSource, bool Resident, bool Fits, IReadOnlyList<AiHiveModelBytes> Drops,
    IReadOnlyList<AiHiveModelBytes> Needs, long ShortBytes, long FreeBytes, long ReclaimableBytes);

/// <summary>
/// A Load with <c>mayEvict</c> (<see cref="ModelRegistry.LoadAsync(ModelRef, IReadOnlyCollection{string}?, IProgress{AiLoadProgress}?, CancellationToken)"/>) that cannot make room by
/// dropping only the named assignments (SpawnDev.ILGPU.ML <see cref="ModelRoomException"/>): nothing was loaded and nothing was dropped (<see cref="Dropped"/> is empty), and an
/// assignment the load created is removed again. The router answers 409 <c>{ error: "model_room", model, id, shortBytes, needs: [{ id, bytes }], dropped }</c>.
/// </summary>
public sealed class ModelRoomRefusedException(string model, string id, long shortBytes, IReadOnlyList<AiHiveModelBytes> needs, IReadOnlyList<AiHiveModelBytes> dropped, Exception inner)
    : Exception($"'{id}' does not fit on this server: {shortBytes >> 20} MB short after dropping only the models 'mayEvict' allows" +
        (needs.Count > 0 ? $"; it would also need {string.Join(", ", needs.Select(n => $"'{n.Id}' ({n.Bytes >> 20} MB)"))} dropped." : ".") +
        (dropped.Count > 0 ? $" The sizes the plan used were wrong: {string.Join(", ", dropped.Select(n => $"'{n.Id}'"))} WAS dropped and it is still short." : " Nothing was loaded or dropped."), inner)
{
    /// <summary>The model the load named.</summary>
    public string Model { get; } = model;
    /// <summary>The assignment id it would have had.</summary>
    public string Id { get; } = id;
    /// <summary>Bytes still missing after every allowed drop.</summary>
    public long ShortBytes { get; } = shortBytes;
    /// <summary>The other idle models that would also have to go, least recently used first, by assignment id (another kind's by its residency key).</summary>
    public IReadOnlyList<AiHiveModelBytes> Needs { get; } = needs;
    /// <summary>
    /// Empty, unless the plan's sizes were wrong (a model held more or less than measured): then the allowed drops happened and it was still short
    /// (SpawnDev.ILGPU.ML throws with no <see cref="Needs"/> then). They are also in <see cref="ModelRegistry.ModelEvicted"/> and the state's RecentEvictions.
    /// </summary>
    public IReadOnlyList<AiHiveModelBytes> Dropped { get; } = dropped;
}

/// <summary>
/// A Managed-mode request for a model that is not assigned to this server, or is assigned and not resident (evicted, still loading, unloading).
/// Nothing was loaded. The router answers 409 <c>{ error: "model_not_assigned", model, assigned }</c> so a hive router tries another peer.
/// </summary>
public sealed class ModelNotAssignedException : Exception
{
    /// <summary>A request for <paramref name="model"/> with no adapter named.</summary>
    public ModelNotAssignedException(string model, IReadOnlyList<string> assigned) : this(model, null, assigned) { }

    /// <summary>A request for <paramref name="model"/> with <paramref name="adapter"/> (the request's <c>adapter</c> field), or none when null.</summary>
    public ModelNotAssignedException(string model, AdapterRef? adapter, IReadOnlyList<string> assigned)
        : base($"Model '{model}'{(adapter != null ? $" with adapter '{adapter.NameOrPath}' at strength {adapter.Strength.ToString("R", CultureInfo.InvariantCulture)}" : "")} " +
               $"is not assigned to this server (assigned: {(assigned.Count == 0 ? "none" : string.Join(", ", assigned))}).")
    {
        Model = model;
        Adapter = adapter;
        Assigned = assigned;
    }

    /// <summary>The model the request asked for.</summary>
    public string Model { get; }
    /// <summary>The adapter the request asked for, or null when it named none.</summary>
    public AdapterRef? Adapter { get; }
    /// <summary>The assignment ids this server holds (model, or model + adapter @ strength).</summary>
    public IReadOnlyList<string> Assigned { get; }
}

/// <summary>
/// An OnDemand request whose <c>adapter</c> field is not the adapter this server runs the model with (another adapter, another strength, or any adapter on a
/// model that runs without one). An OnDemand server never swaps adapters per request (an adapter changes the model for every client, and on the session engine
/// it means a reload), so the request is refused rather than served by a different model than it asked for. Nothing was loaded. The router answers 400 in the
/// protocol's error shape. A <see cref="NotSupportedException"/>, so a refusal after a stream started is the protocol's error event, as other refused options are.
/// </summary>
public sealed class AdapterMismatchException : NotSupportedException
{
    /// <summary>The refusal of <paramref name="requested"/> on <paramref name="model"/>, which runs with <paramref name="loadedLabel"/> at <paramref name="loadedStrength"/> (null = no adapter).</summary>
    public AdapterMismatchException(string model, AdapterRef requested, string? loadedLabel, float? loadedStrength)
        : base($"Model '{model}' runs {(loadedLabel != null ? $"with adapter '{loadedLabel}' at strength {loadedStrength?.ToString("R", CultureInfo.InvariantCulture)}" : "without a LoRA adapter")} on this server, " +
               $"and the request asked for adapter '{requested.NameOrPath}' at strength {requested.Strength.ToString("R", CultureInfo.InvariantCulture)}. " +
               "This server does not swap adapters per request (OnDemand mode: the server sets a model's adapter, ModelRegistry.SetAdapterAsync). " +
               "Send the request without 'adapter', or with the adapter the server runs.")
    {
        Model = model;
        Requested = requested;
        LoadedLabel = loadedLabel;
        LoadedStrength = loadedStrength;
    }

    /// <summary>The model the request asked for.</summary>
    public string Model { get; }
    /// <summary>The adapter the request asked for.</summary>
    public AdapterRef Requested { get; }
    /// <summary>The label of the adapter the model runs with, or null when it runs without one.</summary>
    public string? LoadedLabel { get; }
    /// <summary>That adapter's strength, or null.</summary>
    public float? LoadedStrength { get; }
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
        // The load state (AiHiveAssignmentState), all under lock(_assigned): Load / Pin directives in progress for it, the latest stage one of them reported,
        // and why the last one failed (cleared when the next one starts).
        public int Loads;
        public AiLoadProgress? Progress;
        public string? Error;
        // Completed when Loads returns to 0 (the load succeeded or failed): requests that reached this peer while it loads wait on it (WaitForLoadAsync).
        public TaskCompletionSource? Settled;
    }

    // A placement names a peer while its Load runs, so requests arrive during the load. They wait for it to settle instead of a 409 (Hive M2 gate, Seven,
    // 2026-11-30: a 409 there sent traffic elsewhere for nothing); a load that fails still ends in the 409 that follows.
    private async Task WaitForLoadAsync(Assignment? a, CancellationToken ct)
    {
        if (a == null) return;
        Task? settled;
        lock (_assigned) settled = a.Loads > 0 ? (a.Settled ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task : null;
        if (settled != null) await settled.WaitAsync(ct).ConfigureAwait(false);
    }

    // Loads announced before they start (ExpectLoad), by assignment id; lock(_assigned). Completed when the load registers its assignment (Loading) or with
    // EndExpectedLoad: the requests waiting on it then look again.
    private readonly Dictionary<string, TaskCompletionSource> _expected = new(StringComparer.Ordinal);

    /// <summary>
    /// Announce a load that is about to start (Managed mode): from now until it registers its assignment (Loading), or until <see cref="EndExpectedLoad"/>, a
    /// request for <paramref name="assignmentId"/> (<see cref="AiHiveAssignment.Id"/>) that finds it neither loading nor resident WAITS for it instead of being
    /// refused (409 <c>model_not_assigned</c>). Synchronous, so a hive peer can call it while it dispatches the Load directive, before it acknowledges the
    /// directive: from SpawnDev.Hive 0.2.6 the coordinator makes the peer routable for the skill once that acknowledgement arrives, and the load itself only
    /// registers its assignment after resolving the model (awaits), so without this a request routed in that gap was refused (SpawnDev.AI hive-m2-test,
    /// 2026-11-30, 1 run in 5: 409, a stale report, another plan, a resend). Every call must be ended: <see cref="EndExpectedLoad"/> when the load has run
    /// or will not run (SpawnDevAiHiveHost does both through its Observe and LoadAsync).
    /// </summary>
    public void ExpectLoad(string assignmentId)
    {
        ArgumentException.ThrowIfNullOrEmpty(assignmentId);
        lock (_assigned)
            if (!_expected.ContainsKey(assignmentId)) _expected[assignmentId] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>Ends an <see cref="ExpectLoad"/> (the load has run, or will not): the requests waiting for it look again, and are refused if nothing is assigned.</summary>
    public void EndExpectedLoad(string assignmentId)
    {
        ArgumentException.ThrowIfNullOrEmpty(assignmentId);
        lock (_assigned) StartedExpected(assignmentId);
    }

    // Under lock(_assigned): the expected load of `id` started (or will not): release its waiters.
    private void StartedExpected(string id)
    {
        if (_expected.Remove(id, out var started)) started.TrySetResult();
    }

    // A request whose model has no loading or resident assignment `a`: while a load of it is expected (ExpectLoad), wait until that load registers its
    // assignment (or will not run), then find the assignment again. Otherwise `a` as it is.
    private async Task<Assignment?> WaitForExpectedLoadAsync(string canonical, AdapterRef? adapter, Assignment? a, CancellationToken ct)
    {
        string id;
        try { id = AssignmentId(canonical, adapter); }
        catch (ArgumentException) { return a; }   // an adapter field FindAssignment already found nothing for
        Task? started;
        lock (_assigned)
        {
            if (a != null && a.Loads > 0) return a;   // loading: WaitForLoadAsync waits for it
            started = _expected.TryGetValue(id, out var tcs) ? tcs.Task : null;
        }
        if (started == null || (a != null && _residency.Resident.Any(r => r.Key == a.Key))) return a;
        await started.WaitAsync(ct).ConfigureAwait(false);
        return FindAssignment(canonical, adapter);
    }

    // Under lock(_assigned): the load count reached 0, so the waiters may look again.
    private static void Settle(Assignment a)
    {
        a.Progress = null;
        a.Settled?.TrySetResult();
        a.Settled = null;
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
    /// is a no-op when it is resident. While it runs the assignment's state is <see cref="AiHiveAssignmentState.Loading"/> with the latest stage in
    /// <see cref="AiHiveAssignment.Progress"/>; when it fails (or is cancelled) the exception is thrown here and the assignment STAYS, as
    /// <see cref="AiHiveAssignmentState.Failed"/> with the reason, until it is loaded again or unloaded.
    /// </summary>
    public Task<string> LoadAsync(ModelRef model, IProgress<AiLoadProgress>? progress = null, CancellationToken ct = default)
        => LoadCoreAsync(model, pin: false, null, progress, ct);

    /// <summary>
    /// <see cref="LoadAsync(ModelRef, IProgress{AiLoadProgress}?, CancellationToken)"/> where the planner decides what may go (SpawnDev.Hive's <c>mayEvict</c>): room is made by
    /// dropping ONLY the idle assignments in <paramref name="mayEvict"/> (assignment ids, as <see cref="AiHiveAssignment.Id"/>), least recently used first and no more than needed
    /// (SpawnDev.ILGPU.ML <see cref="ModelResidency.AcquireAsync{T}(string, Func{Task{T}}, long, string?, Func{string, bool})"/>). Never another kind's model, never a pinned or
    /// leased one, and never a load over the budget: when that is not enough it throws <see cref="ModelRoomRefusedException"/> (what else would have to go, and how short) having
    /// loaded and dropped nothing. An empty list drops nothing (load only if it fits as is); null is the other overload (the residency drops the least recently used idle
    /// models, and loads anyway when still short). A model already resident is a no-op either way. An id that is not an assignment of this server throws
    /// <see cref="ArgumentException"/> before anything happens.
    /// <para>
    /// After a refusal for room, an assignment this load CREATED is removed again (the registry is as it was: nothing assigned, loaded or dropped), and one that existed
    /// (Evicted, or Failed earlier) is <see cref="AiHiveAssignmentState.Failed"/> with the refusal as its reason, like any failed load of it. Never left Loading.
    /// </para>
    /// </summary>
    public Task<string> LoadAsync(ModelRef model, IReadOnlyCollection<string>? mayEvict, IProgress<AiLoadProgress>? progress, CancellationToken ct = default)
        => LoadCoreAsync(model, pin: false, mayEvict, progress, ct);

    /// <summary>Hold a lease on <paramref name="model"/> so the residency never drops it (loads and assigns it first if needed). Pinning twice is one pin.</summary>
    public Task PinAsync(ModelRef model, CancellationToken ct = default) => LoadCoreAsync(model, pin: true, null, null, ct);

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

    /// <summary>
    /// Set the residency's budget (<see cref="ModelResidency.BudgetBytes"/>, which also bounds every allocation of the accelerator through ILGPU's
    /// <c>DeviceMemoryBudgetBytes</c>) and trim to it: idle models (no lease, not pinned) are dropped, least recently used first, until the budget holds
    /// (<see cref="ModelResidency.TrimAsync"/>; each drop is a <see cref="ModelEvicted"/> with reason <c>Trimmed</c>, and a dropped assignment reports Evicted).
    /// A model in use or pinned is never dropped, so the device may stay over a lowered budget until those leases end; every later load is placed within it, and
    /// a load with <c>mayEvict</c> that cannot make room in it is refused (<see cref="ModelRoomRefusedException"/>). Null clears the budget (nothing is trimmed).
    /// This is the hive's SetBudget (SpawnDev.Hive finding F, POST /ai/hive/budget): the host's share of a device it shares with other hosts. The budget is the
    /// residency's, so it covers every kind of model sharing it (an image pipeline included). Any mode. Returns how many models were dropped.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">A budget of zero or less.</exception>
    public async Task<int> SetBudgetAsync(long? bytes, CancellationToken ct = default)
    {
        if (bytes is <= 0) throw new ArgumentOutOfRangeException(nameof(bytes), bytes, "A budget must be a positive number of bytes (null clears it).");
        ct.ThrowIfCancellationRequested();
        _residency.BudgetBytes = bytes;
        return bytes != null ? await _residency.TrimAsync().ConfigureAwait(false) : 0;
    }

    /// <summary>
    /// The assignment id <paramref name="model"/> has (or would have) on this server: <see cref="AiHiveAssignment.Id"/>, the residency key without its <c>chat:</c>
    /// prefix: the canonical model name, plus <c>+</c> adapter <c>@</c> strength for an adapter variant (a registered adapter by its name, a directory by its full
    /// path). A hive skill's key (SpawnDev.Hive PLAN-Hive finding E). Nothing loads. Throws as <see cref="LoadAsync(ModelRef, IProgress{AiLoadProgress}?, CancellationToken)"/>
    /// does for a model the provider does not serve or more than one adapter.
    /// </summary>
    public async Task<string> AssignmentIdAsync(ModelRef model, CancellationToken ct = default)
    {
        var (_, id, _) = await ResolveRefAsync(model, ct).ConfigureAwait(false);
        return id;
    }

    /// <summary>
    /// The inverse of <see cref="AssignmentIdAsync"/>: the <see cref="ModelRef"/> whose assignment id on this server is <paramref name="id"/> (a hive Load directive
    /// names a skill by that id). A canonical name the provider serves is the model alone; otherwise the id splits at a <c>+</c> into a canonical model name and
    /// <c>adapter@strength</c> (the strength after the LAST <c>@</c>, as <see cref="float"/> "R" wrote it), trying each <c>+</c> in turn so a model or adapter name
    /// that contains one still maps. The answer is checked: its own assignment id must be <paramref name="id"/>. Nothing loads.
    /// </summary>
    /// <exception cref="FormatException"><paramref name="id"/> is no assignment id this server could have.</exception>
    public async Task<ModelRef> ModelRefForAssignmentIdAsync(string id, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(id);
        if (await _provider.ResolveAsync(id, ct).ConfigureAwait(false) == id) return new ModelRef(id);
        for (int plus = id.IndexOf('+'); plus > 0; plus = id.IndexOf('+', plus + 1))
        {
            string canonical = id[..plus], rest = id[(plus + 1)..];
            int at = rest.LastIndexOf('@');
            if (at <= 0 || !float.TryParse(rest[(at + 1)..], NumberStyles.Float, CultureInfo.InvariantCulture, out float strength) || !float.IsFinite(strength)) continue;
            if (await _provider.ResolveAsync(canonical, ct).ConfigureAwait(false) != canonical) continue;
            var candidate = new ModelRef(canonical, new[] { new AdapterRef(rest[..at], strength) });
            if (await AssignmentIdAsync(candidate, ct).ConfigureAwait(false) == id) return candidate;
        }
        throw new FormatException($"'{id}' is not an assignment id of this server: neither a model its provider serves nor model+adapter@strength of one.");
    }

    /// <summary>
    /// The planner's view: see <see cref="AiHiveState"/>. Synchronous and cheap (in-memory tables only), so its <see cref="AiHiveState.Cached"/> is null:
    /// <see cref="GetStateAsync"/> lists the cached models too.
    /// </summary>
    public AiHiveState GetState()
    {
        // One clock reading converts every residency timestamp, so the LastUsed values and AtUtc of one state are consistent with each other. Read after the
        // residency's table, so no LastUsed is later than AtUtc.
        var onDevice = _residency.Resident;
        DateTime now = DateTime.UtcNow;
        long ticksNow = System.Diagnostics.Stopwatch.GetTimestamp();
        DateTime ToUtc(long timestamp) => now - System.Diagnostics.Stopwatch.GetElapsedTime(timestamp, ticksNow);
        var resident = onDevice.Where(r => r.Key.StartsWith(KeyPrefix, StringComparison.Ordinal))
            .Select(r => new AiHiveResidentModel(r.Key[KeyPrefix.Length..], r.Bytes, r.Leases, WaitingFor(r.Key), TelemetrySnapshot(r.Key), ToUtc(r.LastUsedTimestamp))).ToList();
        List<AiHiveAssignment> assigned;
        lock (_assigned)
            assigned = _assigned.Values.Select(a =>
            {
                var r = resident.FirstOrDefault(m => m.Id == a.Id);
                // On the device wins (a re-sent Load of a resident model is a no-op, not a load); the residency lists a model only once its load finished.
                var state = r != null ? AiHiveAssignmentState.Resident
                    : a.Loads > 0 ? AiHiveAssignmentState.Loading
                    : a.Error != null ? AiHiveAssignmentState.Failed
                    : AiHiveAssignmentState.Evicted;
                return new AiHiveAssignment(a.Id, a.Canonical, a.Model.Adapters ?? Array.Empty<AdapterRef>(), a.Pin != null, r != null, r?.Bytes ?? 0, r?.Leases ?? 0,
                    state, state == AiHiveAssignmentState.Loading ? a.Progress : null, state == AiHiveAssignmentState.Failed ? a.Error : null);
            }).ToList();
        bool draining; int active;
        lock (_drainLock) { draining = _draining; active = _active; }
        var room = _residency.CanFit(0);   // the residency's own figures (budget-aware free, idle scratch, idle droppable models), as a load would see them
        return new AiHiveState(_mode, assigned, resident, resident.Sum(r => r.Bytes), Volatile.Read(ref _waiting), active, draining, draining && active == 0,
            _residency.BudgetBytes, _residency.ReserveBytes, room.FreeBytes >= 0 ? room.FreeBytes : null, room.ReclaimableBytes, room.DroppableBytes,
            RecentEvictions(), null, now);
    }

    /// <summary>
    /// <see cref="GetState"/> plus <see cref="AiHiveState.Cached"/>: the models the provider can load without a download (<see cref="IAiModelProvider.ListCachedAsync"/>).
    /// What that costs is the provider's: <see cref="OllamaCacheModelProvider"/> walks Ollama's manifest folder and reads each manifest (the same walk every
    /// ResolveAsync, i.e. every request, already makes); <see cref="HubModelProvider"/> asks its model store once per configured model (OPFS in the browser).
    /// GET /ai/hive/state answers with this.
    /// </summary>
    public async Task<AiHiveState> GetStateAsync(CancellationToken ct = default)
    {
        var cached = await _provider.ListCachedAsync(ct).ConfigureAwait(false);
        return GetState() with { Cached = cached };
    }

    /// <summary>
    /// Would <paramref name="model"/> fit on this server now, before anything loads (the planner places without trial loads): SpawnDev.ILGPU.ML's
    /// <see cref="ModelResidency.CanFit"/> for the bytes this registry would make room for at that model's load: its measured size (IDeviceSized,
    /// <see cref="LoadedModel.DeviceBytes"/>) when its residency key has loaded before, else the provider's estimate. Any mode; nothing loads, nothing is
    /// assigned or dropped. Throws <see cref="FileNotFoundException"/> for a model the provider does not serve or an adapter that is neither registered
    /// (<see cref="RegisterAdapter"/>) nor a directory, <see cref="NotSupportedException"/> for more than one adapter.
    /// </summary>
    public async Task<AiHiveFit> CanFitAsync(ModelRef model, CancellationToken ct = default)
    {
        var (key, id, bytes, source) = await CandidateAsync(model, ct).ConfigureAwait(false);
        var fit = _residency.CanFit(bytes);
        bool resident = _residency.Resident.Any(r => r.Key == key);
        return new AiHiveFit(id, bytes, source, resident, fit.Fits, fit.FitsWithoutDropping, fit.FreeBytes, fit.ReclaimableBytes, fit.DroppableBytes);
    }

    /// <summary>
    /// <see cref="CanFitAsync(ModelRef, CancellationToken)"/> when only the assignments in <paramref name="mayEvict"/> (assignment ids; empty = none) may be dropped: the plan
    /// <see cref="LoadAsync(ModelRef, IReadOnlyCollection{string}?, IProgress{AiLoadProgress}?, CancellationToken)"/> with the same list follows (SpawnDev.ILGPU.ML
    /// <see cref="ModelResidency.CanFit(long, Func{string, bool})"/>): which of them would go, and if that is not enough, how short and what else would have to go. Any mode;
    /// nothing loads, nothing is assigned or dropped. Throws as the other overload does, and <see cref="ArgumentException"/> for an id that is not an assignment of this server.
    /// </summary>
    public async Task<AiHiveDropPlan> CanFitAsync(ModelRef model, IReadOnlyCollection<string> mayEvict, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(mayEvict);
        var (key, id, bytes, source) = await CandidateAsync(model, ct).ConfigureAwait(false);
        var mayDrop = MayDropKeys(mayEvict);
        var plan = _residency.CanFit(bytes, mayDrop.Contains);
        bool resident = _residency.Resident.Any(r => r.Key == key);
        return new AiHiveDropPlan(id, bytes, source, resident, plan.Fits, ToIds(plan.Drops), ToIds(plan.Needs), plan.ShortBytes, plan.FreeBytes, plan.ReclaimableBytes);
    }

    // A fit candidate: its key and id, and the bytes a load of it makes room for with their source. Refuses what the load would refuse, without loading.
    private async Task<(string Key, string Id, long Bytes, AiHiveFitBytesSource Source)> CandidateAsync(ModelRef model, CancellationToken ct)
    {
        var (key, id, canonical) = await ResolveRefAsync(model, ct).ConfigureAwait(false);
        if (model.Adapters is { Count: 1 } adapters)
        {
            // what ReadAdapter would refuse at the load, without reading the adapter's tensors
            string nameOrPath = adapters[0].NameOrPath;
            bool named;
            lock (_namedAdapters) named = _namedAdapters.ContainsKey(nameOrPath);
            if (!named && !Directory.Exists(Path.GetFullPath(nameOrPath)))
                throw new FileNotFoundException($"Adapter '{nameOrPath}' is neither a registered adapter name nor a PEFT adapter directory.");
        }
        var (bytes, source) = await LoadSizeAsync(key, canonical, ct).ConfigureAwait(false);
        return (key, id, bytes, source);
    }

    /// <summary>
    /// Throw now what a chat request for <paramref name="modelName"/> would throw at its acquire: <see cref="ModelDrainingException"/> while draining,
    /// <see cref="ModelNotAssignedException"/> in Managed mode for a model that is not assigned or not resident. A model the provider does not know passes
    /// (the route answers 404). For routes that start a stream before they acquire: the refusal goes out as a status, not an in-stream error.
    /// </summary>
    public Task CheckServableAsync(string modelName, CancellationToken ct = default) => CheckServableAsync(modelName, null, ct);

    /// <summary>
    /// <see cref="CheckServableAsync(string, CancellationToken)"/> for a request that names an adapter (null = none, exactly that overload): in Managed mode
    /// the variant with that adapter and strength must be assigned and resident (<see cref="ModelNotAssignedException"/>); in OnDemand mode the adapter must be
    /// the one the registry runs the model with (<see cref="AdapterMismatchException"/>).
    /// </summary>
    public async Task CheckServableAsync(string modelName, AdapterRef? adapter, CancellationToken ct = default)
    {
        lock (_drainLock) if (_draining) throw new ModelDrainingException(DrainRetryAfterSeconds);
        if (_mode != ResidencyMode.Managed && adapter == null) return;
        var canonical = await _provider.ResolveAsync(modelName, ct).ConfigureAwait(false);
        if (canonical == null) return;
        if (_mode != ResidencyMode.Managed)
        {
            CheckOnDemandAdapter(modelName, canonical, adapter!);
            return;
        }
        var a = await WaitForExpectedLoadAsync(canonical, adapter, FindAssignment(canonical, adapter), ct).ConfigureAwait(false);
        await WaitForLoadAsync(a, ct).ConfigureAwait(false);
        if (a == null || !_residency.Resident.Any(r => r.Key == a.Key)) throw new ModelNotAssignedException(modelName, adapter, AssignedIds());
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
    private async Task<Lease> AcquireAssignedAsync(string modelName, AdapterRef? adapter, CancellationToken ct)
    {
        var canonical = await _provider.ResolveAsync(modelName, ct).ConfigureAwait(false);
        var a = canonical == null ? null : await WaitForExpectedLoadAsync(canonical, adapter, FindAssignment(canonical, adapter), ct).ConfigureAwait(false);
        await WaitForLoadAsync(a, ct).ConfigureAwait(false);
        var lease = a == null ? null : _residency.TryAcquireResident<LoadedModel>(a.Key, a.Key);
        if (lease == null) throw new ModelNotAssignedException(modelName, adapter, AssignedIds());
        try { await WaitGateAsync(a!.Key, ct).ConfigureAwait(false); }
        catch { await lease.DisposeAsync().ConfigureAwait(false); throw; }
        return new Lease(this, lease);
    }

    // The request's model field selects among the assignments of that base model. With the request's `adapter` field: the assignment with exactly that
    // adapter and strength (model + adapter + strength is the residency key), or none. Without it: the base one when it is assigned, else the first
    // assigned with adapters.
    private Assignment? FindAssignment(string canonical, AdapterRef? adapter)
    {
        if (adapter != null)
        {
            if (string.IsNullOrEmpty(adapter.NameOrPath) || !float.IsFinite(adapter.Strength)) return null;
            string key = KeyPrefix + AssignmentId(canonical, adapter);
            lock (_assigned) return _assigned.TryGetValue(key, out var exact) ? exact : null;
        }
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
        await CheckChatsAsync(canonical, ct).ConfigureAwait(false);
        var adapters = model.Adapters ?? Array.Empty<AdapterRef>();
        if (adapters.Count > 1) throw new NotSupportedException("One LoRA adapter per model (SpawnDev.ILGPU.ML LoraAdapterSet); merge the adapters into one.");
        AdapterRef? only = null;
        if (adapters.Count == 1)
        {
            only = adapters[0];
            if (!float.IsFinite(only.Strength)) throw new ArgumentOutOfRangeException(nameof(model), only.Strength, "LoRA strength must be a finite number.");
        }
        string id = AssignmentId(canonical, only);
        return (KeyPrefix + id, id, canonical);
    }

    // An assignment's id (its key without the prefix): <canonical>[+<adapter id>@<strength>]. A request's `adapter` field builds the same id to find its variant.
    private string AssignmentId(string canonical, AdapterRef? adapter)
        => adapter == null ? canonical : canonical + "+" + AdapterId(adapter.NameOrPath) + "@" + adapter.Strength.ToString("R", CultureInfo.InvariantCulture);

    private string AdapterId(string nameOrPath)
    {
        ArgumentException.ThrowIfNullOrEmpty(nameOrPath);
        lock (_namedAdapters) if (_namedAdapters.ContainsKey(nameOrPath)) return nameOrPath;
        return FullAdapterPath(nameOrPath);
    }

    // A PEFT directory's identity: its full path without a trailing separator ("D:/a/tutor/" and "D:\a\tutor" are one adapter).
    private static string FullAdapterPath(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    // An adapter field that names a directory rather than a label: a rooted path or one with a separator.
    private static bool LooksLikePath(string nameOrPath)
        => Path.IsPathRooted(nameOrPath) || nameOrPath.IndexOfAny(new[] { '/', '\\' }) >= 0;

    /// <summary>
    /// OnDemand: <paramref name="requested"/> must be the adapter the registry runs <paramref name="canonical"/> with (SetAdapterAsync): named by its label
    /// (the directory's name for a directory adapter, else the label given), or by its directory path, at the same strength (exact float equality: both are
    /// the numbers given, never computed). Throws <see cref="AdapterMismatchException"/> otherwise; nothing is loaded or swapped.
    /// </summary>
    private void CheckOnDemandAdapter(string modelName, string canonical, AdapterRef requested)
    {
        (LoraAdapterSet Set, string Label, string? Dir) current;
        bool has;
        lock (_adapters) has = _adapters.TryGetValue(canonical, out current);
        if (has && !string.IsNullOrEmpty(requested.NameOrPath) && requested.Strength == current.Set.Strength)
        {
            bool named = LooksLikePath(requested.NameOrPath)
                ? current.Dir != null && string.Equals(FullAdapterPath(requested.NameOrPath), current.Dir, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
                : string.Equals(requested.NameOrPath, current.Label, StringComparison.Ordinal);
            if (named) return;
        }
        throw new AdapterMismatchException(modelName, requested, has ? current.Label : null, has ? current.Set.Strength : null);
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

    // The residency keys of the assignments a planner named (mayEvict): what the residency may drop for a load. Every id must be an assignment of this server, so a
    // planner's stale or mistyped id is a 400 rather than a silently narrower plan. Another kind's keys are never in it.
    private HashSet<string> MayDropKeys(IReadOnlyCollection<string> mayEvict)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        lock (_assigned)
            foreach (var id in mayEvict)
            {
                var a = _assigned.Values.FirstOrDefault(x => string.Equals(x.Id, id, StringComparison.Ordinal))
                    ?? throw new ArgumentException($"mayEvict: '{id}' is not an assignment of this server (assigned: {(_assigned.Count == 0 ? "none" : string.Join(", ", _assigned.Values.Select(x => x.Id)))}).");
                keys.Add(a.Key);
            }
        return keys;
    }

    // A residency key as the planner knows it: this registry's assignment id, else the key as is (another kind's engine or model, an OnDemand model).
    private IReadOnlyList<AiHiveModelBytes> ToIds(IEnumerable<ResidentModel> models)
    {
        lock (_assigned)
            return models.Select(m => new AiHiveModelBytes(_assigned.TryGetValue(m.Key, out var a) ? a.Id : m.Key, m.Bytes)).ToList();
    }

    private async Task<string> LoadCoreAsync(ModelRef model, bool pin, IReadOnlyCollection<string>? mayEvict, IProgress<AiLoadProgress>? progress, CancellationToken ct)
    {
        RequireManaged();
        var (key, id, canonical) = await ResolveRefAsync(model, ct).ConfigureAwait(false);
        // null = the residency's own choice (least recently used idle models); else only these keys (none for an empty list)
        HashSet<string>? mayDrop = mayEvict != null ? MayDropKeys(mayEvict) : null;
        Assignment a;
        bool created;
        lock (_assigned)
        {
            created = !_assigned.TryGetValue(key, out var existing);
            a = existing ?? (_assigned[key] = new Assignment(key, id, canonical, model));
            // Loading from here (AiHiveAssignmentState): a coordinator reading the state sees the load in progress, never an empty slot.
            a.Loads++;
            a.Error = null;
            // An announced load (ExpectLoad) has started: its waiting requests now find the assignment Loading and wait for it there.
            StartedExpected(id);
        }
        // Every stage goes to the assignment (GetState's Progress) and to the caller's progress.
        void Report(string stage, double fraction)
        {
            var p = new AiLoadProgress(id, stage, fraction);
            lock (_assigned) a.Progress = p;
            progress?.Report(p);
        }
        // A planned load's own drops (MakeRoom for this id): empty on a refusal, unless the plan's sizes were wrong (ModelRoomRefusedException.Dropped).
        var droppedFor = new List<AiHiveModelBytes>();
        void OnDropped(AiHiveEviction e)
        {
            if (e.Reason == ModelEvictionReason.MakeRoom && e.For == id) lock (droppedFor) droppedFor.Add(new AiHiveModelBytes(e.Id, e.Bytes));
        }
        if (mayDrop != null) ModelEvicted += OnDropped;
        try
        {
            Report("waiting", 0);
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                Report("loading", 0);
                Task<LoadedModel> Load()
                {
                    var (set, label) = ReadAdapter(model);
                    return LoadModelAsync(key, canonical, set, label, ct);
                }
                long expected = await ExpectedBytesAsync(key, canonical, ct).ConfigureAwait(false);
                var lease = mayDrop == null
                    ? await _residency.AcquireAsync(key, Load, expected, key).ConfigureAwait(false)
                    : await _residency.AcquireAsync(key, Load, expected, key, mayDrop.Contains).ConfigureAwait(false);
                bool kept = false;
                if (pin) lock (_assigned) if (a.Pin == null && _assigned.TryGetValue(key, out var still) && ReferenceEquals(still, a)) { a.Pin = lease; kept = true; }
                if (!kept) await lease.DisposeAsync().ConfigureAwait(false);
                Report("ready", 1);
            }
            finally { _gate.Release(); }
            lock (_assigned) if (--a.Loads == 0) Settle(a);
            return id;
        }
        catch (ModelRoomException room) when (mayDrop != null)
        {
            // Refused for room: nothing loaded. A new assignment goes again (the registry is as before the load); an existing one is Failed with the reason.
            List<AiHiveModelBytes> dropped;
            lock (droppedFor) dropped = droppedFor.ToList();
            var refused = new ModelRoomRefusedException(model.Model, id, room.ShortBytes, ToIds(room.Needs), dropped, room);
            lock (_assigned)
            {
                a.Loads--;
                if (created && a.Loads == 0 && a.Pin == null && _assigned.TryGetValue(key, out var still) && ReferenceEquals(still, a)) _assigned.Remove(key);
                else a.Error = $"{nameof(ModelRoomRefusedException)}: {refused.Message}";
                if (a.Loads == 0) Settle(a);
            }
            throw refused;
        }
        catch (Exception ex)
        {
            // The assignment stays, as Failed with the reason (a new assignment too: the coordinator reads why, and requests for it get 409 as for any assignment
            // not on the device). Load it again to retry, Unload to take it off.
            lock (_assigned)
            {
                a.Loads--;
                a.Error = ex is OperationCanceledException ? "The load was cancelled." : $"{ex.GetType().Name}: {ex.Message}";
                if (a.Loads == 0) Settle(a);
            }
            throw;
        }
        finally { if (mayDrop != null) ModelEvicted -= OnDropped; }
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
