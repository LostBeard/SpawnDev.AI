using System.Net;
using System.Text;
using System.Text.Json;
using ILGPU.Runtime;
using SpawnDev.AI.Server;
using SpawnDev.ILGPU.ML;
using SpawnDev.ILGPU.ML.Hub;

/// <summary>
/// `thinking-test [cpu|cuda|opencl] [models folder]` - a model that reasons before it answers, when it is asked to: over HTTP with Ollama's, OpenAI's and Anthropic's names for it, whole
/// and as a stream. The same model with tools on Ollama's route, whole and as a stream. Real: Kestrel, Qwen3 0.6B (639 MB, kept in the folder, or the usual one when none is named) and the 1 MB toy, which cannot reason.
/// </summary>
internal static class ThinkingChecks
{
    const string Toy = "tinystories:260k", Qwen = "qwen3:0.6b-q8_0", Question = "Say hello.";

    public static async Task<int> RunAsync(string[] args)
    {
        string device = args.Length > 1 ? args[1] : "cpu";
        int failures = 0;
        void Check(bool ok, string what) { Console.WriteLine($"TEST: {what.ReplaceLineEndings(" ")}|{(ok ? "PASS" : "FAIL")}"); if (!ok) failures++; }
        static string Short(string? text) => text is null ? "-" : text.Length > 70 ? text[..70] + "..." : text;

        using var context = MLContext.Create().ToContext();
        using var accelerator = device switch
        {
            "cuda" => context.Devices.First(d => d.AcceleratorType == AcceleratorType.Cuda).CreateAccelerator(context),
            "opencl" => context.Devices.First(d => d.AcceleratorType == AcceleratorType.OpenCL).CreateAccelerator(context),
            _ => MLContext.CreateCpuAccelerator(context),
        };
        using var web = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        var provider = new HubModelProvider(new HttpClientModelSource(web, args.Length > 2 ? new FileModelStore(args[2]) : FileModelStore.Default()), web,
        [
            new(Toy, "ggml-org/models", "tinyllamas/stories260K.gguf", 1_185_376, "A toy."),
            new(Qwen, "Qwen/Qwen3-0.6B-GGUF", "Qwen3-0.6B-Q8_0.gguf", 639_446_688, "Reasons when asked."),
        ]);
        await using var registry = new ModelRegistry(provider, accelerator, 4096) { ContextLengthFor = name => name == Toy ? 1024 : 0 };
        var router = new AiApiRouter(new AiChatEngine(registry) { MaxOutputTokens = 2048 });
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        await using var app = builder.Build();
        app.Run(async http =>
        {
            using var text = new StreamReader(http.Request.Body);
            if (!await router.TryHandleAsync(http.Request.Method, http.Request.Path.Value!, JsonDocument.Parse(await text.ReadToEndAsync()).RootElement, new HttpAiServerTransport(http))) http.Response.StatusCode = 404;
        });
        await app.StartAsync();
        using var client = new HttpClient { BaseAddress = new(app.Urls.First()), Timeout = TimeSpan.FromSeconds(120) };
        // NDJSON and the data lines of server-sent events alike: one element per frame.
        async Task<JsonElement[]> Ask(string path, object body)
        {
            using var answer = await client.PostAsync(path, new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"));
            var raw = await answer.Content.ReadAsStringAsync();
            if (!answer.IsSuccessStatusCode) throw new InvalidOperationException($"{path}: {(int)answer.StatusCode} {raw}");
            return [.. raw.Split('\n').Select(l => l.StartsWith("data: ") ? l[6..] : l).Where(l => l.StartsWith('{')).Select(l => JsonDocument.Parse(l).RootElement)];
        }
        static string? Field(JsonElement e, params string[] path)
        {
            foreach (var name in path) if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out e)) return null;
            return e.ValueKind == JsonValueKind.String ? e.GetString() : null;
        }
        static string Join(IEnumerable<string?> parts) => string.Concat(parts);
        object[] user = [new { role = "user", content = Question }];

        // Ollama. At temperature 0 a model repeats itself, so a stream has to say what the whole answer said.
        object Chat(string model, object? think, bool stream, int most = 1500) => new { model, messages = user, think, stream, options = new { temperature = 0, num_predict = most } };
        // Every answer that is compared goes on from a prompt that was read before. A prompt read whole gives scores up to 0.016 apart from one whose last token alone is read again (other kernels, another order of the sums), and in
        // this answer two words are closer than that. MEASURED 2026-12-30, CUDA, step 15: 0.0018 apart on ML 5.8.89-local.6, 0.00006 on local.10, where a whole prompt and a reused one began to choose differently.
        Task Read() => Ask("/api/chat", Chat(Qwen, true, false, 1));
        await Read();
        var whole = (await Ask("/api/chat", Chat(Qwen, true, false)))[0];
        var (thought, said) = (Field(whole, "message", "thinking"), Field(whole, "message", "content"));
        Check(thought is { Length: > 50 } && said is { Length: > 0 } && !(thought + said).Contains("think>") && said == said.Trim() && thought == thought.Trim(), $"/api/chat: thought {thought?.Length} characters \"{Short(thought)}\", then \"{Short(said)}\"");
        var frames = await Ask("/api/chat", Chat(Qwen, "high", true));
        Check(Join(frames.Select(f => Field(f, "message", "thinking"))) == thought && Join(frames.Select(f => Field(f, "message", "content"))) == said, $"/api/chat as a stream, with a level: the same in {frames.Length} frames");
        int lastThought = Array.FindLastIndex(frames, f => Field(f, "message", "thinking") != null), firstWord = Array.FindIndex(frames, f => Field(f, "message", "content") is { Length: > 0 });
        Check(lastThought > 10 && firstWord > lastThought, $"the thoughts come first, piece by piece: {lastThought + 1} frames, the answer from frame {firstWord + 1}");
        foreach (object? off in new object?[] { null, false, "none" })
        {
            var plain = (await Ask("/api/chat", Chat(Qwen, off, false)))[0];
            Check(Field(plain, "message", "thinking") == null && Field(plain, "message", "content") is { Length: > 0 }, $"think: {off ?? "not said"} answers at once: \"{Short(Field(plain, "message", "content"))}\"");
        }
        var cut = (await Ask("/api/chat", Chat(Qwen, true, false, 20)))[0];
        Check(Field(cut, "message", "content") == "" && Field(cut, "message", "thinking") is { Length: > 0 } && Field(cut, "done_reason") == "length", $"out of tokens while it still thinks: no answer, {Field(cut, "done_reason")}, \"{Short(Field(cut, "message", "thinking"))}\"");
        var toy = (await Ask("/api/chat", Chat(Toy, true, false, 20)))[0];
        Check(Field(toy, "message", "thinking") == null && Field(toy, "message", "content") is { Length: > 0 }, "a model that cannot reason just answers");
        foreach (var (model, can) in new[] { (Qwen, true), (Toy, false) })
            Check((await Ask("/api/show", new { model }))[0].GetProperty("capabilities").EnumerateArray().Any(c => c.GetString() == "thinking") == can, $"/api/show: {model} {(can ? "can" : "cannot")} think");
        await Read();       // the toy took its place
        var generated = await Ask("/api/generate", new { model = Qwen, prompt = Question, think = true, options = new { temperature = 0, num_predict = 1500 } });
        Check(Join(generated.Select(f => Field(f, "thinking"))) == thought && Join(generated.Select(f => Field(f, "response"))) == said, "/api/generate: the same thoughts and answer");

        // OpenAI
        object Completion(bool stream) => new { model = Qwen, messages = user, reasoning_effort = "medium", temperature = 0, max_tokens = 1500, stream };
        var message = (await Ask("/v1/chat/completions", Completion(false)))[0].GetProperty("choices")[0].GetProperty("message");
        Check(Field(message, "reasoning") == thought && Field(message, "content") == said, "/v1/chat/completions: message.reasoning and content");
        var chunks = (await Ask("/v1/chat/completions", Completion(true))).Where(c => c.GetProperty("choices").GetArrayLength() > 0).Select(c => c.GetProperty("choices")[0].GetProperty("delta")).ToArray();
        Check(Join(chunks.Select(c => Field(c, "reasoning"))) == thought && Join(chunks.Select(c => Field(c, "content"))) == said && Field(chunks[0], "role") == "assistant", $"/v1/chat/completions as a stream: the same in {chunks.Length} chunks");
        object Respond(bool stream) => new { model = Qwen, input = Question, reasoning = new { effort = "low" }, temperature = 0, max_output_tokens = 1500, stream };
        var output = (await Ask("/v1/responses", Respond(false)))[0].GetProperty("output");
        Check(Field(output[0], "type") == "reasoning" && Field(output[0].GetProperty("summary")[0], "text") == thought && Field(output[1].GetProperty("content")[0], "text") == said, "/v1/responses: a reasoning item, then the message");
        var events = await Ask("/v1/responses", Respond(true));
        string[] order = [.. events.Select(e => Field(e, "type")!["response.".Length..]).Aggregate(new List<string>(), (list, type) => { if (list.LastOrDefault() != type) list.Add(type); return list; })];
        Check(order.SequenceEqual(["created", "in_progress", "output_item.added", "reasoning_summary_part.added", "reasoning_summary_text.delta", "reasoning_summary_text.done", "reasoning_summary_part.done", "output_item.done",
            "output_item.added", "content_part.added", "output_text.delta", "output_text.done", "content_part.done", "output_item.done", "completed"]), $"/v1/responses as a stream: {string.Join(" ", order)}");
        Check(events[^1].GetProperty("response").GetProperty("output").GetRawText().Contains("rs_") && Join(events.Where(e => Field(e, "type") == "response.output_text.delta").Select(e => Field(e, "delta"))) == said
            && events.Where(e => Field(e, "type") == "response.output_text.delta").All(e => e.GetProperty("output_index").GetInt32() == 1), "/v1/responses as a stream: the message is the second item");

        // Anthropic
        object Message(bool stream) => new { model = Qwen, messages = user, thinking = new { type = "enabled", budget_tokens = 1024 }, temperature = 0, max_tokens = 1500, stream };
        var content = (await Ask("/v1/messages", Message(false)))[0].GetProperty("content");
        Check(Field(content[0], "type") == "thinking" && Field(content[0], "thinking") == thought && Field(content[1], "text") == said, "/v1/messages: a thinking block, then the text");
        var blocks = await Ask("/v1/messages", Message(true));
        var starts = blocks.Where(b => Field(b, "type") == "content_block_start").Select(b => $"{b.GetProperty("index").GetInt32()} {Field(b, "content_block", "type")}").ToArray();
        var stops = blocks.Where(b => Field(b, "type") == "content_block_stop").Select(b => b.GetProperty("index").GetInt32()).ToArray();
        Check(starts.SequenceEqual(["0 thinking", "1 text"]) && stops.SequenceEqual([0, 1]) && Join(blocks.Select(b => Field(b, "delta", "thinking"))) == thought && Join(blocks.Select(b => Field(b, "delta", "text"))) == said,
            $"/v1/messages as a stream: blocks {string.Join(", ", starts)}");

        // Tools on Ollama's route. A stream says the same as the whole answer, word by word, and the call comes in a message of its own before the last one.
        object[] tools = [new { type = "function", function = new { name = "get_weather", description = "Gets the weather in a city.", parameters = new { type = "object", properties = new { city = new { type = "string" } }, required = new[] { "city" } } } }];
        object WithTools(bool stream, params object[] messages) => new { model = Qwen, messages, tools, stream, think = false, options = new { temperature = 0, num_predict = 200 } };
        static (string Name, string? City)[] Calls(IEnumerable<JsonElement> frames) => [.. frames.SelectMany(f => f.GetProperty("message").TryGetProperty("tool_calls", out var calls) ? calls.EnumerateArray().Select(c => (Field(c, "function", "name")!, Field(c, "function", "arguments", "city"))) : [])];
        object ask = new { role = "user", content = "What is the weather in Paris?" }, talk = new { role = "user", content = "Write three sentences about the sea." };
        var called = await Ask("/api/chat", WithTools(false, ask));
        Check(Calls(called) is [("get_weather", "Paris")] && Field(called[0], "message", "content") == "" && Field(called[0], "done_reason") == "stop", $"/api/chat calls a tool: {called[0].GetProperty("message").GetRawText()}");
        frames = await Ask("/api/chat", WithTools(true, ask));
        Check(Calls(frames) is [("get_weather", "Paris")] && Calls([frames[^2]]).Length == 1 && !frames[^2].GetProperty("done").GetBoolean() && frames[^1].GetProperty("done").GetBoolean() && !Join(frames.Select(f => Field(f, "message", "content"))).Contains('<'),
            $"/api/chat calls it in a stream too: {frames.Length} frames, {Calls(frames).Length} calls, text \"{Join(frames.Select(f => Field(f, "message", "content")))}\"");
        said = Field((await Ask("/api/chat", WithTools(false, talk)))[0], "message", "content");
        frames = await Ask("/api/chat", WithTools(true, talk));
        Check(frames.Length > 20 && Calls(frames).Length == 0 && Join(frames.Select(f => Field(f, "message", "content"))) == said, $"/api/chat with a tool nobody needs: word by word, {frames.Length} frames, \"{Short(said)}\"");
        frames = await Ask("/api/chat", WithTools(true, ask, new { role = "assistant", content = "", tool_calls = new[] { new { function = new { name = "get_weather", arguments = new { city = "Paris" } } } } }, new { role = "tool", content = "Heavy snow, minus 3 degrees" }));
        Check(Calls(frames).Length == 0 && Join(frames.Select(f => Field(f, "message", "content"))).Contains("snow"), $"/api/chat answers from the tool's result: \"{Join(frames.Select(f => Field(f, "message", "content")))}\"");

        Console.WriteLine(failures == 0 ? "thinking-test: all passed" : $"thinking-test: {failures} FAILED");
        return failures == 0 ? 0 : 1;
    }
}
