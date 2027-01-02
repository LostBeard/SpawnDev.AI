using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using SpawnDev.ILGPU.ML.GGUF;
using SpawnDev.ILGPU.ML.Hub;
using SpawnDev.ILGPU.ML.Preprocessing;

namespace SpawnDev.AI.Server;

/// <summary>A repository with GGUF files on Hugging Face.</summary>
/// <param name="Id">owner/name.</param>
/// <param name="Architecture">As the files name it ("qwen3"). Null when Hugging Face has not read them.</param>
/// <param name="ContextLength">The longest chat the model was made for, in tokens; 0 when unknown.</param>
/// <param name="Parameters">How many numbers the model has; 0 when unknown.</param>
/// <param name="Gated">Only for people who are signed in and have accepted its terms: it cannot be downloaded from here.</param>
/// <param name="Task">What Hugging Face files it under ("text-generation").</param>
/// <param name="Thinks">Whether it can reason before it answers, by its chat template.</param>
/// <param name="Tools">Whether it was trained to call tools, by its chat template.</param>
public sealed record HubRepo(string Id, long Downloads, long Likes, string? Architecture, long ContextLength, long Parameters, bool Gated, string? Task, DateTime? Updated, bool Thinks = false, bool Tools = false)
{
    /// <summary>
    /// The quantizations it comes in, each once, by the names of its files: a host can tell whether it reads any of them before it asks for the files (<see cref="HuggingFaceModels.FilesAsync"/>).
    /// "" for a file whose name does not say.
    /// </summary>
    public IReadOnlyList<string> Quantizations { get; init; } = [];

    /// <summary>
    /// The engine writes a chat the way this model has learned it. False: it does not know that format, or Hugging Face does not tell which it is. Then the model gets ChatML, and one that has never seen
    /// it can answer worse and write signs of it into its answers.
    /// </summary>
    public bool KnownFormat { get; init; } = true;

    /// <summary>When the repository was made. Null when unknown.</summary>
    public DateTime? Created { get; init; }

    /// <summary>How much attention it gets these days, by Hugging Face's own count: the order of <see cref="HubSort.Trending"/>. Not always a whole number.</summary>
    public double TrendingScore { get; init; }

    /// <summary>Its licence as Hugging Face files it ("apache-2.0", "gemma"; "other" for one of its own). Null when the page names none.</summary>
    public string? License { get; init; }

    /// <summary>The part that reads pictures is there (a GGUF file with "mmproj" in its name). Whether the engine can use it is another question.</summary>
    public bool HasVisionPart { get; init; }
}

/// <summary>What comes first in a search (<see cref="HuggingFaceModels.SearchAsync(string, HubSort, int, CancellationToken)"/>).</summary>
public enum HubSort
{
    /// <summary>The most downloaded.</summary>
    Downloads,
    /// <summary>The most liked.</summary>
    Likes,
    /// <summary>What gets the most attention now.</summary>
    Trending,
    /// <summary>The newest repository.</summary>
    Created,
    /// <summary>The one changed last.</summary>
    Updated,
}

/// <summary>One model of a repository: a file, or several files that belong together (<see cref="Parts"/>).</summary>
/// <param name="Name">What clients ask for, as with Ollama: <c>hf.co/owner/repo:Q4_K_M</c>. No other model of the repository has it, also when upper and lower case count as the same.</param>
/// <param name="File">Of a model in several files the first one.</param>
/// <param name="SizeBytes">Of all its files together.</param>
/// <param name="Sha256">As the host publishes it. Null for a model in several files, which has one for each.</param>
public sealed record HubFile(string Name, string Repo, string File, long SizeBytes, string Quantization, string? Sha256)
{
    /// <summary>The file of the repository with the part of the model that sees (mmproj), which a pull fetches after the model. Null: none.</summary>
    public string? VisionFile { get; init; }
    /// <summary>Its size. <see cref="SizeBytes"/> does not count it.</summary>
    public long VisionBytes { get; init; }
    /// <summary>The file of the repository with the small model that drafts for this one (mtp-*.gguf). Null: none.</summary>
    public string? DraftFile { get; init; }
    /// <summary>Its size. <see cref="SizeBytes"/> does not count it.</summary>
    public long DraftBytes { get; init; }

    /// <summary>How many files it is in: more than one after llama.cpp's gguf-split.</summary>
    public int Parts { get; init; } = 1;
}

/// <summary>
/// Finds GGUF models on Hugging Face: search, the files of a repository, and what the start of a file says about the model, all without downloading one. In a browser too.
/// The words of a search and the names of repositories go to huggingface.co, so ask only when the user does.
/// </summary>
public sealed class HuggingFaceModels(HttpClient http)
{
    /// <summary>What such a model's name begins with. <c>huggingface.co/</c> is understood too.</summary>
    public const string Prefix = "hf.co/";
    private const string LongPrefix = "huggingface.co/";

    public string BaseUrl { get; set; } = "https://huggingface.co";

    /// <summary>Repositories with GGUF files that match the words, the most downloaded first.</summary>
    public Task<IReadOnlyList<HubRepo>> SearchAsync(string words, int most = 20, CancellationToken ct = default) => SearchAsync(words, HubSort.Downloads, most, ct);

    /// <summary>Repositories with GGUF files that match the words (none: all there are), in the order asked for. Hugging Face sorts, over everything it has: sorting what an earlier search found is not the same.</summary>
    public async Task<IReadOnlyList<HubRepo>> SearchAsync(string words, HubSort first, int most = 20, CancellationToken ct = default)
    {
        string[] fields = ["gguf", "downloads", "likes", "gated", "pipeline_tag", "lastModified", "siblings", "createdAt", "trendingScore", "tags"];
        string sort = first switch
        {
            HubSort.Downloads => "downloads", HubSort.Likes => "likes", HubSort.Trending => "trendingScore", HubSort.Created => "createdAt", HubSort.Updated => "lastModified",
            _ => throw new ArgumentOutOfRangeException(nameof(first), first, null),
        };
        using var answer = await GetAsync($"api/models?search={Uri.EscapeDataString(words.Trim())}&filter=gguf&sort={sort}&direction=-1&limit={most}{string.Concat(fields.Select(f => "&expand[]=" + f))}", ct).ConfigureAwait(false);
        return [.. answer.RootElement.EnumerateArray().Select(m =>
        {
            var gguf = m.TryGetProperty("gguf", out var g) && g.ValueKind == JsonValueKind.Object ? g : default;
            List<string> files = m.TryGetProperty("siblings", out var all) && all.ValueKind == JsonValueKind.Array ? [.. all.EnumerateArray().Select(f => Text(f, "rfilename")).OfType<string>()] : [];
            return new HubRepo(Text(m, "id") ?? "", Number(m, "downloads"), Number(m, "likes"), Text(gguf, "architecture"), Number(gguf, "context_length"), Number(gguf, "total"),
                m.TryGetProperty("gated", out var gated) && gated.ValueKind is not (JsonValueKind.False or JsonValueKind.Null), // false, "auto" or "manual"
                Text(m, "pipeline_tag"), Date(m, "lastModified"),
                GgufFiles.CanThink(Text(gguf, "chat_template")), GgufFiles.KnowsTools(Text(gguf, "chat_template")))
            {
                KnownFormat = KnowsFormat(Text(gguf, "architecture"), Text(gguf, "chat_template")),
                Quantizations = [.. WholeModels(files).Select(parts => LocalModels.QuantizationOf(LocalModels.NameOf(parts[0])) ?? "").Distinct()],
                Created = Date(m, "createdAt"),
                TrendingScore = m.TryGetProperty("trendingScore", out var score) && score.ValueKind == JsonValueKind.Number ? score.GetDouble() : 0,
                License = m.TryGetProperty("tags", out var tags) && tags.ValueKind == JsonValueKind.Array
                    ? tags.EnumerateArray().Select(t => t.ValueKind == JsonValueKind.String ? t.GetString()! : "").FirstOrDefault(t => t.StartsWith("license:", StringComparison.Ordinal))?["license:".Length..] : null,
                HasVisionPart = files.Exists(f => f.EndsWith(Ending, StringComparison.OrdinalIgnoreCase) && Path.GetFileName(f).Contains("mmproj", StringComparison.OrdinalIgnoreCase)),
            };
        }).Where(r => r.Id.Length > 0)];
    }

    private static bool KnowsFormat(string? architecture, string? template)
    {
        var said = new GGUFModel();
        if (architecture != null) said.Metadata["general.architecture"] = architecture;
        if (template != null) said.Metadata["tokenizer.chat_template"] = template;
        return ChatTemplates.DetectChatFormat(said) != ChatTemplates.ChatFormat.Unknown;
    }

    /// <summary>
    /// The models among these files, each with all the files it is in. Not the files that only help a model (<see cref="LocalModels.IsHelper"/>), and none of which a file is missing. Of files whose names differ only in upper
    /// and lower case it is the first: a store keeps them under one name on Windows and macOS, so each would overwrite the other (7 of 3,234 repositories have such pairs, 2026-12-25, the same model made twice).
    /// </summary>
    private static List<string[]> WholeModels(IEnumerable<string> files)
    {
        var all = files.Where(f => f.EndsWith(Ending, StringComparison.OrdinalIgnoreCase) && !LocalModels.IsHelper(Path.GetFileNameWithoutExtension(f))).Order(StringComparer.Ordinal)
            .Select(f => (File: f, Part: LocalModels.PartOfSeveral().Match(f[..^Ending.Length]))).ToList();
        var there = all.Select(f => f.File).ToHashSet();
        // Anyone can write "-of-99999" into a name: no more names are made up than there are files of that kind.
        static string Whole((string File, Match Part) f) => $"{f.File[..f.Part.Index]}|{f.Part.Groups["count"].Value}|{f.File[^Ending.Length..]}";
        var counted = all.Where(f => f.Part.Success).GroupBy(Whole).ToDictionary(g => g.Key, g => g.Count());
        var (models, kept) = (new List<string[]>(), new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        foreach (var f in all)
        {
            string[] parts = [f.File];
            if (f.Part.Success && int.Parse(f.Part.Groups["count"].ValueSpan, CultureInfo.InvariantCulture) is > 0 and var count)
            {
                if (f.Part.Groups["no"].ValueSpan is not "00001" || count > counted[Whole(f)]) continue;
                parts = GGUFSplitStream.PartNames(f.File);
                if (!parts.All(there.Contains)) continue;
            }
            if (kept.Add(f.File.Replace('/', '_'))) models.Add(parts); // as the store names it
        }
        return models;
    }

    private const string Ending = ".gguf";

    /// <summary>
    /// What tells a model from the others of its repository. The quantization, when no other has it or this is the only one in one piece that has it. Else the file's name, when no other has that. Else the
    /// whole path: 549 of 3,234 repositories have a quantization twice, and 46 a file's name (2026-12-25).
    /// </summary>
    private static List<HubFile> Named(string repo, List<HubFile> files)
    {
        var first = files.Where(f => f.Quantization.Length > 0).GroupBy(f => f.Quantization, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.Count() == 1 ? g.First() : g.Count(f => f.Parts == 1) == 1 ? g.First(f => f.Parts == 1) : null).OfType<HubFile>().ToHashSet();
        var taken = first.Select(f => f.Quantization).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var called = files.GroupBy(f => LocalModels.NameOf(f.File), StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
        return [.. files.Select(f => f with { Name = $"{Prefix}{repo}:{(first.Contains(f) ? f.Quantization : LocalModels.NameOf(f.File) is var name && called[name] == 1 && !taken.Contains(name) ? name : PathOf(f.File))}" })];
    }

    private static string PathOf(string file) => file.EndsWith(Ending, StringComparison.OrdinalIgnoreCase) ? file[..^Ending.Length] : file;

    /// <summary>
    /// Whether what stands after the colon means this file of the repository, for a host that knows only some of its files. It is the file's when nothing else in the repository can have it
    /// (<see cref="Named"/>). Where the host gave the file a name of its own, nobody knows what else is there, and the quantization or the file's name is enough.
    /// </summary>
    internal static bool Means(string tag, string name, string file)
    {
        if (Same(PathOf(file), tag)) return true;
        var (called, quantization) = (LocalModels.NameOf(file), LocalModels.QuantizationOf(LocalModels.NameOf(file)) ?? "");
        if (Split(name) is not (_, { } its)) return Same(called, tag) || Same(quantization, tag);
        return Same(its, tag) || (Same(its, quantization) && Same(called, tag));
    }

    /// <summary>
    /// The models of a repository, the smallest first. A model cut into several files (<c>name-00001-of-00003.gguf</c>) is one entry, by its first file and with the size of all of them; when one
    /// of its files is not there, it is left out. Not among them either: the parts of vision models that read pictures. Throws a
    /// <see cref="FileNotFoundException"/> when there is no such repository, or it is not open to everyone.
    /// </summary>
    public async Task<IReadOnlyList<HubFile>> FilesAsync(string repo, CancellationToken ct = default)
    {
        var all = await TreeAsync(repo, ct).ConfigureAwait(false);
        var eyes = all.Keys.Where(VisionPart.Is).ToList();
        var drafts = all.Keys.Where(DraftPart.Is).ToList();
        List<HubFile> files = [.. WholeModels(all.Keys).Select(parts => new HubFile("", repo, parts[0], parts.Sum(p => all[p].Size), LocalModels.QuantizationOf(LocalModels.NameOf(parts[0])) ?? "",
            parts.Length == 1 ? all[parts[0]].Sha256 : null) { Parts = parts.Length })
            .Select(f => VisionPart.InOrder(eyes, f.File).FirstOrDefault() is { } eye ? f with { VisionFile = eye, VisionBytes = all[eye].Size } : f)
            .Select(f => DraftPart.InOrder(drafts, f.File).FirstOrDefault() is { } small ? f with { DraftFile = small, DraftBytes = all[small].Size } : f)];
        return [.. Named(repo, files).OrderBy(f => f.SizeBytes)];
    }

    private async Task<Dictionary<string, (long Size, string? Sha256)>> TreeAsync(string repo, CancellationToken ct)
    {
        using var answer = await GetAsync($"api/models/{RepoPath(repo)}/tree/main?recursive=true", ct).ConfigureAwait(false);
        var all = new Dictionary<string, (long Size, string? Sha256)>();
        foreach (var f in answer.RootElement.EnumerateArray())
        {
            if (Text(f, "path") is { } path) all[path] = (Number(f, "size"), Text(f.TryGetProperty("lfs", out var l) && l.ValueKind == JsonValueKind.Object ? l : default, "oid"));
        }
        return all;
    }

    /// <summary>
    /// Whether the engine runs a model, and what is missing if not, before it is downloaded. It reads the complete header, of a model in several files that of each: a few megabytes, nearly all of it the
    /// vocabulary. A few numbers for a list are cheaper with <see cref="StartOfAsync"/>. Throws a <see cref="FileNotFoundException"/> when a file of the model is not there, and an
    /// <see cref="InvalidDataException"/> when it is no GGUF file.
    /// </summary>
    /// <param name="file">Of a model in several files any of them.</param>
    public async Task<GgufSupport> SupportAsync(string repo, string file, CancellationToken ct = default)
    {
        var all = await TreeAsync(repo, ct).ConfigureAwait(false);
        await using var model = await GGUFSplitStream.OpenAsync(file, name => all.TryGetValue(name, out var f)
            ? Task.FromResult<Stream>(new BufferedStream(new HttpRangeStream(http, UrlOf(repo, name), f.Size), 1 << 20)) // the header is read number by number, and each read would be a request
            : throw new FileNotFoundException($"{repo} has no file {name}.")).ConfigureAwait(false);
        return GgufSupport.Of(await HeaderOfAsync(model, file, ct).ConfigureAwait(false), model.Length);
    }

    /// <summary>The parser has several exceptions for a file that it cannot read. Here they are one, which no trouble with the connection throws.</summary>
    internal static async Task<GGUFModel> HeaderOfAsync(Stream file, string name, CancellationToken ct)
    {
        try { return await GGUFParser.ParseHeaderAsync(file, ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or EndOfStreamException or OverflowException) { throw new InvalidDataException($"'{name}' cannot be read as a GGUF file: {ex.Message}", ex); }
    }

    private string UrlOf(string repo, string file) => $"{BaseUrl}/{RepoPath(repo)}/resolve/main/{string.Join('/', file.Split('/').Select(Uri.EscapeDataString))}";

    /// <summary>
    /// The file that a name means: <c>hf.co/owner/repo:Q4_K_M</c>, a file's name or path after the colon, or neither, which takes Q4_K_M or else the smallest from 4 bits on. What several have means the
    /// one in one piece, or else the smallest. Null when the name is not one of these or the repository has no such file.
    /// </summary>
    public async Task<HubFile?> FindAsync(string name, CancellationToken ct = default)
    {
        if (Split(name) is not (var repo, var tag)) return null;
        IReadOnlyList<HubFile> files;
        try { files = await FilesAsync(repo, ct).ConfigureAwait(false); }
        catch (FileNotFoundException) { return null; }
        if (tag != null && files.FirstOrDefault(f => Same(f.Name[(Prefix.Length + repo.Length + 1)..], tag)) is { } named) return named;
        var whole = files.OrderBy(f => f.Parts > 1).ToList();
        if (tag == null)
            return whole.Find(f => f.Quantization == "Q4_K_M") ?? files.FirstOrDefault(f => f.Quantization.Length > 0 && !f.Quantization.TrimStart('I').StartsWith("Q1") && !f.Quantization.TrimStart('I').StartsWith("Q2")
                && !f.Quantization.TrimStart('I').StartsWith("Q3")) ?? files.FirstOrDefault();
        return whole.Find(f => Same(PathOf(f.File), tag)) ?? whole.Find(f => Same(LocalModels.NameOf(f.File), tag)) ?? whole.Find(f => Same(f.Quantization, tag));
    }

    /// <summary>
    /// What the first kilobytes of a file say: its architecture, the length of a chat, layers and heads, as the header of a model without its vocabulary and tensors. For
    /// <see cref="ModelRegistry.EstimateKvBytes"/> before a download. Null when the host does not serve parts of files, or the facts are not at the start.
    /// </summary>
    public async Task<GGUFModel?> StartOfAsync(string repo, string file, CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, UrlOf(repo, file));
        request.Headers.Range = new(0, 128 * 1024 - 1);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.PartialContent) return null; // anything else could be the whole file
        return ReadStart(await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false));
    }

    /// <summary>
    /// Reads the entries that are there, without lists. The vocabulary, which is most of a header, comes after the model's own numbers in all but some old files. Null when
    /// the number of layers is not among them.
    /// </summary>
    public static GGUFModel? ReadStart(ReadOnlySpan<byte> data)
    {
        if (data.Length < 24 || !data[..4].SequenceEqual("GGUF"u8) || BinaryPrimitives.ReadUInt32LittleEndian(data[4..]) is not (2 or 3)) return null;
        var model = new GGUFModel { Version = BinaryPrimitives.ReadUInt32LittleEndian(data[4..]) };
        var entries = BinaryPrimitives.ReadUInt64LittleEndian(data[16..]);
        var at = 24;
        for (ulong i = 0; i < entries && Take(data, ref at, 8, out var type) is { } key; i++)
            if (Value(data, ref at, type) is { } value) model.Metadata[key] = value;
            else if (at < 0) break;
        return model.BlockCount > 0 ? model : null;

        static string? Take(ReadOnlySpan<byte> data, ref int at, uint kind, out uint next)
        {
            next = 0;
            if (Value(data, ref at, kind) is not string text || at + 4 > data.Length) return null;
            next = BinaryPrimitives.ReadUInt32LittleEndian(data[at..]);
            at += 4;
            return text;
        }

        // Null with at < 0: not all of it is here. Null otherwise: a list, which nobody needs before a download.
        static object? Value(ReadOnlySpan<byte> data, ref int at, uint type)
        {
            var size = type switch { 0 or 1 or 7 => 1, 2 or 3 => 2, 4 or 5 or 6 => 4, 8 or 10 or 11 or 12 => 8, 9 => 12, _ => int.MaxValue };
            if (at < 0 || size > data.Length - at) { at = -1; return null; }
            var here = data[at..];
            at += size;
            switch (type)
            {
                case 0: return here[0];
                case 1: return (sbyte)here[0];
                case 2: return BinaryPrimitives.ReadUInt16LittleEndian(here);
                case 3: return BinaryPrimitives.ReadInt16LittleEndian(here);
                case 4: return BinaryPrimitives.ReadUInt32LittleEndian(here);
                case 5: return BinaryPrimitives.ReadInt32LittleEndian(here);
                case 6: return BinaryPrimitives.ReadSingleLittleEndian(here);
                case 7: return here[0] != 0;
                case 10: return BinaryPrimitives.ReadUInt64LittleEndian(here);
                case 11: return BinaryPrimitives.ReadInt64LittleEndian(here);
                case 12: return BinaryPrimitives.ReadDoubleLittleEndian(here);
                case 8:
                    var length = BinaryPrimitives.ReadUInt64LittleEndian(here);
                    if (length > (ulong)(data.Length - at)) { at = -1; return null; }
                    at += (int)length;
                    return Encoding.UTF8.GetString(here.Slice(8, (int)length));
                default:
                    var (inner, count) = (BinaryPrimitives.ReadUInt32LittleEndian(here), BinaryPrimitives.ReadUInt64LittleEndian(here[4..]));
                    // No model has lists of lists. A made-up file with thousands of them in each other would end the process (the stack), so they are not read.
                    if (inner == 9) { at = -1; return null; }
                    for (ulong i = 0; i < count && at >= 0; i++) Value(data, ref at, inner);
                    return null;
            }
        }
    }

    /// <summary>The repository and what stands after the colon ("latest" and nothing are the same). Null when it is no name of a model on Hugging Face.</summary>
    internal static (string Repo, string? Tag)? Split(string name)
    {
        var rest = name.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase) ? name[Prefix.Length..] : name.StartsWith(LongPrefix, StringComparison.OrdinalIgnoreCase) ? name[LongPrefix.Length..] : null;
        if (rest == null) return null;
        var colon = rest.IndexOf(':');
        var (repo, tag) = colon < 0 ? (rest, "") : (rest[..colon], rest[(colon + 1)..]);
        if (tag.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase)) tag = tag[..^5];
        return repo.Split('/') is [{ Length: > 0 }, { Length: > 0 }] ? (repo, tag.Length == 0 || Same(tag, "latest") ? null : tag) : null;
    }

    private async Task<JsonDocument> GetAsync(string path, CancellationToken ct)
    {
        using var response = await http.GetAsync($"{BaseUrl}/{path}", ct).ConfigureAwait(false);
        // Hugging Face answers 401 for a repository that does not exist, so that nobody learns which private ones do
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) throw new FileNotFoundException("Hugging Face has no such repository, or it is not open to everyone.");
        if (response.StatusCode == HttpStatusCode.TooManyRequests) throw new HttpRequestException("Hugging Face asks for a break: too many requests from this address. Try again in a few minutes.", null, response.StatusCode);
        response.EnsureSuccessStatusCode();
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
    }

    // Hugging Face has no name with a colon. SpawnDev.ILGPU.ML names files of the user that way ("user-file:..."), and those names must not leave the computer: no request, and not in the error either
    internal static bool IsUsersFile(string repo) => repo.Contains(':');
    private static string RepoPath(string repo) => IsUsersFile(repo) ? throw new ArgumentException("A file of the user is not a repository.") : repo.Split('/') is [{ Length: > 0 } owner, { Length: > 0 } name] && owner != ".." && name != ".."
        ? $"{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(name)}" : throw new ArgumentException($"'{repo}' is not a repository: owner/name.");

    private static bool Same(string one, string other) => string.Equals(one, other, StringComparison.OrdinalIgnoreCase);
    private static string? Text(JsonElement of, string name) => of.ValueKind == JsonValueKind.Object && of.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    private static DateTime? Date(JsonElement of, string name) => Text(of, name) is { } text && DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var date) ? date : null;
    private static long Number(JsonElement of, string name) => of.ValueKind == JsonValueKind.Object && of.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : 0;
}
