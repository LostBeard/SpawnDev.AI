using SpawnDev.ILGPU.ML.GGUF;

namespace SpawnDev.AI.Server;

/// <summary>A file in a folder that the user chose, e.g. in a browser (<c>showDirectoryPicker</c>).</summary>
/// <param name="Path">From the chosen folder on, with "/" between the names and without the folder's own name.</param>
public sealed record ChosenFile(string Path, long SizeBytes, DateTime ModifiedUtc);

/// <summary>A model in a chosen folder, as <see cref="HubModelProvider.Add"/> takes it, and which file stands for which of its files.</summary>
/// <param name="Model">Its coordinates in the source's cache. Without a known repository they are made up.</param>
/// <param name="Files">Every file of it that is there: the cache knows it by <c>source.CacheKey(Repo, File)</c>, and its bytes are in the chosen folder at Path.</param>
public sealed record ChosenModel(HubModelOption Model, IReadOnlyList<(string Repo, string File, string Path)> Files);

public static partial class LocalModels
{
    /// <summary>
    /// The models in a folder that only the list of its files is known of, by the same rules as <see cref="FindAll"/>: a browser shows a page the folder that the user chose, and no path. Ollama's store is found by its manifests, Hugging Face's cache
    /// and LM Studio's folder by their names for folders, wherever they are in it; every other GGUF file goes by its name. <see cref="LocalModel.Path"/> and the other paths of the result are those of the list.
    /// </summary>
    /// <param name="folder">The chosen folder's own name: somebody can choose <c>models--owner--repo</c> itself.</param>
    /// <param name="files">All files in it, those of its subfolders too. Ollama's have no ending, so leave none out.</param>
    /// <param name="read">Reads one of them. Only Ollama's manifests and settings are asked for, a few thousand bytes each, and the lists of Hugging Face's cache where its links are not seen.</param>
    /// <param name="readPart">So many bytes of a file from a place on. For Hugging Face's cache on Linux and macOS, whose links a page does not see: where the cache has no list of the repository's files either, the models are named by their
    /// headers, some megabytes each. Null: those are not found.</param>
    public static async Task<IReadOnlyList<LocalModel>> FindInAsync(string folder, IReadOnlyList<ChosenFile> files, Func<ChosenFile, CancellationToken, Task<byte[]>> read, CancellationToken ct = default,
        Func<ChosenFile, long, int, CancellationToken, Task<byte[]>>? readPart = null)
    {
        Dictionary<string, ChosenFile> byPath = new(StringComparer.Ordinal);
        foreach (var file in files) byPath[file.Path] = file;
        List<LocalModel> found = [];

        // Ollama: wherever there are manifests beside blobs
        HashSet<string> stores = new(StringComparer.Ordinal);
        foreach (var path in byPath.Keys)
            if (("/" + path).IndexOf("/blobs/sha256-", StringComparison.Ordinal) is >= 0 and var at) stores.Add(path[..at]);      // what comes before "blobs/"
        foreach (var store in stores)
        {
            // the store is read without waiting, from what is here already; what it missed is brought, and it is read again: a manifest first, then what that names
            Dictionary<string, byte[]> have = new(StringComparer.Ordinal); HashSet<string> missing = new(StringComparer.Ordinal);
            OllamaModelStore Look() => new(store, file => byPath.ContainsKey(file), file => byPath[file].ModifiedUtc, below => byPath.Keys.Where(p => p.StartsWith(below + "/", StringComparison.Ordinal)),
                file => have.TryGetValue(file, out var bytes) ? bytes : Missing(file));
            byte[] Missing(string file) { missing.Add(file); throw new IOException("not read yet"); }
            IReadOnlyList<OllamaModel> its;
            while (true)
            {
                missing.Clear(); its = Look().List(); if (missing.Count == 0) break;
                foreach (var path in missing)
                    try { have[path] = byPath[path].SizeBytes <= MostInManifest ? await read(byPath[path], ct).ConfigureAwait(false) : []; }
                    catch (Exception ex) when (ex is not OperationCanceledException) { have[path] = []; }       // the others still count
            }
            found.AddRange(its.Select(OfOllama));
        }

        var blobs = await NamesOfBlobsAsync(folder, byPath, read, readPart, ct).ConfigureAwait(false);
        found.AddRange(Group([.. byPath.Keys.Where(p => p.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase)), .. blobs.Keys], Place, p => (byPath.TryGetValue(p, out var f) || blobs.TryGetValue(p, out f)) && f.SizeBytes > 0 ? (f.Path, f.SizeBytes, f.ModifiedUtc) : null, blobs.Count > 0));
        return found;

        (string Owner, string? Repo, string Root) Place(string path)
        {
            var names = $"{folder}/{path}".Split('/');
            for (int i = 0; i < names.Length - 1; i++)
            {
                if (i + 3 < names.Length && names[i + 1] == "snapshots" && RepoOfCache(names[i]) is { } repo) return ("Hugging Face", repo, Root(i + 3));
                if (names[i + 1] == ByHeader && RepoOfCache(names[i]) != null) return ("Hugging Face", null, "");
                // owner/repo/file says nothing by itself, and a wrong guess would ask Hugging Face about private names: only in LM Studio's own folder
                if (i + 5 == names.Length && (names[i] is ".lmstudio" or "lm-studio") && names[i + 1] == "models") return ("LM Studio", $"{names[i + 2]}/{names[i + 3]}", Root(i + 4));
            }
            return (folder, null, "");
            string Root(int count) => count <= 1 ? "" : string.Join('/', names[1..count]) + "/";
        }
    }

    // A manifest with its list of layers, and a model's settings. Their files are under 10 KB.
    private const long MostInManifest = 1 << 20;

    /// <summary>
    /// How <see cref="HubModelProvider"/> knows a model of <see cref="FindInAsync"/>: with a known repository by its real names, so that a check for a newer version works as for a downloaded one; else under <paramref name="ownRepo"/>, which no request names.
    /// </summary>
    /// <param name="ownRepo">A repository name for files that have none: <c>user-file:</c> and something that stands for the folder.</param>
    /// <param name="private">Also a known repository goes by <paramref name="ownRepo"/>: then nobody is asked about it.</param>
    public static ChosenModel Choose(LocalModel model, string ownRepo, bool @private = false)
    {
        if (!HuggingFaceModels.IsUsersFile(ownRepo)) throw new ArgumentException("The name has to begin with user-file: or Hugging Face is asked about it.", nameof(ownRepo));
        var (repo, root) = model.Repo != null && !@private ? (model.Repo, model.RepoRoot) : (ownRepo, "");
        List<(string Repo, string File, string Path)> files = [.. model.Parts.Concat(model.VisionFiles.Take(1)).Concat(model.DraftFiles.Take(1)).Select(path => (repo, FileOf(path), path))];
        return new(new HubModelOption(model.Name, repo, FileOf(model.Path), model.SizeBytes) { VisionFile = model.VisionFiles.Count > 0 ? FileOf(model.VisionFiles[0]) : null, DraftFile = model.DraftFiles.Count > 0 ? FileOf(model.DraftFiles[0]) : null }, files);
        // beside the model's own folder there is nothing of its repository
        string FileOf(string real) => (model.ListedAs?.GetValueOrDefault(real) ?? real) is var path && path.StartsWith(root, StringComparison.Ordinal) ? path[root.Length..] : path;
    }
}
