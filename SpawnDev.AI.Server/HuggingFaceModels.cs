using System.Buffers.Binary;
using System.Net;
using System.Text;
using System.Text.Json;
using SpawnDev.ILGPU.ML.GGUF;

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
public sealed record HubRepo(string Id, long Downloads, long Likes, string? Architecture, long ContextLength, long Parameters, bool Gated, string? Task, DateTime? Updated, bool Thinks = false, bool Tools = false);

/// <summary>One model file of a repository.</summary>
/// <param name="Name">What clients ask for, as with Ollama: <c>hf.co/owner/repo:Q4_K_M</c>.</param>
/// <param name="Sha256">As the host publishes it.</param>
public sealed record HubFile(string Name, string Repo, string File, long SizeBytes, string Quantization, string? Sha256);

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
    public async Task<IReadOnlyList<HubRepo>> SearchAsync(string words, int most = 20, CancellationToken ct = default)
    {
        string[] fields = ["gguf", "downloads", "likes", "gated", "pipeline_tag", "lastModified"];
        using var answer = await GetAsync($"api/models?search={Uri.EscapeDataString(words.Trim())}&filter=gguf&sort=downloads&direction=-1&limit={most}{string.Concat(fields.Select(f => "&expand[]=" + f))}", ct).ConfigureAwait(false);
        return [.. answer.RootElement.EnumerateArray().Select(m =>
        {
            var gguf = m.TryGetProperty("gguf", out var g) && g.ValueKind == JsonValueKind.Object ? g : default;
            return new HubRepo(Text(m, "id") ?? "", Number(m, "downloads"), Number(m, "likes"), Text(gguf, "architecture"), Number(gguf, "context_length"), Number(gguf, "total"),
                m.TryGetProperty("gated", out var gated) && gated.ValueKind is not (JsonValueKind.False or JsonValueKind.Null), // false, "auto" or "manual"
                Text(m, "pipeline_tag"), Text(m, "lastModified") is { } date && DateTime.TryParse(date, null, System.Globalization.DateTimeStyles.AdjustToUniversal, out var updated) ? updated : null,
                GgufFiles.CanThink(Text(gguf, "chat_template")), GgufFiles.KnowsTools(Text(gguf, "chat_template")));
        }).Where(r => r.Id.Length > 0)];
    }

    /// <summary>
    /// The models of a repository, the smallest first. Not among them: the parts of vision models that read pictures, and models cut into several files. Throws a
    /// <see cref="FileNotFoundException"/> when there is no such repository, or it is not open to everyone.
    /// </summary>
    public async Task<IReadOnlyList<HubFile>> FilesAsync(string repo, CancellationToken ct = default)
    {
        using var answer = await GetAsync($"api/models/{RepoPath(repo)}/tree/main?recursive=true", ct).ConfigureAwait(false);
        List<HubFile> files = [];
        foreach (var f in answer.RootElement.EnumerateArray())
        {
            if (Text(f, "path") is not { } path || !path.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase)) continue;
            var name = Path.GetFileNameWithoutExtension(path);
            if (!LocalModels.IsWholeModel(name)) continue;
            var lfs = f.TryGetProperty("lfs", out var l) && l.ValueKind == JsonValueKind.Object ? l : default;
            files.Add(new HubFile("", repo, path, Number(f, "size"), LocalModels.QuantizationOf(name) ?? "", Text(lfs, "oid")));
        }
        // Two files of the same quantization ("model-Q4_K_M.gguf" and "model-other-Q4_K_M.gguf"): then the file's name tells them apart, as Ollama allows it too
        return [.. files.Select(f => f with { Name = $"{Prefix}{repo}:{(f.Quantization.Length > 0 && files.Count(o => o.Quantization == f.Quantization) == 1 ? f.Quantization : Path.GetFileNameWithoutExtension(f.File))}" })
            .OrderBy(f => f.SizeBytes)];
    }

    /// <summary>
    /// The file that a name means: <c>hf.co/owner/repo:Q4_K_M</c>, a file's name after the colon, or neither, which takes Q4_K_M or else the smallest from 4 bits on. Null when
    /// the name is not one of these or the repository has no such file.
    /// </summary>
    public async Task<HubFile?> FindAsync(string name, CancellationToken ct = default)
    {
        if (Split(name) is not (var repo, var tag)) return null;
        IReadOnlyList<HubFile> files;
        try { files = await FilesAsync(repo, ct).ConfigureAwait(false); }
        catch (FileNotFoundException) { return null; }
        if (tag == null)
            return files.FirstOrDefault(f => f.Quantization == "Q4_K_M") ?? files.FirstOrDefault(f => f.Quantization.Length > 0 && !f.Quantization.TrimStart('I').StartsWith("Q1") && !f.Quantization.TrimStart('I').StartsWith("Q2")
                && !f.Quantization.TrimStart('I').StartsWith("Q3")) ?? files.FirstOrDefault();
        return files.FirstOrDefault(f => Same(f.Name[(f.Name.LastIndexOf(':') + 1)..], tag)) ?? files.FirstOrDefault(f => Same(Path.GetFileNameWithoutExtension(f.File), tag)) ?? files.FirstOrDefault(f => Same(f.Quantization, tag));
    }

    /// <summary>
    /// What the first kilobytes of a file say: its architecture, the length of a chat, layers and heads, as the header of a model without its vocabulary and tensors. For
    /// <see cref="ModelRegistry.EstimateKvBytes"/> before a download. Null when the host does not serve parts of files, or the facts are not at the start.
    /// </summary>
    public async Task<GGUFModel?> StartOfAsync(string repo, string file, CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{BaseUrl}/{RepoPath(repo)}/resolve/main/{string.Join('/', file.Split('/').Select(Uri.EscapeDataString))}");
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

    private static string RepoPath(string repo) => repo.Split('/') is [{ Length: > 0 } owner, { Length: > 0 } name] && owner != ".." && name != ".."
        ? $"{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(name)}" : throw new ArgumentException($"'{repo}' is not a repository: owner/name.");

    private static bool Same(string one, string other) => string.Equals(one, other, StringComparison.OrdinalIgnoreCase);
    private static string? Text(JsonElement of, string name) => of.ValueKind == JsonValueKind.Object && of.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    private static long Number(JsonElement of, string name) => of.ValueKind == JsonValueKind.Object && of.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : 0;
}
