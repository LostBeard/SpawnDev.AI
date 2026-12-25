using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using ILGPU.Runtime;
using SpawnDev.AI;
using SpawnDev.AI.Server;
using SpawnDev.ILGPU.ML;
using SpawnDev.ILGPU.ML.Hub;

/// <summary>
/// Models that other programs keep on this computer, with real files: a 1 MB model in the folders of Hugging Face and LM Studio, and in one that Ollama's own program made
/// (with its path as the last argument). They answer from where they lie, and nothing of theirs is changed.
/// </summary>
static class LocalModelChecks
{
    const string Toy = "tinystories:260k";

    public static async Task<int> RunAsync(string[] args)
    {
        var failures = 0;
        void Check(bool ok, string what) { Console.WriteLine($"TEST: {what}|{(ok ? "PASS" : "FAIL")}"); if (!ok) failures++; }
        var folder = Directory.CreateTempSubdirectory("local-models-test").FullName;
        using var context = MLContext.Create().ToContext();
        using var accelerator = args.ElementAtOrDefault(1) switch
        {
            "cuda" => context.Devices.First(d => d.AcceleratorType == AcceleratorType.Cuda).CreateAccelerator(context),
            "opencl" => context.Devices.First(d => d.AcceleratorType == AcceleratorType.OpenCL).CreateAccelerator(context),
            _ => MLContext.CreateCpuAccelerator(context),
        };

        // Our own copy, downloaded as an app does it
        using var web = new HttpClient();
        var store = new FileModelStore(Path.Combine(folder, "own"));
        var own = new HubModelProvider(new HttpClientModelSource(web, store), web, [new(Toy, "ggml-org/models", "tinyllamas/stories260K.gguf", 1_185_376, "A toy.")]);
        await own.PullAsync(Toy, _ => Task.CompletedTask);
        var toy = Directory.EnumerateFiles(store.RootDirectory).Single(f => !f.EndsWith(".meta"));
        string Copy(params string[] parts)
        {
            var to = Path.Combine([folder, .. parts]);
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            File.Copy(toy, to);
            return to;
        }

        // Hugging Face: a link into its blobs where the system allows links, a copy where it does not (Windows without developer mode), as its own library does it
        var blob = Copy("hf", "models--Some-One--Toy--Model-GGUF", "blobs", "abc");
        var link = Path.Combine(folder, "hf", "models--Some-One--Toy--Model-GGUF", "snapshots", "0123abc", "toy-model-Q4_K_M.gguf");
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        bool linked = true;
        try { File.CreateSymbolicLink(link, blob); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { File.Copy(toy, link); linked = false; }
        Copy("hf", "models--Some-One--Toy--Model-GGUF", "snapshots", "0123abc", "mmproj-toy-model-f16.gguf");
        Copy("hf", "models--Big--Cut-GGUF", "snapshots", "1", "cut-Q8_0-00001-of-00002.gguf");
        var hf = LocalModels.FindHuggingFace(Path.Combine(folder, "hf"));
        Check(hf is [{ Name: "hf.co/Some-One/Toy--Model-GGUF:Q4_K_M", SizeBytes: 1_185_376, Owner: "Hugging Face" }], $"Hugging Face ({(linked ? "a link" : "a copy")}), without picture readers and cut models: {string.Join(", ", hf.Select(m => m.Name))}");

        Copy("lms", "bartowski", "Toy-GGUF", "Toy-IQ3_XS.gguf"); Copy("lms", "bartowski", "Toy-GGUF", "Toy-bf16.gguf"); Copy("lms", "bartowski", "Toy-GGUF", "toy-of-qwen3.gguf");
        var lms = LocalModels.FindLmStudio(Path.Combine(folder, "lms"));
        Check(lms.Select(m => m.Name).SequenceEqual(["hf.co/bartowski/Toy-GGUF:BF16", "hf.co/bartowski/Toy-GGUF:IQ3_XS", "hf.co/bartowski/Toy-GGUF:toy-of-qwen3"]), $"LM Studio: {string.Join(", ", lms.Select(m => m.Name))}");

        Copy("mine", "deep", "er", "my toy.gguf"); File.WriteAllBytes(Path.Combine(folder, "mine", "empty.gguf"), []); File.WriteAllText(Path.Combine(folder, "mine", "notes.txt"), "no model");
        var mine = LocalModels.FindFolder(Path.Combine(folder, "mine"));
        Check(mine is [{ Name: "my toy" }], $"any folder: {string.Join(", ", mine.Select(m => m.Name))}");
        Check(LocalModels.FindFolder(Path.Combine(folder, "nowhere")).Count + LocalModels.FindOllama(Path.Combine(folder, "nowhere")).Count + LocalModels.FindHuggingFace(Path.Combine(folder, "nowhere")).Count
            + LocalModels.FindLmStudio(Path.Combine(folder, "nowhere")).Count == 0, "folders that are not there have none");
        _ = LocalModels.FindAll();   // whatever this computer has: it must not throw

        IReadOnlyList<LocalModel> ollama = [];
        if (args.ElementAtOrDefault(2) is { } program)
        {
            await CreateWithOllamaAsync(program, folder, toy);
            ollama = LocalModels.FindOllama(Path.Combine(folder, "ollama"));
            Check(ollama is [{ Name: "my-toy:latest", SizeBytes: 1_185_376, Owner: "Ollama", Digest.Length: 64 } made] && made.DefaultOptionsJson!.Contains("0.25"), $"Ollama, made by its own program: {string.Join(", ", ollama)}");
        }

        if (ollama.Count == 1)
        {
            // Ollama writes to manifests-v2 (0.40.25) or to manifests (0.34.4): the other one is where a computer that has seen both keeps some too.
            // The same manifest there, under Hugging Face's host, and as a list: named by its digest (a current Ollama keeps every manifest as a blob too), after one for Macs
            bool current = Directory.Exists(Path.Combine(folder, "ollama", "manifests-v2"));
            var written = Directory.EnumerateFiles(Path.Combine(folder, "ollama", current ? "manifests-v2" : "manifests"), "latest", SearchOption.AllDirectories).Single();
            string Manifest(string root, params string[] name) { var to = Path.Combine([folder, "ollama", root, .. name]); Directory.CreateDirectory(Path.GetDirectoryName(to)!); return to; }
            File.Copy(written, Manifest(current ? "manifests" : "manifests-v2", "registry.ollama.ai", "library", "my-toy", "latest")); // in both: one model
            File.Copy(written, Manifest("manifests", "registry.ollama.ai", "library", "old-toy", "1b"));
            File.Copy(written, Manifest("manifests-v2", "hf.co", "bartowski", "Toy-GGUF", "Q8_0"));
            var asBlob = Path.Combine(folder, "ollama", "blobs", "sha256-" + ollama[0].Digest);
            if (!current && !File.Exists(asBlob)) File.Copy(written, asBlob);
            File.WriteAllText(Manifest("manifests-v2", "ollama.com", "someone", "listed", "latest"), $$"""
                {"schemaVersion":2,"mediaType":"application/vnd.ollama.manifest.list.v2+json","manifests":[
                {"mediaType":"application/vnd.docker.distribution.manifest.v2+json","runner":"mlx","format":"safetensors","digest":"sha256:{{new string('0', 64)}}"},
                {"mediaType":"application/vnd.docker.distribution.manifest.v2+json","runner":"llamacpp","format":"gguf","digest":"sha256:{{ollama[0].Digest}}"}]}
                """);
            File.WriteAllText(Manifest("manifests-v2", "ollama.com", "library", "broken", "latest"), "{ not a manifest");
            ollama = LocalModels.FindOllama(Path.Combine(folder, "ollama"));
            Check(ollama.Select(m => m.Name).SequenceEqual(["hf.co/bartowski/Toy-GGUF:Q8_0", "my-toy:latest", "old-toy:1b", "someone/listed:latest"]), $"Ollama's old folder, another host, and a list: {string.Join(", ", ollama.Select(m => m.Name))}");
            var cache = new OllamaModelStore(Path.Combine(folder, "ollama"));
            Check(cache.Resolve("bartowski/Toy-GGUF:Q8_0")?.Name == ollama[0].Name && cache.Resolve("old-toy") == null && cache.Resolve("MY-TOY")?.Name == "my-toy:latest", "a host can be left out, a tag other than latest cannot");
        }

        // They answer, word for word like our own copy
        var before = Hashes(folder);
        var local = new LocalModelProvider(() => [.. hf, .. lms, .. mine, .. ollama]);
        await using (var registry = new ModelRegistry(new CombinedModelProvider(own, local), accelerator, 512))
        {
            var engine = new AiChatEngine(registry);
            async Task<string> Ask(string model) => (await engine.ChatAsync(new AiChatRequest { Model = model, Messages = [new("user", "Once upon a time")], Options = new() { Temperature = 0, MaxOutputTokens = 24 } })).Text;
            var expected = await Ask(Toy);
            foreach (var model in local.Models.Select(m => m.Name).Append("MY-TOY").Where(m => m != "MY-TOY" || ollama.Count > 0))
                Check(expected.Length > 20 && await Ask(model) == expected, $"{model} answers like our own copy");
            var shown = await registry.Provider.ShowAsync(hf[0].Name);
            Check(shown is { Family: "llama", ContextLength: > 0, QuantizationLevel: "Q4_K_M" } && await registry.Provider.EstimateDeviceBytesAsync(hf[0].Name, 512) > hf[0].SizeBytes, $"show reads the header: {shown}");
            var listed = await registry.Provider.ListAsync();
            Check(listed.Count == 1 + local.Models.Count && listed[0].Name == Toy, $"all are listed, ours first: {listed.Count}");

            var router = new AiApiRouter(engine) { AllowModelChanges = true, InstalledModelsOnly = true };
            var refused = new Recorder();
            await router.TryHandleAsync("DELETE", "/api/delete", System.Text.Json.JsonSerializer.SerializeToElement(new { model = hf[0].Name }), refused);
            Check(refused.Status == 403 && refused.Body.Contains("belongs to another program"), $"deleting another program's model: {refused.Status} {refused.Body}");
            // A model that is not offered: as if it were not there, also while it is loaded, and whatever way its name is written.
            var secret = hf[0].Name;
            var choosy = new AiApiRouter(engine) { AllowModelChanges = true, InstalledModelsOnly = true, Offers = name => name != secret };
            async Task<Recorder> Tell(string method, string path, object? body = null, AiApiRouter? by = null)
            {
                var told = new Recorder();
                await (by ?? choosy).TryHandleAsync(method, path, body is null ? null : System.Text.Json.JsonSerializer.SerializeToElement(body), told);
                return told;
            }
            var question = new[] { new { role = "user", content = "Once upon a time" } };
            await Ask(secret);
            var lists = new List<(string Path, bool All, bool Choosy)>();
            foreach (var path in new[] { "/api/tags", "/v1/models", "/api/ps" }) lists.Add((path, (await Tell("GET", path, by: router)).Body.Contains(secret), (await Tell("GET", path)).Body.Contains(secret)));
            Check(lists.TrueForAll(l => l is { All: true, Choosy: false }), $"a model that is not offered is on no list: {string.Join(", ", lists)}");
            var asked = new List<int>();
            foreach (var name in new[] { secret, secret.ToUpperInvariant() })
                foreach (var (method, path, body) in new (string, string, object)[] { ("POST", "/api/chat", new { model = name, messages = question, stream = false }), ("POST", "/api/generate", new { model = name, prompt = "Once", stream = false }), ("POST", "/api/show", new { model = name }), ("DELETE", "/api/delete", new { model = name }),
                    ("POST", "/v1/chat/completions", new { model = name, messages = question }), ("POST", "/v1/messages", new { model = name, max_tokens = 8, messages = question }), ("POST", "/v1/messages/count_tokens", new { model = name, messages = question }) }) asked.Add((await Tell(method, path, body)).Status);
            Check(asked.TrueForAll(s => s == 404), $"and a question about it is a 404: {string.Join(" ", asked)}");
            Check((await Tell("POST", "/api/chat", new { model = Toy, messages = question, stream = false, options = new { num_predict = 4 } })).Status == 200, "the others answer");
            Check(before.SequenceEqual(Hashes(folder)), "no file has been changed or removed");

            // The other program removes a model that is loaded here
            await Ask(mine[0].Name);
            File.Delete(mine[0].Path);
            Check(!File.Exists(mine[0].Path) && await Ask(mine[0].Name) == expected, "its owner can delete a model that is loaded here, and it answers until it is unloaded");
        }

        // The same name twice: the one that is on the disk
        var twice = new HubModelProvider(new HttpClientModelSource(web, new FileModelStore(Path.Combine(folder, "empty"))), web, [new("my toy", "ggml-org/models", "tinyllamas/stories260K.gguf", 1_185_376), new("only there:1b", "a/b", "c.gguf")]);
        var there = Copy("again", "my toy.gguf");
        var both = new CombinedModelProvider(twice, new LocalModelProvider(() => LocalModels.FindFolder(Path.Combine(folder, "again"))));
        List<AiPullProgress> pulled = [];
        await both.PullAsync("my toy", p => { pulled.Add(p); return Task.CompletedTask; });
        Check((await both.InstalledAsync("my toy"))?.SizeBytes == 1_185_376 && pulled is [{ CompletedBytes: 1_185_376 }] && !Directory.EnumerateFiles(Path.Combine(folder, "empty")).Any(), "a model that is here under that name is used, not downloaded");
        Check(await both.InstalledAsync("only there:1b") == null && await both.ResolveAsync("only there:1b") == "only there:1b" && await both.ResolveAsync("nonsense") == null, "one that is not here can still be downloaded, an unknown one is unknown");

        Directory.Delete(folder, true);
        Console.WriteLine(failures == 0 ? "local-models-test: all passed" : $"local-models-test: {failures} FAILED");
        return failures == 0 ? 0 : 1;
    }

    static string[] Hashes(string folder) => [.. Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Order().Select(f => { using var s = File.OpenRead(f); return f + Convert.ToHexString(SHA256.HashData(s)); })];

    /// <summary>"ollama create" from our file, with a setting of its own, into a folder of its own.</summary>
    static async Task CreateWithOllamaAsync(string program, string folder, string toy)
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        Process Start(params string[] arguments)
        {
            var start = new ProcessStartInfo(program, arguments) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            foreach (var (name, value) in new[] { ("OLLAMA_HOST", $"127.0.0.1:{port}"), ("OLLAMA_MODELS", Path.Combine(folder, "ollama")), ("USERPROFILE", Path.Combine(folder, "home")), ("HOME", Path.Combine(folder, "home")) }) start.Environment[name] = value;
            var process = Process.Start(start)!;
            process.OutputDataReceived += (_, _) => { }; process.BeginOutputReadLine();
            return process;
        }
        Directory.CreateDirectory(Path.Combine(folder, "home"));
        var modelfile = Path.Combine(folder, "home", "Modelfile");
        await File.WriteAllTextAsync(modelfile, $"FROM {toy}\nPARAMETER temperature 0.25\n");
        using var server = Start("serve");
        server.ErrorDataReceived += (_, _) => { }; server.BeginErrorReadLine();
        try
        {
            using var web = new HttpClient();
            for (var clock = Stopwatch.StartNew(); ; await Task.Delay(100))
                try { await web.GetStringAsync($"http://127.0.0.1:{port}/"); break; }
                catch (HttpRequestException) when (clock.Elapsed < TimeSpan.FromSeconds(20)) { }
            using var create = Start("create", "my-toy", "-f", modelfile);
            var errors = create.StandardError.ReadToEndAsync();
            await create.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
            if (create.ExitCode != 0) throw new InvalidOperationException("ollama create: " + await errors);
        }
        finally { server.Kill(true); await server.WaitForExitAsync(); }
        File.Delete(modelfile);
    }

    sealed class Recorder : IAiServerTransport
    {
        public int Status; public string Body = "";
        public CancellationToken Aborted => default;
        public Task WriteJsonAsync(int statusCode, object payload) => WriteTextAsync(statusCode, System.Text.Json.JsonSerializer.Serialize(payload));
        public Task WriteTextAsync(int statusCode, string text) { (Status, Body) = (statusCode, text); return Task.CompletedTask; }
        public Task StartEventStreamAsync(AiEventStreamKind kind) => Task.CompletedTask;
        public Task WriteEventAsync(string? eventName, object payload) => Task.CompletedTask;
        public Task WriteRawAsync(string text) => Task.CompletedTask;
    }
}
