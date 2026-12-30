using System.Net;
using System.Text;
using System.Text.Json;
using ILGPU.Runtime;
using SpawnDev.AI;
using SpawnDev.AI.Server;
using SpawnDev.ILGPU.ML;

/// <summary>
/// `format-test [cuda|opencl|cpu] folder [name part]` - answers in the form a program asks for, with every model of a folder: greedy, and by chance at a temperature at which a model
/// writes nonsense, each answer is JSON and what the schema asks for. With reasoning, tools, stop strings, a text that goes on, and over HTTP with the names that Ollama's, OpenAI's and Anthropic's
/// clients have for it. The rules themselves have a check without a model (`json-test`).
/// </summary>
internal static class FormatChecks
{
    private static readonly (string Name, string Ask, string Schema)[] Questions =
    [
        ("a person", "Ada Lovelace was born on 10 December 1815 in London. She wrote about the Analytical Engine. Give me the facts as JSON, the date as YYYY-MM-DD.",
            """{"type":"object","properties":{"name":{"type":"string"},"born":{"type":"string","format":"date"},"city":{"type":"string"},"alive":{"type":"boolean"}},"required":["name","born","city","alive"]}"""),
        ("a choice", "Is this review good or bad? \"The soup was cold and the waiter was rude.\" Answer as JSON.",
            """{"type":"object","properties":{"mood":{"enum":["good","bad","mixed"]},"stars":{"type":"integer","minimum":1,"maximum":5}},"required":["mood","stars"],"additionalProperties":false}"""),
        ("a list", "Name three fruits and their colours, as JSON.",
            """{"type":"array","items":{"type":"object","properties":{"fruit":{"type":"string","maxLength":40},"colour":{"type":"string","maxLength":40}},"required":["fruit","colour"]},"minItems":3,"maxItems":3}"""),
        ("other letters", "Write \"good morning\" in German, Russian, Japanese and as one emoji, as JSON.",
            """{"type":"object","properties":{"de":{"type":"string","maxLength":40},"ru":{"type":"string","maxLength":40},"ja":{"type":"string","maxLength":40},"emoji":{"type":"string","maxLength":8}},"required":["de","ru","ja","emoji"]}"""),
        ("a code", "Invent a licence plate: two capital letters, a hyphen, four digits.", """{"type":"string","pattern":"^[A-Z]{2}-[0-9]{4}$"}"""),
    ];

    public static async Task<int> RunAsync(string[] args)
    {
        int failures = 0;
        void Check(bool ok, string what) { Console.WriteLine($"TEST: {what.ReplaceLineEndings(" ")}|{(ok ? "PASS" : "FAIL")}"); if (!ok) failures++; }
        static string Short(string? text) => text is null ? "-" : text.Length > 160 ? text[..160] + "..." : text;
        using var context = MLContext.Create().ToContext();
        using var accelerator = args.ElementAtOrDefault(1) switch
        {
            "cpu" => MLContext.CreateCpuAccelerator(context),
            "opencl" => context.Devices.First(d => d.AcceleratorType == AcceleratorType.OpenCL).CreateAccelerator(context),
            _ => context.Devices.First(d => d.AcceleratorType == AcceleratorType.Cuda).CreateAccelerator(context),
        };
        var found = LocalModels.FindFolder(args[2]).Where(m => args.Length < 4 || m.Name.Contains(args[3], StringComparison.OrdinalIgnoreCase)).ToList();
        Check(found.Count > 0, $"{found.Count} models in {args[2]}");
        await using var registry = new ModelRegistry(new LocalModelProvider(() => found), accelerator, 4096);
        var engine = new AiChatEngine(registry) { MaxOutputTokens = 2048 };
        AiGenerationOptions Greedy(int most, string? format) => new() { MaxOutputTokens = most, Temperature = 0, Strategy = "greedy", Format = format };

        foreach (var model in found)
        {
            string name = model.Name;
            if (Environment.GetEnvironmentVariable("FORMAT_SPEED") == "1") { await SpeedAsync(engine, registry, name); continue; }
            async Task<(AiChatResult Answer, string Streamed, string Thought)> Ask(string ask, AiGenerationOptions options, bool? think = false, string? goesOnWith = null, IReadOnlyList<string>? tools = null)
            {
                var streamed = new StringBuilder(); var thought = new StringBuilder();
                List<AiChatMessage> messages = [new("user", ask)];
                if (goesOnWith != null) messages.Add(new("assistant", goesOnWith));
                var answer = await engine.ChatStreamAsync(new AiChatRequest
                {
                    Model = name, Messages = messages, Options = options, Think = think, ToolsJson = tools, ResumeFinalMessage = goesOnWith != null,
                    OnThinking = t => { thought.Append(t); return Task.CompletedTask; },
                }, t => { streamed.Append(t); return Task.CompletedTask; });
                return (answer, streamed.ToString(), thought.ToString());
            }
            static string? Wrong(string answer, string schema) => JsonFormChecks.Why(Encoding.UTF8.GetBytes(answer), JsonDocument.Parse(schema).RootElement) is var why && why != "fits" ? why : null;

            // An answer without a form, before and after all the others: nothing of a form may stay with the model
            const string Plain = "Write two sentences about the sea.";
            var (before, _, _) = await Ask(Plain, Greedy(60, null));
            int free = 0;
            foreach (var (what, ask, schema) in Questions)
            {
                if (Wrong((await Ask(ask, Greedy(300, null))).Answer.Text.Trim(), schema) == null) free++;
                var (answer, streamed, _) = await Ask(ask, Greedy(300, schema));
                Check(answer.Stop == AiStopKind.Stop && Wrong(answer.Text, schema) == null && streamed == answer.Text, $"{name}: {what}, greedy: {Wrong(answer.Text, schema)} {answer.Stop} {Short(answer.Text)}{(streamed == answer.Text ? "" : $" BUT STREAMED {Short(streamed)}")}");
                var bad = new List<string>(); int cut = 0;
                for (int seed = 1; seed <= 5; seed++)
                {
                    var wild = await Ask(ask, new() { MaxOutputTokens = 300, Temperature = 1.7f, Strategy = "top_p", TopP = 1f, Seed = seed, Format = schema });
                    if (wild.Answer.Stop == AiStopKind.Length) { cut++; continue; }       // a name without an end: cut off is no fault of the form
                    if (Wrong(wild.Answer.Text, schema) is { } why) bad.Add($"{why}: {Short(wild.Answer.Text)}");
                    if (wild.Streamed != wild.Answer.Text) bad.Add($"streamed {Short(wild.Streamed)}, not {Short(wild.Answer.Text)}");
                }
                Check(bad.Count == 0 && (cut < 5 || what == "a person"), $"{name}: {what}, by chance: 5 answers, {cut} cut off{(bad.Count > 0 ? ": " + string.Join("; ", bad) : "")}");
            }
            Console.WriteLine($"  {name}: without a form {free} of {Questions.Length} greedy answers are what the schema asks for");

            var (any, _, _) = await Ask("Describe a bicycle as a JSON object.", Greedy(600, "json"));
            Check(any.Stop == AiStopKind.Length || JsonDocument.Parse(any.Text).RootElement.ValueKind == JsonValueKind.Object, $"{name}: JSON without a schema: {any.Stop} {Short(any.Text)}");

            // The marks of a reasoning and of a call, as text of a string
            const string Marks = """{"type":"object","properties":{"text":{"const":"<think>a</think> [THINK] <tool_call>{}</tool_call> ```"}},"required":["text"]}""";
            var marks = await Ask("Copy the text.", Greedy(200, Marks), tools: ["""{"type":"function","function":{"name":"nothing","description":"Never needed.","parameters":{"type":"object","properties":{}}}}"""]);
            Check(marks.Answer.ToolCalls.Count > 0 || Wrong(marks.Answer.Text, Marks) == null && marks.Streamed == marks.Answer.Text, $"{name}: marks in a string stay there: {marks.Answer.ToolCalls.Count} calls, {Short(marks.Answer.Text)}");

            var (reasoned, said, thought) = await Ask("Which is larger, 9.9 or 9.11? Answer as JSON.", Greedy(2000, """{"type":"object","properties":{"larger":{"type":"number"}},"required":["larger"]}"""), think: true);
            Check(reasoned.Stop == AiStopKind.Length && said == "" || JsonDocument.Parse(reasoned.Text).RootElement.GetProperty("larger").ValueKind == JsonValueKind.Number && said == reasoned.Text && !thought.Contains("\"larger\":") | thought.Length > 0,
                $"{name}: told to think: {thought.Length} characters of thoughts, then {Short(reasoned.Text)} {reasoned.Stop}");

            // One answer in two parts: the second goes on inside of a string
            string person = Questions[0].Schema;
            var goesOn = await Ask(Questions[0].Ask, Greedy(300, person), goesOnWith: "{\"name\": \"Ada");
            Check(Wrong("{\"name\": \"Ada" + goesOn.Answer.Text, person) == null && goesOn.Streamed == goesOn.Answer.Text, $"{name}: goes on inside of a string: {{\"name\": \"Ada|{Short(goesOn.Answer.Text)}");
            bool refused = false; try { await Ask("Hello", Greedy(20, person), goesOnWith: "Hello, "); } catch (NotSupportedException) { refused = true; }
            Check(refused, $"{name}: a text that is not in the form cannot go on");

            var stop = Greedy(300, person); stop.Stops = ["\"born\""];
            var stopped = await Ask(Questions[0].Ask, stop);
            Check(!stopped.Answer.Text.Contains("born") && stopped.Answer.Text.StartsWith('{') && stopped.Streamed == stopped.Answer.Text, $"{name}: a stop string ends it: {Short(stopped.Answer.Text)}");

            var (after, _, _) = await Ask(Plain, Greedy(60, null));
            Check(after.Text == before.Text && after.Text.Length > 20, $"{name}: an answer without a form is the same as before: {Short(after.Text)}");

            // What it costs: the same length of text, with and without
            const string Story = """{"type":"object","properties":{"story":{"type":"string","minLength":500,"maxLength":900}},"required":["story"]}""";
            var speeds = new List<string>();
            foreach (var format in new[] { null, Story, null, Story })
            {
                var (long1, _, _) = await Ask("Write a story about a lighthouse, 150 words long.", Greedy(150, format));
                if (long1.Timings?.EvalMs is > 0 and var ms) speeds.Add($"{(format == null ? "free" : "in a form")} {(long1.GeneratedTokens - 1) / (ms / 1000):F1}");
            }
            Console.WriteLine($"BENCH: {name} on {accelerator.AcceleratorType}, tokens/s: {string.Join(", ", speeds)}");
        }

        if (found.Count > 0 && Environment.GetEnvironmentVariable("FORMAT_SPEED") != "1") await OverHttp(engine, found[0].Name, Check, Short);
        Console.WriteLine($"RESULTS: {failures} failed");
        return failures;
    }

    /// <summary><c>FORMAT_SPEED=1</c>: only what a form costs, free and in a form by turns, for a card that nothing else uses.</summary>
    private static async Task SpeedAsync(AiChatEngine engine, ModelRegistry registry, string name)
    {
        var rates = new Dictionary<string, List<double>> { ["free"] = [], ["in a form"] = [] }; var again = new List<int>();
        int rounds = int.TryParse(Environment.GetEnvironmentVariable("FORMAT_ROUNDS"), out var asked) ? asked : 5;     // with FORMAT_ROUNDS each answer has its own line
        for (int round = 0; round < rounds; round++)
            foreach (var how in rates.Keys)
            {
                var answer = await engine.ChatAsync(new AiChatRequest
                {
                    Model = name, Messages = [new("user", "Write a story about a lighthouse, 200 words long. Answer with JSON: {\"story\": \"...\"}")], Think = false,
                    Options = new() { MaxOutputTokens = 200, Temperature = 0, Strategy = "greedy", Format = how == "free" ? null : """{"type":"object","properties":{"story":{"type":"string","minLength":700}},"required":["story"]}""" },
                });
                if (round > 0 && answer.Timings?.EvalMs is > 0 and var ms) rates[how].Add((answer.GeneratedTokens - 1) / (ms / 1000));
                await using var lease = await registry.AcquireAsync(name);
                var writer = lease.Model.Generator;
                if (how != "free") again.Add(writer.TokensDrawnAgain);
                if (asked > 0) Console.WriteLine($"ROUND {DateTime.Now:HH:mm:ss.f} {round} {how}: {(answer.GeneratedTokens - 1) / ((answer.Timings?.EvalMs ?? 0) / 1000):F1} tokens/s, {answer.GeneratedTokens} tokens, "
                    + $"steps ahead {writer.StepsRunAhead}, recorded {writer.DecodeCaptureInfo}, ms of a step {writer.LastDecodeCaptureStepMs}, drawn on the host {writer.DeviceSamplerFallbacks}");
            }
        Console.WriteLine($"BENCH: {name}: " + string.Join("; ", rates.Select(r => $"{r.Key} {r.Value.Order().ElementAt(r.Value.Count / 2):F1} ({r.Value.Min():F1} to {r.Value.Max():F1})")) + $" tokens/s; drawn again {string.Join(", ", again)}");
    }

    private static async Task OverHttp(AiChatEngine engine, string model, Action<bool, string> check, Func<string?, string> brief)
    {
        var router = new AiApiRouter(engine);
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
        async Task<(int Status, string Raw, JsonElement[] Frames)> Ask(string path, object body)
        {
            using var answer = await client.PostAsync(path, new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"));
            var raw = await answer.Content.ReadAsStringAsync();
            return ((int)answer.StatusCode, raw, [.. raw.Split('\n').Select(l => l.StartsWith("data: ") ? l[6..] : l).Where(l => l.StartsWith('{')).Select(l => JsonDocument.Parse(l).RootElement)]);
        }
        var (_, ask, text) = Questions[1];
        var schema = JsonDocument.Parse(text).RootElement;
        object[] messages = [new { role = "user", content = ask }];
        var greedy = new { temperature = 0, num_predict = 300 };
        string Join(JsonElement[] frames, Func<JsonElement, string?> part) => string.Concat(frames.Select(part));
        static string? At(JsonElement e, params object[] path)
        {
            foreach (var step in path)
                if (step is int i) { if (e.ValueKind != JsonValueKind.Array || e.GetArrayLength() <= i) return null; e = e[i]; }
                else if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty((string)step, out e)) return null;
            return e.ValueKind == JsonValueKind.String ? e.GetString() : null;
        }
        bool Fits(string answer) => JsonFormChecks.Why(Encoding.UTF8.GetBytes(answer), schema) == "fits";

        foreach (bool stream in new[] { false, true })
        {
            string how = stream ? " as a stream" : "";
            foreach (var (path, body, part) in new (string, object, Func<JsonElement, string?>)[]
            {
                ("/api/chat", new { model, messages, stream, format = schema, options = greedy }, f => At(f, "message", "content")),
                ("/api/generate", new { model, prompt = ask, stream, format = schema, options = greedy }, f => At(f, "response")),
                ("/v1/chat/completions", new { model, messages, stream, temperature = 0, max_tokens = 300, response_format = new { type = "json_schema", json_schema = new { name = "review", strict = true, schema } } }, f => At(f, "choices", 0, stream ? "delta" : "message", "content")),
                ("/v1/responses", new { model, input = ask, stream, temperature = 0, max_output_tokens = 300, text = new { format = new { type = "json_schema", name = "review", strict = true, schema } } },
                    f => stream ? At(f, "type") == "response.output_text.delta" ? At(f, "delta") : null : At(f, "output", 0, "content", 0, "text")),
                ("/v1/messages", new { model, messages, stream, temperature = 0, max_tokens = 300, output_config = new { format = new { type = "json_schema", schema } } }, f => stream ? At(f, "delta", "text") : At(f, "content", 0, "text")),
            })
            {
                var (status, raw, frames) = await Ask(path, body);
                string said = Join(frames, part);
                check(status == 200 && Fits(said), $"{path}{how}, a schema: {status} {brief(said.Length > 0 ? said : raw)}");
            }
            foreach (var (path, body, part) in new (string, object, Func<JsonElement, string?>)[]
            {
                ("/api/chat", new { model, messages, stream, format = "json", options = greedy }, f => At(f, "message", "content")),
                ("/v1/chat/completions", new { model, messages, stream, temperature = 0, max_tokens = 300, response_format = new { type = "json_object" } }, f => At(f, "choices", 0, stream ? "delta" : "message", "content")),
            })
            {
                var (status, raw, frames) = await Ask(path, body);
                string said = Join(frames, part); bool json = false;
                try { json = JsonDocument.Parse(said).RootElement.ValueKind == JsonValueKind.Object; } catch (JsonException) { }
                check(status == 200 && json, $"{path}{how}, any JSON: {status} {brief(said.Length > 0 ? said : raw)}");
            }
        }
        // What cannot be held to is said before a model is asked
        var no = JsonDocument.Parse("""{"type":"object","patternProperties":{"^a":{}}}""").RootElement;
        foreach (var (path, body) in new (string, object)[]
        {
            ("/api/chat", new { model, messages, format = no }), ("/api/generate", new { model, prompt = ask, format = no }), ("/api/chat", new { model, messages, format = "xml" }),
            ("/v1/chat/completions", new { model, messages, response_format = new { type = "json_schema", json_schema = new { name = "x", schema = no } } }), ("/v1/chat/completions", new { model, messages, response_format = new { type = "json_schema" } }),
            ("/v1/responses", new { model, input = ask, text = new { format = new { type = "json_schema", name = "x", schema = no } } }), ("/v1/messages", new { model, messages, max_tokens = 20, output_config = new { format = new { type = "json_schema", schema = no } } }),
        })
        {
            var (status, raw, _) = await Ask(path, body);
            check(status == 400 && raw.Contains("error"), $"{path} refuses what it cannot hold a model to: {status} {brief(raw)}");
        }
        {
            var (status, raw, _) = await Ask("/api/chat", new { model, messages = new object[] { new { role = "user", content = ask }, new { role = "assistant", content = "Well, " } }, stream = true, resume_final_message = true, format = schema });
            check(status == 400, $"/api/chat, a stream that should go on with a text outside of the form: {status} {brief(raw)}");
        }
        foreach (var (path, body) in new (string, object)[] { ("/api/chat", new { model, messages, stream = false, format = "", options = new { num_predict = 5 } }), ("/v1/chat/completions", new { model, messages, max_tokens = 5, response_format = new { type = "text" } }) })
        {
            var (status, raw, _) = await Ask(path, body);
            check(status == 200, $"{path} with an empty form is any text: {status} {brief(raw)}");
        }
    }
}
