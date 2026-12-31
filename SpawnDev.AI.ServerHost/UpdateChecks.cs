using System.Text.Json;
using SpawnDev.AI;
using SpawnDev.AI.Server;
using SpawnDev.ILGPU.ML;
using SpawnDev.ILGPU.ML.Hub;

/// <summary>
/// Whether models that are here have a newer version: a real file of 1 MB on Hugging Face whose recorded sha256 is changed or missing, and played answers for models of several files that share some. Models of Ollama are in
/// <see cref="OllamaRegistryChecks"/>. Network, no GPU.
/// </summary>
static class UpdateChecks
{
    const string Repo = "someone/seers", Eye = "mmproj-F16.gguf", Small = "seer-Q4_K_M.gguf", Large = "seer-Q8_0-00001-of-00002.gguf", Rest = "seer-Q8_0-00002-of-00002.gguf", Reader = "reader-Q6_K.gguf";
    const string ToyRepo = "ggml-org/models", ToyFile = "tinyllamas/stories260K.gguf";
    const long ToyBytes = 1_185_376;

    public static async Task<int> RunAsync()
    {
        var failures = 0;
        void Check(bool ok, string what) { Console.WriteLine($"TEST: {what}|{(ok ? "PASS" : "FAIL")}"); if (!ok) failures++; }
        var folder = Directory.CreateTempSubdirectory("update-test").FullName;
        try
        {
            await RealAsync(Check, Path.Combine(folder, "real"));
            await PlayedAsync(Check, Path.Combine(folder, "played"));
        }
        finally { Directory.Delete(folder, true); }
        Console.WriteLine($"RESULTS: {failures} failed");
        return failures == 0 ? 0 : 1;
    }

    static async Task RealAsync(Action<bool, string> check, string folder)
    {
        using var web = new HttpClient();
        var store = new FileModelStore(folder);
        var source = new HttpClientModelSource(web, store);
        var provider = new HubModelProvider(source, web, [new("toy", ToyRepo, ToyFile, ToyBytes)]);
        var key = source.CacheKey(ToyRepo, ToyFile);
        check(await provider.CheckUpdateAsync("toy") == null && await provider.CheckStoredAsync("toy", _ => throw new InvalidOperationException("a report")) == null, "a model that is not here has no answer");
        await provider.PullAsync("toy", _ => Task.CompletedTask);
        var same = await provider.CheckUpdateAsync("TOY");
        check(same is { Name: "toy", State: AiUpdateState.Same, Bytes: 0, Why: null, CanBeChecked: false, Files: [{ Name: ToyFile, Bytes: ToyBytes }] }, $"just pulled: {same?.State} {same?.Why}");

        await store.SetContentIdAsync(key, new ModelContentId(new string('0', 64), null));
        var newer = await provider.CheckUpdateAsync("toy");
        check(newer is { State: AiUpdateState.Newer, Bytes: ToyBytes, Why: null, CanBeChecked: false, PublishedAt: { } at } && at < DateTimeOffset.UtcNow, $"another version was downloaded once: {newer?.State}, {newer?.Bytes:N0} bytes of {newer?.PublishedAt:d}");

        // As from a version that recorded nothing
        await using (var stored = (await store.OpenReadAsync(key))!)
        {
            var bytes = new byte[ToyBytes];
            await stored.ReadExactlyAsync(bytes);
            await stored.DisposeAsync();
            await store.RemoveAsync(key);
            await store.PutAsync(key, new MemoryStream(bytes));
        }
        var unknown = await provider.CheckUpdateAsync("toy");
        check(unknown is { State: AiUpdateState.Unknown, Bytes: 0, Why.Length: > 0, CanBeChecked: true }, $"nothing recorded: {unknown?.State}, {unknown?.Why}");
        try { await provider.CheckStoredAsync("toy", _ => throw new IOException("the client is gone")); check(false, "a report that throws stops it"); }
        catch (IOException ex) { check(ex.Message == "the client is gone", "a report that throws stops it"); }
        await using (var again = new Router(provider))
        {
            // hashed or not by the attempt that was stopped: a new copy
            await store.RemoveAsync(key); await provider.PullAsync("toy", _ => Task.CompletedTask);
            var bytes = await File.ReadAllBytesAsync(Path.Combine(folder, key)); await store.RemoveAsync(key); await store.PutAsync(key, new MemoryStream(bytes));
            var frames = (await again.AskAsync("POST", "/ai/models/check", new { name = "Toy" })).Body.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(f => JsonDocument.Parse(f).RootElement).ToList();
            check(frames.Count >= 3 && frames[^2].GetProperty("completed").GetInt64() == ToyBytes && frames[^2].GetProperty("total").GetInt64() == ToyBytes && frames[0].GetProperty("status").GetString() == "checking " + ToyFile
                && frames[^1].GetProperty("status").GetString() == "success" && frames[^1].GetProperty("model").GetProperty("state").GetString() == "same", $"read once, it is known: {string.Join(" ", frames.Select(f => f.GetRawText()))}");
            var second = await again.AskAsync("POST", "/ai/models/check", new { name = "toy" });
            check(second.Body.Count(c => c == '\n') == 1 && second.Body.Contains("\"state\":\"same\""), "and no second time is needed");
        }
    }

    static async Task PlayedAsync(Action<bool, string> check, string folder)
    {
        using var web = new HttpClient();
        var store = new FileModelStore(folder);
        var source = new Played(new HttpClientModelSource(web, store));
        HubModelOption Seer(string name, string file) => new(name, Repo, file, 100) { VisionFile = Eye, VisionBytes = 9000 };
        var provider = new HubModelProvider(source, web, [Seer("small", Small), Seer("large", Large), Seer("reader", Reader), new("elsewhere", "someone/else", "other.gguf", 100), Seer("absent", "seer-Q2_K.gguf")]);
        foreach (var (repo, file, bytes) in new[] { (Repo, Small, SplitModelChecks.Header("gemma4", 1)), (Repo, Large, SplitModelChecks.Header("gemma4", 2, 0, 2)), (Repo, Rest, SplitModelChecks.Header("gemma4", 3, 1, 2)), (Repo, Reader, SplitModelChecks.Header("qwen2", 4)), (Repo, Eye, SplitModelChecks.Bytes(9000, 5)), ("someone/else", "other.gguf", SplitModelChecks.Header("qwen2", 6)) })
        {
            await store.PutAsync(source.CacheKey(repo, file), new MemoryStream(bytes));
            await store.SetContentIdAsync(source.CacheKey(repo, file), new ModelContentId(new string('a', 64), null));
        }
        string[] names = ["small", "large", "reader", "elsewhere", "absent", "small", "nobody"];
        async Task<string> Is() => string.Join("; ", (await provider.CheckUpdatesAsync(names)).Select(u => $"{u.Name} {u.State} {u.Bytes}{(u.Why is { } why ? " " + why : "")}"));

        var all = await Is();
        check(all == "small Same 0; large Same 0; reader Same 0; elsewhere Same 0" && source.Asked.Count == 2 && source.Asked.Contains($"{Repo}: {Eye}, {Reader}, {Small}, {Large}, {Rest}"), $"each file is asked for once, a repository at a time: {all} ({string.Join("; ", source.Asked)})");
        source.States[Eye] = new(Eye, ModelFileState.Newer, new('a', 64), new('b', 64), 9100, new(2026, 12, 30, 0, 0, 0, TimeSpan.Zero), null);
        all = await Is();
        check(all == "small Newer 9100; large Newer 9100; reader Same 0; elsewhere Same 0", $"a new part that sees is new for the models that use it: {all}");
        source.States[Rest] = new(Rest, ModelFileState.Unknown, new('a', 64), null, null, null, "nobody says so");
        source.States[Reader] = new(Reader, ModelFileState.Unknown, new('a', 64), null, null, null, "nobody says so");
        all = await Is();
        check(all == "small Newer 9100; large Newer 9100; reader Unknown 0 nobody says so; elsewhere Same 0", $"newer counts before unknown: {all}");
        source.States.Remove(Eye);
        all = await Is();
        check(all == "small Same 0; large Unknown 0 nobody says so; reader Unknown 0 nobody says so; elsewhere Same 0", $"one file of two that nobody knows about: {all}");
        check(await provider.CheckUpdateAsync("large") is { CanBeChecked: false }, "reading a file again does not help when its version is recorded");
        // Two files that do not belong together: no model that could run, and no reason to say nothing about the others, or to keep it
        await store.PutAsync(source.CacheKey(Repo, Rest), new MemoryStream(SplitModelChecks.Header("gemma4", 7)));
        await store.SetContentIdAsync(source.CacheKey(Repo, Rest), new ModelContentId(new string('a', 64), null));
        check(await Is() == all, "a damaged model stops nothing");
        await store.PutAsync(source.CacheKey(Repo, Rest), new MemoryStream(SplitModelChecks.Header("gemma4", 3, 1, 2)));
        await store.SetContentIdAsync(source.CacheKey(Repo, Rest), new ModelContentId(new string('a', 64), null));
        await store.RemoveAsync(source.CacheKey(Repo, Eye));
        source.Asked.Clear();
        await provider.CheckUpdateAsync("small");
        check(source.Asked is [$"{Repo}: {Small}"], $"without the part that sees it is not asked for: {string.Join("; ", source.Asked)}");

        // Another program's models are left to it, and its files are not asked for
        var others = new HubModelProvider(new HttpClientModelSource(web, store), web, []);
        var both = new CombinedModelProvider(others, provider);
        source.Asked.Clear();
        check((await both.CheckUpdatesAsync(names)).Count == 4 && source.Asked.Count == 2 && (await both.CheckStoredAsync("small", _ => throw new InvalidOperationException("a report")))?.State == AiUpdateState.Same, "the same through a combined provider");

        await using var router = new Router(provider);
        var list = await router.AskAsync("GET", "/ai/models/updates");
        using var doc = JsonDocument.Parse(list.Body);
        var models = doc.RootElement.GetProperty("models").EnumerateArray().Select(m => $"{m.GetProperty("name").GetString()} {m.GetProperty("state").GetString()}").Order(StringComparer.Ordinal).ToList();
        check(list.Status == 200 && models.SequenceEqual(["elsewhere same", "large unknown", "reader unknown", "small same"]), $"the route, for all that are here: {string.Join(", ", models)}");
        var one = await router.AskAsync("GET", "/ai/models/updates?name=LARGE");
        var read = JsonDocument.Parse(one.Body).RootElement.GetProperty("models").Deserialize<List<AiModelUpdate>>(new JsonSerializerOptions(JsonSerializerDefaults.Web) { Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } })!;
        check(read is [{ Name: "large", State: AiUpdateState.Unknown, Why: "nobody says so", Files.Count: 2 }], $"for one: {one.Body}");
        var (missing, empty) = (await router.AskAsync("GET", "/ai/models/updates?name=absent"), await router.AskAsync("POST", "/ai/models/check", new { }));
        check(missing.Status == 404 && empty.Status == 400, $"a model that is not here {missing.Status}, no name {empty.Status}");
        router.Is.Offers = name => name != "small";
        var hidden = await router.AskAsync("GET", "/ai/models/updates?name=small");
        var rest = await router.AskAsync("GET", "/ai/models/updates");
        check(hidden.Status == 404 && hidden.Body == missing.Body.Replace("absent", "small") && !rest.Body.Contains("\"small\"") && (await router.AskAsync("POST", "/ai/models/check", new { name = "small" })).Status == 404, "a hidden model is one that nobody has");
        router.Is.AllowModelChanges = false;
        source.Asked.Clear();
        check((await router.AskAsync("GET", "/ai/models/updates")).Status == 403 && (await router.AskAsync("POST", "/ai/models/check", new { name = "large" })).Status == 403 && source.Asked.Count == 0, "only where clients may change models");
    }

    /// <summary>A source whose files are really stored, and whose publisher says what a check wants.</summary>
    sealed class Played(HttpClientModelSource inner) : ICachingModelSource
    {
        public Dictionary<string, ModelFileUpdate> States { get; } = [];
        public List<string> Asked { get; } = [];
        public IModelStore Store => inner.Store;
        public string CacheKey(string repoId, string filePath) => inner.CacheKey(repoId, filePath);
        public IReadOnlyList<ActiveModelDownload> ActiveDownloads => [];
        public Task<Stream> OpenAsync(string repoId, string filePath, CancellationToken cancellationToken = default) => inner.OpenAsync(repoId, filePath, cancellationToken);
        public Task<byte[]> FetchBytesAsync(string repoId, string filePath, CancellationToken cancellationToken = default) => inner.FetchBytesAsync(repoId, filePath, cancellationToken);
        public Task<IReadOnlyList<ModelFileUpdate>> CheckForUpdatesAsync(string repoId, IReadOnlyList<string> filePaths, CancellationToken cancellationToken = default)
        {
            Asked.Add($"{repoId}: {string.Join(", ", filePaths.Order(StringComparer.Ordinal))}");
            return Task.FromResult<IReadOnlyList<ModelFileUpdate>>([.. filePaths.Select(f => States.GetValueOrDefault(f) ?? new(f, ModelFileState.Same, new('a', 64), new('a', 64), 100, null, null))]);
        }
    }

    /// <summary>The routes over a provider. No model is loaded.</summary>
    sealed class Router : IAsyncDisposable
    {
        readonly ILGPU.Context _context = MLContext.Create().ToContext();
        readonly ILGPU.Runtime.Accelerator _accelerator;
        readonly ModelRegistry _registry;
        public AiApiRouter Is { get; }

        public Router(IAiModelProvider provider)
        {
            _accelerator = MLContext.CreateCpuAccelerator(_context);
            _registry = new(provider, _accelerator, 512);
            Is = new(new AiChatEngine(_registry)) { AllowModelChanges = true };
        }

        public async Task<(int Status, string Body)> AskAsync(string method, string path, object? body = null)
        {
            var to = new LocalModelChecks.Recorder();
            if (!await Is.TryHandleAsync(method, path, body == null ? null : JsonSerializer.SerializeToElement(body), to)) return (0, "");
            return (to.Status, to.Body);
        }

        public async ValueTask DisposeAsync() { await _registry.DisposeAsync(); _accelerator.Dispose(); _context.Dispose(); }
    }
}
