using System.Net;
using System.Text;
using System.Text.Json;
using ILGPU.Runtime;
using SpawnDev.AI.Server;
using SpawnDev.ILGPU.ML;
using SpawnDev.ILGPU.ML.Hub;

/// <summary>
/// `embedding-test [cpu|cuda|opencl]` - texts as numbers over HTTP, by Ollama's and OpenAI's routes. Real: Kestrel, all-MiniLM-L6-v2 (46 MB, pulled through the server) and the 1 MB
/// toy, which cannot do it and answers a chat meanwhile. The three similarities are those Hugging Face shows for this model.
/// </summary>
internal static class EmbeddingChecks
{
    const string Toy = "tinystories:260k", Mini = "all-minilm";

    public static async Task<int> RunAsync(string[] args)
    {
        string device = args.Length > 1 ? args[1] : "cpu";
        int failures = 0;
        void Check(bool ok, string what) { Console.WriteLine($"TEST: {what.ReplaceLineEndings(" ")}|{(ok ? "PASS" : "FAIL")}"); if (!ok) failures++; }

        using var context = MLContext.Create().ToContext();
        using var accelerator = device switch
        {
            "cuda" => context.Devices.First(d => d.AcceleratorType == AcceleratorType.Cuda).CreateAccelerator(context),
            "opencl" => context.Devices.First(d => d.AcceleratorType == AcceleratorType.OpenCL).CreateAccelerator(context),
            _ => MLContext.CreateCpuAccelerator(context),
        };
        var folder = Path.Combine(Path.GetTempPath(), "embedding-test-" + Guid.NewGuid().ToString("N"));
        using var web = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        var source = new HttpClientModelSource(web, new FileModelStore(folder));
        var provider = new HubModelProvider(source, web, [new(Toy, "ggml-org/models", "tinyllamas/stories260K.gguf", 1_185_376, "A toy."), AiEmbeddingEngine.AllMiniLm]);
        await using var residency = new ModelResidency(accelerator) { Log = Console.WriteLine };
        await using var registry = new ModelRegistry(provider, accelerator, 1024, residency);
        var router = new AiApiRouter(new AiChatEngine(registry)) { InstalledModelsOnly = true, AllowModelChanges = true, Embeddings = new(source, accelerator, residency, provider.Models) };
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        await using var app = builder.Build();
        app.Run(async http =>
        {
            using var text = new StreamReader(http.Request.Body);
            var body = await text.ReadToEndAsync();
            if (!await router.TryHandleAsync(http.Request.Method, http.Request.Path.Value!, body.Length > 0 ? JsonDocument.Parse(body).RootElement : null, new HttpAiServerTransport(http))) http.Response.StatusCode = 404;
        });
        await app.StartAsync();
        using var client = new HttpClient { BaseAddress = new(app.Urls.First()), Timeout = TimeSpan.FromSeconds(120) };
        async Task<(int Status, JsonElement Said, string Raw)> Ask(string path, object? body, string method = "POST")
        {
            using var request = new HttpRequestMessage(new(method), path) { Content = body is null ? null : new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
            using var answer = await client.SendAsync(request);
            var raw = await answer.Content.ReadAsStringAsync();
            return ((int)answer.StatusCode, raw.StartsWith('{') && !raw.TrimEnd().Contains('\n') ? JsonDocument.Parse(raw).RootElement : default, raw);
        }
        static float[] Numbers(JsonElement e) => [.. e.EnumerateArray().Select(n => n.GetSingle())];
        static double Dot(float[] a, float[] b) => a.Zip(b, (x, y) => (double)x * y).Sum();
        static bool Same(float[] a, float[] b) => a.Length == b.Length && a.Zip(b, (x, y) => Math.Abs(x - y)).Max() < 1e-5;

        // Not here yet, then pulled as "ollama pull" does it.
        var early = await Ask("/api/embed", new { model = Mini, input = "Hello" });
        Check(early.Status == 404 && early.Raw.Contains("not found"), $"before it is pulled: {early.Status} {early.Raw}");
        var pulled = await Ask("/api/pull", new { model = Mini });
        Check(pulled.Status == 200 && pulled.Raw.TrimEnd().EndsWith("{\"status\":\"success\"}"), "/api/pull all-minilm");
        await Ask("/api/pull", new { model = Toy });
        var show = await Ask("/api/show", new { model = Mini });
        Check(show.Said.GetProperty("capabilities").EnumerateArray().Select(c => c.GetString()).SequenceEqual(["embedding"]), $"/api/show: {show.Said.GetProperty("capabilities")}");
        Check((await Ask("/api/tags", null, "GET")).Said.GetProperty("models").EnumerateArray().Any(m => m.GetProperty("name").GetString() == Mini), "/api/tags lists it");

        string[] texts = ["That is a happy person", "That is a happy dog", "That is a very happy person", "Today is a sunny day"];
        var many = await Ask("/api/embed", new { model = Mini, input = texts });
        var vectors = many.Said.GetProperty("embeddings").EnumerateArray().Select(Numbers).ToArray();
        Check(vectors.Length == 4 && vectors.All(v => v.Length == 384 && Math.Abs(Dot(v, v) - 1) < 1e-4), "/api/embed: 4 texts, 384 numbers each, length 1");
        double[] near = [.. vectors[1..].Select(v => Dot(vectors[0], v))], expected = [0.6946, 0.9429, 0.2569];
        Check(near.Zip(expected, (a, b) => Math.Abs(a - b)).Max() < 0.001, $"as similar as Hugging Face says: {string.Join(", ", near.Select(n => n.ToString("F4")))}");
        Check(many.Said.GetProperty("prompt_eval_count").GetInt32() == 7 + 7 + 8 + 7 && many.Said.GetProperty("load_duration").GetInt64() > 0 && many.Said.GetProperty("total_duration").GetInt64() > many.Said.GetProperty("load_duration").GetInt64(), $"counts and times: {many.Said.GetProperty("prompt_eval_count")} tokens");
        var one = await Ask("/api/embed", new { model = Mini + ":latest", input = texts[1] });
        Check(Same(Numbers(one.Said.GetProperty("embeddings")[0]), vectors[1]) && one.Said.GetProperty("load_duration").GetInt64() == 0, "one text, by the name with :latest: the same numbers, nothing loaded again");
        Check((await Ask("/api/embed", new { model = Mini })).Said.GetProperty("embeddings").GetArrayLength() == 0, "no text: no numbers");
        var few = Numbers((await Ask("/api/embed", new { model = Mini, input = texts[0], dimensions = 64 })).Said.GetProperty("embeddings")[0]);
        Check(few.Length == 64 && Math.Abs(Dot(few, few) - 1) < 1e-4 && Math.Abs(few[3] / few[9] - vectors[0][3] / vectors[0][9]) < 1e-3, "64 dimensions: the first 64 numbers, length 1 again");
        Check(Same(Numbers((await Ask("/api/embeddings", new { model = Mini, prompt = texts[2] })).Said.GetProperty("embedding")), vectors[2]), "/api/embeddings, the older route");

        // Longer than it reads.
        var beginning = string.Join(' ', Enumerable.Repeat("dog", 254));
        var cut = await Ask("/api/embed", new { model = Mini, input = new[] { beginning, beginning + " and a cat that nobody reads about" } });
        Check(Same(Numbers(cut.Said.GetProperty("embeddings")[0]), Numbers(cut.Said.GetProperty("embeddings")[1])) && cut.Said.GetProperty("prompt_eval_count").GetInt32() == 512, "a long text is cut after 256 tokens");
        var refused = await Ask("/api/embed", new { model = Mini, input = beginning + " and more", truncate = false });
        Check(refused.Status == 400 && refused.Raw.Contains("the input length exceeds the context length"), $"truncate false: {refused.Status} {refused.Raw}");

        var open = await Ask("/v1/embeddings", new { model = Mini, input = texts });
        Check(open.Said.GetProperty("data").EnumerateArray().Select((d, i) => d.GetProperty("index").GetInt32() == i && Same(Numbers(d.GetProperty("embedding")), vectors[i])).All(ok => ok)
            && open.Said.GetProperty("usage").GetProperty("total_tokens").GetInt32() == 29, "/v1/embeddings: the same numbers");
        var packed = Convert.FromBase64String((await Ask("/v1/embeddings", new { model = Mini, input = texts[3], encoding_format = "base64" })).Said.GetProperty("data")[0].GetProperty("embedding").GetString()!);
        Check(Same([.. Enumerable.Range(0, packed.Length / 4).Select(i => BitConverter.ToSingle(packed, i * 4))], vectors[3]), "/v1/embeddings as base64: the same numbers");
        foreach (object? wrong in new object?[] { new[] { 1, 2, 3 }, 7, "" })
        {
            var no = await Ask("/v1/embeddings", new { model = Mini, input = wrong });
            Check(no.Status == 400 && no.Said.GetProperty("error").GetProperty("message").GetString() is { Length: > 10 }, $"input {JsonSerializer.Serialize(wrong)}: {no.Status} {no.Raw}");
        }

        // The wrong kind of model.
        var toy = await Ask("/api/embed", new { model = Toy, input = "Hello" });
        Check(toy.Status == 400 && toy.Raw.Contains("does not support embeddings"), $"a chat model makes none: {toy.Status} {toy.Raw}");
        foreach (var (path, body) in new (string, object)[] { ("/api/chat", new { model = Mini, messages = new[] { new { role = "user", content = "Hi" } } }), ("/api/generate", new { model = Mini, prompt = "Hi" }), ("/v1/chat/completions", new { model = Mini, messages = new[] { new { role = "user", content = "Hi" } } }) })
        {
            var no = await Ask(path, body);
            Check(no.Status == 400 && no.Raw.Contains("does not support chat"), $"{path} with it: {no.Status} {no.Raw}");
        }

        // While a chat is answered, and many at once.
        var chat = Ask("/api/generate", new { model = Toy, prompt = "Once upon a time", stream = false, options = new { temperature = 0, num_predict = 200, repeat_penalty = 1 } });
        var alone = await chat;
        chat = Ask("/api/generate", new { model = Toy, prompt = "Once upon a time", stream = false, options = new { temperature = 0, num_predict = 200, repeat_penalty = 1 } });
        var busy = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Ask("/api/embed", new { model = Mini, input = Enumerable.Repeat(texts, 5).SelectMany(t => t) })));
        Check(busy.All(b => b.Said.GetProperty("embeddings").EnumerateArray().Select((e, i) => Same(Numbers(e), vectors[i % 4])).All(ok => ok)), "six lists of 20 texts at once, while a chat is answered: the same numbers");
        Check((await chat).Said.GetProperty("response").GetString() is { Length: > 100 } story && story == alone.Said.GetProperty("response").GetString(), "and the chat says what it says alone");

        var ps = (await Ask("/api/ps", null, "GET")).Said.GetProperty("models").EnumerateArray().ToDictionary(m => m.GetProperty("name").GetString()!, m => m.GetProperty("size").GetInt64());
        Check(ps.ContainsKey(Toy) && ps.GetValueOrDefault(Mini) is > 40_000_000 and < 69_000_000, $"/api/ps: {string.Join(", ", ps.Select(p => $"{p.Key} {p.Value / 1e6:F0} MB"))}");
        await Ask("/api/embed", new { model = Mini, input = "Hello", keep_alive = 0 });
        Check(!(await Ask("/api/ps", null, "GET")).Raw.Contains(Mini), "keep_alive 0 lets go of it");
        var gone = await Ask("/api/delete", new { model = Mini }, "DELETE");
        Check(gone.Status == 200 && Directory.GetFiles(folder).All(f => !f.Contains("MiniLM", StringComparison.OrdinalIgnoreCase)), $"/api/delete: {gone.Status}, left in the folder: {string.Join(", ", Directory.GetFiles(folder).Select(Path.GetFileName))}");
        await app.StopAsync();
        try { Directory.Delete(folder, true); } catch (IOException) { }
        Console.WriteLine(failures == 0 ? "embedding-test: all passed" : $"embedding-test: {failures} FAILED");
        return failures == 0 ? 0 : 1;
    }
}
