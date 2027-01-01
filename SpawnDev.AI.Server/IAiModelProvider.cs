using ILGPU.Runtime;

namespace SpawnDev.AI.Server;

/// <summary>
/// Where models come from. Desktop: <see cref="OllamaCacheModelProvider"/> reads Ollama's on-disk
/// content-addressed cache (zero-copy blob paths). Browser: <see cref="HubModelProvider"/> streams
/// GGUF weights from the SpawnDev hub (HTTP / HuggingFace) straight to the GPU. The
/// <see cref="ModelRegistry"/>'s gate/resident-swap logic is provider-independent.
/// </summary>
public interface IAiModelProvider
{
    /// <summary>Models this provider can serve (shallow metadata - no weights touched).</summary>
    Task<IReadOnlyList<AiModelInfo>> ListAsync(CancellationToken ct = default);

    /// <summary>Detailed metadata for one model (may read the GGUF header), or null if unknown.</summary>
    Task<AiModelInfo?> ShowAsync(string name, CancellationToken ct = default);

    /// <summary>The longest chat a model was made for, in tokens, by its canonical name. Null: not known, for one that the provider does not have here.</summary>
    async Task<int?> MostTokensAsync(string name, CancellationToken ct = default) =>
        await ShowAsync(name, ct).ConfigureAwait(false) is { ContextLength: > 0 } info ? (int)Math.Min(info.ContextLength, int.MaxValue) : null;

    /// <summary>Resolve a requested name to its canonical form ("qwen2.5" → "qwen2.5:latest"), or null
    /// if the model isn't servable. Cheap - called per request; must not touch weights.</summary>
    Task<string?> ResolveAsync(string name, CancellationToken ct = default);

    /// <summary>
    /// Whether a chat can be had with the model. False for one that only draws, speaks, hears or makes embeddings: a request for a chat with it is refused before anything makes room for it.
    /// True for a name that is not known. Cheap - called per request; must not touch weights.
    /// </summary>
    Task<bool> ChatsAsync(string name, CancellationToken ct = default) => Task.FromResult(true);

    /// <summary>Load a model onto the accelerator (session + generator + tokenizer + chat format).</summary>
    Task<LoadedModel> LoadAsync(string name, Accelerator accelerator, int maxSeqLen,
        bool enableWebGPUDecodeCapture, CancellationToken ct = default);

    /// <summary>
    /// Load a model with LoRA adapters applied (SpawnDev.ILGPU.ML <c>GgufGenerator.CreateAsync(..., lora:)</c>, either engine), or the base
    /// model when <paramref name="lora"/> is null. The default implementation serves only the base model; the built-in providers implement it.
    /// </summary>
    Task<LoadedModel> LoadAsync(string name, Accelerator accelerator, int maxSeqLen, bool enableWebGPUDecodeCapture,
        SpawnDev.ILGPU.ML.Training.LoraAdapterSet? lora, CancellationToken ct = default)
        => lora == null
            ? LoadAsync(name, accelerator, maxSeqLen, enableWebGPUDecodeCapture, ct)
            : throw new NotSupportedException($"{GetType().Name} does not load LoRA adapters.");

    /// <summary>
    /// Load a model the way the host wants it (<see cref="ModelRegistry.SettingsFor"/>). <paramref name="maxSeqLen"/> is what counts for the context, not the length in <paramref name="settings"/>.
    /// The default implementation knows only the defaults; the built-in providers implement it.
    /// </summary>
    Task<LoadedModel> LoadAsync(string name, Accelerator accelerator, int maxSeqLen, bool enableWebGPUDecodeCapture,
        SpawnDev.ILGPU.ML.Training.LoraAdapterSet? lora, ModelSettings? settings, CancellationToken ct = default)
        => settings is null or { KvPrecision: null, ExpertCacheBytes: null, Drafts: null }
            ? LoadAsync(name, accelerator, maxSeqLen, enableWebGPUDecodeCapture, lora, ct)
            : throw new NotSupportedException($"{GetType().Name} does not take settings for a model.");

    /// <summary>
    /// What a load of <paramref name="name"/> at <paramref name="maxSeqLen"/> is expected to hold on the device, for <see cref="SpawnDev.ILGPU.ML.ModelResidency"/>
    /// to make room before the model's FIRST load (after it, the model's measured <see cref="LoadedModel.DeviceBytes"/> is used). 0 = unknown. The default is
    /// the size <see cref="ShowAsync"/> reports (the GGUF file, or a hub model's configured size); <see cref="OllamaCacheModelProvider"/> and <see cref="LocalModelProvider"/>
    /// read the header (<see cref="SpawnDev.ILGPU.ML.ModelNeeds"/>).
    /// </summary>
    async Task<long> EstimateDeviceBytesAsync(string name, int maxSeqLen, CancellationToken ct = default)
        => (await ShowAsync(name, ct).ConfigureAwait(false))?.SizeBytes ?? 0;

    /// <summary>The same for a load with <paramref name="settings"/>. The default does not know them.</summary>
    Task<long> EstimateDeviceBytesAsync(string name, int maxSeqLen, ModelSettings? settings, CancellationToken ct = default) => EstimateDeviceBytesAsync(name, maxSeqLen, ct);

    /// <summary>
    /// The header of a chat model and the size of its file, as a load would read them first: a model that is not here is downloaded for it. The registry asks before it chooses how long a chat may start
    /// (<see cref="ModelRegistry.GrowsWithTheChat"/>). Null, the default: not known.
    /// </summary>
    Task<(SpawnDev.ILGPU.ML.GGUF.GGUFModel Header, long FileBytes)?> ReadHeaderAsync(string name, CancellationToken ct = default) => Task.FromResult<(SpawnDev.ILGPU.ML.GGUF.GGUFModel, long)?>(null);

    /// <summary>
    /// The same without a download: of a model that is not here only the header is fetched, some MB with its vocabulary. Null, the default: not without one. Asked where a device has a fixed limit
    /// (<see cref="AiWorkerServerOptions.PhoneBytes"/>), so that nobody waits for a file that cannot run.
    /// </summary>
    Task<(SpawnDev.ILGPU.ML.GGUF.GGUFModel Header, long FileBytes)?> PeekHeaderAsync(string name, CancellationToken ct = default) => Task.FromResult<(SpawnDev.ILGPU.ML.GGUF.GGUFModel, long)?>(null);

    /// <summary>
    /// The models this provider can load now WITHOUT a download, by canonical name (exactly what <see cref="ResolveAsync"/> returns for them, which is what
    /// <see cref="LoadAsync(string, Accelerator, int, bool, CancellationToken)"/> loads): the hive planner prefers a peer that has a model's weights already
    /// (<see cref="AiHiveState.Cached"/>). No weights are touched. The default is none (a provider that cannot tell claims nothing, so a planner never counts on a
    /// download-free load that is not); <see cref="OllamaCacheModelProvider"/> lists every model whose GGUF blob is on disk, <see cref="HubModelProvider"/> every
    /// configured model its caching source holds complete.
    /// </summary>
    Task<IReadOnlyList<string>> ListCachedAsync(CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());

    /// <summary>
    /// The complete copy of <paramref name="name"/> on this device, or null when there is none (never downloaded, a partial, an unknown name). The default is
    /// null: a provider that cannot tell claims nothing, and serves nothing under <see cref="AiApiRouter.InstalledModelsOnly"/>.
    /// </summary>
    Task<AiInstalledModel?> InstalledAsync(string name, CancellationToken ct = default) => Task.FromResult<AiInstalledModel?>(null);

    /// <summary>Whether <see cref="PullAsync"/> and <see cref="DeleteAsync"/> work here. Default false.</summary>
    bool CanChangeModels => false;

    /// <summary>
    /// Download <paramref name="name"/> to this device without loading it (POST /api/pull). <paramref name="report"/> gets the bytes about four times a second,
    /// one call at a time; when it throws (the client is gone) the download stops, and the part that is there is resumed by the next one.
    /// Throws <see cref="FileNotFoundException"/> for a model this provider does not know.
    /// </summary>
    Task PullAsync(string name, Func<AiPullProgress, Task> report, CancellationToken ct = default)
        => throw new NotSupportedException($"{GetType().Name} does not download models.");

    /// <summary>
    /// Whether a download of <paramref name="name"/> would bring something else than what is on this device. Asks the place that the download would use, so call it when the user wants to know. Nothing is downloaded.
    /// Null when the model is not here complete, or this provider cannot tell for any model. When nobody answers, the state is <see cref="AiUpdateState.Unknown"/> with that as the reason.
    /// </summary>
    Task<AiModelUpdate?> CheckUpdateAsync(string name, CancellationToken ct = default) => Task.FromResult<AiModelUpdate?>(null);

    /// <summary><see cref="CheckUpdateAsync"/> for several models, which asks once for the files of one repository. Models it would answer null for are left out.</summary>
    async Task<IReadOnlyList<AiModelUpdate>> CheckUpdatesAsync(IReadOnlyList<string> names, CancellationToken ct = default)
    {
        List<AiModelUpdate> found = [];
        foreach (var name in names)
            if (await CheckUpdateAsync(name, ct).ConfigureAwait(false) is { } one) found.Add(one);
        return found;
    }

    /// <summary>
    /// For a model with <see cref="AiModelUpdate.CanBeChecked"/>: reads the files whose bytes nobody recorded through once, records their sha256, and answers as <see cref="CheckUpdateAsync"/> does. Several gigabytes take a while.
    /// <paramref name="report"/> gets the bytes about four times a second, one call at a time; when it throws, the reading stops.
    /// </summary>
    Task<AiModelUpdate?> CheckStoredAsync(string name, Func<AiPullProgress, Task> report, CancellationToken ct = default) => CheckUpdateAsync(name, ct);

    /// <summary>Remove <paramref name="name"/>, or the part of it that is there, from this device's disk (DELETE /api/delete). False when nothing was there. Unload it first.</summary>
    Task<bool> DeleteAsync(string name, CancellationToken ct = default)
        => throw new NotSupportedException($"{GetType().Name} does not delete models.");
}

/// <summary>A model file on this device.</summary>
/// <param name="Digest">sha256 as 64 hex digits: of the manifest for a model of Ollama's cache (as Ollama shows it), of the file otherwise. Null when it was never recorded.</param>
/// <param name="SizeBytes">Its size on disk.</param>
/// <param name="ModifiedUtc">When it was last written, or null when the store does not say.</param>
public sealed record AiInstalledModel(string? Digest, long SizeBytes, DateTime? ModifiedUtc);

/// <summary>Whether a stored model, or one file of it, is what its publisher offers under that name now.</summary>
public enum AiUpdateState
{
    /// <summary>The same bytes.</summary>
    Same,
    /// <summary>Other bytes. What is published last counts as the newer one.</summary>
    Newer,
    /// <summary>Nobody can say, for the reason in <see cref="AiModelUpdate.Why"/>.</summary>
    Unknown,
}

/// <summary>One file of a model in <see cref="AiModelUpdate"/>.</summary>
/// <param name="Name">Its name where it is published.</param>
/// <param name="State">Of this file.</param>
/// <param name="Bytes">Of the published file, 0 when that is not known.</param>
/// <param name="PublishedAt">When the published file was last changed, null when the publisher does not say.</param>
public sealed record AiFileUpdate(string Name, AiUpdateState State, long Bytes, DateTimeOffset? PublishedAt)
{
    /// <summary>Unknown because nobody recorded which bytes are here (an older download): <see cref="IAiModelProvider.CheckStoredAsync"/> reads the file and finds out.</summary>
    public bool CanBeChecked { get; init; }
}

/// <summary>Whether there is a newer version of a model that is on this device.</summary>
/// <param name="Name">The model, by the name that <see cref="IAiModelProvider.ResolveAsync"/> gives.</param>
/// <param name="Why">For people: why the state is not known. Null otherwise.</param>
/// <param name="Files">All files of the model that are here.</param>
public sealed record AiModelUpdate(string Name, string? Why, IReadOnlyList<AiFileUpdate> Files)
{
    /// <summary>Newer when one file is; else unknown when one is; else the same.</summary>
    public AiUpdateState State => Files.Any(f => f.State == AiUpdateState.Newer) ? AiUpdateState.Newer : Files.Any(f => f.State == AiUpdateState.Unknown) ? AiUpdateState.Unknown : AiUpdateState.Same;

    /// <summary>Unknown, and <see cref="IAiModelProvider.CheckStoredAsync"/> can find out more.</summary>
    public bool CanBeChecked => State == AiUpdateState.Unknown && Files.Any(f => f.CanBeChecked);

    /// <summary>What an update downloads: the newer files.</summary>
    public long Bytes => Files.Where(f => f.State == AiUpdateState.Newer).Sum(f => f.Bytes);

    /// <summary>The latest date of the newer files.</summary>
    public DateTimeOffset? PublishedAt => Files.Where(f => f.State == AiUpdateState.Newer).Max(f => f.PublishedAt);

    /// <summary>As the routes write it and the worker's client reads it.</summary>
    internal static readonly System.Text.Json.JsonSerializerOptions Json = new(System.Text.Json.JsonSerializerDefaults.Web)
    { Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter<AiUpdateState>(System.Text.Json.JsonNamingPolicy.CamelCase) } };
}

/// <summary>How far a pull is.</summary>
/// <param name="Digest">"sha256:" + 64 hex digits of the file being fetched, or its name when nobody publishes a hash of it.</param>
/// <param name="CompletedBytes">Bytes on this device, the part of an earlier attempt included.</param>
/// <param name="TotalBytes">The whole file.</param>
public readonly record struct AiPullProgress(string Digest, long CompletedBytes, long TotalBytes);
