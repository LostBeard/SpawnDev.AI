using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using SpawnDev.ILGPU.ML.GGUF;

namespace SpawnDev.AI.Server;

// Hugging Face's cache for somebody who does not see links. Its files have their names only in snapshots/<commit>/, as links to blobs/<sha256>; where links are used (Linux, macOS), a browser shows a page that folder as empty, and the blobs without names.
// Newer versions of huggingface_hub also write trees/<commit>.json, the list of all files of the repository with their hashes. Without it the header of each blob has to say what it is.
// From 2.9 on the bytes are in ONE store for all repositories, blobs/<first two of the hash>/<xet_hash> beside the models--owner--name, and blobs/<sha256> of a repository is a link to it, on Windows too. The lists have the xet_hash. Without a list, <xet_hash>.refs says
// which repositories link to a blob: a line models--owner--name/blobs/<sha256> for each, a hint that can be out of date (layout found by Worf with real downloads, 2027-01-02).
public static partial class LocalModels
{
    /// <summary>The names of blobs that no name in the list stands for: a path as the cache would have it, and the blob's file.</summary>
    private static async Task<Dictionary<string, ChosenFile>> NamesOfBlobsAsync(string folder, Dictionary<string, ChosenFile> byPath, Func<ChosenFile, CancellationToken, Task<byte[]>> read, Func<ChosenFile, long, int, CancellationToken, Task<byte[]>>? readPart, CancellationToken ct)
    {
        Dictionary<string, ChosenFile> named = new(StringComparer.Ordinal);
        HashSet<string> withNames = new(StringComparer.Ordinal); Dictionary<string, List<ChosenFile>> withoutList = new(StringComparer.Ordinal);      // both by the repository's root
        foreach (var repo in byPath.Keys.Select(p => OfRepo().Match(p)).Where(m => m.Success).GroupBy(m => m.Groups["repo"].Value, m => m.Groups["hash"].Value, StringComparer.Ordinal))
        {
            string root = repo.Key, its = FolderOf(root);       // with the "/" behind it, or "" when the repository itself was chosen
            if (RepoOfCache(its) == null) continue;
            string? shared = root.Length > 0 ? root[..^(its.Length + 1)] + "blobs/" : null;       // the store for all repositories, which nobody sees who chose only this one
            // names that are there: real files, as on Windows
            if (byPath.Keys.Any(p => p.StartsWith(root + "snapshots/", StringComparison.Ordinal) && p.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase))) { withNames.Add(root); continue; }
            string? main = byPath.TryGetValue(root + "refs/main", out var head) ? Encoding.UTF8.GetString(await ReadOr(head, 1000).ConfigureAwait(false)).Trim() : null;
            bool listed = false;
            foreach (var tree in byPath.Values.Where(f => f.Path.StartsWith(root + "trees/", StringComparison.Ordinal) && f.Path.EndsWith(".json", StringComparison.Ordinal)).OrderByDescending(f => Commit(f) == main).ThenByDescending(f => f.ModifiedUtc).ToList())
                try
                {
                    using var json = JsonDocument.Parse(await ReadOr(tree, 16 << 20).ConfigureAwait(false));
                    foreach (var file in json.RootElement.GetProperty("files").EnumerateObject())
                    {
                        if (!file.Name.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase) || file.Name.Split('/').Any(n => n is "" or "." or "..")) continue;
                        listed = true;
                        string? hash = Text(file.Value, "lfs_sha256") ?? Text(file.Value, "blob_id"), xet = Text(file.Value, "xet_hash"); ChosenFile? blob = hash == null ? null : byPath.GetValueOrDefault($"{root}blobs/{hash}");
                        if (blob == null && shared != null && xet?.Length == 64) blob = byPath.GetValueOrDefault($"{shared}{xet[..2]}/{xet}");
                        if (blob != null && (!file.Value.TryGetProperty("size", out var size) || size.TryGetInt64(out long bytes) && bytes == blob.SizeBytes)) named.TryAdd($"{root}snapshots/{Commit(tree)}/{file.Name}", blob);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException) { /* damaged, or another format: the other lists, or the headers */ }
            if (listed) withNames.Add(root); else withoutList[root] = [.. repo.Where(h => h.Length == 64).Select(h => byPath[$"{root}blobs/{h}"])];
        }
        if (readPart == null) return named;
        var have = named.Values.ToHashSet();
        foreach (var shared in byPath.Keys.Select(p => SharedBlob().Match(p)).Where(m => m.Success).ToList())
        {
            if (have.Contains(byPath[shared.Value]) || !byPath.TryGetValue(shared.Value + ".refs", out var refs)) continue;
            foreach (var line in Encoding.UTF8.GetString(await ReadOr(refs, 1 << 20).ConfigureAwait(false)).Split('\n'))
            {
                if (LinkToBlob().Match(line.Trim()) is not { Success: true } link || RepoOfCache(link.Groups["repo"].Value) == null) continue;
                string root = $"{shared.Groups["above"].Value}{link.Groups["repo"].Value}/"; if (withNames.Contains(root)) continue;
                if (!withoutList.TryGetValue(root, out var its)) withoutList[root] = its = [];
                its.Add(byPath[shared.Value]); break;
            }
        }
        foreach (var (root, its) in withoutList)
            foreach (var (file, blob) in await ByHeadersAsync(RepoOfCache(FolderOf(root))!, its, readPart, ct).ConfigureAwait(false)) named.TryAdd($"{root}{ByHeader}/{file}.gguf", blob);
        return named;

        string FolderOf(string root) => (root.Length > 0 ? root.TrimEnd('/') : folder).Split('/')[^1];
        static string Commit(ChosenFile tree) => System.IO.Path.GetFileNameWithoutExtension(tree.Path);
        static string? Text(JsonElement of, string key) => of.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        async Task<byte[]> ReadOr(ChosenFile file, long most) { try { return file.SizeBytes <= most ? await read(file, ct).ConfigureAwait(false) : []; } catch (Exception ex) when (ex is not OperationCanceledException) { return []; } }
    }

    /// <summary>
    /// Whether somebody chose one repository of Hugging Face's cache whose files are in the store for all repositories beside it, as huggingface_hub 2.9 and newer keep them: a page cannot see them from there. Then <see cref="FindInAsync"/> finds nothing
    /// in it, and the folder above it (<c>hub</c>) is the one to choose.
    /// </summary>
    /// <param name="folder">The chosen folder's own name.</param>
    /// <param name="files">All files in it.</param>
    public static bool IsInFolderAbove(string folder, IReadOnlyList<ChosenFile> files)
        => RepoOfCache(folder.Split('/')[^1]) != null && files.Any(f => f.Path.StartsWith("refs/", StringComparison.Ordinal) || f.Path.StartsWith("trees/", StringComparison.Ordinal))
            && !files.Any(f => f.Path.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase) || BlobOfCache().Match(f.Path) is { Success: true } blob && blob.Groups["hash"].Length == 64);

    private const string ByHeader = "named-by-header";       // in place of snapshots/<commit>: what follows is no name of the repository's

    // What each blob calls itself. The parts of a model in several files are put together only where there is no choice. Models with the same name in their headers have the beginning of their hash in it.
    private static async Task<List<(string File, ChosenFile Blob)>> ByHeadersAsync(string repo, IReadOnlyList<ChosenFile> blobs, Func<ChosenFile, long, int, CancellationToken, Task<byte[]>> readPart, CancellationToken ct)
    {
        List<(string Name, string Part, ChosenFile Model, ChosenFile Blob)> named = []; List<(ChosenFile Blob, GGUFModel Header, int No, int Count)> parts = [];
        foreach (var blob in blobs)
            try
            {
                if (blob.SizeBytes < 32 || !(await readPart(blob, 0, 4, ct).ConfigureAwait(false)).AsSpan().SequenceEqual("GGUF"u8)) continue;
                await using var from = new PartsOfFile(blob, readPart); var header = await GGUFParser.ParseHeaderAsync(from, ct).ConfigureAwait(false);
                int count = (int)header.GetMetadataInt("split.count", 1), no = (int)header.GetMetadataInt("split.no", 0);
                if (count > 1) { parts.Add((blob, header, no, count)); continue; }
                if (header.GetMetadataString("general.type") == "imatrix" || header.Tensors.Length == 0) continue;
                string kind = header.Architecture == "clip" ? "mmproj-" : header.Tensors.Any(t => t.Name.StartsWith("blk.0.", StringComparison.Ordinal)) ? "" : "mtp-";      // the small model that drafts has no first block
                named.Add((kind + NameIn(header), "", blob, blob));
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { /* no GGUF file, or one that is still on its way */ }
        foreach (var first in parts.Where(p => p.No == 0))
        {
            var rest = Enumerable.Range(1, first.Count - 1).Select(no => parts.Where(p => p.No == no && p.Count == first.Count).ToList()).ToList();
            if (rest.Any(r => r.Count != 1)) continue;
            var all = rest.Select(r => r[0]).Prepend(first).ToList(); long tensors = first.Header.GetMetadataInt("split.tensors.count", -1);
            if (tensors >= 0 && all.Sum(p => (long)p.Header.Tensors.Length) != tensors) continue;
            foreach (var p in all) named.Add((NameIn(first.Header), $"-{p.No + 1:00000}-of-{p.Count:00000}", first.Blob, p.Blob));
        }
        var same = named.GroupBy(n => n.Name, StringComparer.OrdinalIgnoreCase).Where(g => g.Select(n => n.Model).Distinct().Count() > 1).Select(g => g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return [.. named.Select(n => ((same.Contains(n.Name) ? $"{n.Name}-{n.Model.Path.Split('/')[^1][..8]}" : n.Name) + n.Part, n.Blob))];

        static string Plain(string name) { name = name.EndsWith("-GGUF", StringComparison.OrdinalIgnoreCase) ? name[..^5] : name; return new([.. name.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant)]); }
        string NameIn(GGUFModel header)
        {
            // A repository called ...-GGUF has one model, and its name is the one the user knows: "SmolLM2-135M-Instruct", where the header says "Smollm2 135M 8k Lc100K Mix1 Ep2"
            string ofRepo = repo.Split('/')[^1]; bool ofOneModel = ofRepo.Length > 5 && ofRepo.EndsWith("-GGUF", StringComparison.OrdinalIgnoreCase);
            string name = !ofOneModel && header.GetMetadataString("general.name") is { Length: > 0 } own ? own : ofRepo; if (name.EndsWith("-GGUF", StringComparison.OrdinalIgnoreCase)) name = name[..^5];
            // "llama" says little: with the repository's name where the two have nothing in common
            string itsRepo = Plain(ofRepo), its = Plain(name); if (!itsRepo.Contains(its) && !its.Contains(itsRepo)) name = $"{repo.Replace('/', '-')}-{name}";
            name = Unfit().Replace(name, "-").Trim('-', '.'); string? format = header.Metadata.ContainsKey("general.file_type") ? TypeOfFile(header.GetMetadataInt("general.file_type", -1)) : null;
            return format == null || QuantizationOf(name) == format ? name : $"{name}-{format}";
        }
    }

    // llama.cpp's llama_ftype
    private static string? TypeOfFile(long type) => type switch
    {
        0 => "F32", 1 => "F16", 2 => "Q4_0", 3 => "Q4_1", 7 => "Q8_0", 8 => "Q5_0", 9 => "Q5_1", 10 => "Q2_K", 11 => "Q3_K_S", 12 => "Q3_K_M", 13 => "Q3_K_L", 14 => "Q4_K_S", 15 => "Q4_K_M", 16 => "Q5_K_S", 17 => "Q5_K_M", 18 => "Q6_K",
        19 => "IQ2_XXS", 20 => "IQ2_XS", 21 => "Q2_K_S", 22 => "IQ3_XS", 23 => "IQ3_XXS", 24 => "IQ1_S", 25 => "IQ4_NL", 26 => "IQ3_S", 27 => "IQ3_M", 28 => "IQ2_S", 29 => "IQ2_M", 30 => "IQ4_XS", 31 => "IQ1_M", 32 => "BF16", _ => null,
    };

    [GeneratedRegex(@"^(?<repo>(.*/)?)blobs/(?<hash>[0-9a-f]{64}|[0-9a-f]{40})\z", RegexOptions.CultureInvariant)]
    private static partial Regex BlobOfCache();
    /// <summary>A blob of a repository, or a list of its files (then without a hash).</summary>
    [GeneratedRegex(@"^(?<repo>(.*/)?)(blobs/(?<hash>[0-9a-f]{64}|[0-9a-f]{40})|trees/[^/]+\.json)\z", RegexOptions.CultureInvariant)]
    private static partial Regex OfRepo();
    [GeneratedRegex(@"^(?<above>(.*/)?)blobs/(?<two>[0-9a-f]{2})/\k<two>[0-9a-f]{62}\z", RegexOptions.CultureInvariant)]
    private static partial Regex SharedBlob();
    [GeneratedRegex(@"^(?<repo>models--[^/\\]+)/blobs/[0-9a-f]+\z", RegexOptions.CultureInvariant)]
    private static partial Regex LinkToBlob();
    [GeneratedRegex(@"[^\p{L}\p{N}._-]+")]
    private static partial Regex Unfit();

    /// <summary>The beginning of a file, read front to back.</summary>
    private sealed class PartsOfFile(ChosenFile file, Func<ChosenFile, long, int, CancellationToken, Task<byte[]>> read) : Stream
    {
        private const int Most = 4 << 20; private long _at;
        public override async ValueTask<int> ReadAsync(Memory<byte> into, CancellationToken ct = default)
        {
            int count = (int)Math.Min(Math.Min(into.Length, Most), file.SizeBytes - _at); if (count <= 0) return 0;
            var got = await read(file, _at, count, ct).ConfigureAwait(false); if (got.Length != count) throw new EndOfStreamException($"{got.Length} of {count} bytes");
            got.CopyTo(into); _at += count; return count;
        }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false; public override long Length => file.SizeBytes; public override long Position { get => _at; set => throw new NotSupportedException(); }
        public override void Flush() { } public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException(); public override void SetLength(long value) => throw new NotSupportedException(); public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
