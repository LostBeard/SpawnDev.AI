using System.Text.RegularExpressions;
using ILGPU.Runtime;
using SpawnDev.ILGPU.ML.GGUF;
using SpawnDev.ILGPU.ML.Pipelines;
using SpawnDev.ILGPU.ML.Preprocessing;

namespace SpawnDev.AI.Server;

/// <summary>A GGUF file on this disk that another program downloaded.</summary>
/// <param name="Name">What clients ask for. From Ollama's folder its own name (<c>qwen3:4b</c>); from a folder laid out like Hugging Face the name Ollama gives such a
/// file (<c>hf.co/Qwen/Qwen3-4B-GGUF:Q4_K_M</c>); from any other folder the file's name without its ending.</param>
/// <param name="Path">The file, of a model that is cut into several the first one. It is read where it lies, never copied, changed or deleted.</param>
/// <param name="SizeBytes">Of all its files.</param>
/// <param name="Owner">Whose folder it is: "Ollama", "LM Studio", "Hugging Face", "Unsloth", or the folder itself.</param>
public sealed record LocalModel(string Name, string Path, long SizeBytes, DateTime ModifiedUtc, string Owner)
{
    /// <summary>sha256 of the manifest for a model of Ollama's, as Ollama shows it. Null when nobody recorded one.</summary>
    public string? Digest { get; init; }
    /// <summary>The model's own sampling defaults (Ollama's "params" layer).</summary>
    public string? DefaultOptionsJson { get; init; }
    /// <summary>All files of the model, in order. Large ones are cut into several (<c>name-00001-of-00003.gguf</c>), and the engine reads them as one.</summary>
    public IReadOnlyList<string> Parts { get => field ?? [Path]; init; }
    /// <summary>Files beside it that may hold the part of it that sees (mmproj), the likeliest first. Which one belongs to it, if any, is known when it is loaded.</summary>
    public IReadOnlyList<string> VisionFiles { get; init; } = [];
    /// <summary>Files beside it that may be the small model that drafts for it (mtp-*.gguf), the likeliest first.</summary>
    public IReadOnlyList<string> DraftFiles { get; init; } = [];

    /// <summary>The repository it came from (<c>owner/repo</c>), when its folder says so.</summary>
    public string? Repo { get; init; }
    /// <summary>What comes before a file's name in the repository, in the paths of <see cref="LocalModels.FindInAsync"/>.</summary>
    internal string RepoRoot { get; init; } = "";
    /// <summary>The names of its files where the paths do not have them: blobs of Hugging Face's cache. One blob can be a part of several models, and has another name in each.</summary>
    internal IReadOnlyDictionary<string, string>? ListedAs { get; init; }

    /// <summary>Its bytes, all files as one stream. Others may delete them meanwhile, as Ollama does with a model it is told to remove: the name goes at once, the bytes when the stream is closed.</summary>
    public Stream OpenRead() => GgufFiles.Open(Parts);
}

/// <summary>Finds the models that other programs keep on this computer. Only names and sizes are read, no file is opened except Ollama's small manifests and the place where Unsloth's program notes its folders.</summary>
public static partial class LocalModels
{
    /// <summary>The folders of Ollama, LM Studio, Hugging Face and Unsloth, where they are by default or where the programs' own variables and settings say. A folder that is not there has none. Unsloth's program can look in the
    /// others' folders: a file of theirs is not named a second time.</summary>
    public static IReadOnlyList<LocalModel> FindAll() => WithUnsloth([.. FindOllama(), .. FindLmStudio(), .. FindHuggingFace()], FindUnsloth());
    internal static IReadOnlyList<LocalModel> WithUnsloth(IReadOnlyList<LocalModel> others, IReadOnlyList<LocalModel> unsloth) { var known = others.SelectMany(m => m.Parts).ToHashSet(Paths); return [.. others, .. unsloth.Where(m => !known.Contains(m.Path))]; }

    /// <param name="root">Default: <see cref="OllamaModelStore.DefaultRoot"/> (<c>OLLAMA_MODELS</c>, or <c>.ollama/models</c> in the user's folder).</param>
    public static IReadOnlyList<LocalModel> FindOllama(string? root = null) => [.. new OllamaModelStore(root).List().Select(OfOllama)];
    private static LocalModel OfOllama(OllamaModel m) => new(m.Name, m.GgufPath, m.GgufSize, m.ModifiedUtc, "Ollama") { Digest = m.ManifestDigest, DefaultOptionsJson = m.ParamsJson, VisionFiles = m.MmprojPath is { } eye ? [eye] : [] };

    /// <summary>LM Studio's folder: <c>owner/repo/file.gguf</c>.</summary>
    /// <param name="root">Default: <c>.lmstudio/models</c> in the user's folder, or the older <c>.cache/lm-studio/models</c>.</param>
    public static IReadOnlyList<LocalModel> FindLmStudio(string? root = null)
    {
        root ??= new[] { InHome(".lmstudio", "models"), InHome(".cache", "lm-studio", "models") }.FirstOrDefault(Directory.Exists);
        if (root == null) return [];
        return Files(root, "LM Studio", file => file.Split('/') is [var owner, var repo, _] ? $"{owner}/{repo}" : null);
    }

    /// <summary>Hugging Face's cache: <c>models--owner--repo/snapshots/revision/file.gguf</c>. Of several revisions of a file the newest counts.</summary>
    /// <param name="root">Default: <c>HF_HUB_CACHE</c>, <c>HF_HOME/hub</c>, or <c>.cache/huggingface/hub</c> in the user's folder.</param>
    public static IReadOnlyList<LocalModel> FindHuggingFace(string? root = null)
    {
        root ??= Variable("HF_HUB_CACHE") ?? (Variable("HF_HOME") is { } home ? System.IO.Path.Combine(home, "hub") : InHome(".cache", "huggingface", "hub"));
        return Files(root, "Hugging Face", file => file.Split('/') is [var repo, "snapshots", _, ..] ? RepoOfCache(repo) : null);
    }

    /// <summary>owner/repo from the name of a folder in Hugging Face's cache, or null.</summary>
    private static string? RepoOfCache(string folder) => folder.Split("--") is ["models", var owner, .. var name] && name.Length > 0 ? $"{owner}/{string.Join("--", name)}" : null;

    /// <summary>Any folder with GGUF files, its subfolders included.</summary>
    public static IReadOnlyList<LocalModel> FindFolder(string root) => Files(root, root, _ => null);

    private static List<LocalModel> Files(string root, string owner, Func<string, string?> repoOf)
    {
        if (!Directory.Exists(root)) return [];
        // A folder we may not read is somebody else's business; the others still count. Hugging Face's cache links to its blobs, so links are followed for files, not for folders.
        var all = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = 0, MaxRecursionDepth = 8 };
        return Group([.. Directory.EnumerateFiles(root, "*.gguf", all).Select(p => System.IO.Path.GetRelativePath(root, p).Replace(System.IO.Path.DirectorySeparatorChar, '/'))], path => (owner, repoOf(path), ""),
            path => Real(System.IO.Path.Combine(root, path.Replace('/', System.IO.Path.DirectorySeparatorChar))) is { } real ? (real.FullName, real.Length, real.LastWriteTimeUtc) : null);

        static FileInfo? Real(string path)
        {
            try
            {
                var info = new FileInfo(path);
                if (info.LinkTarget != null) info = info.ResolveLinkTarget(true) as FileInfo ?? info;
                return info is { Exists: true, Length: > 0 } ? info : null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        }
    }

    /// <summary>The models among GGUF files.</summary>
    /// <param name="paths">From the searched folder on, with "/" between the names.</param>
    /// <param name="placeOf">Whose folder a file is in, its repository if that is known, and the part of the path that comes before the file's name in the repository.</param>
    /// <param name="real">The file itself: where it is read, its length and its time; null when it is empty or not there.</param>
    /// <param name="names">Some files are read under another path than they are listed by: remember both.</param>
    private static List<LocalModel> Group(IReadOnlyList<string> paths, Func<string, (string Owner, string? Repo, string Root)> placeOf, Func<string, (string Path, long Length, DateTime Modified)?> real, bool names = false)
    {
        var found = new Dictionary<string, LocalModel>(StringComparer.OrdinalIgnoreCase);
        var eyes = paths.Where(VisionPart.Is).ToLookup(Above, StringComparer.OrdinalIgnoreCase);
        var drafts = paths.Where(DraftPart.Is).ToLookup(Above, StringComparer.OrdinalIgnoreCase);
        foreach (var path in paths)
        {
            var file = System.IO.Path.GetFileNameWithoutExtension(path);
            if (IsHelper(file)) continue;   // not a model by itself
            // A model in several files goes by its first one, and is there when all of them are: a download can still be on its way.
            var several = PartOfSeveral().Match(file);
            if (several.Success && several.Groups["no"].Value != "00001") continue;
            List<(string Path, long Length, DateTime Modified)> parts = [];
            foreach (var part in several.Success ? GGUFSplitStream.PartNames(path) : [path])
            {
                if (real(part) is not { } there) break;
                parts.Add(there);
            }
            if (parts.Count != (several.Success ? int.Parse(several.Groups["count"].Value, System.Globalization.CultureInfo.InvariantCulture) : 1)) continue;
            var (owner, repo, root) = placeOf(path);
            var name = repo != null ? $"hf.co/{repo}:{QuantizationOf(file) ?? NameOf(path)}" : NameOf(path);
            var model = new LocalModel(name, parts[0].Path, parts.Sum(p => p.Length), parts.Max(p => p.Modified), owner) { Repo = repo, RepoRoot = root };
            if (parts.Count > 1) model = model with { Parts = [.. parts.Select(p => p.Path)] };
            // beside it, or in the folder above when each quantization has one of its own
            var folder = Above(path); var upper = folder.Length > 0 ? Above(folder) : null;
            var beside = eyes[folder].Any() ? eyes[folder] : upper != null ? eyes[upper] : [];
            if (beside.Any()) model = model with { VisionFiles = There(VisionPart.InOrder(beside, path)) };
            // beside it, in a folder of their own under it (as in Unsloth's repositories), or the same from the folder above: a large model in several files has a folder for each quantization
            var small = new[] { folder, Under(folder), upper, upper == null ? null : Under(upper) }.OfType<string>().Select(f => drafts[f]).FirstOrDefault(f => f.Any());
            if (small != null) model = model with { DraftFiles = There(DraftPart.InOrder(small, path)) };
            if (names)
            {
                Dictionary<string, string> listed = new(StringComparer.Ordinal);
                foreach (var p in (several.Success ? GGUFSplitStream.PartNames(path) : [path]).Concat(beside).Concat(small ?? [])) if (real(p) is { } there) listed[there.Path] = p;
                model = model with { ListedAs = listed };
            }
            if (!found.TryGetValue(name, out var other) || other.ModifiedUtc < model.ModifiedUtc) found[name] = model;
        }
        return [.. found.Values.OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase)];

        static string Above(string path) => path.LastIndexOf('/') is > 0 and var at ? path[..at] : "";
        static string Under(string folder) => folder.Length > 0 ? folder + "/MTP" : "MTP";
        IReadOnlyList<string> There(IEnumerable<string> files) => [.. files.Select(real).OfType<(string Path, long Length, DateTime Modified)>().Select(f => f.Path)];
    }

    /// <summary>
    /// A file beside a model that is none by itself: the part of a vision model that reads pictures (mmproj), a small network that guesses the next tokens for the model (mtp, dflash, dspark, draft), and the
    /// statistics a quantization was made with (imatrix). Whole models have some of these words in their names, too ("...-MTP-Q4_K_M", "...-Q2_K-imatrix"), so for those the place counts.
    /// A model with such a network built in is called by its number of layers ("...-DSpark-5L-f16") and is a whole one.
    /// </summary>
    /// <param name="fileName">The name without folders and without its ending.</param>
    public static bool IsHelper(string fileName) => Helper().IsMatch(fileName);

    /// <summary>What a file is called, without its folder, its ending and its place among several files of the same model.</summary>
    internal static string NameOf(string file) => PartOfSeveral().Replace(System.IO.Path.GetFileNameWithoutExtension(file), "");

    internal static string? QuantizationOf(string fileName) => Quantization().Match(fileName) is { Success: true } q ? q.Value.ToUpperInvariant() : null;

    [GeneratedRegex(@"mmproj|^(mtp|draft|imatrix)([-_.]|\z)|(^|[-_.])(dflash|dspark)[0-9]*([-_.](?![0-9]+L([-_.]|\z))|\z)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Helper();

    /// <summary>The place of a file among several of the same model, at the end of its name without the ending.</summary>
    [GeneratedRegex(@"-(?<no>[0-9]{5})-of-(?<count>[0-9]{5})\z")]
    internal static partial Regex PartOfSeveral();
    [GeneratedRegex(@"(?<![A-Za-z0-9])(I?Q[0-9](_[A-Z0-9]+)*|BF16|F16|F32)(?![A-Za-z0-9])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.RightToLeft)]
    private static partial Regex Quantization();

    private static string? Variable(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value : null;
    private static string InHome(params string[] parts) => System.IO.Path.Combine([Variable("USERPROFILE") ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), .. parts]);
}

/// <summary>
/// Serves <see cref="LocalModel"/>s from where they lie. It downloads and deletes nothing: the files belong to the programs that fetched them.
/// </summary>
/// <param name="find">Which there are, e.g. <see cref="LocalModels.FindAll"/>. Asked again when the last answer is older than <see cref="Fresh"/>.</param>
public sealed class LocalModelProvider(Func<IReadOnlyList<LocalModel>> find) : IAiModelProvider
{
    private readonly Lock _lock = new();
    private IReadOnlyList<LocalModel> _models = [];
    private long _asked = long.MinValue;

    /// <summary>How long a look at the disk counts. A model is looked up for every request. Zero: looks every time.</summary>
    public TimeSpan Fresh { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Which decoder a loaded model uses (see <see cref="OllamaCacheModelProvider.Engine"/>).</summary>
    public GgufEngine Engine { get; set; } = GgufEngine.Auto;

    /// <summary>The models that are there now.</summary>
    public IReadOnlyList<LocalModel> Models
    {
        get
        {
            lock (_lock)
            {
                if (_asked == long.MinValue || Environment.TickCount64 - _asked >= Fresh.TotalMilliseconds) (_models, _asked) = (find(), Environment.TickCount64);
                return _models;
            }
        }
    }

    /// <summary>By its name; one without a tag means <c>:latest</c>, as with Ollama.</summary>
    public LocalModel? Find(string name) => Models.FirstOrDefault(m => Is(m, name)) ?? (name.Contains(':') ? null : Models.FirstOrDefault(m => Is(m, name + ":latest")));

    private static bool Is(LocalModel m, string name) => string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase);

    public Task<IReadOnlyList<AiModelInfo>> ListAsync(CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<AiModelInfo>>([.. Models.Select(m => new AiModelInfo(m.Name, m.SizeBytes, "gguf", OllamaCacheModelProvider.QuantOf(m.Name), 0, GgufFiles.Capabilities))]);

    public async Task<AiModelInfo?> ShowAsync(string name, CancellationToken ct = default)
    {
        if (Find(name) is not { } m) return null;
        var (family, context, can) = ("gguf", 0L, GgufFiles.Capabilities);
        try
        {
            var says = await GgufFiles.SaysAsync(m.Parts, ct).ConfigureAwait(false);
            (family, context, can) = (says.Family, says.ContextLength, GgufFiles.With(can, says, m.VisionFiles.Count > 0));
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { }   // the load says what is wrong with the file
        return new AiModelInfo(m.Name, m.SizeBytes, family, OllamaCacheModelProvider.QuantOf(m.Name), context, can) { DefaultOptionsJson = m.DefaultOptionsJson };
    }

    public Task<string?> ResolveAsync(string name, CancellationToken ct = default) => Task.FromResult(Find(name)?.Name);

    public Task<IReadOnlyList<string>> ListCachedAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<string>>([.. Models.Select(m => m.Name)]);

    public Task<AiInstalledModel?> InstalledAsync(string name, CancellationToken ct = default)
        => Task.FromResult(Find(name) is { } m ? new AiInstalledModel(m.Digest, m.SizeBytes, m.ModifiedUtc) : null);

    public Task<long> EstimateDeviceBytesAsync(string name, int maxSeqLen, CancellationToken ct = default) => EstimateDeviceBytesAsync(name, maxSeqLen, null, ct);

    public async Task<long> EstimateDeviceBytesAsync(string name, int maxSeqLen, ModelSettings? settings, CancellationToken ct = default)
    {
        if (Find(name) is not { } m) return 0;
        try { return ModelSize.Estimate(await GgufFiles.HeaderAsync(m, ct).ConfigureAwait(false), m.SizeBytes, maxSeqLen, settings, GgufFiles.SizeOf(m.VisionFiles)); }
        catch (Exception ex) when (ex is not OperationCanceledException) { return m.SizeBytes; }
    }

    public async Task<(GGUFModel Header, long FileBytes)?> ReadHeaderAsync(string name, CancellationToken ct = default)
    {
        if (Find(name) is not { } m) return null;
        try { return (await GgufFiles.HeaderAsync(m, ct).ConfigureAwait(false), m.SizeBytes); }
        catch (Exception ex) when (ex is not OperationCanceledException) { return null; }      // the load says what is wrong with the file
    }

    public Task<LoadedModel> LoadAsync(string name, Accelerator accelerator, int maxSeqLen, bool enableWebGPUDecodeCapture, CancellationToken ct = default)
        => LoadAsync(name, accelerator, maxSeqLen, enableWebGPUDecodeCapture, null, ct);

    public Task<LoadedModel> LoadAsync(string name, Accelerator accelerator, int maxSeqLen, bool enableWebGPUDecodeCapture, SpawnDev.ILGPU.ML.Training.LoraAdapterSet? lora, CancellationToken ct = default)
        => LoadAsync(name, accelerator, maxSeqLen, enableWebGPUDecodeCapture, lora, null, ct);

    public Task<LoadedModel> LoadAsync(string name, Accelerator accelerator, int maxSeqLen, bool enableWebGPUDecodeCapture, SpawnDev.ILGPU.ML.Training.LoraAdapterSet? lora, ModelSettings? settings, CancellationToken ct = default)
        => Find(name) is { } m
            ? GgufFiles.LoadAsync(m.Parts, new AiModelInfo(m.Name, m.SizeBytes, "gguf", OllamaCacheModelProvider.QuantOf(m.Name), 0, GgufFiles.Capabilities) { DefaultOptionsJson = m.DefaultOptionsJson },
                accelerator, maxSeqLen, enableWebGPUDecodeCapture, Engine, lora, settings, m.VisionFiles, m.DraftFiles, ct)
            : throw new FileNotFoundException($"The model '{name}' is not on this computer any more.");
}

/// <summary>Loading a GGUF file of the local disk, shared by the providers that have one.</summary>
internal static class GgufFiles
{
    public static readonly IReadOnlyList<string> Capabilities = ["completion", "tools"];

    /// <summary>"thinking" as well when the model's chat template says that it reasons first (<see cref="AiChatRequest.Think"/>).</summary>
    /// <param name="sees">The part that sees is there. It counts for a model that takes pictures here ("vision", <see cref="AiChatMessage.Pictures"/>).</param>
    public static IReadOnlyList<string> With(IReadOnlyList<string> capabilities, GGUFModel header, bool sees) => With(capabilities, Says(header), sees);

    /// <inheritdoc cref="With(IReadOnlyList{string}, GGUFModel, bool)"/>
    public static IReadOnlyList<string> With(IReadOnlyList<string> capabilities, HeaderSays says, bool sees)
    {
        List<string> all = [.. capabilities.Where(c => c != "vision")];
        if (sees && says.TakesPictures) all.Add("vision");
        if (says.CanThink && !all.Contains("thinking")) all.Add("thinking");
        return all;
    }

    /// <summary>What a request wants to know of a model's header.</summary>
    public readonly record struct HeaderSays(string Family, long ContextLength, bool TakesPictures, bool CanThink);
    private static HeaderSays Says(GGUFModel header) => new(header.Architecture, header.ContextLength, GGUFGraphBuilder.TakesPictures(header), ModelRegistry.CanThink(header));

    // By the files of a model: their lengths and times when they were read. A header holds the whole vocabulary, and reading it took 8 to 15 ms of every chat request (measured by Tuvok, Qwen3 4B, 2027-01-01).
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (string Files, HeaderSays Says)> _says = new(StringComparer.Ordinal);
    /// <summary>How often <see cref="SaysAsync"/> had to read a file. For the checks.</summary>
    internal static int HeadersRead;

    /// <summary>What the header of a model says, read again only when one of its files has another length or time than before. Throws when it cannot be read.</summary>
    /// <param name="parts">All files of the model, in order.</param>
    public static async Task<HeaderSays> SaysAsync(IReadOnlyList<string> parts, CancellationToken ct)
    {
        string name = string.Join('|', parts), files = string.Join('|', parts.Select(Stamp));
        if (_says.TryGetValue(name, out var known) && known.Files == files) return known.Says;
        Interlocked.Increment(ref HeadersRead); HeaderSays says;
        await using (var file = Open(parts)) says = Says(await GGUFParser.ParseHeaderAsync(file, ct).ConfigureAwait(false));
        _says[name] = (files, says); return says;       // stamped before it was read: a file that changed meanwhile is read again

        // Hugging Face's cache holds links, whose own length and time say nothing about the file
        static string Stamp(string path) { var file = new FileInfo(path); if (file.LinkTarget != null && file.ResolveLinkTarget(true) is FileInfo to) file = to; return $"{file.FullName} {file.Length} {file.LastWriteTimeUtc.Ticks}"; }
    }

    /// <summary>Of the file that would be tried first.</summary>
    public static long SizeOf(IReadOnlyList<string> visionFiles) => visionFiles.Count > 0 && new FileInfo(visionFiles[0]) is { Exists: true } file ? file.Length : 0;

    /// <summary>Qwen3 and DeepSeek write their reasoning between think tags, gemma4 has a token that asks for it.</summary>
    public static bool CanThink(string? chatTemplate) => chatTemplate != null
        && (ChatTemplates.HasThinkingSwitch(chatTemplate) || chatTemplate.Contains("<think>", StringComparison.Ordinal) || chatTemplate.Contains("<|think|>", StringComparison.Ordinal));

    /// <summary>A model that was trained to call tools has a place for them in its chat template: that is also how Ollama tells.</summary>
    public static bool KnowsTools(string? chatTemplate) => chatTemplate?.Contains("tools", StringComparison.Ordinal) == true;

    /// <param name="parts">All files of one model, in order.</param>
    public static Stream Open(IReadOnlyList<string> parts)
    {
        List<Stream> open = [];
        try
        {
            foreach (var part in parts) open.Add(new FileStream(part, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 1 << 20, useAsync: true));
            return open is [var one] ? one : GGUFSplitStream.Create(open);
        }
        catch { foreach (var stream in open) stream.Dispose(); throw; }
    }

    public static async Task<GGUFModel> HeaderAsync(LocalModel model, CancellationToken ct)
    {
        await using var file = model.OpenRead();
        return await GGUFParser.ParseHeaderAsync(file, ct).ConfigureAwait(false);
    }

    /// <param name="info">What is known without the file; family and context length are filled in from its header.</param>
    /// <param name="parts">All files of the model, in order.</param>
    public static async Task<LoadedModel> LoadAsync(IReadOnlyList<string> parts, AiModelInfo info, Accelerator accelerator, int maxSeqLen, bool enableWebGPUDecodeCapture, GgufEngine engine,
        SpawnDev.ILGPU.ML.Training.LoraAdapterSet? lora, ModelSettings? settings, IReadOnlyList<string> visionFiles, IReadOnlyList<string> draftFiles, CancellationToken ct)
    {
        // The generator owns this stream on either engine (ownsStream): the session engine reads weights from it on demand.
        var fs = Open(parts);
        GgufGenerator gen; GGUFModel gguf; Func<CancellationToken, Task<Stream?>>? again; string? blind;
        try
        {
            gguf = await GGUFParser.ParseHeaderAsync(fs, ct).ConfigureAwait(false);
            VisionPart.MarkTokens(gguf);
            int ctxCap = gguf.ContextLength > 0 ? Math.Min((int)gguf.ContextLength, maxSeqLen) : maxSeqLen;
            (var eye, again, blind) = await VisionPart.OpenAsync(gguf, [.. visionFiles.Select(path => (Func<CancellationToken, Task<Stream?>>)(_ => Task.FromResult<Stream?>(File.Exists(path) ? Open([path]) : null)))], engine, settings, ct).ConfigureAwait(false);
            await using var _ = eye;     // (read during the load only)
            await using var small = await DraftPart.OpenAsync(gguf, fs.Length, [.. draftFiles.Select(path => (Func<CancellationToken, Task<Stream?>>)(_ => Task.FromResult<Stream?>(File.Exists(path) ? Open([path]) : null)))], accelerator, ctxCap, settings, lora != null, ct).ConfigureAwait(false);
            gen = await GgufGenerator.CreateAsync(accelerator, fs, ctxCap, model: gguf, engine: engine, ownsStream: true, ct: ct, lora: lora, mmproj: settings?.Pictures == true ? eye : null, pictures: eye != null, draftModel: small,
                expertCacheBytes: settings?.ExpertCacheBytes, drafts: settings?.Drafts, kvPrecision: settings?.KvPrecision ?? SpawnDev.ILGPU.ML.Kernels.KVCachePrecision.F16).ConfigureAwait(false);
        }
        catch { fs.Dispose(); throw; }
        gen.EnableWebGPUDecodeCapture = enableWebGPUDecodeCapture;
        DraftPart.TellOwn(gguf, gen, settings);
        Console.WriteLine($"[SpawnDev.AI] {info.Name}: decoding with {gen.Engine}{(gen.EngineReason.Length > 0 ? " (" + gen.EngineReason + ")" : "")}");
        return new LoadedModel
        {
            Info = info with { Family = string.IsNullOrEmpty(gguf.Architecture) ? "gguf" : gguf.Architecture, ContextLength = gguf.ContextLength, Capabilities = With(info.Capabilities, gguf, again != null) },
            BlindBecause = blind,
            SeeingPart = gen.Vision == null ? again : null,
            Gguf = gguf,
            Session = gen.Engine == GgufEngine.Generator ? gen.Session : null,
            Generator = gen,
            Tokenizer = gen.Tokenizer,
            Format = ChatTemplates.DetectChatFormat(gguf),
        };
    }
}
