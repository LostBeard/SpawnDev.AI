using System.Text.Json;

namespace SpawnDev.AI.Server;

/// <summary>
/// A model resolved from Ollama's on-disk cache — points DIRECTLY at the content-addressed blobs
/// (zero-copy; we never duplicate the GGUF). <see cref="GgufPath"/> is loadable straight by
/// <c>InferenceSession.CreateFromGGUFFileAsync</c>.
/// </summary>
public sealed record OllamaModel(
    string Name,            // display name as Ollama shows it, e.g. "gemma4:12b" or "ZimaBlueAI/X:latest"
    string GgufPath,        // blobs/sha256-<hex> — the model layer
    long GgufSize,
    string? MmprojPath,     // projector (vision mmproj) blob, or null for text-only
    string? ParamsJson,     // params blob (sampling defaults / stop arrays) JSON, or null
    bool HasOllamaTemplate, // an Ollama "template" layer is present (Go template; secondary to GGUF chat_template)
    bool HasSystem)         // an Ollama "system" layer is present
{
    /// <summary>sha256 of the manifest (64 hex digits): the id Ollama shows and reports as "digest".</summary>
    public string ManifestDigest { get; init; } = "";
    /// <summary>When the manifest was written (UTC): Ollama's "modified_at".</summary>
    public DateTime ModifiedUtc { get; init; }
}

/// <summary>
/// Reads Ollama's model cache (<c>~/.ollama/models</c> or <c>$OLLAMA_MODELS</c>) — an OCI/Docker
/// content-addressed store — and resolves model names to their GGUF (and projector/params) blobs
/// WITHOUT copying anything. Verified against a real cache (17/17 models resolved: gemma4, gpt-oss,
/// qwen2.5-coder, deepseek-r1, llama3.1, custom spawndev-coder, …).
/// </summary>
/// <remarks>
/// Ollama keeps its manifests in two folders, checked with 0.40.25: <c>manifests-v2</c>, which it writes now, and <c>manifests</c>, from before. A name in both counts from
/// the first, as in Ollama. A manifest can also be a list with one manifest per runner; the one with a GGUF file is ours.
/// </remarks>
public sealed class OllamaModelStore
{
    private const string ModelMedia     = "application/vnd.ollama.image.model";
    private const string ProjectorMedia = "application/vnd.ollama.image.projector";
    private const string ParamsMedia    = "application/vnd.ollama.image.params";
    private const string TemplateMedia  = "application/vnd.ollama.image.template";
    private const string SystemMedia    = "application/vnd.ollama.image.system";

    private readonly string _root;            // …/models
    private readonly string[] _manifestRoots; // …/models/manifests-v2 and …/models/manifests
    private readonly Func<string, bool> _exists = File.Exists;
    private readonly Func<string, DateTime> _modified = File.GetLastWriteTimeUtc;
    private readonly Func<string, IEnumerable<string>> _below = folder => Directory.Exists(folder) ? Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories) : [];
    private readonly Func<string, byte[]> _read = File.ReadAllBytes;

    public OllamaModelStore(string? modelsRoot = null)
    {
        _root = modelsRoot ?? DefaultRoot();
        _manifestRoots = [Path.Combine(_root, "manifests-v2"), Path.Combine(_root, "manifests")];
    }

    /// <summary>A store that is no folder of this computer's file system (<see cref="LocalModels.FindInAsync"/>). Paths have "/" between the names.</summary>
    /// <param name="root">What comes before "manifests/" and "blobs/": empty, or with a "/" at its end.</param>
    internal OllamaModelStore(string root, Func<string, bool> exists, Func<string, DateTime> modified, Func<string, IEnumerable<string>> below, Func<string, byte[]> read)
    {
        _root = root; _manifestRoots = [root + "manifests-v2", root + "manifests"];
        (_exists, _modified, _below, _read, _inBlobs) = (exists, modified, below, read, root + "blobs/");
    }

    /// <summary>Default cache root: <c>$OLLAMA_MODELS</c> else <c>%USERPROFILE%/.ollama/models</c>.</summary>
    public static string DefaultRoot()
    {
        var env = Environment.GetEnvironmentVariable("OLLAMA_MODELS");
        if (!string.IsNullOrWhiteSpace(env)) return env;
        var home = Environment.GetEnvironmentVariable("USERPROFILE")
                   ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(home, ".ollama", "models");
    }

    public bool CacheExists => _manifestRoots.Any(Directory.Exists);

    /// <summary>Enumerate every cached model whose GGUF blob is present on disk.</summary>
    public IReadOnlyList<OllamaModel> List()
    {
        var result = new List<OllamaModel>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in _manifestRoots)
            foreach (var manifestFile in _below(root))
            {
                var name = DisplayName(root, manifestFile);
                if (!seen.Contains(name) && TryParseManifest(name, manifestFile) is { } m && seen.Add(name)) result.Add(m);
            }
        result.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
        return result;
    }

    /// <summary>
    /// Resolve a requested model name to its blobs. Accepts the forms Ollama clients send:
    /// "gemma4:12b", "gemma4" (→ "gemma4:latest"), "ZimaBlueAI/Model:latest", "hf.co/bartowski/Model:Q4_K_M" (also without its host). Returns null if not cached.
    /// </summary>
    public OllamaModel? Resolve(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        string wanted = name.Contains(':') ? name : name + ":latest";
        // Match by display name (handles the library/ namespace + tag normalization uniformly).
        var all = List();
        return all.FirstOrDefault(m => string.Equals(m.Name, wanted, StringComparison.OrdinalIgnoreCase))
            ?? all.FirstOrDefault(m => m.Name.Split('/') is [_, _, _] && string.Equals(m.Name[(m.Name.IndexOf('/') + 1)..], wanted, StringComparison.OrdinalIgnoreCase));
    }

    private OllamaModel? TryParseManifest(string name, string manifestFile)
    {
        try
        {
            var manifest = _read(manifestFile);
            using var doc = JsonDocument.Parse(manifest);
            var choices = doc.RootElement.TryGetProperty("manifests", out var list) && list.ValueKind == JsonValueKind.Array ? list.EnumerateArray().ToArray() : [doc.RootElement];
            foreach (var choice in choices)
                if (FromManifest(name, manifestFile, manifest, choice) is { } model) return model;
            return null;
        }
        catch
        {
            return null; // a malformed/partial manifest must not break listing the rest
        }
    }

    // One manifest. In a list it is either there in full or only named by its digest, and then it is a blob of its own.
    private OllamaModel? FromManifest(string name, string manifestFile, byte[] manifest, JsonElement element)
    {
        JsonDocument? referenced = null;
        try
        {
            if (!element.TryGetProperty("layers", out var layers))
            {
                if (!element.TryGetProperty("digest", out var reference) || reference.GetString() is not { } digest || !_exists(BlobPath(digest))) return null;
                referenced = JsonDocument.Parse(_read(BlobPath(digest)));
                if (!referenced.RootElement.TryGetProperty("layers", out layers)) return null;
            }

            string? modelDigest = null, projDigest = null, paramsDigest = null;
            long modelSize = 0;
            bool hasTemplate = false, hasSystem = false;

            foreach (var l in layers.EnumerateArray())
            {
                var mt = l.GetProperty("mediaType").GetString();
                var dg = l.TryGetProperty("digest", out var d) ? d.GetString() : null;
                var sz = l.TryGetProperty("size", out var s) ? s.GetInt64() : 0;
                switch (mt)
                {
                    case ModelMedia:     modelDigest = dg; modelSize = sz; break;
                    case ProjectorMedia: projDigest = dg; break;
                    case ParamsMedia:    paramsDigest = dg; break;
                    case TemplateMedia:  hasTemplate = true; break;
                    case SystemMedia:    hasSystem = true; break;
                }
            }
            if (modelDigest == null) return null;

            string ggufPath = BlobPath(modelDigest);
            if (!_exists(ggufPath)) return null; // manifest references a blob we don't have

            string? projPath = projDigest != null ? BlobPath(projDigest) : null;
            if (projPath != null && !_exists(projPath)) projPath = null;

            string? paramsJson = null;
            if (paramsDigest != null)
            {
                var pp = BlobPath(paramsDigest);
                if (_exists(pp)) paramsJson = System.Text.Encoding.UTF8.GetString(_read(pp));
            }

            return new OllamaModel(name, ggufPath, modelSize, projPath, paramsJson,
                hasTemplate, hasSystem)
            {
                ManifestDigest = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(manifest)),
                ModifiedUtc = _modified(manifestFile),
            };
        }
        finally { referenced?.Dispose(); }
    }

    // Manifest digests are "sha256:<hex>"; on disk the blob file is "sha256-<hex>".
    private string BlobPath(string digest) => (_inBlobs ?? Path.Combine(_root, "blobs") + Path.DirectorySeparatorChar) + digest.Replace(':', '-');
    private readonly string? _inBlobs;

    // <host>/<ns>/<model>/<tag> → "<model>:<tag>", with the host unless it is Ollama's own, and the namespace unless it is "library": what Ollama shows.
    private static string DisplayName(string root, string manifestFile)
    {
        var rel = manifestFile[root.Length..].Replace('\\', '/').TrimStart('/');
        var parts = rel.Split('/');
        if (parts.Length < 4) return rel; // unexpected shape — surface raw rather than guess
        var ns = parts[1];
        var model = string.Join('/', parts[2..^1]);
        var tag = parts[^1];
        var host = parts[0].Replace("%3A", ":", StringComparison.OrdinalIgnoreCase);
        var prefix = !(host is "registry.ollama.ai" or "ollama.com") ? $"{host}/{ns}/{model}" : ns == "library" ? model : $"{ns}/{model}";
        return $"{prefix}:{tag}";
    }
}
