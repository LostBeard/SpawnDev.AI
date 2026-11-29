using ILGPU.Runtime;
using SpawnDev.ILGPU.ML;
using SpawnDev.ILGPU.ML.GGUF;
using SpawnDev.ILGPU.ML.Pipelines;
using SpawnDev.ILGPU.ML.Preprocessing;

namespace SpawnDev.AI.Server;

/// <summary>
/// A model loaded onto the accelerator: the session, the reusable generator, the tokenizer, and the
/// detected chat format. One per resident model.
/// </summary>
public sealed class LoadedModel : IDisposable
{
    public required AiModelInfo Info { get; init; }
    public required GGUFModel Gguf { get; init; }
    /// <summary>The graph session, when the generator decodes with one (<see cref="GgufGenerator.Engine"/> = Generator); null on the batch decoder,
    /// which has none. Owned by <see cref="Generator"/> when it was made by <c>GgufGenerator.CreateAsync</c>.</summary>
    public InferenceSession? Session { get; init; }
    public required GgufGenerator Generator { get; init; }
    public required SentencePieceTokenizer Tokenizer { get; init; }
    public required ChatTemplates.ChatFormat Format { get; init; }
    /// <summary>An owned backing resource disposed with the model (a hub model stream in the browser).</summary>
    public IDisposable? OwnedStream { get; init; }

    /// <summary>The label of the LoRA adapter this model generates with (<see cref="ModelRegistry.SetAdapterAsync(string, SpawnDev.ILGPU.ML.Training.LoraAdapterSet?, string?, CancellationToken)"/>), or null for the base model.</summary>
    public string? AdapterLabel { get; internal set; }

    /// <summary>A LoRA runtime swapped onto the resident batch decoder by the registry (the generator owns the one it was created with).</summary>
    internal SpawnDev.ILGPU.ML.Training.LoraRuntime? SwappedLora { get; set; }

    /// <summary>Disposes the generator (and with it the session and stream it owns) and any other owned resource.</summary>
    public void Dispose() { Generator.Dispose(); SwappedLora?.Dispose(); SwappedLora = null; OwnedStream?.Dispose(); }
}

/// <summary>
/// Loads models on demand from an <see cref="IAiModelProvider"/> and serializes generation.
/// <see cref="InferenceSession"/> is single-decode-at-a-time (one mutable KV cursor, no locks), so
/// all generation goes through a single gate - which is also what real Ollama does on one GPU. v1
/// keeps ONE model resident and swaps when a request asks for a different one (these models are
/// GBs; one-at-a-time bounds GPU/VRAM memory).
/// </summary>
public sealed class ModelRegistry : IAsyncDisposable
{
    private readonly IAiModelProvider _provider;
    private readonly Accelerator _accelerator;
    private readonly int _maxSeqLen;
    private readonly SemaphoreSlim _gate = new(1, 1); // serialize decode (and model swaps)
    private LoadedModel? _resident;
    private long _loadGeneration;
    // LoRA adapter per canonical model name: applied at every load of that model and on the resident one when set.
    private readonly Dictionary<string, (SpawnDev.ILGPU.ML.Training.LoraAdapterSet Set, string Label)> _adapters = new(StringComparer.OrdinalIgnoreCase);

    public ModelRegistry(IAiModelProvider provider, Accelerator accelerator, int maxSeqLen = 8192)
    {
        _provider = provider;
        _accelerator = accelerator;
        _maxSeqLen = maxSeqLen;
    }

    /// <summary>The model provider backing this registry (listing / metadata endpoints).</summary>
    public IAiModelProvider Provider => _provider;

    /// <summary>
    /// Enable WebGPU decode capture/replay on loaded generators (the 1.5 -&gt; 34 tok/s browser lever:
    /// the first decode step captures the graph as a dispatch plan, every token after is a patched
    /// single-round-trip replay). No-op on non-WebGPU accelerators, so it defaults ON.
    /// </summary>
    public bool EnableWebGPUDecodeCapture { get; set; } = true;

    /// <summary>
    /// Called at the START of every <see cref="AcquireAsync"/> (before this registry loads/uses its model)
    /// to evict the OTHER model kind (the image pipeline) from the shared GPU - one large model resident per
    /// device. Prevents the LLM + SD-Turbo co-residence OOM / WebGPU device-loss (page crash). No-op if null.
    /// </summary>
    public Func<Task>? EvictOtherKind { get; set; }

    /// <summary>
    /// A serialized lease on a loaded model. Hold it for the duration of ONE generation, then dispose to
    /// release the gate. The model is loaded (or swapped in) before the lease is returned.
    /// </summary>
    public sealed class Lease : IDisposable
    {
        private readonly SemaphoreSlim _gate;
        private bool _released;
        public LoadedModel Model { get; }
        internal Lease(LoadedModel model, SemaphoreSlim gate) { Model = model; _gate = gate; }
        public void Dispose() { if (!_released) { _released = true; _gate.Release(); } }
    }

    /// <summary>
    /// Acquire the generation gate and ensure <paramref name="modelName"/> is the resident model (loading
    /// or swapping as needed). Throws <see cref="FileNotFoundException"/> if the provider can't serve it.
    /// </summary>
    public async Task<Lease> AcquireAsync(string modelName, CancellationToken ct = default)
    {
        // Free the OTHER kind's GPU model (the image pipeline) BEFORE we take our gate / load - one large
        // model resident per device. Called gate-free here so it cannot deadlock against the image gate.
        if (EvictOtherKind != null) await EvictOtherKind().ConfigureAwait(false);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var canonical = await _provider.ResolveAsync(modelName, ct).ConfigureAwait(false)
                ?? throw new FileNotFoundException($"Model '{modelName}' is not available from this provider.");

            if (_resident == null || !string.Equals(_resident.Info.Name, canonical, StringComparison.OrdinalIgnoreCase))
            {
                _resident?.Dispose();
                _resident = null;
                _adapters.TryGetValue(canonical, out var adapter);
                _resident = await _provider.LoadAsync(canonical, _accelerator, _maxSeqLen,
                    EnableWebGPUDecodeCapture, adapter.Set, ct).ConfigureAwait(false);
                _resident.AdapterLabel = adapter.Set != null ? adapter.Label : null;
                Interlocked.Increment(ref _loadGeneration);
            }
            return new Lease(_resident, _gate);
        }
        catch
        {
            _gate.Release(); // never strand the gate on a load failure
            throw;
        }
    }

    /// <summary>
    /// Generate with LoRA adapters on <paramref name="modelName"/> (null = the base model again). Remembered per model: applied at every later load
    /// of it, so an evicted model comes back with its adapter. If the model is resident: on the batch decoder the adapter is swapped in place
    /// (<c>GgufGenerator.Lora</c>; the prefix cache is forgotten, so the next request prefills in full); on the session engine, which takes
    /// adapters only at load, the model is unloaded and the next request reloads it with the adapter. <paramref name="label"/> names the adapter
    /// in <see cref="LoadedModel.AdapterLabel"/> and <see cref="AiChatPass.AdapterLabel"/> (training and evaluation lines record which adapter
    /// produced them).
    /// </summary>
    public async Task SetAdapterAsync(string modelName, SpawnDev.ILGPU.ML.Training.LoraAdapterSet? adapter, string? label = null, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var canonical = await _provider.ResolveAsync(modelName, ct).ConfigureAwait(false)
                ?? throw new FileNotFoundException($"Model '{modelName}' is not available from this provider.");
            if (adapter != null) _adapters[canonical] = (adapter, label ?? "adapter");
            else _adapters.Remove(canonical);
            if (_resident == null || !string.Equals(_resident.Info.Name, canonical, StringComparison.OrdinalIgnoreCase)) return;
            Interlocked.Increment(ref _loadGeneration);
            if (_resident.Generator.Engine == GgufEngine.BatchDecoder)
            {
                var runtime = adapter != null ? SpawnDev.ILGPU.ML.Training.LoraRuntime.Load(_accelerator, adapter) : null;
                _resident.Generator.Lora = runtime;
                _resident.SwappedLora?.Dispose();
                _resident.SwappedLora = runtime;
                _resident.AdapterLabel = adapter != null ? label ?? "adapter" : null;
            }
            else
            {
                _resident.Dispose();
                _resident = null;
            }
        }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// <see cref="SetAdapterAsync(string, SpawnDev.ILGPU.ML.Training.LoraAdapterSet?, string?, CancellationToken)"/> from a PEFT adapter directory
    /// (<c>adapter_model.safetensors</c> + <c>adapter_config.json</c>; desktop). Null = the base model. The label is the directory's name.
    /// </summary>
    public Task SetAdapterAsync(string modelName, string? adapterDirectory, CancellationToken ct = default)
    {
        if (adapterDirectory == null) return SetAdapterAsync(modelName, (SpawnDev.ILGPU.ML.Training.LoraAdapterSet?)null, null, ct);
        var set = SpawnDev.ILGPU.ML.Training.LoraAdapterSet.Load(
            File.ReadAllBytes(Path.Combine(adapterDirectory, "adapter_model.safetensors")),
            File.ReadAllText(Path.Combine(adapterDirectory, "adapter_config.json")));
        return SetAdapterAsync(modelName, set, Path.GetFileName(Path.TrimEndingDirectorySeparator(adapterDirectory)), ct);
    }

    /// <summary>Whether an LLM currently holds GPU memory.</summary>
    /// <remarks>
    /// Exposed so the model residency (SpawnDev.ILGPU.ML ModelResidency) can decide whether anything actually needs evicting - a budget
    /// that cannot see what is resident has to assume the worst, which is the eviction thrash it exists to
    /// stop.
    /// </remarks>
    public bool IsLoaded => _resident != null;

    /// <summary>
    /// Changes every time the resident model changes: a load or swap, an eviction (also one requested by another
    /// kind's engine), an adapter change. Something that prepared the resident model (a warm-up) compares this value
    /// with the one it saw, so it never mistakes a reloaded or evicted model for the one it prepared.
    /// </summary>
    public long LoadGeneration => Interlocked.Read(ref _loadGeneration);

    /// <summary>Free the resident LLM from GPU memory (for the image engine to call before it loads
    /// SD-Turbo). Safe when nothing is resident (no-op). Serialized on the same gate as generation.</summary>
    public async Task EvictAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try { _resident?.Dispose(); _resident = null; Interlocked.Increment(ref _loadGeneration); }
        finally { _gate.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try { _resident?.Dispose(); _resident = null; Interlocked.Increment(ref _loadGeneration); }
        finally { _gate.Release(); _gate.Dispose(); }
    }
}
