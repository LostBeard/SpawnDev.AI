using System.Diagnostics;
using ILGPU.Runtime;
using SpawnDev.ILGPU.ML;
using SpawnDev.ILGPU.ML.GGUF;
using SpawnDev.ILGPU.ML.Hub;
using SpawnDev.ILGPU.ML.Pipelines;
using SpawnDev.ILGPU.ML.Preprocessing;

namespace SpawnDev.AI.Server;

/// <summary>
/// A model the hub provider can serve: the name clients address it by, plus where to get it.
/// </summary>
/// <param name="Name">What clients ask for, e.g. <c>qwen3:1.7b-q8_0</c>.</param>
/// <param name="Repo">Hugging Face repo id. Empty for an ollama-registry model.</param>
/// <param name="File">File within the repo. Empty for an ollama-registry model. For a model cut into several files (<c>name-00001-of-00003.gguf</c>) the first of them: see <see cref="Parts"/>.</param>
/// <param name="ApproxSizeBytes">
/// Download size. NOT decoration - the UI shows it before asking the user to commit, so a wrong value
/// here misinforms exactly the consent this is meant to obtain. Of all files together.
/// </param>
/// <param name="Description">One line the picker shows: what this model is good for, and its trade-off.</param>
/// <param name="OllamaModel">Ollama registry model name (e.g. <c>gemma4</c>), or null for the HF path.</param>
/// <param name="OllamaTag">Ollama tag (e.g. <c>12b</c>).</param>
/// <remarks>
/// Two sources because the hub proxies both. HF coordinates cover most GGUF quants; the ollama registry is
/// how multi-layer models arrive (gemma4 ships its weights and its vision/audio projector as separate
/// layers), and it is the path the ILGPU.ML demo already uses for gemma4:12b.
/// </remarks>
public sealed record HubModelOption(string Name, string Repo, string File, long ApproxSizeBytes = 0,
    string Description = "", string? OllamaModel = null, string? OllamaTag = null)
{
    /// <summary>
    /// The name of the model that its files belong to: this one is the same model with an adapter (<see cref="ModelRegistry.SetAdapterAsync(string, string?, CancellationToken)"/>), offered under a name
    /// of its own. Whoever deletes this one leaves them. Null: they are its own.
    /// </summary>
    public string? FilesOf { get; init; }

    /// <summary>Whether the model can reason before it answers. Null: not known until its file has been read.</summary>
    public bool? Thinks { get; init; }

    /// <summary>
    /// For a looped model (Dory 2.0): how often it goes through its middle blocks, from 1 to the number it was trained with. More passes give better answers and take more time and memory. Null: as its file says.
    /// The same file can be on the list twice, with different numbers (<see cref="FilesOf"/>). Any other kind of model refuses to load with a number.
    /// </summary>
    public int? Passes { get; init; }

    /// <summary>Set for a model that makes embeddings and cannot chat (<see cref="AiEmbeddingEngine"/>).</summary>
    public HubEmbedding? Embedding { get; init; }

    /// <summary>Set for a model that hears speech and cannot chat (<see cref="AiSpeechEngine"/>). It can be pulled and deleted, but no list offers it to be asked.</summary>
    public bool Hears { get; init; }

    /// <summary>It reads aloud and answers no chat: <see cref="AiVoiceEngine"/> loads it.</summary>
    public bool Speaks { get; init; }

    /// <summary>It makes pictures, videos or 3D objects and answers no chat: <see cref="AiImageEngine"/>, <see cref="AiVideoEngine"/> or <see cref="AiMeshEngine"/> loads it.</summary>
    public bool Draws { get; init; }

    internal bool Chats => Embedding == null && !Hears && !Speaks && !Draws;

    /// <summary>
    /// More files of the repository that belong to it. A pull fetches them before <see cref="File"/>, so that the model is complete when that one is, and
    /// <see cref="ApproxSizeBytes"/> counts them all.
    /// </summary>
    public IReadOnlyList<string> MoreFiles { get; init; } = [];

    /// <summary>Files of other repositories that belong to it. They are pulled, counted and deleted like <see cref="MoreFiles"/>.</summary>
    public IReadOnlyList<(string Repo, string File)> FilesElsewhere { get; init; } = [];

    /// <summary>
    /// The files that the model itself is in, in order: just <see cref="File"/>, unless that is one of several (llama.cpp's gguf-split, <c>name-00001-of-00003.gguf</c>). They are
    /// downloaded one after another, each with a cache entry of its own, and read as one.
    /// </summary>
    public IReadOnlyList<string> Parts => IsOllama ? [] : GGUFSplitStream.PartNames(File);

    /// <summary>
    /// The file of the repository with the part of the model that sees (mmproj), for pictures in a chat. A pull fetches it when the model is complete, and it goes with the last model that uses it. The model is complete without
    /// it: <see cref="IAiModelProvider.InstalledAsync"/> and <see cref="ApproxSizeBytes"/> do not count it. Null: it has none, or a pull has not looked yet (<see cref="HubModelProvider.HuggingFace"/>).
    /// </summary>
    public string? VisionFile { get; init; }

    /// <summary>The size of <see cref="VisionFile"/>.</summary>
    public long VisionBytes { get; init; }

    /// <summary>
    /// The file of the repository with the small model that drafts for this one (Gemma 4: mtp-*.gguf), which makes its answers faster on CUDA and in a browser on an NVIDIA card (GTX 16, RTX 20 and later). A pull fetches it last (<see cref="HubModelProvider.BringsDraftModels"/>), and it goes with the last
    /// model that uses it. As with <see cref="VisionFile"/>, the model is complete without it. Null: it has none, or a pull has not looked yet.
    /// </summary>
    public string? DraftFile { get; init; }

    /// <summary>The size of <see cref="DraftFile"/>.</summary>
    public long DraftBytes { get; init; }

    internal IEnumerable<(string Repo, string File)> Others => (Embedding?.TokenizerFile is { } words ? MoreFiles.Append(words) : MoreFiles).Concat(Parts.Where(p => p != File)).Select(file => (Repo, file)).Concat(FilesElsewhere);

    /// <summary>True when this model comes from the ollama registry rather than Hugging Face.</summary>
    public bool IsOllama => !string.IsNullOrEmpty(OllamaModel);

    /// <summary>An ollama-registry model, e.g. <c>FromOllama("gemma4:12b", "gemma4", "12b", ...)</c>.</summary>
    public static HubModelOption FromOllama(string name, string model, string tag, long approxSizeBytes = 0,
        string description = "")
        => new(name, "", "", approxSizeBytes, description, model, tag);

    /// <summary>The file name this model lands under, used to recognise it in the torrent cache.</summary>
    public string CacheFileHint => IsOllama ? $"{OllamaModel}-{OllamaTag}" : File;
}

/// <summary>
/// The browser model provider: streams GGUF weights from the SpawnDev hub straight onto the GPU
/// (weights load AS they download; later loads hit the browser cache). This is what the in-browser
/// worker server uses in place of Ollama's on-disk cache. Also works on desktop for hub-served models.
/// </summary>
public sealed class HubModelProvider : IAiModelProvider
{
    private readonly IModelSource _source;
    private readonly HttpClient _http;
    private readonly Lock _adding = new();
    private volatile List<HubModelOption> _models;

    /// <summary>Progress callback while weights stream ((stage, percent) per hub events).</summary>
    public Action<string, int>? OnLoadProgress { get; set; }

    /// <summary>
    /// The model <see cref="LoadAsync"/> is working on right now, or empty between loads.
    /// </summary>
    /// <remarks>
    /// 🔴 Needed because <see cref="OnLoadProgress"/> carries a stage and a percent and NOT a name, so a
    /// subscriber could report "uploading weights 43%" without being able to say of what. With several
    /// model kinds sharing one GPU that is genuinely ambiguous to a user watching a page - a chat model
    /// and an image model report the same stage names.
    /// </remarks>
    public string LoadingModel { get; private set; } = "";

    /// <summary>Hub preparation timeout (cold hub cache can take minutes for multi-GB models).</summary>
    public TimeSpan PrepareTimeout { get; set; } = TimeSpan.FromMinutes(8);

    /// <param name="source">
    /// Model delivery. <see cref="HubModelSource"/> is plain HTTP through the hub cached in OPFS.
    /// </param>
    public HubModelProvider(IModelSource source, HttpClient http, IEnumerable<HubModelOption> models)
    {
        _source = source;
        _http = http;
        _models = models.ToList();
    }

    /// <summary>The configured model list (mutable - add options at runtime before they're requested). On a server that answers meanwhile, use <see cref="Add"/>.</summary>
    public List<HubModelOption> Models => _models;

    /// <summary>
    /// When set, a pull of <c>hf.co/owner/repo:Q4_K_M</c>, as with Ollama, looks that file up on Hugging Face, adds it to the models and downloads it. Nothing else looks
    /// there: a question to a model that is not known stays unknown. Null (the default): only the configured models can be pulled.
    /// </summary>
    public HuggingFaceModels? HuggingFace { get; set; }

    /// <summary>
    /// When set, a pull of a name that is no configured model and not one of Hugging Face, like <c>llama3.2:1b</c>, looks it up in Ollama's registry, adds it to the models and downloads it into the same store, as
    /// `ollama pull` does. For a server (a source with an <see cref="IResumableModelStore"/>): the registry does not answer web pages. Null (the default): such a name is unknown.
    /// </summary>
    public OllamaRegistry? Ollama { get; set; }

    /// <summary>Told of a model that a pull found on Hugging Face or in Ollama's registry, before its download, so that a host can remember it for its next start.</summary>
    public Action<HubModelOption>? OnFound { get; set; }

    /// <summary>Told the name of a model whose file was deleted (<see cref="DeleteAsync"/>). A host that remembers what <see cref="OnFound"/> told it can forget it here, and <see cref="Remove"/> it.</summary>
    public Action<string>? OnDeleted { get; set; }

    /// <summary>Adds a model, or replaces the one of the same name, while requests are answered.</summary>
    public void Add(HubModelOption model)
    {
        lock (_adding)
        {
            // A pull may have found the part that sees; the same model again without it does not take that away
            if (model.VisionFile == null && Find(model.Name) is { VisionFile: { } eye } known && (known.Repo, known.File) == (model.Repo, model.File)) model = model with { VisionFile = eye, VisionBytes = known.VisionBytes };
            if (model.DraftFile == null && Find(model.Name) is { DraftFile: { } small } its && (its.Repo, its.File) == (model.Repo, model.File)) model = model with { DraftFile = small, DraftBytes = its.DraftBytes };
            _models = [.. _models.Where(m => !string.Equals(m.Name, model.Name, StringComparison.OrdinalIgnoreCase)), model];
        }
    }

    /// <summary>Forgets a model. Its file stays: see <see cref="DeleteAsync"/>.</summary>
    public bool Remove(string name)
    {
        lock (_adding)
        {
            var left = _models.Where(m => !string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase)).ToList();
            var known = left.Count < _models.Count;
            _models = left;
            return known;
        }
    }

    private async Task<HubModelOption?> LookUpAsync(string name, CancellationToken ct)
    {
        if (Ollama != null && HuggingFaceModels.Split(name) == null)
        {
            if (await Ollama.FindAsync(name, ct).ConfigureAwait(false) is not { } its) return null;
            if (_models.FirstOrDefault(m => string.Equals(m.OllamaModel, its.Model, StringComparison.OrdinalIgnoreCase) && string.Equals(m.OllamaTag, its.Tag, StringComparison.OrdinalIgnoreCase)) is { } same) return same;
            var one = HubModelOption.FromOllama(its.Name, its.Model, its.Tag, its.SizeBytes);
            Add(one);
            OnFound?.Invoke(one);
            return one;
        }
        if (HuggingFace == null || await HuggingFace.FindAsync(name, ct).ConfigureAwait(false) is not { } file) return null;
        // the same file under a name of the host's own
        if (_models.FirstOrDefault(m => m.Repo == file.Repo && m.File == file.File) is { } known) return known;
        var found = new HubModelOption(file.Name, file.Repo, file.File, file.SizeBytes) { VisionFile = file.VisionFile, VisionBytes = file.VisionBytes, DraftFile = file.DraftFile, DraftBytes = file.DraftBytes };
        _lookedFor[(found.Repo, found.File)] = (found.VisionFile == null, found.DraftFile == null);
        Add(found);
        OnFound?.Invoke(found);
        return found;
    }

    public Task<IReadOnlyList<AiModelInfo>> ListAsync(CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<AiModelInfo>>(
            _models.Where(m => m is { Hears: false, Speaks: false, Draws: false }).Select(m => m.Embedding is { } made ? new AiModelInfo(m.Name, m.ApproxSizeBytes, "bert", "F32", made.MaxTokens, ["embedding"]) : new AiModelInfo(m.Name, m.ApproxSizeBytes, "gguf",
                OllamaCacheModelProvider.QuantOf(m.IsOllama ? m.Name : m.File), 0, m.Thinks ?? _thinks.GetValueOrDefault(m.Name) ? [.. GgufFiles.Capabilities, "thinking"] : GgufFiles.Capabilities)).ToList());

    // What the files said that were loaded so far.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> _thinks = new(StringComparer.OrdinalIgnoreCase);

    public async Task<AiModelInfo?> ShowAsync(string name, CancellationToken ct = default)
    {
        var m = Find(name);
        if (m == null) return null;
        return (await ListAsync(ct).ConfigureAwait(false)).FirstOrDefault(i => i.Name == m.Name);
    }

    public Task<string?> ResolveAsync(string name, CancellationToken ct = default)
        => Task.FromResult(Find(name)?.Name);

    /// <inheritdoc />
    public Task<bool> ChatsAsync(string name, CancellationToken ct = default) => Task.FromResult(Find(name)?.Chats != false);

    /// <summary>
    /// How much of this model is cached on this device, 0..1 - or null when nothing has fetched it.
    /// </summary>
    /// <remarks>
    /// Reports progress from <see cref="ICachingModelSource"/> (active downloads and the resumable store).
    /// Consent - whether the user agreed to download - remains the guard for starting a fetch; this value
    /// is for showing progress only.
    /// </remarks>
    public async Task<double?> CachedFractionAsync(string name, CancellationToken ct = default)
    {
        var opt = Find(name);
        if (opt == null) return null;

        // Cache state is a CAPABILITY, not a guarantee: a source that does not cache (a ranged reader, a
        // local-file source) has nothing to report, and null already means "nothing has fetched it".
        if (_source is not ICachingModelSource caching) return null;

        // All of its files count: a model whose second half is missing is half here, not here.
        var keys = KeysOf(opt, caching);
        long bytes = 0, total = 0;
        bool any = false, complete = true;
        foreach (var key in keys)
        {
            // In flight: the downloader knows exactly how far it is.
            if (Active(caching).Where(d => d.Key == key).Select(d => (ActiveModelDownload?)d).FirstOrDefault() is { } download) // a struct: without the "?" there would always be one
            {
                (any, complete) = (true, false);
                bytes += download.BytesReceived;
                total += download.TotalBytes is > 0 and var expected ? expected : 0;
            }
            // Otherwise ask the store. A partial entry reports what it has of the expected total.
            else if (caching.Store is IResumableModelStore resumable)
            {
                var state = await resumable.GetStateAsync(key, ct).ConfigureAwait(false);
                any |= state.Exists;
                complete &= state is { Exists: true, Complete: true };
                if (!state.Exists) continue;
                bytes += state.BytesWritten;
                total += state.Complete ? state.BytesWritten : Math.Max(0, state.TotalBytes);
            }
            else if (await caching.Store.ExistsAsync(key, ct).ConfigureAwait(false)) any = true;
            else complete = false;
        }
        if (!any) return null;
        if (complete) return 1d;
        if (keys.Count > 1) total = Math.Max(total, opt.ApproxSizeBytes); // of a file that was not begun nobody knows the size yet
        return total > 0 ? Math.Clamp((double)bytes / total, 0d, 0.9999d) : 0d; // 1 is for "all of it is here"
    }

    /// <summary>
    /// The configured models whose file this device holds COMPLETE (<see cref="CachedFractionAsync"/> = 1: a finished entry in the caching source's store, not a partial
    /// or an active download), by their configured name (what <see cref="ResolveAsync"/> returns). A source that does not cache lists none. Cost: one store query per
    /// configured model (OPFS in the browser).
    /// </summary>
    public async Task<IReadOnlyList<string>> ListCachedAsync(CancellationToken ct = default)
    {
        var cached = new List<string>();
        foreach (var m in _models.Where(m => m.Chats)) // what LoadAsync loads
            if (await CachedFractionAsync(m.Name, ct).ConfigureAwait(false) == 1d) cached.Add(m.Name);
        return cached;
    }

    private IEnumerable<ActiveModelDownload> Active(ICachingModelSource caching) => Ollama == null ? caching.ActiveDownloads : caching.ActiveDownloads.Concat(Ollama.ActiveDownloads);

    private static string StoreKey(HubModelOption opt, ICachingModelSource caching) => opt.IsOllama
        ? HubModelSource.OllamaCacheKey(opt.OllamaModel!, opt.OllamaTag!, "model")
        : caching.CacheKey(opt.Repo, opt.File);

    /// <inheritdoc />
    public async Task<AiInstalledModel?> InstalledAsync(string name, CancellationToken ct = default)
    {
        if (Find(name) is not { } opt || _source is not ICachingModelSource caching) return null;
        var key = StoreKey(opt, caching);
        if (Active(caching).Any(d => d.Key == key)) return null;
        var keys = KeysOf(opt, caching); // all of its files, or a pull would not bring the one that is missing
        foreach (var part in keys)
            if (!await caching.Store.ExistsAsync(part, ct).ConfigureAwait(false)) return null;
        long size = opt.ApproxSizeBytes;
        if (caching.Store is IResumableModelStore resumable)
        {
            size = 0;
            foreach (var part in keys) size += (await resumable.GetStateAsync(part, ct).ConfigureAwait(false)).BytesWritten;
        }
        var id = caching.Store is IContentIdStore ids ? await ids.GetContentIdAsync(key, ct).ConfigureAwait(false) : null;
        // a FileModelStore keeps each entry as one file named by its key (the key its ListAsync returns is the file name)
        DateTime? modified = caching.Store is FileModelStore files && new FileInfo(Path.Combine(files.RootDirectory, key)) is { Exists: true } file ? file.LastWriteTimeUtc : null;
        return new AiInstalledModel(id?.Sha256, size, modified);
    }

    /// <summary>True when the model source keeps what it downloads.</summary>
    public bool CanChangeModels => _source is ICachingModelSource;

    /// <summary>
    /// Asked before <see cref="PullAsync"/> downloads anything: a text refuses the download and is what the client is told (no room on the disk, say); null allows it.
    /// The bytes are what is still missing. Not asked when a chat request loads a model that is not here: see <see cref="AiApiRouter.InstalledModelsOnly"/>.
    /// </summary>
    public Func<HubModelOption, long, CancellationToken, Task<string?>>? RefusePull { get; set; }

    /// <summary>Given a chat model's header before a pull downloads the rest: throws <see cref="ModelNoRoomException"/> when the device can never hold it (<see cref="ModelRegistry.MostBytes"/>).</summary>
    internal Action<string, GGUFModel, long>? CheckRoom { get; set; }

    /// <summary>Whether the device ends the page that holds more than its budget (an iPhone): prompts are then read in parts that fit in what is left.</summary>
    internal Func<bool>? MemoryHasAnEnd { get; set; }

    /// <inheritdoc />
    public async Task PullAsync(string name, Func<AiPullProgress, Task> report, CancellationToken ct = default)
    {
        var opt = Find(name) ?? await LookUpAsync(name, ct).ConfigureAwait(false) ?? throw new FileNotFoundException(HuggingFace != null && HuggingFaceModels.Split(name) != null
            ? $"Hugging Face has no GGUF file for '{name}', or it is not open to everyone."
            : Ollama != null && OllamaRegistry.Split(name) != null ? $"Ollama has no model '{name}', or it is not open to everyone."
            : $"'{name}' is not a model this server can download. It can download: {string.Join(", ", _models.Select(m => m.Name))}{(HuggingFace != null ? ", and GGUF files from Hugging Face: hf.co/owner/repo:Q4_K_M" : "")}.");
        name = opt.Name;
        if (_source is not ICachingModelSource caching) throw new NotSupportedException($"{_source.GetType().Name} does not keep what it downloads.");
        opt = await WithHelpersAsync(opt, ct).ConfigureAwait(false);
        // Files that add to what the model can do, or to its speed, and are not here
        List<(string File, long Bytes, Func<GGUFModel, bool> HasUse)> helpers = [];
        if (opt.VisionFile is { } eye && !await IsHereAsync(caching.CacheKey(opt.Repo, eye), caching, ct).ConfigureAwait(false)) helpers.Add((eye, opt.VisionBytes, GGUFGraphBuilder.TakesPictures));
        if (BringsDraftModels && opt.DraftFile is { } small && !await IsHereAsync(caching.CacheKey(opt.Repo, small), caching, ct).ConfigureAwait(false)) helpers.Add((small, opt.DraftBytes, m => DraftPart.HasUse(m) && DraftsServe?.Invoke(m) != false));
        var here = await InstalledAsync(name, ct).ConfigureAwait(false);
        if (here != null) await OnlyUsefulAsync().ConfigureAwait(false);
        if (here != null && helpers.Count == 0)
        {
            await report(new(here.Digest is { } sha ? "sha256:" + sha : opt.CacheFileHint, here.SizeBytes, here.SizeBytes)).ConfigureAwait(false);
            return;
        }
        var key = StoreKey(opt, caching);
        long started = 0;
        if (caching.Store is IResumableModelStore resumable)
            foreach (var part in KeysOf(opt, caching)) started += (await resumable.GetStateAsync(part, ct).ConfigureAwait(false)).BytesWritten;
        if (here == null && opt.Chats && CheckRoom != null && await PeekAsync(opt, ct).ConfigureAwait(false) is var (peeked, length)) CheckRoom(opt.Name, peeked, length);
        if (RefusePull != null && await RefusePull(opt, (here != null ? 0 : Math.Max(0, opt.ApproxSizeBytes - started)) + helpers.Sum(h => h.Bytes), ct).ConfigureAwait(false) is { } refusal) throw new IOException(refusal);

        string digest = (opt.IsOllama ? null : await _source.GetContentIdAsync(opt.Repo, opt.File, ct).ConfigureAwait(false)) ?? opt.CacheFileHint;
        await report(new(digest, 0, opt.ApproxSizeBytes)).ConfigureAwait(false);
        // The large file last: when that is complete, the model is.
        long before = 0;
        foreach (var (repo, file) in opt.Others) before += await FetchFileAsync(repo, file).ConfigureAwait(false);
        before += opt.IsOllama ? await FetchAsync(key, token => OpenModelAsync(opt, token)).ConfigureAwait(false) : await FetchFileAsync(opt.Repo, opt.File).ConfigureAwait(false);
        await report(new(digest, before, before)).ConfigureAwait(false);
        if (here == null) await OnlyUsefulAsync().ConfigureAwait(false);
        foreach (var (file, bytes, _) in helpers)
        {
            // The model answers already; this only adds to what it can do. Its own name, as Ollama's clients show a bar for each file.
            digest = await _source.GetContentIdAsync(opt.Repo, file, ct).ConfigureAwait(false) ?? file;
            var last = caching.CacheKey(opt.Repo, file);
            before = 0;
            long size = await FetchAsync(last, token => KeepAsync(opt.Repo, file, token), last, bytes).ConfigureAwait(false);
            await report(new(digest, size, size)).ConfigureAwait(false);
        }

        // Only the model's header says which of them the engine can use with it
        async Task OnlyUsefulAsync()
        {
            if (helpers.Count == 0) return;
            var header = await HeaderAsync(opt, ct).ConfigureAwait(false);
            helpers.RemoveAll(h => header == null || !h.HasUse(header));
        }

        async Task<long> FetchFileAsync(string repo, string file)
        {
            try { return await FetchAsync(caching.CacheKey(repo, file), token => KeepAsync(repo, file, token)).ConfigureAwait(false); }
            catch (Exception ex) when (opt.Parts.Count > 1 && ex is FileNotFoundException or HttpRequestException { StatusCode: System.Net.HttpStatusCode.NotFound })
            {
                throw new FileNotFoundException($"'{opt.Name}' is cut into {opt.Parts.Count} files, and one of them is not there: {file}", file, ex);
            }
        }

        // A load may go on without a stored file, a pull may not: that is all it is for.
        Task<Stream> KeepAsync(string repo, string file, CancellationToken token) => _source is HubModelSource keeper ? keeper.OpenAsync(repo, file, null, true, token) : _source.OpenAsync(repo, file, token);

        async Task<long> FetchAsync(string part, Func<CancellationToken, Task<Stream>> open, string? alone = null, long expected = 0)
        {
            var (main, whole) = alone != null ? (alone, expected) : (key, opt.ApproxSizeBytes);
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var opening = open(stop.Token);
            try
            {
                // The bytes come from the source's own list, which every ICachingModelSource has; reported from here alone, so never two writes at once.
                while (await Task.WhenAny(opening, Task.Delay(250, CancellationToken.None)).ConfigureAwait(false) != opening)
                    foreach (var d in Active(caching))
                        if (d.Key == part) await report(new(digest, before + d.BytesReceived, part == main && d.TotalBytes > 0 ? before + d.TotalBytes : whole)).ConfigureAwait(false);
            }
            catch
            {
                stop.Cancel();
                try { (await opening.ConfigureAwait(false)).Dispose(); } catch { /* it was stopped; what counts is why */ }
                throw;
            }
            await using var file = await opening.ConfigureAwait(false);
            // A source that finds the storage full may give the file straight from the network
            if (!await IsHereAsync(part, caching, ct).ConfigureAwait(false)) throw new IOException($"'{name}' was not saved: the storage has no room for it, or refused it. Free some space and pull it again.");
            return file.Length;
        }
    }

    /// <inheritdoc />
    public async Task<AiModelUpdate?> CheckUpdateAsync(string name, CancellationToken ct = default) => (await CheckUpdatesAsync([name], ct).ConfigureAwait(false)).FirstOrDefault();

    /// <inheritdoc />
    public async Task<IReadOnlyList<AiModelUpdate>> CheckUpdatesAsync(IReadOnlyList<string> names, CancellationToken ct = default)
    {
        if (_source is not ICachingModelSource caching) return [];
        List<AiModelUpdate> all = [];
        List<(HubModelOption Model, List<(string Repo, string File)> Files)> hub = [];
        foreach (var opt in names.Select(Find).OfType<HubModelOption>().DistinctBy(m => m.Name))
        {
            if (await InstalledAsync(opt.Name, ct).ConfigureAwait(false) is not { } here) continue;
            if (!opt.IsOllama) hub.Add((opt, await FilesHereAsync(opt, caching, ct).ConfigureAwait(false)));
            else if (Ollama != null) all.Add(await OllamaUpdateAsync(opt, here, Ollama, ct).ConfigureAwait(false));
        }
        Dictionary<(string Repo, string File), ModelFileUpdate> found = [];
        foreach (var repo in hub.SelectMany(m => m.Files).Distinct().GroupBy(f => f.Repo))
            foreach (var file in await _source.CheckForUpdatesAsync(repo.Key, [.. repo.Select(f => f.File)], ct).ConfigureAwait(false)) found[(repo.Key, file.File)] = file;
        foreach (var (opt, files) in hub)
        {
            var its = files.Select(f => found[f]).ToList();
            var update = new AiModelUpdate(opt.Name, null, [.. its.Select(f => new AiFileUpdate(f.File, f.State switch { ModelFileState.Same => AiUpdateState.Same, ModelFileState.Newer => AiUpdateState.Newer, _ => AiUpdateState.Unknown },
                f.PublishedBytes ?? 0, f.PublishedAt) { CanBeChecked = f.State == ModelFileState.Unknown && f.StoredSha256 == null && caching.Store is IContentIdStore })]);
            all.Add(update.State == AiUpdateState.Unknown ? update with { Why = its.First(f => f.State == ModelFileState.Unknown).Why } : update);
        }
        return all;
    }

    /// <inheritdoc />
    public async Task<AiModelUpdate?> CheckStoredAsync(string name, Func<AiPullProgress, Task> report, CancellationToken ct = default)
    {
        if (Find(name) is { IsOllama: false } opt && _source is ICachingModelSource { Store: IContentIdStore ids } caching && await InstalledAsync(name, ct).ConfigureAwait(false) != null)
            foreach (var (repo, file) in await FilesHereAsync(opt, caching, ct).ConfigureAwait(false))
            {
                var key = caching.CacheKey(repo, file);
                if (await ids.GetContentIdAsync(key, ct).ConfigureAwait(false) != null) continue;
                long size = caching.Store is IResumableModelStore resumable ? (await resumable.GetStateAsync(key, ct).ConfigureAwait(false)).BytesWritten : 0;
                var read = new BytesRead();
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var hashing = _source.HashStoredAsync(repo, file, read, stop.Token);
                try
                {
                    // reported from here alone, so never two writes at once
                    do await report(new(file, read.Bytes, size)).ConfigureAwait(false);
                    while (await Task.WhenAny(hashing, Task.Delay(250, CancellationToken.None)).ConfigureAwait(false) != hashing);
                }
                catch
                {
                    stop.Cancel();
                    try { await hashing.ConfigureAwait(false); } catch { /* it was stopped; what counts is why */ }
                    throw;
                }
                if (await hashing.ConfigureAwait(false) != null) await report(new(file, size, size)).ConfigureAwait(false);
            }
        return await CheckUpdateAsync(name, ct).ConfigureAwait(false);
    }

    private sealed class BytesRead : IProgress<long>
    {
        private long _bytes;
        public long Bytes => Volatile.Read(ref _bytes);
        public void Report(long value) => Volatile.Write(ref _bytes, value);
    }

    // What an update of a model from Hugging Face is about: its own files, and of those it shares with others the ones that are here and that it has a use for.
    private async Task<List<(string Repo, string File)>> FilesHereAsync(HubModelOption opt, ICachingModelSource caching, CancellationToken ct)
    {
        List<(string Repo, string File)> files = [.. opt.Others, (opt.Repo, opt.File)];
        foreach (var (file, hasUse) in new (string?, Func<GGUFModel, bool>)[] { (opt.VisionFile, GGUFGraphBuilder.TakesPictures), (opt.DraftFile, DraftPart.HasUse) })
            if (file != null && await IsHereAsync(caching.CacheKey(opt.Repo, file), caching, ct).ConfigureAwait(false) && await HeaderAsync(opt, ct).ConfigureAwait(false) is { } header && hasUse(header)) files.Add((opt.Repo, file));
        return files;
    }

    // The manifest alone says it: each file has its sha256 recorded with the download
    private static async Task<AiModelUpdate> OllamaUpdateAsync(HubModelOption opt, AiInstalledModel here, OllamaRegistry registry, CancellationToken ct)
    {
        var tag = $"{opt.OllamaModel}:{opt.OllamaTag}";
        AiModelUpdate Unknown(string why) => new(opt.Name, why, [new(tag, AiUpdateState.Unknown, 0, null)]);
        if (here.Digest is not { } sha) return Unknown("It was not recorded which version was downloaded.");
        OllamaFile? now;
        try { now = await registry.FindAsync(tag, ct).ConfigureAwait(false); }
        catch (InvalidDataException) { return Unknown("Ollama offers this model in another form now, which this engine cannot read."); }
        catch (Exception ex) when (ex is HttpRequestException or TimeoutException || ex is OperationCanceledException && !ct.IsCancellationRequested) { return Unknown("Ollama did not answer."); }
        if (now == null) return Unknown("Ollama does not offer this model any more.");
        // The manifest has no date of the file
        return new(opt.Name, null, [new(tag, now.Digest == "sha256:" + sha ? AiUpdateState.Same : AiUpdateState.Newer, now.SizeBytes, null)]);
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<(string Repo, string File), (bool NoVision, bool NoDraft)> _lookedFor = [];     // on Hugging Face, and what is not there

    /// <summary>
    /// Whether a pull brings the small model that drafts for a large one as well (<see cref="HubModelOption.DraftFile"/>, 93 to 490 MB for Gemma 4). Default: not in a browser, where few graphics cards gain
    /// from drafts; <see cref="AiWorkerServer"/> asks its own. False for a host whose device does not (<see cref="GgufGenerator.DraftModelServes"/>).
    /// </summary>
    public bool BringsDraftModels { get; set; } = !OperatingSystem.IsBrowser();

    /// <summary>With <see cref="BringsDraftModels"/>: whether this model, of which only the header is read, gets faster with one on the host's device. Null: every model that has one.</summary>
    public Func<GGUFModel, bool>? DraftsServe { get; set; }

    /// <summary>
    /// The same model with its vision file and its draft model, if its repository has them: a model that was pulled before versions knew these files, or that the host listed itself. Without a connection the model stays as it is known.
    /// </summary>
    private async Task<HubModelOption> WithHelpersAsync(HubModelOption opt, CancellationToken ct, bool drafts = false)
    {
        if (HuggingFace == null || opt.IsOllama || !opt.Chats || opt.FilesOf != null || HuggingFaceModels.IsUsersFile(opt.Repo)) return opt;
        var gone = _lookedFor.GetValueOrDefault((opt.Repo, opt.File));
        if ((opt.VisionFile != null || gone.NoVision) && (opt.DraftFile != null || gone.NoDraft || !(BringsDraftModels || drafts))) return opt;
        try
        {
            if ((await HuggingFace.FilesAsync(opt.Repo, ct).ConfigureAwait(false)).FirstOrDefault(f => f.File == opt.File) is not { } file)
            {
                _lookedFor[(opt.Repo, opt.File)] = (true, true);
                return opt;
            }
            _lookedFor[(opt.Repo, opt.File)] = (file.VisionFile == null, file.DraftFile == null);
            var more = opt;
            if (more.VisionFile == null && file.VisionFile != null) more = more with { VisionFile = file.VisionFile, VisionBytes = file.VisionBytes };
            if (more.DraftFile == null && file.DraftFile != null) more = more with { DraftFile = file.DraftFile, DraftBytes = file.DraftBytes };
            if (ReferenceEquals(more, opt)) return opt;
            Add(more);
            OnFound?.Invoke(more);
            return more;
        }
        catch (Exception ex) when (ex is HttpRequestException or FileNotFoundException or IOException or System.Text.Json.JsonException || (ex is TaskCanceledException && !ct.IsCancellationRequested)) { return opt; }
    }

    private static async Task<bool> IsHereAsync(string key, ICachingModelSource caching, CancellationToken ct) => caching.Store is IResumableModelStore resumable
        ? await resumable.GetStateAsync(key, ct).ConfigureAwait(false) is { Exists: true, Complete: true } : await caching.Store.ExistsAsync(key, ct).ConfigureAwait(false);

    private async Task<Stream?> OpenVisionAsync(HubModelOption opt, ModelSettings? settings, CancellationToken ct)
    {
        if (opt.VisionFile is not { } file) return null;
        // Only when the user asked for it is a file of a gigabyte fetched by a question.
        if (settings?.Pictures != true && _source is ICachingModelSource caching && !await IsHereAsync(caching.CacheKey(opt.Repo, file), caching, ct).ConfigureAwait(false)) return null;
        return await _source.OpenAsync(opt.Repo, file, ct).ConfigureAwait(false);
    }

    private async Task<Stream?> OpenDraftAsync(HubModelOption opt, ModelSettings? settings, CancellationToken ct)
    {
        if (opt.DraftFile is not { } file) return null;
        if (settings?.Drafts != true && _source is ICachingModelSource caching && !await IsHereAsync(caching.CacheKey(opt.Repo, file), caching, ct).ConfigureAwait(false)) return null;
        return await _source.OpenAsync(opt.Repo, file, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task<long> EstimateDeviceBytesAsync(string name, int maxSeqLen, CancellationToken ct = default) => EstimateDeviceBytesAsync(name, maxSeqLen, null, ct);

    /// <summary>
    /// Of a model that is here, what its header says: the weights, the memory for a chat of <paramref name="maxSeqLen"/> tokens and what it works with. Of one that is not, its files' size alone, and nothing is
    /// downloaded for more. The part that sees counts when the load would take it.
    /// </summary>
    public async Task<long> EstimateDeviceBytesAsync(string name, int maxSeqLen, ModelSettings? settings, CancellationToken ct = default)
    {
        if (Find(name) is not { } opt) return 0;
        bool sees = opt.VisionFile is { } eye && settings?.Pictures != false
            && (settings?.Pictures == true || _source is not ICachingModelSource caching || await IsHereAsync(caching.CacheKey(opt.Repo, eye), caching, ct).ConfigureAwait(false));
        long eyes = sees ? opt.VisionBytes : 0;
        // Asked again and again by an app that shows whether a model fits, so the header, with its whole vocabulary, is read once for the same question
        var question = (opt.Repo, opt.File, maxSeqLen, settings, eyes);
        if (_estimated is { } known && known.Question == question) return known.Bytes;
        if (opt is { Chats: true, FilesOf: null } && await InstalledAsync(opt.Name, ct).ConfigureAwait(false) is { SizeBytes: > 0 } here && await HeaderAsync(opt, ct).ConfigureAwait(false) is { } header)
        {
            long bytes = ModelSize.Estimate(header, here.SizeBytes, maxSeqLen, settings, eyes);
            _estimated = new(question, bytes);
            return bytes;
        }
        return opt.ApproxSizeBytes + eyes;
    }

    private sealed record Estimated((string Repo, string File, int Length, ModelSettings? Settings, long Eyes) Question, long Bytes);
    private volatile Estimated? _estimated;

    private static List<string> KeysOf(HubModelOption opt, ICachingModelSource caching) => [.. opt.Others.Select(f => caching.CacheKey(f.Repo, f.File)), StoreKey(opt, caching)];

    /// <inheritdoc />
    public async Task<bool> DeleteAsync(string name, CancellationToken ct = default)
    {
        if (Find(name) is not { } opt) return false;
        if (opt.FilesOf != null)
        {
            Remove(opt.Name);
            OnDeleted?.Invoke(opt.Name);
            return true;
        }
        if (_source is not ICachingModelSource caching) throw new NotSupportedException($"{_source.GetType().Name} does not keep what it downloads.");
        var keys = KeysOf(opt, caching);
        if (opt.VisionFile is { } eye && await IsLastWithAsync(eye, m => m.VisionFile, GGUFGraphBuilder.TakesPictures).ConfigureAwait(false)) keys.Add(caching.CacheKey(opt.Repo, eye));
        if (opt.DraftFile is { } small && await IsLastWithAsync(small, m => m.DraftFile, DraftPart.HasUse).ConfigureAwait(false)) keys.Add(caching.CacheKey(opt.Repo, small));
        if (Active(caching).Any(d => keys.Contains(d.Key))) throw new InvalidOperationException($"'{opt.Name}' is being downloaded right now.");
        bool here = false;
        foreach (var key in keys)
            here |= caching.Store is IResumableModelStore resumable
                ? (await resumable.GetStateAsync(key, ct).ConfigureAwait(false)).Exists
                : await caching.Store.ExistsAsync(key, ct).ConfigureAwait(false);
        if (!here) return false;
        foreach (var key in keys) await caching.Store.RemoveAsync(key, ct).ConfigureAwait(false);
        OnDeleted?.Invoke(opt.Name);
        return true;

        // The quantizations of a model share these files. A model that takes no pictures has no use for the one that sees, though it lies in the same repository.
        async Task<bool> IsLastWithAsync(string file, Func<HubModelOption, string?> its, Func<GGUFModel, bool> hasUse)
        {
            foreach (var other in _models)
                if (other.Repo == opt.Repo && other.File != opt.File && its(other) == file && await InstalledAsync(other.Name, ct).ConfigureAwait(false) != null
                    && await HeaderAsync(other, ct).ConfigureAwait(false) is { } header && hasUse(header)) return false;
            return true;
        }
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> _mostTokens = new(StringComparer.Ordinal);

    /// <summary>From the header of a model that is here. Nothing is downloaded for it.</summary>
    public async Task<int?> MostTokensAsync(string name, CancellationToken ct = default)
    {
        if (Find(name) is not { FilesOf: null } opt || _source is not ICachingModelSource caching) return null;
        if (_mostTokens.TryGetValue(opt.Name, out int known)) return known;
        if (!await IsHereAsync(StoreKey(opt, caching), caching, ct).ConfigureAwait(false)) return null;
        try
        {
            await using var model = await OpenModelAsync(opt, ct).ConfigureAwait(false);
            if (await GGUFParser.ParseHeaderAsync(model, ct).ConfigureAwait(false) is not { ContextLength: > 0 } header) return null;
            return _mostTokens[opt.Name] = (int)Math.Min(header.ContextLength, int.MaxValue);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { return null; }   // the load says what is wrong with the file
    }

    /// <inheritdoc />
    public async Task<(GGUFModel Header, long FileBytes)?> ReadHeaderAsync(string name, CancellationToken ct = default)
    {
        if (Find(name) is not { Chats: true } opt) return null;
        // This can be the model's download, which a UI shows as it shows the load
        LoadingModel = opt.Name;
        try
        {
            OnLoadProgress?.Invoke("fetch", 0);
            await using var model = await OpenModelAsync(opt, ct).ConfigureAwait(false);
            return (await GGUFParser.ParseHeaderAsync(model, ct).ConfigureAwait(false), model.Length);
        }
        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or EndOfStreamException or OverflowException) { return null; }   // the load says what is wrong with the file
        finally { LoadingModel = ""; OnLoadProgress?.Invoke("idle", 100); }
    }

    public async Task<(GGUFModel Header, long FileBytes)?> PeekHeaderAsync(string name, CancellationToken ct = default)
        => Find(name) is not { Chats: true } opt ? null : await InstalledAsync(opt.Name, ct).ConfigureAwait(false) != null ? await ReadHeaderAsync(opt.Name, ct).ConfigureAwait(false) : await PeekAsync(opt, ct).ConfigureAwait(false);

    // Of a model that is not here. Only in a browser, from the places it reads from in parts; an Ollama model is looked at when it is here.
    private async Task<(GGUFModel Header, long FileBytes)?> PeekAsync(HubModelOption opt, CancellationToken ct)
    {
        if (opt.IsOllama || _source is not HubModelSource hub) return null;
        try
        {
            await using var file = await GGUFSplitStream.OpenAsync(opt.File, async part => await hub.OpenForInspectionAsync(opt.Repo, part, ct).ConfigureAwait(false)).ConfigureAwait(false);
            return (await GGUFParser.ParseHeaderAsync(file, ct).ConfigureAwait(false), file.Length);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { return null; }   // offline, or a broken file: the download says so, in its own words
    }

    // For a model that is here: its header says whether a part that sees, or a draft model, would be of any use. Null: it cannot be read.
    private async Task<GGUFModel?> HeaderAsync(HubModelOption opt, CancellationToken ct)
    {
        try
        {
            await using var model = await OpenModelAsync(opt, ct).ConfigureAwait(false);    // files that do not belong together are noticed here
            return await GGUFParser.ParseHeaderAsync(model, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or NotSupportedException or EndOfStreamException or OverflowException) { return null; }   // the load says what is wrong with the file
    }

    /// <summary>Name, size, purpose and how much is cached - what a picker needs before asking.</summary>
    /// <remarks>
    /// The size is the CONFIGURED figure (<c>ApproxSizeBytes</c>), which is hand-entered and worth checking
    /// against the published file.
    /// </remarks>
    public async Task<IReadOnlyList<(string Name, long SizeBytes, string Description, double? CachedFraction)>>
        CatalogueAsync(CancellationToken ct = default)
    {
        var rows = new List<(string, long, string, double?)>(_models.Count);
        foreach (var m in _models)
            rows.Add((m.Name, m.ApproxSizeBytes, m.Description,
                await CachedFractionAsync(m.Name, ct).ConfigureAwait(false)));
        return rows;
    }
    public Task<LoadedModel> LoadAsync(string name, Accelerator accelerator, int maxSeqLen,
        bool enableWebGPUDecodeCapture, CancellationToken ct = default)
        => LoadAsync(name, accelerator, maxSeqLen, enableWebGPUDecodeCapture, null, ct);

    /// <inheritdoc />
    public Task<LoadedModel> LoadAsync(string name, Accelerator accelerator, int maxSeqLen,
        bool enableWebGPUDecodeCapture, SpawnDev.ILGPU.ML.Training.LoraAdapterSet? lora, CancellationToken ct = default)
        => LoadAsync(name, accelerator, maxSeqLen, enableWebGPUDecodeCapture, lora, null, ct);

    /// <inheritdoc />
    public async Task<LoadedModel> LoadAsync(string name, Accelerator accelerator, int maxSeqLen,
        bool enableWebGPUDecodeCapture, SpawnDev.ILGPU.ML.Training.LoraAdapterSet? lora, ModelSettings? settings, CancellationToken ct = default)
    {
        var opt = Find(name)
            ?? throw new FileNotFoundException($"Model '{name}' is not in the hub model list.");
        if (!opt.Chats) throw new NotSupportedException($"\"{opt.Name}\" does not support chat");
        LoadingModel = opt.Name;
        try
        {
            return await LoadCoreAsync(opt, accelerator, maxSeqLen, enableWebGPUDecodeCapture, lora, settings, ct)
                .ConfigureAwait(false);
        }
        finally
        {
            // 🔴 In a finally, always. A load that throws in "upload" would otherwise leave a progress UI
            // reporting a stage that stopped running, which is a frozen bar over a failed request.
            LoadingModel = "";
            OnLoadProgress?.Invoke("idle", 100);
        }
    }

    private async Task<LoadedModel> LoadCoreAsync(HubModelOption opt, Accelerator accelerator, int maxSeqLen,
        bool enableWebGPUDecodeCapture, SpawnDev.ILGPU.ML.Training.LoraAdapterSet? lora, ModelSettings? settings, CancellationToken ct)
    {
        // ⚠️ REPORTED BEFORE THE AWAIT, not after. Opening the stream is where a cold model spends its
        // download - MEASURED 44.4 s for 1.83 GB - and a stage announced only on the way out would leave
        // exactly that stretch unreported, which is the stretch the user is staring at.
        OnLoadProgress?.Invoke("fetch", 0);
        long asked = Stopwatch.GetTimestamp();
        var stream = await OpenModelAsync(opt, ct).ConfigureAwait(false);
        double Since(long from) => Stopwatch.GetElapsedTime(from).TotalMilliseconds;
        double opened = Since(asked);
        try
        {
            stream.Seek(0, SeekOrigin.Begin);
            var gguf = await GGUFParser.ParseHeaderAsync(stream, ct).ConfigureAwait(false);
            VisionPart.MarkTokens(gguf);
            Console.WriteLine($"[SpawnDev.AI] {opt.Name}: opened in {opened:F0} ms, header {GGUFParser.LastHeaderReadMs:F0} read + {GGUFParser.LastHeaderScanMs:F0} scanned + {GGUFParser.LastHeaderParseMs:F0} parsed ms");
            int ctxCap = gguf.ContextLength > 0 ? Math.Min((int)gguf.ContextLength, maxSeqLen) : maxSeqLen;
            // The weights stream JS -> GPU on either engine (no managed copy); the generator owns the stream from here (ownsStream).
            // Asked for by the settings, but nobody has looked for it: the model was pulled before versions knew these files
            if (settings?.Pictures == true && GGUFGraphBuilder.TakesPictures(gguf) || settings?.Drafts == true && DraftPart.HasUse(gguf)) opt = await WithHelpersAsync(opt, ct, settings?.Drafts == true).ConfigureAwait(false);
            async Task<bool> EyeIsHereAsync(HubModelOption? of, CancellationToken stop) => _source is ICachingModelSource caching && of?.VisionFile is { } file && await IsHereAsync(caching.CacheKey(opt.Repo, file), caching, stop).ConfigureAwait(false);
            // Asked before it is opened, and of what this load knows: a pull can bring the file while the model loads, and that is news for this model, too.
            bool eyeWasHere = await EyeIsHereAsync(opt, ct).ConfigureAwait(false);
            var (eye, again, blind) = await VisionPart.OpenAsync(gguf, [stop => OpenVisionAsync(opt, settings, stop)], Engine, settings, ct).ConfigureAwait(false);
            await using var _ = eye;     // (read during the load only)
            await using var small = await DraftPart.OpenAsync(gguf, stream.Length, [stop => OpenDraftAsync(opt, settings, stop)], accelerator, ctxCap, settings, lora != null, ct).ConfigureAwait(false);
            var gen = await GgufGenerator.CreateAsync(accelerator, stream, ctxCap, model: gguf, onProgress: OnLoadProgress, mmproj: settings?.Pictures == true ? eye : null, pictures: eye != null, draftModel: small,
                engine: Engine, ownsStream: true, ct: ct, lora: lora, passes: opt.Passes,
                expertCacheBytes: settings?.ExpertCacheBytes, drafts: settings?.Drafts, kvPrecision: settings?.KvPrecision ?? SpawnDev.ILGPU.ML.Kernels.KVCachePrecision.F16).ConfigureAwait(false);
            gen.EnableWebGPUDecodeCapture = enableWebGPUDecodeCapture;
            DraftPart.TellOwn(gguf, gen, settings);
            if (MemoryHasAnEnd?.Invoke() == true && gen.BatchDecoder is { } reader) reader.PromptWithinBudget = true;
            Console.WriteLine($"[SpawnDev.AI] {opt.Name}: decoding with {gen.Engine}{(gen.EngineReason.Length > 0 ? " (" + gen.EngineReason + ")" : "")}");
            var can = GgufFiles.With(GgufFiles.Capabilities, gguf, again != null);
            _thinks[opt.Name] = can.Contains("thinking");
            return new LoadedModel
            {
                Info = new AiModelInfo(opt.Name, opt.ApproxSizeBytes > 0 ? opt.ApproxSizeBytes : stream.Length,
                    string.IsNullOrEmpty(gguf.Architecture) ? "gguf" : gguf.Architecture,
                    OllamaCacheModelProvider.QuantOf(opt.IsOllama ? opt.Name : opt.File), gguf.ContextLength,
                    can),
                Gguf = gguf,
                Session = gen.Engine == GgufEngine.Generator ? gen.Session : null,
                Generator = gen,       // owns the delivery stream now (ownsStream): it lives and dies with the loaded model
                Tokenizer = gen.Tokenizer,
                BlindBecause = blind,
                SeeingPart = gen.Vision == null ? again : null,
                SeeingPartCame = blind != null && settings?.Pictures != false && !eyeWasHere ? stop => EyeIsHereAsync(Find(opt.Name), stop) : null,
                Format = ChatTemplates.DetectChatFormat(gguf),
            };
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    /// <summary>The GGUF file of a chat model of the list, for whoever has to read it: <see cref="AiTrainingEngine"/>. The caller disposes it.</summary>
    /// <exception cref="FileNotFoundException">There is no such model in the list.</exception>
    public Task<Stream> OpenAsync(string name, CancellationToken ct = default) => Find(name) is not { } opt ? throw new FileNotFoundException($"Model '{name}' is not in the hub model list.")
        : !opt.Chats ? throw new NotSupportedException($"\"{opt.Name}\" does not support chat") : OpenModelAsync(opt, ct);

    // Plain HTTP into OPFS. A range request fetches only what is read.
    // Ollama addressing (model:tag/layer) is deliberately outside IModelSource - it is not repo/path, and
    // pretending otherwise would force every implementer to honour a shape it does not have. So it is a
    // capability test, with a message that names the actual limitation rather than a cast failure.
    private async Task<Stream> OpenModelAsync(HubModelOption opt, CancellationToken ct) => opt.IsOllama
        ? _source is HubModelSource hub
            ? await hub.OpenOllamaAsync(opt.OllamaModel!, opt.OllamaTag!, "model", cancellationToken: ct)
                .ConfigureAwait(false)
            : Ollama is { } registry && _source is ICachingModelSource { Store: IResumableModelStore store } caching
            ? await registry.OpenAsync(opt.OllamaModel!, opt.OllamaTag!, store, StoreKey(opt, caching), ct).ConfigureAwait(false)
            : throw new NotSupportedException(
                $"'{opt.Name}' comes from the ollama registry, which this model source does not serve " +
                $"({_source.GetType().Name}). Use HubModelSource, set {nameof(Ollama)}, or configure the model by its " +
                "HuggingFace repo/file coordinates instead.")
        // Several files are read as one stream. Such a model is large, and one with experts goes on reading them while it answers, so the browser has to have stored them.
        : opt.Parts.Count > 1 && _source is HubModelSource keeper ? await keeper.OpenGgufAsync(opt.Repo, opt.File, null, mustStore: true, ct).ConfigureAwait(false)
        : await _source.OpenGgufAsync(opt.Repo, opt.File, ct).ConfigureAwait(false);

    /// <summary>Which decoder a loaded model uses (see <see cref="OllamaCacheModelProvider.Engine"/>). Default <see cref="GgufEngine.Auto"/>.</summary>
    public GgufEngine Engine { get; set; } = GgufEngine.Auto;

    private HubModelOption? Find(string name)
    {
        var models = _models;
        if (models.FirstOrDefault(m => string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase)) is { } exact) return exact;
        // "all-minilm:latest" is "all-minilm", as with Ollama
        if (name.EndsWith(":latest", StringComparison.OrdinalIgnoreCase)) return Find(name[..^":latest".Length]);
        // and "gemma4" is "gemma4:latest"
        if (models.FirstOrDefault(m => m.IsOllama && string.Equals(m.Name, name + ":latest", StringComparison.OrdinalIgnoreCase)) is { } latest) return latest;
        // "hf.co/owner/repo" and "huggingface.co/owner/repo:Q4_K_M" mean what a pull of that name brought here
        if (HuggingFaceModels.Split(name) is not (var repo, var tag)) return null;
        return models.FirstOrDefault(m => string.Equals(m.Repo, repo, StringComparison.OrdinalIgnoreCase) && (tag == null || HuggingFaceModels.Means(tag, m.Name, m.File)));
    }
}
