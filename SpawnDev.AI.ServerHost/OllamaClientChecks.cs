using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ILGPU.Runtime;
using SpawnDev.AI;
using SpawnDev.AI.Server;
using SpawnDev.ILGPU.ML;
using SpawnDev.ILGPU.ML.Hub;

/// <summary>
/// `ollama-client-test [cpu|cuda|opencl] [path of ollama.exe]` - what Ollama's own clients need besides chat: /api/ps, /api/pull, /api/delete, ids and dates in
/// /api/tags, loading and unloading, and a server that only serves what is on its disk. Everything is real: Kestrel, HttpClientModelSource, a FileModelStore in a
/// new temp folder, and a 1 MB model (ggml-org/models tinyllamas/stories260K) that it downloads and runs. With the path of an ollama.exe it also runs that program
/// against the server: list, pull, show, run, ps, stop, rm. It read our answers more strictly than any JSON test did (2026-12-23, 0.40.25: all of these failed).
/// </summary>
internal static class OllamaClientChecks
{
    const string Toy = "tinystories:260k", Other = "qwen3:0.6b-q8_0";

    public static async Task<int> RunAsync(string[] args)
    {
        string device = args.Length > 1 ? args[1] : "cpu";
        int failures = 0;
        void Check(bool ok, string what) { Console.WriteLine($"TEST: {what}|{(ok ? "PASS" : "FAIL")}"); if (!ok) failures++; }

        var folder = Directory.CreateTempSubdirectory("ollama-client-test").FullName;
        using var context = MLContext.Create().ToContext();
        using var accelerator = device switch
        {
            "cuda" => context.Devices.First(d => d.AcceleratorType == AcceleratorType.Cuda).CreateAccelerator(context),
            "opencl" => context.Devices.First(d => d.AcceleratorType == AcceleratorType.OpenCL).CreateAccelerator(context),
            _ => MLContext.CreateCpuAccelerator(context),
        };
        using var web = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        var store = new FileModelStore(folder);
        var provider = new HubModelProvider(new HttpClientModelSource(web, store), web,
        [
            new(Toy, "ggml-org/models", "tinyllamas/stories260K.gguf", 1_185_376, "A toy."),
            new(Other, "Qwen/Qwen3-0.6B-GGUF", "Qwen3-0.6B-Q8_0.gguf", 639_446_688, "Never downloaded here."),
        ]);
        int loading = 0;   // ms that a load takes longer
        await using var registry = new ModelRegistry(provider, accelerator, 8192) { ContextLengthFor = name => name == Toy ? 1024 : 0, BeforeLoad = (_, _, ct) => loading > 0 ? Task.Delay(loading, ct) : Task.CompletedTask };
        AiChatPass? pass = null;
        int silence = 0;   // ms between the last word and the end of the answer
        var engine = new AiChatEngine(registry) { PassObserver = p => { pass = p; if (silence > 0) Thread.Sleep(silence); }, PerfLog = Console.WriteLine };
        var router = new AiApiRouter(engine);

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        await using var app = builder.Build();
        app.Run(async http =>
        {
            JsonElement? body = null;
            using var text = new StreamReader(http.Request.Body);
            if (await text.ReadToEndAsync() is { Length: > 0 } json) body = JsonDocument.Parse(json).RootElement;
            if (!await router.TryHandleAsync(http.Request.Method, http.Request.Path.Value!, body, new HttpAiServerTransport(http))) http.Response.StatusCode = 404;
        });
        await app.StartAsync();
        var address = app.Urls.First();
        using var client = new HttpClient { BaseAddress = new(address), Timeout = TimeSpan.FromSeconds(60) };
        async Task<(int Status, string Raw, JsonElement[] Frames)> Ask(string method, string path, object? body = null)
        {
            using var request = new HttpRequestMessage(new(method), path);
            if (body != null) request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
            using var answer = await client.SendAsync(request);
            var raw = await answer.Content.ReadAsStringAsync();
            return ((int)answer.StatusCode, raw, [.. raw.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonDocument.Parse(l).RootElement)]);
        }
        async Task<string[]> Names(string path = "/api/tags", string list = "models", string name = "name")
            => [.. (await Ask("GET", path)).Frames[0].GetProperty(list).EnumerateArray().Select(m => m.GetProperty(name).GetString()!)];
        bool Downloaded() => Directory.EnumerateFiles(folder).Any();

        // Changing the disk is refused until the host allows it.
        var refused = await Ask("POST", "/api/pull", new { model = Toy });
        Check(refused.Status == 403 && refused.Raw.Contains("does not let clients download") && !Downloaded(), $"pull is refused by default: {refused.Status} {refused.Raw}");
        refused = await Ask("DELETE", "/api/delete", new { model = Toy });
        Check(refused.Status == 403, $"delete is refused by default: {refused.Status}");
        Check((await Names()).Length == 2, "by default the list has every configured model");
        router.AllowModelChanges = router.InstalledModelsOnly = true;

        // Only what is here is served, and asking for the rest downloads nothing.
        Check((await Names()).Length == 0 && (await Names("/v1/models", "data", "id")).Length == 0, "nothing is listed before anything is downloaded");
        (string Path, object Body)[] asks =
        [
            ("/api/chat", new { model = Toy, messages = new[] { new { role = "user", content = "Hi" } } }), ("/api/generate", new { model = Toy, prompt = "Hi" }), ("/api/show", new { model = Toy }),
            ("/v1/chat/completions", new { model = Toy, messages = new[] { new { role = "user", content = "Hi" } } }),
            ("/v1/completions", new { model = Toy, prompt = "Hi" }), ("/v1/responses", new { model = Toy, input = "Hi" }),
            ("/v1/messages", new { model = Toy, max_tokens = 5, messages = new[] { new { role = "user", content = "Hi" } } }),
            ("/v1/messages/count_tokens", new { model = Toy, messages = new[] { new { role = "user", content = "Hi" } } }),
        ];
        foreach (var (path, body) in asks)
        {
            var answer = await Ask("POST", path, body);
            Check(answer.Status == 404 && answer.Raw.Contains("not found") && !Downloaded(), $"{path} for a model that is not here: {answer.Status}");
        }

        var warm = await Ask("POST", "/api/warm", new { kinds = new[] { "chat" }, model = Toy });
        Check(warm.Frames[0].GetProperty("warmed").GetArrayLength() == 0 && warm.Raw.Contains("not found") && !Downloaded(), $"/api/warm for a model that is not here: {warm.Raw}");

        // Pull
        var pull = await Ask("POST", "/api/pull", new { model = "nonsense:1b" });
        Check(pull.Frames[^1].TryGetProperty("error", out var error) && error.GetString()!.Contains(Toy), $"pulling an unknown model says what there is: {pull.Raw.Split('\n')[^2]}");
        provider.RefusePull = (m, missing, _) => Task.FromResult<string?>($"no room for {missing}");
        pull = await Ask("POST", "/api/pull", new { model = Toy });
        Check(pull.Frames[^1].TryGetProperty("error", out error) && error.GetString() == "no room for 1185376" && !Downloaded(), $"the host can refuse a pull: {error}");
        provider.RefusePull = null;
        pull = await Ask("POST", "/api/pull", new { name = Toy, model = "" });
        var last = pull.Frames.Last(f => f.TryGetProperty("digest", out _));
        Check(pull.Frames[^1].GetProperty("status").GetString() == "success" && last.GetProperty("completed").GetInt64() == 1_185_376 && last.GetProperty("total").GetInt64() == 1_185_376,
            $"pull by 'name' with an empty 'model': {last.GetRawText()}");
        Check((await Names()).SequenceEqual([Toy]), "the pulled model is listed, and only that");
        var row = (await Ask("GET", "/api/tags")).Frames[0].GetProperty("models")[0];
        var file = Directory.EnumerateFiles(folder).Single(f => new FileInfo(f).Length == 1_185_376);
        var sha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(file)));
        Check(row.GetProperty("digest").GetString() == sha && last.GetProperty("digest").GetString() == "sha256:" + sha, $"the digest is the file's sha256: {row.GetProperty("digest")}, pull said {last.GetProperty("digest")}");
        Check(row.GetProperty("modified_at").GetRawText().EndsWith("Z\"") && DateTime.UtcNow - row.GetProperty("modified_at").GetDateTime() is { TotalMinutes: > -1 and < 5 }, $"modified_at: {row.GetProperty("modified_at").GetRawText()}");
        pull = await Ask("POST", "/api/pull", new { model = Toy, stream = false });
        Check(pull.Status == 200 && pull.Frames is [var only] && only.GetProperty("status").GetString() == "success", $"pull again, not streamed: {pull.Raw}");

        // Load, chat, unload
        Check((await Names("/api/ps")).Length == 0, "nothing is loaded before anything is asked");
        var load = await Ask("POST", "/api/generate", new { model = Toy });
        Check(load.Frames is [var loaded] && loaded.GetProperty("done_reason").GetString() == "load" && loaded.GetProperty("response").GetString() == "", $"a generate without a prompt only loads: {load.Raw}");
        var ps = (await Ask("GET", "/api/ps")).Frames[0].GetProperty("models")[0];
        bool processor = device == "cpu";
        Check(ps.GetProperty("name").GetString() == Toy && ps.GetProperty("size").GetInt64() > 0 && ps.GetProperty("size_vram").GetInt64() == (processor ? 0 : ps.GetProperty("size").GetInt64())
            && ps.GetProperty("digest").GetString() == sha && ps.GetProperty("context_length").GetInt32() is > 0 and <= 1024, $"ps: {ps.GetRawText()}");
        var chat = await Ask("POST", "/api/chat", new { model = Toy, messages = new[] { new { role = "user", content = "Once upon a time" } }, options = new { num_predict = 12, temperature = 0 } });
        Check(chat.Frames.Length > 2 && chat.Frames[^1].GetProperty("eval_count").GetInt32() == 12 && !chat.Raw.Contains("\\u002B") && chat.Frames[0].GetProperty("created_at").GetRawText().EndsWith("Z\""),
            $"chat, with a time Go can read: {chat.Frames[0].GetProperty("created_at").GetRawText()}");
        var plain = await Ask("POST", "/api/generate", new { model = Toy, prompt = "Once upon a time", stream = false, options = new { num_predict = 8, temperature = 0 } });
        var system = await Ask("POST", "/api/generate", new { model = Toy, system = "You tell stories about ships and nothing else.", prompt = "Once upon a time", stream = false, options = new { num_predict = 8, temperature = 0 } });
        Check(system.Frames[0].GetProperty("prompt_eval_count").GetInt32() > plain.Frames[0].GetProperty("prompt_eval_count").GetInt32(), "generate reads 'system'");
        // What Claude Code sends: the system prompt as a list of blocks, and a second system message after the question.
        var claude = await Ask("POST", "/v1/messages", new { model = Toy, max_tokens = 4, system = new[] { new { type = "text", text = "Your name is Zork." }, new { type = "text", text = "Be brief." } },
            messages = new object[] { new { role = "user", content = new[] { new { type = "text", text = "A note." }, new { type = "text", text = "Who are you?" } } }, new { role = "system", content = new[] { new { type = "text", text = "It is Monday." } } } } });
        Check(claude.Status == 200 && pass!.Messages is [{ Role: "system", Content: "Your name is Zork.\nBe brief.\n\nIt is Monday." }, { Role: "user", Content: "A note.\nWho are you?" }]
            && pass.RenderedPrompt.Contains("Zork"), $"Anthropic's system blocks reach the model: {JsonSerializer.Serialize(pass!.Messages)}");

        // How long an answer gets that nobody limited
        (engine.DefaultOutputTokens, engine.MaxOutputTokens) = (12, 30);
        async Task<int> Length(object? limits) => (await Ask("POST", "/api/generate", new { model = Toy, prompt = "Once upon a time", stream = false, options = limits ?? new { temperature = 0 } })).Frames[0].GetProperty("eval_count").GetInt32();
        var (none, endless, five) = (await Length(null), await Length(new { temperature = 0, num_predict = -1 }), await Length(new { temperature = 0, num_predict = 5 }));
        var openAiNone = (await Ask("POST", "/v1/chat/completions", new { model = Toy, temperature = 0, messages = new[] { new { role = "user", content = "Once upon a time" } } })).Frames[0].GetProperty("usage").GetProperty("completion_tokens").GetInt32();
        Check((none, openAiNone, endless, five) == (12, 12, 30, 5), $"without a limit {none} tokens (OpenAI {openAiNone}), until it is done {endless}, with 5 {five}");
        (engine.DefaultOutputTokens, engine.MaxOutputTokens) = (512, 1024);

        // Longer than the context (1024 tokens here, so that the processor is done in time)
        int limit = ps.GetProperty("context_length").GetInt32();
        List<object> Talk(int turns) => [new { role = "system", content = "SYSTEM: be kind." }, .. Enumerable.Range(1, turns).SelectMany(i => new object[]
            { new { role = "user", content = $"Question {i}: what did the little dog do?" }, new { role = "assistant", content = $"Answer {i}: it ran to the big tree." } }), new { role = "user", content = $"LAST after {turns}" }];
        var options = new { num_predict = 4, temperature = 0 };
        var shortened = await Ask("POST", "/api/chat", new { model = Toy, messages = Talk(40), options });
        int first = int.Parse(Regex.Match(pass!.RenderedPrompt, @"Question (\d+)").Groups[1].Value);
        int Tokens() => pass!.PromptTokenIds.Length;
        Check(shortened.Status == 200 && Tokens() < limit && first > 1 && pass.RenderedPrompt.Contains("SYSTEM: be kind.") && pass.RenderedPrompt.Contains("LAST after 40")
            && pass.RenderedPrompt.IndexOf("Question", StringComparison.Ordinal) < pass.RenderedPrompt.IndexOf("Answer", StringComparison.Ordinal),
            $"/api/chat forgets the oldest messages and keeps the system prompt: {Tokens()} of {limit} tokens, from question {first}");
        var firsts = new List<int>();
        int reused = 0;
        for (int turns = 41; turns <= 48; turns++)
        {
            await Ask("POST", "/api/chat", new { model = Toy, messages = Talk(turns), options });
            firsts.Add(int.Parse(Regex.Match(pass!.RenderedPrompt, @"Question (\d+)").Groups[1].Value));
            if (pass.ReusedPrefixTokens > Tokens() / 2) reused++;
        }
        Check(firsts.Distinct().Count() is > 1 and <= 4 && reused >= 4, $"it forgets in steps, so that most turns reuse what is cached: from question {string.Join(", ", firsts)}; {reused} of 8 reused more than half");
        await Ask("POST", "/api/chat", new { model = Toy, messages = new[] { new { role = "system", content = "SYSTEM" }, new { role = "user", content = string.Concat(Enumerable.Repeat("a long tale ", 400)) + "THE END" } }, options });
        Check(pass!.RenderedPrompt.Contains("THE END"), "a single message that is too long keeps its end");

        string TooLong((int Status, string Raw, JsonElement[] Frames) a, Func<JsonElement, string?> message) => $"{a.Status} {(a.Frames.Length == 1 ? message(a.Frames[0]) : a.Raw)}";
        const string Expected = @"^400 prompt is too long: \d+ tokens > \d+ maximum$";
        var refusal = TooLong(await Ask("POST", "/api/chat", new { model = Toy, messages = Talk(40), options, truncate = false }), e => e.GetProperty("error").GetString());
        Check(Regex.IsMatch(refusal, Expected), $"/api/chat with truncate false: {refusal}");
        foreach (bool stream in new[] { false, true })
        {
            refusal = TooLong(await Ask("POST", "/v1/messages", new { model = Toy, max_tokens = 32000, messages = Talk(40), stream }), e => e.GetProperty("error").GetProperty("message").GetString());
            Check(Regex.IsMatch(refusal, Expected), $"/v1/messages, stream {stream}: {refusal}");
            var openAi = await Ask("POST", "/v1/chat/completions", new { model = Toy, messages = Talk(40), stream });
            refusal = TooLong(openAi, e => e.GetProperty("error").GetProperty("message").GetString());
            Check(Regex.IsMatch(refusal, Expected) && openAi.Frames[0].GetProperty("error").GetProperty("code").GetString() == "context_length_exceeded", $"/v1/chat/completions, stream {stream}: {refusal}");
        }

        // A long run of tool calls has one question, at its start
        var tools = new[] { new { type = "function", function = new { name = "look", description = "Looks at a place.", parameters = new { type = "object" } } } };
        List<object> work = [new { role = "system", content = "SYSTEM: be kind." }, new { role = "user", content = "QUESTION: where is the dog?" }, .. Enumerable.Range(1, 30).SelectMany(i => new object[]
            { new { role = "assistant", content = "", tool_calls = new[] { new { function = new { name = "look", arguments = new { place = $"place {i}" } } } } }, new { role = "tool", content = $"Result {i}: no dog here." } })];
        var agent = await Ask("POST", "/api/chat", new { model = Toy, messages = work, tools, options });
        var kept = pass!.RenderedPrompt;
        first = int.Parse(Regex.Match(kept, @"place (\d+)").Groups[1].Value);
        Check(agent.Status == 200 && Tokens() < limit && kept.Contains("SYSTEM: be kind.") && kept.Contains("QUESTION") && first is > 1 and < 30 && kept.Contains("Result 30")
            && !kept.Contains($"Result {first - 1}:") && kept.Contains($"Result {first}:"), $"a long run of tool calls keeps its question, and calls with their results: {Tokens()} tokens, from call {first}");

        // count_tokens counts what a request really has, tools included: Claude Code decides by it when to compact.
        var anthropicTools = new[] { new { name = "look", description = "Looks at a place.", input_schema = new { type = "object" } } };
        async Task<int> Count(object body) => (await Ask("POST", "/v1/messages/count_tokens", body)).Frames[0].GetProperty("input_tokens").GetInt32();
        var asked = new { model = Toy, max_tokens = 4, system = "SYSTEM", tools = anthropicTools, messages = new[] { new { role = "user", content = "Where is the dog?" } } };
        int counted = await Count(asked), without = await Count(new { asked.model, asked.system, asked.messages });
        static int N(JsonElement usage, string name) => usage.GetProperty(name).GetInt32(); static int Whole(JsonElement usage) => N(usage, "input_tokens") + N(usage, "cache_creation_input_tokens") + N(usage, "cache_read_input_tokens");
        int real = Whole((await Ask("POST", "/v1/messages", asked)).Frames[0].GetProperty("usage"));
        Check(counted == real && counted > without, $"count_tokens counts the tools: {counted}, really {real}, {without} without them");

        // What a request has used, told by every protocol, streamed or not (Worf, 2027-01-02: a streamed /v1/messages said 0): the prompt's length, and how much of it was still known. Anthropic's input tokens are without that part, OpenAI's with it
        foreach (bool streamed in new[] { false, true })
            foreach (var path in new[] { "/v1/messages", "/v1/chat/completions" })
            {
                async Task<JsonElement> Used(string text)
                {
                    var ask = new Dictionary<string, object> { ["model"] = Toy, ["max_tokens"] = 4, ["temperature"] = 0, ["stream"] = streamed, ["messages"] = new[] { new { role = "user", content = text } } }; if (streamed && path.EndsWith("completions")) ask["stream_options"] = new { include_usage = true };
                    using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent(JsonSerializer.Serialize(ask), Encoding.UTF8, "application/json") }; using var answer = await client.SendAsync(request); var body = await answer.Content.ReadAsStringAsync();
                    var last = streamed ? body.Split('\n').Where(l => l.StartsWith("data: {") && l.Contains("\"usage\":{")).Last()[6..] : body; return JsonDocument.Parse(last).RootElement.GetProperty("usage").Clone();
                }
                string said = $"Once upon a time there was a little dog called {path.Length}{streamed} who"; var fresh = await Used(said); int whole1 = pass!.PromptTokens, known = pass.ReusedPrefixTokens; var again = await Used(said + " ran"); int whole2 = pass.PromptTokens, known2 = pass.ReusedPrefixTokens;
                bool right = path == "/v1/messages" ? Whole(fresh) == whole1 && N(fresh, "cache_read_input_tokens") == known && Whole(again) == whole2 && N(again, "cache_read_input_tokens") == known2
                    : N(fresh, "prompt_tokens") == whole1 && N(fresh.GetProperty("prompt_tokens_details"), "cached_tokens") == known && N(again, "prompt_tokens") == whole2 && N(again.GetProperty("prompt_tokens_details"), "cached_tokens") == known2;
                Check(right && whole1 > 5 && known2 > known, $"{path}{(streamed ? ", streamed" : "")}: {whole1} tokens, {known} known, then {whole2}, {known2} known: {again.GetRawText()}");
            }

        // The same tool in each protocol's own form gives the same prompt: a template looks for its parameters in one place.
        var place = new { type = "object", properties = new { place = new { type = "string", description = "Where to look." } }, required = new[] { "place" } };
        var question = new[] { new { role = "user", content = "Where is the cat?" } };
        List<(string Prompt, string Tools)> prompts = [];
        foreach (var (path, body) in new (string, object)[]
        {
            ("/v1/chat/completions", new { model = Toy, max_tokens = 4, messages = question, tools = new[] { new { type = "function", function = new { name = "look", description = "Looks at a place.", parameters = place } } } }),
            ("/v1/messages", new { model = Toy, max_tokens = 4, messages = question, tools = new[] { new { name = "look", description = "Looks at a place.", input_schema = place } } }),
            ("/v1/responses", new { model = Toy, max_output_tokens = 16, input = "Where is the cat?", tools = new[] { new { type = "function", name = "look", description = "Looks at a place.", parameters = place } } }),
        })
        {
            await Ask("POST", path, body);
            prompts.Add((pass!.RenderedPrompt, string.Join("", pass.ToolsJson ?? [])));
        }
        Check(prompts[0].Prompt.Contains("Where to look.") && prompts.TrueForAll(p => p == prompts[0]), $"a tool stands in the prompt the same way, whichever protocol brought it: {string.Join(" / ", prompts.Select(p => p.Tools).Distinct())}");

        // A client may ask for far more than this server gives: only what it gives is kept free.
        engine.MaxOutputTokens = 64;
        var talk = Talk(6);
        int length;
        do { talk.Insert(talk.Count - 1, new { role = "user", content = "The little dog ran." }); length = await Count(new { model = Toy, messages = talk }); } while (length < 905);
        var fits = await Ask("POST", "/v1/messages", new { model = Toy, max_tokens = 32000, messages = talk });
        Check(fits.Status == 200 && Tokens() == length && length > limit - 1 - 8 - 128, $"max_tokens 32000 with a server that gives 64: {fits.Status} for {length} of {limit} tokens");
        foreach (var (path, number) in new[] { ("/v1/messages", "8.0"), ("/v1/messages", "1e12"), ("/v1/chat/completions", "8.0"), ("/v1/chat/completions", "1e12") })
        {
            var loose = await Ask("POST", path, new { model = Toy, max_tokens = JsonDocument.Parse(number).RootElement, messages = Talk(2) });
            Check(loose.Status == 200, $"{path}: max_tokens {number} is a number too: {loose.Status}");
        }
        engine.MaxOutputTokens = 1024;

        // A sign of life while nothing else is written: a long prompt takes minutes on a weak chip, and Claude Code gives up a silent stream after 5 (PulsingTransport).
        // The silence is made here: a fast chip answers with this model without a gap of 20 ms (RTX 4070).
        silence = 150;
        foreach (var (path, sign) in new[] { ("/v1/messages", "event: ping\ndata: {\"type\":\"ping\"}"), ("/v1/chat/completions", ": still working") })
        {
            async Task<string[]> Stream(double seconds)
            {
                router.StreamPulse = TimeSpan.FromSeconds(seconds);
                List<object> brief = [new { role = "system", content = $"SYSTEM: be kind. {path} {seconds}" }, .. Talk(4).Skip(1)];   // a new beginning, or the prompt is in the cache and read in no time
                using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent(JsonSerializer.Serialize(new { model = Toy, max_tokens = 8, temperature = 0, stream = true, messages = brief }), Encoding.UTF8, "application/json") };
                using var answer = await client.SendAsync(request);
                return (await answer.Content.ReadAsStringAsync()).Split("\n\n", StringSplitOptions.RemoveEmptyEntries);
            }
            var (often, never) = (await Stream(0.02), await Stream(0));
            var rest = often.Where(e => e != sign).ToArray();
            Check(often.Count(e => e == sign) >= 2 && (often[0] != sign || path != "/v1/messages") && often[^1] != sign && rest.All(e => e.Contains("data: ")) && rest.Select(e => e.Split('\n')[0]).Where(l => l.StartsWith("event")).Distinct()
                .SequenceEqual(never.Select(e => e.Split('\n')[0]).Where(l => l.StartsWith("event")).Distinct()), $"{path}: {often.Length - rest.Length} signs of life between {rest.Length} events, first {often[0].Split('\n')[0][..12]}, last {often[^1].Split('\n')[0]}");
            Check(!never.Contains(sign), $"{path}: none when they are turned off");
        }
        silence = 0;

        // A model that loads for long: the stream begins meanwhile, with signs of life, and ends as usual. What is refused after that is an error event; before that time it is a real 400.
        router.StreamPulse = TimeSpan.FromMilliseconds(100);
        foreach (var (path, sign, begins) in new[] { ("/v1/messages", "event: ping\ndata: {\"type\":\"ping\"}", "event: message_start"), ("/v1/chat/completions", ": still working", ": still working"), ("/v1/completions", ": still working", ": still working"), ("/v1/responses", ": still working", "event: response.created") })
        {
            async Task<(int Status, double Headers, double All, string[] Events)> Load(bool tooLong, double within)
            {
                await registry.EvictAsync(Toy); loading = 1500; router.StreamStartsWithin = TimeSpan.FromSeconds(within);
                string said = tooLong ? string.Concat(Enumerable.Repeat("Once upon a time there was a dog. ", 600)) : "Once upon a time";
                object body = path switch
                {
                    "/v1/completions" => new { model = Toy, max_tokens = 8, temperature = 0, stream = true, prompt = said },
                    "/v1/responses" => new { model = Toy, max_output_tokens = 16, temperature = 0, stream = true, input = said },
                    _ => new { model = Toy, max_tokens = 8, temperature = 0, stream = true, messages = new[] { new { role = "user", content = said } } },
                };
                var clock = System.Diagnostics.Stopwatch.StartNew();
                using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
                using var answer = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead); double headers = clock.Elapsed.TotalMilliseconds;
                var events = (await answer.Content.ReadAsStringAsync()).Split("\n\n", StringSplitOptions.RemoveEmptyEntries); loading = 0;
                return ((int)answer.StatusCode, headers, clock.Elapsed.TotalMilliseconds, events);
            }
            var (early, late) = (await Load(false, 0.2), await Load(false, 0));
            Check(early.Status == 200 && early.Headers < 1200 && early.All >= 1400 && early.Events[0].StartsWith(begins) && early.Events.Count(e => e == sign) >= 5 && early.Events[^1] != sign && !early.Events.Any(e => e.Contains("\"error\":{")),
                $"{path}: headers after {early.Headers:F0} ms of a load that took {early.All:F0}, {early.Events.Count(e => e == sign)} signs of life, last {early.Events[^1].Split('\n')[0]}");
            Check(late.Status == 200 && late.Headers >= 1400, $"{path}: turned off, the headers come with the model, after {late.Headers:F0} ms");
            var (soon, after) = (await Load(true, 30), await Load(true, 0.2));
            Check(soon.Status == 400 && after.Status == 200 && after.Events[^1] != sign && after.Events.Any(e => e.Contains("error")), $"{path}, a prompt that is too long: {soon.Status} before the stream has begun, then {after.Status} with {after.Events[^1][..Math.Min(90, after.Events[^1].Length)].Replace('\n', ' ')}");
        }
        router.StreamPulse = TimeSpan.FromSeconds(10); router.StreamStartsWithin = TimeSpan.FromSeconds(30);

        // A program that passes tools and asks for a stream gets one. It was a JSON body, of which OpenAI's own library (2.15.0) reads nothing: no text, no call, no error.
        // The call itself needs a model that can make one; here is what surrounds it. The token counts come when they are asked for, as that library always does.
        object[] offered = [new { type = "function", function = new { name = "look", description = "Looks at a place", parameters = new { type = "object", properties = new { place = new { type = "string" } } } } }];
        foreach (bool counts in new[] { true, false })
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions") { Content = new StringContent(JsonSerializer.Serialize(new
                { model = Toy, max_tokens = 12, temperature = 0, stream = true, stream_options = new { include_usage = counts }, tools = offered, messages = new[] { new { role = "user", content = "Once upon a time" } } }), Encoding.UTF8, "application/json") };
            using var answer = await client.SendAsync(request);
            var events = (await answer.Content.ReadAsStringAsync()).Split("\n\n", StringSplitOptions.RemoveEmptyEntries).Where(e => e.StartsWith("data: ")).Select(e => e["data: ".Length..]).ToArray();
            var chunks = events.Where(e => e[0] == '{').Select(e => JsonDocument.Parse(e).RootElement).ToArray();
            var choices = chunks.SelectMany(c => c.GetProperty("choices").EnumerateArray()).ToArray();
            string said = string.Concat(choices.Select(c => c.GetProperty("delta").TryGetProperty("content", out var piece) ? piece.GetString() : ""));
            int? total = chunks.Length > 0 && chunks[^1].TryGetProperty("usage", out var u) && chunks[^1].GetProperty("choices").GetArrayLength() == 0 ? u.GetProperty("completion_tokens").GetInt32() : null;
            Check(answer.Content.Headers.ContentType?.MediaType == "text/event-stream" && said.Length > 0 && choices[^1].GetProperty("finish_reason").GetString() == "length" && events[^1] == "[DONE]" && total == (counts ? 12 : null),
                $"/v1/chat/completions, a stream with tools: {answer.Content.Headers.ContentType?.MediaType}, {chunks.Length} chunks, usage {(total is { } n ? n : "not sent")}, \"{said}\"");
        }

        // OpenAI's oldest and newest way to ask. A whole answer and a stream say the same; the events of a stream are numbered and end as the answer did.
        // With a model that calls tools: checked with OpenAI's own ResponsesClient (2.15.0) and Qwen3 0.6B, a call, its result and the answer from it (2026-12-23).
        async Task<(string? Type, JsonElement[] Events, string Last)> Events(string path, object body)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
            using var answer = await client.SendAsync(request);
            var lines = (await answer.Content.ReadAsStringAsync()).Split('\n').Where(l => l.StartsWith("data: ")).Select(l => l["data: ".Length..]).ToArray();
            return (answer.Content.Headers.ContentType?.MediaType, [.. lines.Where(l => l[0] == '{').Select(l => JsonDocument.Parse(l).RootElement)], lines.LastOrDefault() ?? "");
        }
        var completion = (await Ask("POST", "/v1/completions", new { model = Toy, prompt = "Once upon a time", max_tokens = 12, temperature = 0 })).Frames[0];
        string completed = completion.GetProperty("choices")[0].GetProperty("text").GetString()!;
        var pieces = await Events("/v1/completions", new { model = Toy, prompt = new[] { "Once upon a time" }, max_tokens = 12, temperature = 0, stream = true, stream_options = new { include_usage = true } });
        string joined = string.Concat(pieces.Events.SelectMany(e => e.GetProperty("choices").EnumerateArray()).Select(c => c.GetProperty("text").GetString()));
        Check(completed.Length > 0 && joined.Trim() == completed.Trim() && pieces is { Type: "text/event-stream", Last: "[DONE]" } && pieces.Events[^1].GetProperty("usage").GetProperty("completion_tokens").GetInt32() == 12
            && pieces.Events[^2].GetProperty("choices")[0].GetProperty("finish_reason").GetString() == "length", $"/v1/completions: \"{completed}\", in {pieces.Events.Length} chunks \"{joined}\"");
        foreach (object wrong in new object[] { new { model = Toy, prompt = new[] { "a", "b" } }, new { model = Toy }, new { model = Toy, prompt = "a", suffix = "b" } })
            Check((await Ask("POST", "/v1/completions", wrong)).Status == 400, $"/v1/completions refuses {JsonSerializer.Serialize(wrong)}");

        object Items(bool streamed, int most) => new
        {
            model = Toy, stream = streamed, max_output_tokens = most, temperature = 0, instructions = "Tell a story.", tools = offered.Append(new { type = "web_search" }),
            input = new object[]
            {
                new { role = "user", content = "Hello." }, new { type = "reasoning", summary = Array.Empty<object>() },
                new { type = "message", role = "assistant", content = new[] { new { type = "output_text", text = "I look." } } }, new { type = "function_call", call_id = "c1", name = "look", arguments = "{\"place\":\"sea\"}" },
                new { type = "function_call_output", call_id = "c1", output = "It is blue." }, new { type = "message", role = "user", content = new[] { new { type = "input_text", text = "Once upon a time" } } },
            },
        };
        var response = (await Ask("POST", "/v1/responses", Items(false, 12))).Frames[0];
        string answered = response.GetProperty("output")[0].GetProperty("content")[0].GetProperty("text").GetString()!;
        Check(response.GetProperty("status").GetString() == "incomplete" && response.GetProperty("incomplete_details").GetProperty("reason").GetString() == "max_output_tokens" && answered.Length > 0
            && response.GetProperty("usage").GetProperty("output_tokens").GetInt32() == 12 && response.GetProperty("tools").GetArrayLength() == 0, $"/v1/responses, cut short: \"{answered}\"");
        var told = await Events("/v1/responses", Items(true, 12));
        string[] order = [.. told.Events.Select(e => e.GetProperty("type").GetString()!["response.".Length..])];
        string streamedText = string.Concat(told.Events.Where(e => e.GetProperty("type").GetString() == "response.output_text.delta").Select(e => e.GetProperty("delta").GetString()));
        Check(told.Type == "text/event-stream" && order.Distinct().SequenceEqual(["created", "in_progress", "output_item.added", "content_part.added", "output_text.delta", "output_text.done", "content_part.done", "output_item.done", "incomplete"])
            && told.Events.Select((e, i) => e.GetProperty("sequence_number").GetInt32() == i).All(right => right) && streamedText.Trim() == answered.Trim()
            && told.Events[^1].GetProperty("response").GetProperty("output")[0].GetProperty("content")[0].GetProperty("text").GetString() == streamedText, $"/v1/responses, a stream: {string.Join(" ", order.Distinct())}: \"{streamedText}\"");
        foreach (var (wrong, why) in new (object, string)[]
        {
            (new { model = Toy, input = "a", previous_response_id = "resp_1" }, "keeps no conversations"), (new { model = Toy, input = "a", background = true }, "background"), (new { model = Toy }, "'input' is required"),
            (new { model = Toy, input = "a", text = new { format = new { type = "json_schema" } } }, "json_schema"), (new { model = Toy, input = new[] { new { type = "item_reference", id = "x" } } }, "item_reference"),
            (new { model = Toy, stream = true, input = new[] { new { role = "user", content = new[] { new { type = "input_image", image_url = "data:image/png;base64,aGVsbG8=" } } } } }, "cannot see pictures"),
        })
        {
            var no = await Ask("POST", "/v1/responses", wrong);
            Check(no.Status == 400 && no.Frames[0].GetProperty("error").GetProperty("message").GetString()!.Contains(why), $"/v1/responses refuses: {no.Raw}");
        }

        // What the server adds itself can be too much as well.
        engine.Tools = new();
        engine.Tools.Register(new LongTool());
        foreach (var path in new[] { "/v1/messages", "/v1/chat/completions" })
        {
            var small = await Ask("POST", path, new { model = Toy, max_tokens = 4, messages = new[] { new { role = "user", content = "Hello." } }, stream = true });
            refusal = TooLong(small, e => e.GetProperty("error").GetProperty("message").GetString());
            Check(Regex.IsMatch(refusal, Expected), $"{path}, too long because of the server's own tools, stream: {refusal}");
        }
        // A client that rules tools out gets none: not the ones it sent along, and not the server's
        var one = new { type = "object" };
        foreach (var (path, body) in new (string, object)[]
        {
            ("/v1/chat/completions", new { model = Toy, max_tokens = 4, messages = question, tool_choice = "none", tools = new[] { new { type = "function", function = new { name = "look", description = "Looks.", parameters = one } } } }),
            ("/v1/chat/completions", new { model = Toy, max_tokens = 4, messages = question, tool_choice = "none" }),
            ("/v1/messages", new { model = Toy, max_tokens = 4, messages = question, tool_choice = new { type = "none" }, tools = new[] { new { name = "look", description = "Looks.", input_schema = one } } }),
            ("/v1/responses", new { model = Toy, max_output_tokens = 16, input = "Where is the cat?", tool_choice = "none", tools = new[] { new { type = "function", name = "look", description = "Looks.", parameters = one } } }),
        })
        {
            pass = null;
            var free = await Ask("POST", path, body);
            Check(free.Status == 200 && pass is { ToolsJson: null } && !pass.RenderedPrompt.Contains("look"), $"{path}, tool_choice none: {free.Status}, tools in the prompt: {string.Join("", pass?.ToolsJson ?? [])}");
        }
        engine.Tools = null;

        var unload = await Ask("POST", "/api/chat", new { model = Toy, messages = Array.Empty<object>(), keep_alive = 0 });
        Check(unload.Frames is [var gone] && gone.GetProperty("done_reason").GetString() == "unload" && (await Names("/api/ps")).Length == 0, $"keep_alive 0 unloads: {unload.Raw}");

        // Delete, from memory and from the disk
        await Ask("POST", "/api/generate", new { model = Toy });
        var delete = await Ask("DELETE", "/api/delete", new { name = Toy, model = "" });
        Check(delete.Status == 200 && !Downloaded() && (await Names()).Length == 0 && (await Names("/api/ps")).Length == 0, $"delete: {delete.Status}, files left {Directory.EnumerateFiles(folder).Count()}");
        Check((await Ask("DELETE", "/api/delete", new { model = Toy })).Status == 404, "deleting it again is a 404");

        if (args.Length > 2) await RunOllamasProgramAsync(args[2], address, folder, Check);

        await app.StopAsync();
        await registry.EvictAsync();
        Directory.Delete(folder, true);
        Console.WriteLine(failures == 0 ? "ollama-client-test: all passed" : $"ollama-client-test: {failures} FAILED");
        return failures == 0 ? 0 : 1;
    }

    static async Task RunOllamasProgramAsync(string program, string address, string folder, Action<bool, string> check)
    {
        var home = Directory.CreateTempSubdirectory("ollama-home").FullName;   // it writes a key pair into its user's folder
        async Task<(int Code, string Text)> Run(params string[] arguments)
        {
            var start = new ProcessStartInfo(program, arguments) { RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true, UseShellExecute = false,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8 };
            start.Environment["OLLAMA_HOST"] = address; start.Environment["USERPROFILE"] = start.Environment["HOME"] = home;
            using var process = Process.Start(start)!;
            process.StandardInput.Close();
            var (output, errors) = (process.StandardOutput.ReadToEndAsync(), process.StandardError.ReadToEndAsync());
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            try { await process.WaitForExitAsync(limit.Token); } catch (OperationCanceledException) { process.Kill(true); }
            var text = Regex.Replace(await output + await errors, "\u001b\\[[0-9;?]*[A-Za-z]", "").Trim();
            Console.WriteLine($"--- ollama {string.Join(' ', arguments)} -> {process.ExitCode}\n{text}");
            return (process.ExitCode, text);
        }
        check(await Run("list") is (0, var none) && !none.Contains(Toy), "ollama list, empty");
        check(await Run("run", Toy, "Once upon a time") is (0, { Length: > 40 }), "ollama run downloads the model and answers");
        check(await Run("list") is (0, var some) && Regex.IsMatch(some, @"tinystories:260k\s+[0-9a-f]{12}\s+1\.2 MB\s+.*ago"), "ollama list");
        check(await Run("ps") is (0, var up) && Regex.IsMatch(up, @"tinystories:260k\s+[0-9a-f]{12}\s+.*100% (CPU|GPU).*Forever"), "ollama ps");
        check(await Run("show", Toy) is (0, var shown) && shown.Contains("architecture"), "ollama show");
        check(await Run("stop", Toy) is (0, _) && await Run("ps") is (0, var down) && !down.Contains(Toy), "ollama stop");
        check(await Run("pull", Toy) is (0, var pulled) && pulled.Contains("success"), "ollama pull");
        check(await Run("rm", Toy) is (0, var removed) && removed.Contains("deleted") && !Directory.EnumerateFiles(folder).Any(), "ollama rm");
        check(await Run("pull", "nonsense:1b") is (not 0, var unknown) && unknown.Contains(Toy), "ollama pull of an unknown model says what there is");
        Directory.Delete(home, true);
    }

    sealed class LongTool : IAiTool
    {
        public string Name => "long_tool";
        public string Description { get; } = string.Concat(Enumerable.Repeat("It does one more thing. ", 400));
        public string ParametersJsonSchema => """{"type":"object"}""";
        public Task<AiToolExecutionResult> ExecuteAsync(string argumentsJson, CancellationToken ct = default) => Task.FromResult(new AiToolExecutionResult("done"));
    }
}
