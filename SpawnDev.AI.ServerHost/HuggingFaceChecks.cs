using System.Text.Json;
using SpawnDev.AI;
using SpawnDev.AI.Server;
using SpawnDev.ILGPU.ML;
using SpawnDev.ILGPU.ML.GGUF;
using SpawnDev.ILGPU.ML.Hub;

/// <summary>Finding models on Hugging Face, asked for real: search, files, names as Ollama writes them, the start of a file, and a pull of a 1 MB model by such a name.</summary>
static class HuggingFaceChecks
{
    const string Toy = "hf.co/ggml-org/models:stories260K";

    public static async Task<int> RunAsync()
    {
        var failures = 0;
        void Check(bool ok, string what) { Console.WriteLine($"TEST: {what}|{(ok ? "PASS" : "FAIL")}"); if (!ok) failures++; }
        var counter = new Counter();
        using var web = new HttpClient(counter);
        var hub = new HuggingFaceModels(web);

        var found = await hub.SearchAsync("smollm2 360m instruct", 10);
        Check(found.Count is > 3 and <= 10 && found.Count(r => r.Quantizations.Contains("Q8_0")) > 1 && found.Zip(found.Skip(1)).All(p => p.First.Downloads >= p.Second.Downloads) && found.Any(r => r is { Architecture: "llama", ContextLength: 8192, Parameters: > 300_000_000, Gated: false, Updated.Year: > 2023 }),
            $"search: {string.Join("; ", found.Take(3))}");
        var old = await hub.SearchAsync("TheBloke/Llama-2-7B-Chat-GGUF", 10); // from before files carried their chat format
        Check(found.Single(r => r.Id == "bartowski/SmolLM2-360M-Instruct-GGUF").KnownFormat && !old.Single(r => r.Id == "TheBloke/Llama-2-7B-Chat-GGUF").KnownFormat, "a model whose chat format is not known is marked");
        Check((await hub.SearchAsync("no-such-model-has-ever-been-called-this-7f3a")).Count == 0, "nothing found is an empty list");
        var gated = await hub.SearchAsync("google gemma 3 qat q4_0 gguf", 20);
        Check(gated.Any(r => r.Gated) && gated.Any(r => !r.Gated), $"models that want an account are marked: {gated.Count(r => r.Gated)} of {gated.Count}");

        var files = await hub.FilesAsync("bartowski/SmolLM2-360M-Instruct-GGUF");
        Check(files.Count > 10 && files.Zip(files.Skip(1)).All(p => p.First.SizeBytes <= p.Second.SizeBytes) && files.All(f => f.Sha256?.Length == 64 && f.SizeBytes > 100_000_000)
            && files.Single(f => f.Quantization == "Q8_0") is { Name: "hf.co/bartowski/SmolLM2-360M-Instruct-GGUF:Q8_0", File: "SmolLM2-360M-Instruct-Q8_0.gguf" }, $"files: {string.Join(", ", files.Select(f => f.Quantization))}");
        var cut = await hub.FilesAsync("Qwen/Qwen2.5-7B-Instruct-GGUF");
        Check(cut.Count(f => f.Parts > 1) > 3 && cut.All(f => f.File.Contains("-of-") == (f.Parts > 1) && (f.Parts == 1 || f.File.Contains("-00001-of-"))) && cut.DistinctBy(f => f.Name).Count() == cut.Count,
            $"a model cut into several files is one of them: {string.Join(", ", cut.Select(f => $"{f.Name[(f.Name.LastIndexOf(':') + 1)..]} {f.SizeBytes / 1e9:F1} GB in {f.Parts}"))}");
        async Task<string> Refused(string repo) { try { await hub.FilesAsync(repo); return "not refused"; } catch (Exception ex) when (ex is FileNotFoundException or ArgumentException) { return ex.Message; } }
        Check((await Refused("nobody-7f3a/nothing")).Contains("no such repository") && (await Refused("../../secrets")).Contains("is not a repository"), "a repository that is not there");
        string own = await Refused("user-file:3f2a/private");
        Check(own.Contains("is not a repository") && !own.Contains("3f2a") && await Refused("user-file:3f2a") == own, "a file of the user is asked about nowhere");

        const string Repo = "hf.co/bartowski/SmolLM2-360M-Instruct-GGUF";
        foreach (var (name, file) in new[] { (Repo, "SmolLM2-360M-Instruct-Q4_K_M.gguf"), (Repo + ":latest", "SmolLM2-360M-Instruct-Q4_K_M.gguf"), ("huggingface.co/bartowski/SmolLM2-360M-Instruct-GGUF:q8_0", "SmolLM2-360M-Instruct-Q8_0.gguf"),
            (Repo + ":SmolLM2-360M-Instruct-Q6_K.gguf", "SmolLM2-360M-Instruct-Q6_K.gguf"), (Repo + ":Q9_X", null), ("hf.co/nobody-7f3a/nothing", null), ("qwen3:4b", null), ("hf.co/only-an-owner", null) })
            Check((await hub.FindAsync(name))?.File == file, $"{name} is {file ?? "nothing"}");

        // Known from the complete headers
        foreach (var (repo, file, cache, chat) in new[] { ("Qwen/Qwen3-0.6B-GGUF", "Qwen3-0.6B-Q8_0.gguf", 114_688, 40_960), ("Qwen/Qwen3-4B-GGUF", "Qwen3-4B-Q4_K_M.gguf", 147_456, 40_960), ("HuggingFaceTB/SmolLM2-360M-Instruct-GGUF", "smollm2-360m-instruct-q8_0.gguf", 40_960, 8192) })
        {
            var start = await hub.StartOfAsync(repo, file);
            Check(start != null && ModelRegistry.EstimateKvBytes(start, 1) == cache && start.ContextLength == chat, $"the start of {file}: {start?.Architecture}, {(start == null ? 0 : ModelRegistry.EstimateKvBytes(start, 1))} bytes per token, {start?.ContextLength} tokens");
        }

        // A looped model keeps its past once for every pass. From the start of its file, before a download.
        var dory = await hub.StartOfAsync("niruai/NVIDIA-Nemotron-Labs-Dory2.0-4B-GGUF", "Dory2.0-4B-Q4_K_M.gguf");
        long Cache(int passes) { dory!.Passes = passes; return ModelRegistry.EstimateKvBytes(dory, 1); }
        Check(dory?.Architecture == "dory2" && Cache(1) > 0 && Cache(2) > Cache(1) && Cache(4) - Cache(2) == 2 * (Cache(2) - Cache(1)), $"{dory?.Architecture}: {Cache(1):N0}, {Cache(2):N0} and {Cache(4):N0} bytes per token with one, two and four passes");

        // Of a file in one piece, of one in several, and of a kind that is no chat model
        foreach (var (repo, file, kind, task) in new[] { ("ggml-org/models", "tinyllamas/stories260K.gguf", "llama", GgufTask.Text), ("Qwen/Qwen2.5-7B-Instruct-GGUF", cut.Last(f => f.Parts > 1).File, "qwen2", GgufTask.Text),
            ("nomic-ai/nomic-embed-text-v1.5-GGUF", "nomic-embed-text-v1.5.Q4_0.gguf", "nomic-bert", GgufTask.Embedding) })
        {
            counter.Asked.Clear();
            var support = await hub.SupportAsync(repo, file);
            Check(support.Kind == kind && support.Standing == GgufStanding.Checked && support.Runs && support.Task == task && counter.Asked.Count < 40, $"{file}: {support.Text} Its chats: {support.Chat}. {counter.Asked.Count} requests");
        }
        try { await hub.SupportAsync("ggml-org/models", "tinyllamas/not-there.gguf"); Check(false, "a file that is not there"); }
        catch (FileNotFoundException ex) { Check(ex.Message.Contains("not-there"), $"a file that is not there: {ex.Message}"); }
        try { await hub.SupportAsync("Qwen/Qwen2.5-7B-Instruct-GGUF", "README.md"); Check(false, "a file that is no GGUF file"); }
        catch (Exception ex) { Check(ex is InvalidDataException && ex.Message.Contains("README.md"), $"a file that is no GGUF file: {ex.GetType().Name} {ex.Message}"); }

        var folder = Directory.CreateTempSubdirectory("hugging-face-test").FullName;
        var store = new FileModelStore(folder);
        var (told, provider) = (new List<string>(), new HubModelProvider(new HttpClientModelSource(web, store), web, [new("tiny", "Qwen/Qwen3-0.6B-GGUF", "Qwen3-0.6B-Q8_0.gguf", 639_446_688)]));
        async Task<string> PullAsync(string name) { try { await provider.PullAsync(name, _ => Task.CompletedTask); return ""; } catch (FileNotFoundException ex) { return ex.Message; } }
        counter.Asked.Clear();
        Check((await PullAsync(Toy)).Contains("not a model this server can download") && counter.Asked.Count == 0, "without HuggingFace set, nobody is asked");
        provider.HuggingFace = hub;
        provider.OnFound = m => told.Add(m.Name);
        Check(await provider.ResolveAsync(Toy) == null && await provider.InstalledAsync(Toy) == null && counter.Asked.Count == 0, "a question alone asks nobody either");
        Check(await PullAsync(Toy) == "" && told.SequenceEqual([Toy]) && (await provider.InstalledAsync(Toy))?.SizeBytes == 1_185_376, $"a pull finds and downloads it: {string.Join(", ", told)}");
        counter.Asked.Clear();
        Check(await PullAsync(Toy) == "" && counter.Asked.Count == 0 && told.Count == 1, "a second pull needs no network");
        foreach (var name in new[] { "hf.co/ggml-org/models", "HF.co/GGML-org/models:latest", "huggingface.co/ggml-org/models:stories260k", "hf.co/ggml-org/models:stories260K.gguf" })
            Check(await provider.ResolveAsync(name) == Toy, $"{name} afterwards: {await provider.ResolveAsync(name)}");
        var no = await PullAsync("hf.co/nobody-7f3a/nothing");
        Check(no.Contains("Hugging Face has no GGUF file for"), $"an unknown one: {no}");
        // The same file as one of the host's own: that one is meant, nothing is added. Broken off before its 639 MB.
        using (var stop = new CancellationTokenSource())
        {
            try { await provider.PullAsync("hf.co/Qwen/Qwen3-0.6B-GGUF:Q8_0", _ => { stop.Cancel(); return Task.CompletedTask; }, stop.Token); } catch (OperationCanceledException) { }
            Check(provider.Models.Count == 2 && told.Count == 1 && await provider.ResolveAsync("hf.co/Qwen/Qwen3-0.6B-GGUF:Q8_0") == "tiny", "a file the host knows under another name");
        }
        var bytes = File.ReadAllBytes(Directory.GetFiles(folder).Single(f => new FileInfo(f).Length == 1_185_376));
        var lengths = Enumerable.Range(0, 20_000).Select(n => HuggingFaceModels.ReadStart(bytes.AsSpan(0, n))).Select(m => m == null ? -1 : ModelRegistry.EstimateKvBytes(m, 1)).ToList();
        Check(lengths[0] == -1 && lengths[^1] == 640, $"cut off anywhere, the start of a file is read or refused, never an error: {lengths.Count(l => l < 0)} times nothing, {lengths.Count(l => l == 640)} times 640");
        await SplitModelChecks.AnswersAsTheWholeAsync(bytes, Check);
        // A header of nothing but lists, each in the one before: 10,000 levels in 120 KB
        var nested = new byte[24 + 8 + 1 + 4 + 12 * 10_000];
        "GGUF"u8.CopyTo(nested); nested[4] = 3; nested[16] = 1; nested[24] = 1; nested[32] = (byte)'x'; nested[33] = 9;
        for (var n = 37; n < nested.Length; n += 12) { nested[n] = 9; nested[n + 4] = 1; }
        Check(HuggingFaceModels.ReadStart(nested) == null, "lists in lists in lists are refused, and the process lives");

        var deleted = new List<string>();
        provider.OnDeleted = deleted.Add;
        Check(await provider.DeleteAsync("hf.co/ggml-org/models") && deleted.SequenceEqual([Toy]) && await provider.InstalledAsync(Toy) == null, $"a deletion is told: {string.Join(", ", deleted)}");
        Check(!await provider.DeleteAsync(Toy) && deleted.Count == 1, "but not when there was nothing to delete");

        // A page adds a model to its worker
        using var context = MLContext.Create().ToContext();
        using var accelerator = MLContext.CreateCpuAccelerator(context);
        var worker = new HubModelProvider(new HttpClientModelSource(web, store), web, []);
        await using (var registry = new ModelRegistry(worker, accelerator, 512))
        {
            var router = new AiApiRouter(new AiChatEngine(registry)) { HubModels = worker };
            var add = JsonSerializer.SerializeToElement(new { name = Toy, repo = "ggml-org/models", file = "tinyllamas/stories260K.gguf", sizeBytes = 1_185_376, description = "A toy." });
            var answer = new Recorder();
            Check(!await router.TryHandleAsync("POST", "/ai/models", add, answer) && worker.Models.Count == 0, "models can only be added where the host allows it");
            router.AllowAddingModels = true;
            for (var i = 0; i < 2; i++) await router.TryHandleAsync("POST", "/ai/models", add, answer = new());
            Check(answer.Status == 200 && worker.Models is [{ ApproxSizeBytes: 1_185_376, Description: "A toy." }], $"a page adds a model, twice is once: {answer.Status} {answer.Body}");
            await router.TryHandleAsync("POST", "/ai/models", JsonSerializer.SerializeToElement(new { name = "x", repo = "no-owner", file = "y" }), answer = new());
            Check(answer.Status == 400 && worker.Models.Count == 1, $"half a model: {answer.Status} {answer.Body}");
            int before = worker.Models.Count; await router.TryHandleAsync("POST", "/ai/models", JsonSerializer.SerializeToElement(new { name = "own", repo = "user-file:3f2a", file = "y.gguf", sizeBytes = 5 }), answer = new());
            Check(answer.Status == 200 && worker.Models.Count == before + 1 && worker.Models.Any(m => m.Name == "own" && m.Repo == "user-file:3f2a"), "a file of the user is added, its name needs no owner"); worker.Remove("own");
            await router.TryHandleAsync("POST", "/ai/models", JsonSerializer.SerializeToElement(new { name = "x", repo = "a/b", file = "y", sizeBytes = "many" }), answer = new());
            Check(answer.Status == 200 && worker.Models.Count == 2 && worker.Remove("x"), $"a size that is no number counts as unknown: {answer.Status} {answer.Body}");
            foreach (var (eye, eyeBytes) in new (string?, long)[] { ("mmproj.gguf", 7), (null, 0) })      // the second time as a page that knows nothing of it
                await router.TryHandleAsync("POST", "/ai/models", JsonSerializer.SerializeToElement(new { name = "sees", repo = "a/b", file = "y", visionFile = eye, visionBytes = eyeBytes }), answer = new());
            Check(worker.Models is [_, { VisionFile: "mmproj.gguf", VisionBytes: 7 }], $"with its part that sees, which stays: {worker.Models[^1].VisionFile} {worker.Models[^1].VisionBytes}");
            await router.TryHandleAsync("POST", "/ai/models", JsonSerializer.SerializeToElement(new { name = "sees", repo = "a/b", file = "another" }), answer = new());
            Check(worker.Models[^1].VisionFile == null && worker.Remove("sees"), "but not with another file under the same name");
            await router.TryHandleAsync("POST", "/api/chat", JsonSerializer.SerializeToElement(new { model = Toy, stream = false, messages = new[] { new { role = "user", content = "Once" } }, options = new { num_predict = 12 } }), answer = new());
            Check(answer.Status == 200 && answer.Body.Contains("\"done\":true"), $"and it answers: {answer.Status} {(answer.Body.Length > 160 ? answer.Body[..160] : answer.Body)}");
            Check(worker.Remove(Toy) && !worker.Remove(Toy) && await worker.ResolveAsync(Toy) == null, "and can be forgotten");
        }

        Directory.Delete(folder, true);
        Console.WriteLine(failures == 0 ? "hugging-face-test: all passed" : $"hugging-face-test: {failures} FAILED");
        return failures == 0 ? 0 : 1;
    }

    /// <summary>Real requests, written down.</summary>
    sealed class Counter() : DelegatingHandler(new HttpClientHandler())
    {
        public List<string> Asked { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            lock (Asked) Asked.Add(request.RequestUri!.ToString());
            return base.SendAsync(request, ct);
        }
    }

    sealed class Recorder : IAiServerTransport
    {
        public int Status; public string Body = "";
        public CancellationToken Aborted => default;
        public Task WriteJsonAsync(int statusCode, object payload) => WriteTextAsync(statusCode, JsonSerializer.Serialize(payload));
        public Task WriteTextAsync(int statusCode, string text) { (Status, Body) = (statusCode, text); return Task.CompletedTask; }
        public Task StartEventStreamAsync(AiEventStreamKind kind) => Task.CompletedTask;
        public Task WriteEventAsync(string? eventName, object payload) => Task.CompletedTask;
        public Task WriteRawAsync(string text) => Task.CompletedTask;
    }
}
