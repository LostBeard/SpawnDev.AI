using ILGPU.Runtime;
using SpawnDev.ILGPU.ML;
using SpawnDev.ILGPU.ML.GGUF;
using SpawnDev.ILGPU.ML.Pipelines;
using SpawnDev.ILGPU.ML.Preprocessing;
using SpawnDev.ILGPU.ML.Training;

namespace SpawnDev.AI.Server;

/// <summary>
/// A model loaded onto the accelerator: the session, the reusable generator, the tokenizer, and the
/// detected chat format. One per resident model.
/// </summary>
public sealed class LoadedModel : IDisposable, IDeviceSized
{
    public required AiModelInfo Info { get; init; }
    public required GGUFModel Gguf { get; init; }
    /// <summary>The graph session, when the generator decodes with one (<see cref="GgufGenerator.Engine"/> = Generator); null on the batch decoder,
    /// which has none. Owned by <see cref="Generator"/> when it was made by <c>GgufGenerator.CreateAsync</c>.</summary>
    public InferenceSession? Session { get; init; }
    public required GgufGenerator Generator { get; init; }
    public required SentencePieceTokenizer Tokenizer { get; init; }
    public required ChatTemplates.ChatFormat Format { get; init; }
    /// <summary>Why it cannot be shown pictures, when it could with another setting or file. Null: it can, or it is a model that never could.</summary>
    internal string? BlindBecause { get; init; }
    internal PictureShelf Pictures { get; } = new();
    /// <summary>The model's tokens in the order of their bytes, for answers in a form (<see cref="AiGenerationOptions.Format"/>). Made for the first of them.</summary>
    internal Json.TextVocabulary Vocabulary => _vocabulary ??= new(Tokenizer.VocabSize, Tokenizer.TokenToBytes);
    private Json.TextVocabulary? _vocabulary;
    /// <summary>Opens the part that sees, for a model that was loaded without it. Null: it is there, or there is none.</summary>
    internal Func<CancellationToken, Task<Stream?>>? SeeingPart { get; init; }
    /// <summary>For a model that was loaded without its part that sees because the file was not there: whether it is there now. Null for every other model.</summary>
    internal Func<CancellationToken, Task<bool>>? SeeingPartCame { get; init; }
    /// <summary>The generator stopped recording its step in an answer with a picture (<see cref="GgufGenerator.EnableWebGPUDecodeCapture"/>): the next answer without one switches it on again.</summary>
    internal bool NotRecordedForPictures { get; set; }
    /// <summary>Whose chat is on the device, for <see cref="KeptChats"/>.</summary>
    internal KeptChats.OnDevice? Context { get; set; }
    /// <summary>How many tokens of a prompt it read in a second, the last time there were enough to tell.</summary>
    internal double? ReadsPerSecond { get; set; }
    /// <summary>It can be shown pictures, now or after its part that sees was loaded.</summary>
    internal bool CanSee => Generator.Vision != null || SeeingPart != null;

    /// <summary>The part that sees, loaded now if it was not yet. Only for the holder of the lease, between two answers.</summary>
    /// <param name="chatGoes">Called before a long chat has to leave the device for it.</param>
    internal async Task<GgufVisionEncoder> SeeingAsync(Func<CancellationToken, Task>? chatGoes, CancellationToken ct)
    {
        if (Generator.Vision is { } there) return there;
        try
        {
            await using var file = await SeeingPart!(ct).ConfigureAwait(false) ?? throw new AiPictureException("the file of the part that sees (mmproj) is no longer there. Pull the model again to get it");
            await Generator.AddVisionAsync(file, ct: ct, contextGoes: chatGoes).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or AiPictureException)) { throw new AiPictureException($"the part of the model that sees could not be loaded: {ex.Message}"); }     // the model goes on without it
        return Generator.Vision!;
    }
    /// <summary>
    /// Takes the part that sees off the device where the experts of a mixture of experts need its room: with fewer of them there, every token waits for more (Qwen4 35B-A3B on an RTX 2060 in Chrome, Lore, 2026-12-29). Pictures that were
    /// looked at stay, and a new one loads the part again. Only for the holder of the lease, between two answers.
    /// </summary>
    /// <param name="tokens">With a new picture, which was just looked at: the length of the chat with its answer. The part stays for the next picture where this chat leaves the experts room beside it.</param>
    internal Task MakeRoomForExpertsAsync(CancellationToken ct, int? tokens = null) => Generator.Vision != null && (tokens is not { } n || !Generator.VisionFitsBeside(n)) && SeeingPart != null && Generator.ExpertMemoryBytes != null ? Generator.RemoveVisionAsync(ct) : Task.CompletedTask;
    /// <summary>An owned backing resource disposed with the model (a hub model stream in the browser).</summary>
    public IDisposable? OwnedStream { get; init; }

    /// <summary>The label of the LoRA adapter this model generates with (<see cref="ModelRegistry.SetAdapterAsync(string, LoraAdapterSet?, string?, CancellationToken)"/>), or null for the base model.</summary>
    public string? AdapterLabel { get; internal set; }
    /// <summary>Tokens of prompt and answer together that it runs with: the registry's limit, or the model's own when that is smaller. 0 = not loaded by a registry.</summary>
    public int ContextLength { get; internal set; }
    /// <summary>What the registry loaded it with (<see cref="ModelRegistry.SettingsFor"/>, the context length filled in).</summary>
    internal ModelSettings Settings { get; set; } = new();

    /// <summary>A LoRA runtime swapped onto the resident batch decoder by the registry (the generator owns the one it was created with).</summary>
    internal LoraRuntime? SwappedLora { get; set; }

    /// <summary>
    /// Bytes this model holds on the device (SpawnDev.ILGPU.ML <see cref="IDeviceSized"/>): the generator's weights, KV cache at its max sequence length,
    /// scratch and the adapters it was created with, plus an adapter the registry swapped in. <see cref="ModelResidency"/> reads it after the load and at
    /// every lease end, so the budget counts what the model really holds instead of a flat guess.
    /// </summary>
    public long DeviceBytes => Generator.DeviceBytes + (SwappedLora?.DeviceBytes ?? 0) + Pictures.DeviceBytes;

    /// <summary>Disposes the generator (and with it the session and stream it owns) and any other owned resource.</summary>
    public void Dispose() { Pictures.Dispose(); Generator.Dispose(); SwappedLora?.Dispose(); SwappedLora = null; OwnedStream?.Dispose(); }
}

/// <summary>Who decides which chat models are resident (<see cref="ModelRegistry.Mode"/>). JSON: "OnDemand" / "Managed".</summary>
[System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter<ResidencyMode>))]
public enum ResidencyMode
{
    /// <summary>The request's model field: a request for another model loads it and swaps the one resident model out (the default; what Ollama does on one GPU).</summary>
    OnDemand,
    /// <summary>
    /// The hive planner's directives (<see cref="ModelRegistry.LoadAsync(ModelRef, IProgress{AiLoadProgress}?, CancellationToken)"/>, Pin, Unload, Drain): a request
    /// is served only by a model that was assigned AND is resident, and refused with <see cref="ModelNotAssignedException"/> otherwise. Nothing loads for a request.
    /// </summary>
    Managed,
}

/// <summary>
/// Loads models from an <see cref="IAiModelProvider"/> and serializes generation.
/// <see cref="InferenceSession"/> is single-decode-at-a-time (one mutable KV cursor, no locks), so
/// all generation goes through a single gate - which is also what real Ollama does on one GPU.
/// <para>
/// The models live in a SpawnDev.ILGPU.ML <see cref="ModelResidency"/> (its own one, or a shared one passed to the constructor), acquired as
/// <c>ModelLease&lt;LoadedModel&gt;</c>: a model with a live lease is never dropped, and its size is its <see cref="LoadedModel.DeviceBytes"/>.
/// In <see cref="ResidencyMode.OnDemand"/> (the default) ONE chat model is resident and a request for a different one swaps it (these models are
/// GBs; one at a time bounds device memory). In <see cref="ResidencyMode.Managed"/> the planner's directives decide (ModelRegistry.Hive.cs).
/// </para>
/// <para>One registry per residency: the keys (<c>chat:</c> + model) are not unique across registries, and one key is one model.</para>
/// </summary>
public sealed partial class ModelRegistry : IAsyncDisposable
{
    private const string KeyPrefix = "chat:";
    private readonly IAiModelProvider _provider;
    private readonly Accelerator _accelerator;
    private readonly int _maxSeqLen;
    private readonly ModelResidency _residency;
    private readonly bool _ownsResidency;
    private readonly SemaphoreSlim _gate = new(1, 1); // serialize decode (and model swaps / loads)
    private readonly SemaphoreSlim _loading = new(1, 1);    // from BeforeLoad to the end of that load; taken before _gate, never under it
    private int _waiting;                             // callers waiting on _gate (the queue depth)
    private string? _slotKey;                         // OnDemand: the key of the one chat model; under _gate
    private long _loadGeneration;
    private readonly Dictionary<string, (AiModelInfo? Info, int ContextLength, ModelRunInfo? Run, ModelSettings? Settings, long Bytes)> _loadedInfo = new(StringComparer.Ordinal);   // what each key's last load read from the model file, and what it runs with; lock(_loadedInfo)
    private readonly HashSet<string> _settingsChanged = new(StringComparer.Ordinal);   // keys that were loaded with different settings: the residency's size of them may be from the others; lock(_loadedInfo)
    private readonly Dictionary<string, int> _waitingByKey = new(StringComparer.Ordinal);   // the same callers per model key; lock(_waitingByKey)
    // LoRA adapter per canonical model name: applied at every OnDemand load of that model and on the resident one when set. Dir = the PEFT
    // directory's full path when it was set from one (SetAdapterAsync(string, string?)), so a request's `adapter` field can name it by path.
    private readonly Dictionary<string, (LoraAdapterSet Set, string Label, string? Dir)> _adapters = new(StringComparer.OrdinalIgnoreCase);

    public ModelRegistry(IAiModelProvider provider, Accelerator accelerator, int maxSeqLen = 8192)
        : this(provider, accelerator, maxSeqLen, null) { }

    /// <summary>
    /// A registry whose chat models live in <paramref name="residency"/>: pass the application's shared <see cref="ModelResidency"/> so chat models
    /// and the other kinds share one budget (then do NOT also register a "chat" holder with it). Null = a residency of its own, with no budget, which
    /// keeps the one OnDemand model exactly as before; a holder registered for the registry (<see cref="IsLoaded"/> / <see cref="EvictAsync()"/>) then
    /// stands for it in the application's residency.
    /// </summary>
    public ModelRegistry(IAiModelProvider provider, Accelerator accelerator, int maxSeqLen, ModelResidency? residency)
    {
        _provider = provider;
        _accelerator = accelerator;
        _maxSeqLen = maxSeqLen;
        _ownsResidency = residency == null;
        _residency = residency ?? new ModelResidency(accelerator);
        _residency.Evicted += OnEvicted;
    }

    /// <summary>
    /// The context length a model is loaded with (prompt and answer together, in tokens), by its canonical name. The whole cache is allocated at the load, so this is
    /// how a host gives each model as much as its chip has room for (<see cref="EstimateKvBytes"/> says what it costs). A model's own limit still caps it. 0, or no
    /// function: the constructor's length. <see cref="SettingsFor"/> goes first. The answer may change: see there.
    /// </summary>
    public Func<string, int>? ContextLengthFor { get; init; }

    /// <summary>
    /// How a model is loaded, by its canonical name: its context length, the precision of its keys and values, memory for experts, drafts. Null, or no function: all of it automatic. Asked before every
    /// request. When the answer is another one than the model in memory was loaded with, that model is loaded again for the next request, and a memory size that was measured with the old settings no
    /// longer counts. In Managed mode a model keeps what it was loaded with until it is loaded again. What became of them: <see cref="RunInfo"/>.
    /// </summary>
    public Func<string, ModelSettings?>? SettingsFor { get; init; }

    /// <summary>
    /// Called before a request that will load its model, with the name and the bytes it is expected to hold (0: unknown). For a host whose device cannot say what is free: it can find out here. Like
    /// <see cref="EvictOtherKind"/> it is called without the gate, so it may drop models, this registry's own too. One call at a time; a request that comes while a model loads waits for that load first.
    /// </summary>
    internal Func<string, long, CancellationToken, Task>? BeforeLoad { get; set; }

    // Told after a load: the model, what it runs with, and the device memory it holds.
    internal Action<string, ModelRunInfo, long>? AfterLoad { get; set; }

    // With the context length filled in, so that two of them are equal when nothing about the load is different.
    private ModelSettings SettingsOf(string canonical)
    {
        var settings = SettingsFor?.Invoke(canonical) ?? new();
        if (settings.ContextLength is > 0) return settings;
        int automatic = ContextLengthFor?.Invoke(canonical) is int length and > 0 ? length : _maxSeqLen;
        return settings with { ContextLength = GrownTo(canonical, settings) is not { } grown ? automatic : grown.Short ? Math.Min(automatic, grown.Length) : Math.Max(automatic, grown.Length) };
    }

    /// <summary>What a model in memory runs with, as it was after its load or after its latest answer. Null when it is not in memory.</summary>
    /// <param name="id">As <see cref="Loaded"/> names it.</param>
    public ModelRunInfo? RunInfo(string id)
    {
        if (!_residency.Resident.Any(r => r.Key == KeyPrefix + id)) return null;
        lock (_loadedInfo) return _loadedInfo.GetValueOrDefault(KeyPrefix + id).Run;
    }

    /// <summary>The model provider backing this registry (listing / metadata endpoints).</summary>
    public IAiModelProvider Provider => _provider;

    /// <summary>The residency the chat models live in (its <see cref="ModelResidency.Resident"/> lists them as <c>chat:</c> + model).</summary>
    public ModelResidency Residency => _residency;

    /// <summary>
    /// Enable WebGPU decode capture/replay on loaded generators (the 1.5 -&gt; 34 tok/s browser lever:
    /// the first decode step captures the graph as a dispatch plan, every token after is a patched
    /// single-round-trip replay). No-op on non-WebGPU accelerators, so it defaults ON.
    /// </summary>
    public bool EnableWebGPUDecodeCapture { get; set; } = true;

    /// <summary>
    /// Called at the START of every OnDemand <see cref="AcquireAsync(string, AdapterRef?, CancellationToken)"/> (before this registry loads/uses its model)
    /// to evict the OTHER model kind (the image pipeline) from the shared GPU - one large model resident per
    /// device. Prevents the LLM + SD-Turbo co-residence OOM / WebGPU device-loss (page crash). No-op if null.
    /// Not called in Managed mode, where a request never loads.
    /// </summary>
    public Func<Task>? EvictOtherKind { get; set; }

    /// <summary>
    /// A serialized lease on a loaded model. Hold it for the duration of ONE generation, then dispose to
    /// release the gate. The model is loaded (or swapped in) before the lease is returned.
    /// </summary>
    public sealed class Lease : IDisposable, IAsyncDisposable
    {
        private readonly ModelRegistry _owner;
        private readonly ModelLease<LoadedModel> _lease;
        private readonly ModelTelemetry? _telemetry;   // the telemetry of the load this lease uses (a reload has a new one)
        private int _released;
        public LoadedModel Model => _lease.Model;
        internal string Key => _lease.Key;
        internal Lease(ModelRegistry owner, ModelLease<LoadedModel> lease) { _owner = owner; _lease = lease; _telemetry = owner.TelemetryFor(lease.Key); }

        /// <summary>
        /// One finished generation pass on this lease's model, for the planner's telemetry (<see cref="AiHiveResidentModel.Telemetry"/>): the engine's own
        /// <see cref="GenerationResult.Stats"/> and the chat engine's time to the first text delta (no GPU sync, nothing on the decode loop): see <see cref="ModelTelemetry.Record"/>.
        /// </summary>
        internal void RecordPass(GenerationStats? stats, double? timeToFirstDeltaMs) => _telemetry?.Record(stats, timeToFirstDeltaMs);

        /// <summary>Ends the lease, then releases the gate. A model unloaded while this lease used it (<see cref="UnloadAsync"/>) is dropped here, before the next request runs.</summary>
        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _released, 1) != 0) return;
            _owner.NoteRun(_lease.Key, _lease.Model);
            try { await _lease.DisposeAsync().ConfigureAwait(false); }
            finally { _owner._gate.Release(); _owner.EndRequest(); }
        }

        /// <summary>
        /// <see cref="DisposeAsync"/> without awaiting it. It completes synchronously (the gate is released before this returns) unless the model was
        /// unloaded while leased, in which case the gate is released once the model is dropped. Prefer <c>await using</c>.
        /// </summary>
        public void Dispose() => _ = DisposeAsync().AsTask();
    }

    /// <summary>
    /// Acquire the generation gate and the model for <paramref name="modelName"/>. OnDemand: loads it or swaps it in (throws
    /// <see cref="FileNotFoundException"/> if the provider can't serve it). Managed: only a model that is assigned and resident; otherwise
    /// <see cref="ModelNotAssignedException"/> and nothing loads. While draining (<see cref="DrainAsync"/>): <see cref="ModelDrainingException"/>.
    /// </summary>
    public Task<Lease> AcquireAsync(string modelName, CancellationToken ct = default) => AcquireAsync(modelName, null, ct);

    /// <summary>
    /// <see cref="AcquireAsync(string, CancellationToken)"/> for a request that names the adapter it expects (the protocols' <c>adapter</c> field; null =
    /// no expectation, exactly the overload without it). Managed: the assigned variant of the model with exactly this adapter and strength (one residency
    /// key), else <see cref="ModelNotAssignedException"/>. OnDemand: the model runs with the registry's adapter for it
    /// (<see cref="SetAdapterAsync(string, LoraAdapterSet?, string?, CancellationToken)"/>), never one swapped per request, so another adapter or strength
    /// (or any adapter on a model that has none) is refused with <see cref="AdapterMismatchException"/> before anything loads.
    /// </summary>
    public async Task<Lease> AcquireAsync(string modelName, AdapterRef? adapter, CancellationToken ct = default)
    {
        BeginRequest();
        bool loads = false;
        try
        {
            if (Mode == ResidencyMode.Managed) return await AcquireAssignedAsync(modelName, adapter, ct).ConfigureAwait(false);
            await CheckChatsAsync(modelName, ct).ConfigureAwait(false);

            // Free the OTHER kind's GPU model (the image pipeline) BEFORE we take our gate / load - one large
            // model resident per device. Called gate-free here so it cannot deadlock against the image gate.
            if (EvictOtherKind != null) await EvictOtherKind().ConfigureAwait(false);
            // Resolved before the gate (the provider's resolve is cheap and touches no weights; Managed mode and CheckServableAsync already call it
            // gate-free) so the wait is counted against the model's key: the planner's per-model queue depth.
            var canonical = await _provider.ResolveAsync(modelName, ct).ConfigureAwait(false)
                ?? throw new FileNotFoundException($"Model '{modelName}' is not available from this provider.");
            string key = KeyPrefix + canonical;
            bool IsHere() => IsHereAsWanted(key, canonical);
            if (BeforeLoad != null && !IsHere())
            {
                // A message often comes while its model still loads. Making room for it then would throw out what has just been loaded, for a second load.
                await _loading.WaitAsync(ct).ConfigureAwait(false);
                loads = true;
                if (!IsHere())
                {
                    await CheckMostAsync(canonical, ct).ConfigureAwait(false);
                    // Of a model that is not here only the file's size is known, and a chat needs more than that.
                    var header = StartsByItself(canonical) && await _provider.InstalledAsync(canonical, ct).ConfigureAwait(false) == null ? await _provider.ReadHeaderAsync(canonical, ct).ConfigureAwait(false) : null;
                    long expected = await ExpectedBytesAsync(key, canonical, ct).ConfigureAwait(false);
                    await BeforeLoad(canonical, expected, ct).ConfigureAwait(false);
                    await ChooseStartAsync(canonical, expected, header, ct).ConfigureAwait(false);
                }
            }
            await WaitGateAsync(key, ct).ConfigureAwait(false);
            try
            {
                // Under the gate: SetAdapterAsync changes the model's adapter under it, so this compares with the adapter the model runs with.
                if (adapter != null) CheckOnDemandAdapter(modelName, canonical, adapter);
                // The resident model: a lease, nothing else (no size estimate, no load).
                var lease = _residency.TryAcquireResident<LoadedModel>(key, key);
                if (lease != null && (lease.Model.Settings != SettingsOf(canonical) || await CameAsync(lease).ConfigureAwait(false)))
                {
                    // The host wants it otherwise now, or a pull brought the part that sees
                    await lease.DisposeAsync().ConfigureAwait(false);
                    lease = null;
                    await _residency.ReleaseAsync(key).ConfigureAwait(false);
                }
                if (lease == null)
                {
                    // A swap: the one resident model goes before the next one loads (nothing else holds a lease on it: leases are taken under the gate).
                    if (_slotKey != null && _slotKey != key) await _residency.ReleaseAsync(_slotKey).ConfigureAwait(false);
                    _slotKey = null;
                    (LoraAdapterSet Set, string Label, string? Dir) current;
                    lock (_adapters) _adapters.TryGetValue(canonical, out current);
                    long expected = await ExpectedBytesAsync(key, canonical, ct).ConfigureAwait(false);
                    lease = await _residency.AcquireAsync(key, () => LoadModelAsync(key, canonical, current.Set, current.Label, ct), expected, key).ConfigureAwait(false);
                }
                _slotKey = key;
                return new Lease(this, lease);
            }
            catch
            {
                _gate.Release(); // never strand the gate on a load failure
                throw;
            }
        }
        catch
        {
            EndRequest();
            throw;
        }
        finally { if (loads) _loading.Release(); }
    }

    // Before anything is dropped for it: a model that cannot chat would fail to load after the others are gone.
    private async Task CheckChatsAsync(string modelName, CancellationToken ct)
    {
        if (!await _provider.ChatsAsync(modelName, ct).ConfigureAwait(false)) throw new NotSupportedException($"\"{modelName}\" does not support chat");
    }

    // The loader delegate ModelResidency runs (once per key; a failure leaves nothing behind). A load starts the key's telemetry over.
    private async Task<LoadedModel> LoadModelAsync(string key, string canonical, LoraAdapterSet? adapter, string? label, CancellationToken ct)
    {
        var settings = SettingsOf(canonical);
        int maxSeqLen = settings.ContextLength!.Value;
        LoadedModel? model = null;
        try
        {
            model = await _provider.LoadAsync(canonical, _accelerator, maxSeqLen, EnableWebGPUDecodeCapture, adapter, settings, ct).ConfigureAwait(false);
            // WebGPU tells at the next wait that there was no memory. Without this one the first answer would find out, and the model without its memory would count as loaded.
            await _accelerator.SynchronizeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            model?.Dispose();
            if (ModelNoRoomException.Is(ex)) throw new ModelNoRoomException(canonical, ex);
            throw;
        }
        model.Settings = settings;
        model.AdapterLabel = adapter != null ? label : null;
        model.ContextLength = model.Info is { ContextLength: > 0 } info ? (int)Math.Min(info.ContextLength, maxSeqLen) : maxSeqLen;
        lock (_loadedInfo)
        {
            if (_loadedInfo.TryGetValue(key, out var last) && last.Settings is { } old && old != settings) _settingsChanged.Add(key);
            _loadedInfo[key] = (model.Info, model.ContextLength, ModelRunInfo.Of(model), settings, model.DeviceBytes);
        }
        AfterLoad?.Invoke(canonical, ModelRunInfo.Of(model), model.DeviceBytes);
        ResetTelemetry(key);
        Interlocked.Increment(ref _loadGeneration);
        return model;
    }

    // After an answer: its drafts are the news, and a model can have grown.
    private void NoteRun(string key, LoadedModel model)
    {
        lock (_loadedInfo)
            if (_loadedInfo.TryGetValue(key, out var known)) _loadedInfo[key] = (known.Info, known.ContextLength, ModelRunInfo.Of(model), known.Settings, Math.Max(known.Bytes, model.DeviceBytes));
    }

    // What a load of `key` is expected to hold, for ModelResidency to make room: what it held the last time with the same settings when known, else the provider's estimate.
    // Whether the file is there is no reason for a request to fail, and the caller holds a lease that has to end.
    private static async Task<bool> CameAsync(ModelLease<LoadedModel> lease)
    {
        try { return lease.Model.SeeingPartCame is { } came && await came(CancellationToken.None).ConfigureAwait(false); }
        catch (Exception ex) { Console.WriteLine($"[SpawnDev.AI] {lease.Key}: whether its part that sees is there now is not known: {ex.Message}"); return false; }
    }

    private async Task<long> ExpectedBytesAsync(string key, string canonical, CancellationToken ct)
    {
        var (bytes, source) = await LoadSizeAsync(key, canonical, ct).ConfigureAwait(false);
        return source is AiHiveFitBytesSource.Estimate or AiHiveFitBytesSource.Measured ? bytes : 0;
    }

    // The bytes a load of `key` makes room for, and where the number comes from (CanFitAsync reports both): the residency's measured size of the key
    // (IDeviceSized, the largest it was measured at) when it loaded before, else the provider's estimate, else what ModelResidency assumes for a load of
    // unknown size (UnknownSizeBytes, else the largest size it measured). ExpectedBytesAsync passes only the estimate on: the residency applies the rest itself.
    private async Task<(long Bytes, AiHiveFitBytesSource Source)> LoadSizeAsync(string key, string canonical, CancellationToken ct)
    {
        var known = _residency.KnownSizes;
        var settings = SettingsOf(canonical);
        ModelSettings? before; long held; bool changed;
        lock (_loadedInfo) { var last = _loadedInfo.GetValueOrDefault(key); (before, held) = (last.Settings, last.Bytes); changed = _settingsChanged.Contains(key); }
        // The residency keeps the largest size a key ever had, with whatever settings. (Without a load by this registry it is from an earlier session, whose settings nobody knows.)
        // Not the larger of this and the estimate: a budget counts what models say they hold, and the estimate has the kernels' own memory, too (6 to 26% more on real models, model-size-test).
        // A model that fitted would be refused the next time.
        long measured = before != null && before != settings ? 0 : changed ? held : Math.Max(held, known.GetValueOrDefault(key));
        if (measured > 0) return (measured, AiHiveFitBytesSource.Measured);
        if (GrownTo(canonical, SettingsFor?.Invoke(canonical)) is { } grown && grown.Length == settings.ContextLength) return (grown.Bytes, AiHiveFitBytesSource.Estimate);
        long estimate = await _provider.EstimateDeviceBytesAsync(canonical, settings.ContextLength!.Value, settings, ct).ConfigureAwait(false);
        if (estimate > 0) return (estimate, AiHiveFitBytesSource.Estimate);
        if (_residency.UnknownSizeBytes is long unknown) return (unknown, AiHiveFitBytesSource.UnknownSizeBytes);
        long largest = known.Count > 0 ? known.Values.Max() : 0;
        return largest > 0 ? (largest, AiHiveFitBytesSource.LargestKnown) : (0, AiHiveFitBytesSource.Unknown);
    }

    // The decode gate, counted as a waiter of `key` while it waits (the queue depth, in total and per model).
    private async Task WaitGateAsync(string key, CancellationToken ct)
    {
        Interlocked.Increment(ref _waiting);
        lock (_waitingByKey) _waitingByKey[key] = _waitingByKey.GetValueOrDefault(key) + 1;
        try { await _gate.WaitAsync(ct).ConfigureAwait(false); }
        finally
        {
            Interlocked.Decrement(ref _waiting);
            lock (_waitingByKey)
            {
                int left = _waitingByKey[key] - 1;
                if (left == 0) _waitingByKey.Remove(key); else _waitingByKey[key] = left;
            }
        }
    }

    private int WaitingFor(string key)
    {
        lock (_waitingByKey) return _waitingByKey.GetValueOrDefault(key);
    }

    /// <summary>How many of the latest evictions <see cref="AiHiveState.RecentEvictions"/> keeps.</summary>
    public const int RecentEvictionCapacity = 32;
    private readonly Queue<AiHiveEviction> _recentEvictions = new();   // lock(_recentEvictions)

    /// <summary>
    /// One of this registry's chat models was dropped from the device (SpawnDev.ILGPU.ML <see cref="ModelResidency.Evicted"/>, filtered to this registry's keys):
    /// an OnDemand swap, an Unload, a mode change, a budget trim, or another load making room (which may be another kind's load in a shared residency). For a
    /// hive host, a consistency check of what its coordinator planned. Raised on the thread that dropped it, after the drop, inside the residency's own
    /// eviction path: keep handlers short, and do not throw from one (the exception reaches the call that made the room).
    /// The last <see cref="RecentEvictionCapacity"/> are also in <see cref="AiHiveState.RecentEvictions"/>.
    /// </summary>
    public event Action<AiHiveEviction>? ModelEvicted;

    // One of our models was dropped (a swap, an Unload, or another kind's load making room): the warm state is gone.
    private void OnEvicted(ModelEviction eviction)
    {
        if (!eviction.Key.StartsWith(KeyPrefix, StringComparison.Ordinal)) return;
        Interlocked.Increment(ref _loadGeneration);
        string? forId = eviction.ForKey is { } f && f.StartsWith(KeyPrefix, StringComparison.Ordinal) ? f[KeyPrefix.Length..] : eviction.ForKey;
        var e = new AiHiveEviction(eviction.Key[KeyPrefix.Length..], eviction.Bytes, eviction.Reason, forId, DateTime.UtcNow);
        lock (_recentEvictions)
        {
            _recentEvictions.Enqueue(e);
            while (_recentEvictions.Count > RecentEvictionCapacity) _recentEvictions.Dequeue();
        }
        ModelEvicted?.Invoke(e);
    }

    private IReadOnlyList<AiHiveEviction> RecentEvictions()
    {
        lock (_recentEvictions) return _recentEvictions.ToArray();
    }

    /// <summary>Whether a model can reason before it answers (<see cref="AiChatRequest.Think"/>), by its chat template.</summary>
    public static bool CanThink(GGUFModel header) => GgufFiles.CanThink(header.GetMetadataString("tokenizer.chat_template"));

    /// <summary>
    /// Whether the model was trained to call tools, as far as its header says. Every model here takes tool definitions, but one that never learned them may imitate them in its
    /// answers instead of calling, so a program with tools of its own does well to ask before it offers them.
    /// </summary>
    public static bool KnowsTools(GGUFModel header) => GgufFiles.KnowsTools(header.GetMetadataString("tokenizer.chat_template"));

    /// <summary>
    /// The size estimate of a GGUF's KV cache at <paramref name="maxSeqLen"/> (capped by the model's own context length, as the loaders cap it): every layer's
    /// K and V rows at 16 bits (both engines' default precision). With the complete header it counts the stores that are made: one for each pass of a looped model
    /// (<see cref="GGUFModel.Passes"/>), none for blocks that keep no K and V; of the start of a file only its numbers are known. For <see cref="IAiModelProvider.EstimateDeviceBytesAsync"/> before a model's first load;
    /// after it, <see cref="LoadedModel.DeviceBytes"/> is the size.
    /// </summary>
    public static long EstimateKvBytes(GGUFModel header, int maxSeqLen)
    {
        long ctx = header.ContextLength > 0 ? Math.Min(header.ContextLength, maxSeqLen) : maxSeqLen;
        if (header.Tensors.Length > 0 || header.Passes != null)
            try
            {
                var (stores, widths) = GGUFGraphBuilder.GetKvCacheGeometry(header);
                return stores.Zip(widths, (n, width) => 4L * n * width).Sum() * ctx;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException) { }   // a kind that is not built here, or a number of passes it does not have: the load says so
        long heads = header.AttentionHeadCount;
        long kvHeads = header.AttentionHeadCountKV > 0 ? header.AttentionHeadCountKV : heads;
        long keyLen = header.GetMetadataInt($"{header.Architecture}.attention.key_length", heads > 0 ? header.EmbeddingLength / heads : 0);
        long valueLen = header.GetMetadataInt($"{header.Architecture}.attention.value_length", keyLen);
        return Math.Max(0, header.BlockCount * kvHeads * (keyLen + valueLen) * ctx * 2);
    }

    /// <summary>
    /// Generate with LoRA adapters on <paramref name="modelName"/> (null = the base model again). Remembered per model: applied at every later load
    /// of it, so an evicted model comes back with its adapter. If the model is resident: on the batch decoder the adapter is swapped in place
    /// (<c>GgufGenerator.Lora</c>; the prefix cache is forgotten, so the next request prefills in full); on the session engine, which takes
    /// adapters only at load, the model is unloaded and the next request reloads it with the adapter. <paramref name="label"/> names the adapter
    /// in <see cref="LoadedModel.AdapterLabel"/> and <see cref="AiChatPass.AdapterLabel"/> (training and evaluation lines record which adapter
    /// produced them). OnDemand's model: in Managed mode an assignment's adapters are fixed by its <see cref="ModelRef"/>.
    /// </summary>
    /// <remarks>
    /// Because an OnDemand model's adapter changes in place, its residency key is the model alone (<c>chat:</c> + model), not model + adapter: a key
    /// names one model object for its whole life. A Managed assignment's key includes its adapter and strength, which never change.
    /// </remarks>
    public Task SetAdapterAsync(string modelName, LoraAdapterSet? adapter, string? label = null, CancellationToken ct = default)
        => SetAdapterCoreAsync(modelName, adapter, label, null, ct);

    private async Task SetAdapterCoreAsync(string modelName, LoraAdapterSet? adapter, string? label, string? dir, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var canonical = await _provider.ResolveAsync(modelName, ct).ConfigureAwait(false)
                ?? (adapter == null ? modelName : throw new FileNotFoundException($"Model '{modelName}' is not available from this provider.")); // one that is gone can still lose its adapter
            // lock(_adapters): written under the gate, also read gate-free by CheckServableAsync's adapter check
            lock (_adapters)
            {
                if (adapter != null) _adapters[canonical] = (adapter, label ?? "adapter", dir);
                else _adapters.Remove(canonical);
            }
            string key = KeyPrefix + canonical;
            if (_slotKey != key) return;
            var lease = _residency.TryAcquireResident<LoadedModel>(key, key);
            if (lease == null) return;   // dropped meanwhile: its next load applies the adapter
            Interlocked.Increment(ref _loadGeneration);
            var resident = lease.Model;
            if (resident.Generator.Engine == GgufEngine.BatchDecoder)
            {
                var runtime = adapter != null ? LoraRuntime.Load(_accelerator, adapter) : null;
                resident.Generator.Lora = runtime;
                resident.SwappedLora?.Dispose();
                resident.SwappedLora = runtime;
                resident.AdapterLabel = adapter != null ? label ?? "adapter" : null;
                ResetTelemetry(key);   // another adapter is another model to the planner: its numbers start over
                await lease.DisposeAsync().ConfigureAwait(false);
            }
            else
            {
                await lease.DisposeAsync().ConfigureAwait(false);
                await _residency.ReleaseAsync(key).ConfigureAwait(false);
                _slotKey = null;
            }
        }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// <see cref="SetAdapterAsync(string, LoraAdapterSet?, string?, CancellationToken)"/> from a PEFT adapter directory
    /// (<c>adapter_model.safetensors</c> + <c>adapter_config.json</c>; desktop). Null = the base model. The label is the directory's name.
    /// </summary>
    public Task SetAdapterAsync(string modelName, string? adapterDirectory, CancellationToken ct = default)
    {
        if (adapterDirectory == null) return SetAdapterAsync(modelName, (LoraAdapterSet?)null, null, ct);
        return SetAdapterCoreAsync(modelName, LoadPeftDirectory(adapterDirectory), Path.GetFileName(Path.TrimEndingDirectorySeparator(adapterDirectory)),
            FullAdapterPath(adapterDirectory), ct);
    }

    private static LoraAdapterSet LoadPeftDirectory(string adapterDirectory) => LoraAdapterSet.Load(
        File.ReadAllBytes(Path.Combine(adapterDirectory, "adapter_model.safetensors")),
        File.ReadAllText(Path.Combine(adapterDirectory, "adapter_config.json")));

    // resident, and with the settings the host wants for it now
    private bool IsHereAsWanted(string key, string canonical)
    {
        if (!_residency.Resident.Any(r => r.Key == key)) return false;
        lock (_loadedInfo) return _loadedInfo.GetValueOrDefault(key).Settings == SettingsOf(canonical);
    }

    /// <summary>Whether the next request for this model finds it loaded. False also when its settings have changed (<see cref="SettingsFor"/>): that request loads it again. In Managed mode, where no request loads: whether a model is loaded.</summary>
    internal async Task<bool> StaysLoadedAsync(string modelName, CancellationToken ct = default)
        => Mode == ResidencyMode.Managed ? IsLoaded : await _provider.ResolveAsync(modelName, ct).ConfigureAwait(false) is { } canonical && IsHereAsWanted(KeyPrefix + canonical, canonical);

    /// <summary>Whether an LLM currently holds GPU memory.</summary>
    /// <remarks>
    /// Exposed so the model residency (SpawnDev.ILGPU.ML ModelResidency) can decide whether anything actually needs evicting - a budget
    /// that cannot see what is resident has to assume the worst, which is the eviction thrash it exists to
    /// stop.
    /// </remarks>
    public bool IsLoaded => _residency.Resident.Any(r => r.Key.StartsWith(KeyPrefix, StringComparison.Ordinal));

    /// <summary>
    /// Changes every time the resident model changes: a load or swap, an eviction (also one requested by another
    /// kind's engine), an adapter change. Something that prepared the resident model (a warm-up) compares this value
    /// with the one it saw, so it never mistakes a reloaded or evicted model for the one it prepared.
    /// </summary>
    public long LoadGeneration => Interlocked.Read(ref _loadGeneration);

    /// <summary>Free the OnDemand LLM from GPU memory (for the image engine to call before it loads
    /// SD-Turbo). Safe when nothing is resident (no-op). Serialized on the same gate as generation.
    /// Managed assignments are not touched: the residency's budget and the planner's Unload decide those.</summary>
    public async Task EvictAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_slotKey != null) await _residency.ReleaseAsync(_slotKey).ConfigureAwait(false);
            _slotKey = null;
            Interlocked.Increment(ref _loadGeneration);
        }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// Free <paramref name="modelName"/> from GPU memory if it is the OnDemand model, after the generation in progress; any other resident model stays. False when it
    /// was not resident, and always in Managed mode, where the planner's Unload decides (a client's keep_alive 0 is not the planner's word).
    /// </summary>
    public async Task<bool> EvictAsync(string modelName, CancellationToken ct = default)
    {
        if (Mode == ResidencyMode.Managed || await _provider.ResolveAsync(modelName, ct).ConfigureAwait(false) is not { } canonical) return false;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_slotKey != KeyPrefix + canonical) return false;
            int released = await _residency.ReleaseAsync(_slotKey).ConfigureAwait(false);
            _slotKey = null;
            Interlocked.Increment(ref _loadGeneration);
            return released > 0;
        }
        finally { _gate.Release(); }
    }

    /// <summary>The chat models in device memory, for GET /api/ps: id, bytes held, what the model file says, the context length they run with.</summary>
    public IReadOnlyList<(string Id, long Bytes, AiModelInfo? Info, int ContextLength)> Loaded()
    {
        var loaded = new List<(string, long, AiModelInfo?, int)>();
        foreach (var r in _residency.Resident)
        {
            if (!r.Key.StartsWith(KeyPrefix, StringComparison.Ordinal)) continue;
            (AiModelInfo? Info, int ContextLength, ModelRunInfo?, ModelSettings?, long) known;
            lock (_loadedInfo) known = _loadedInfo.GetValueOrDefault(r.Key);
            loaded.Add((r.Key[KeyPrefix.Length..], r.Bytes, known.Info, known.ContextLength));
        }
        return loaded;
    }

    /// <summary>True when the models run on the processor, so that what they hold is ordinary memory.</summary>
    public bool OnProcessor => _accelerator.AcceleratorType is AcceleratorType.CPU or AcceleratorType.Velocity;

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await ReleaseAllAssignmentsAsync().ConfigureAwait(false);
            if (_slotKey != null) await _residency.ReleaseAsync(_slotKey).ConfigureAwait(false);
            _slotKey = null;
            if (_ownsResidency) await _residency.DisposeAsync().ConfigureAwait(false);
            _residency.Evicted -= OnEvicted;
            Interlocked.Increment(ref _loadGeneration);
        }
        finally { _gate.Release(); _gate.Dispose(); }
    }
}
