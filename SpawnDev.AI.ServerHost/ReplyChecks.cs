using ILGPU.Runtime;
using SpawnDev.AI;
using SpawnDev.AI.Server;
using SpawnDev.ILGPU.ML;

/// <summary>
/// `reply-test [cuda|opencl]` - calls of tools as real models write them, each family in its own form: the call is executed on the server, the model answers from the result, and nothing of the call or of the reasoning gets into the stream.
/// The models are those of Ollama on this computer; one that is not there is not tested, and says so.
/// </summary>
internal static class ReplyChecks
{
    sealed class Weather : IAiTool
    {
        public readonly List<string> Asked = [];
        public string Name => "get_weather";
        public string Description => "Gets the current weather in a city.";
        public string ParametersJsonSchema => """{"type":"object","properties":{"city":{"type":"string","description":"The name of the city"}},"required":["city"]}""";
        public Task<AiToolExecutionResult> ExecuteAsync(string argumentsJson, CancellationToken ct = default) { Asked.Add(argumentsJson); return Task.FromResult(new AiToolExecutionResult("Heavy snow, minus 7 degrees.")); }
    }

    // Arguments that repeat themselves: every reading has the same names in it
    sealed class Readings : IAiTool
    {
        public readonly List<string> Asked = [];
        public string Name => "store_readings";
        public string Description => "Stores the readings of weather stations.";
        public string ParametersJsonSchema => """{"type":"object","properties":{"readings":{"type":"array","items":{"type":"object","properties":{"station":{"type":"string"},"temperature":{"type":"number"},"unit":{"type":"string","enum":["celsius"]}},"required":["station","temperature","unit"]}}},"required":["readings"]}""";
        public Task<AiToolExecutionResult> ExecuteAsync(string argumentsJson, CancellationToken ct = default) { Asked.Add(argumentsJson); return Task.FromResult(new AiToolExecutionResult("Stored.")); }

        public static readonly (string Station, double Temperature)[] All = [("north", 11), ("south", 14), ("east", 11), ("west", 12), ("harbour", 14), ("airport", 11), ("castle", 12), ("market", 14)];

        /// <summary>What is wrong with the arguments, or null.</summary>
        public static string? Fault(string json)
        {
            try
            {
                using var document = System.Text.Json.JsonDocument.Parse(json);
                var got = document.RootElement.GetProperty("readings").EnumerateArray().Select(r => (r.GetProperty("station").GetString() ?? "", r.GetProperty("temperature").GetDouble(), r.GetProperty("unit").GetString())).ToArray();
                return got.SequenceEqual(All.Select(r => (r.Station, r.Temperature, (string?)"celsius"))) ? null : $"{got.Length} readings: {string.Join(", ", got)}";
            }
            catch (Exception e) when (e is System.Text.Json.JsonException or KeyNotFoundException or InvalidOperationException or FormatException) { return e.Message; }
        }
    }

    public static async Task<int> RunAsync(string[] args)
    {
        int failures = 0, tested = 0;
        void Check(bool ok, string what) { Console.WriteLine($"TEST: {what.ReplaceLineEndings(" ")}|{(ok ? "PASS" : "FAIL")}"); if (!ok) failures++; }
        var type = args.Length > 1 && args[1] == "opencl" ? AcceleratorType.OpenCL : AcceleratorType.Cuda;
        using var context = MLContext.Create().ToContext();
        using var accelerator = context.Devices.First(d => d.AcceleratorType == type).CreateAccelerator(context);
        var here = new LocalModelProvider(() => LocalModels.FindOllama());
        await using var registry = new ModelRegistry(here, accelerator, 4096);
        foreach (var (model, thinks) in new[] { ("ministral-3:3b", false), ("llama3.1:8b", false), ("qwen3:1.7b", false), ("qwen3:1.7b", true) })
        {
            if (here.Find(model) == null) { Console.WriteLine($"NOT TESTED: {model} is not on this computer"); continue; }
            tested++;
            var tool = new Weather(); var tools = new AiToolRegistry(); tools.Register(tool);
            var passes = new List<AiChatPass>();
            var engine = new AiChatEngine(registry) { Tools = tools, PassObserver = passes.Add };
            var (streamed, thought) = ("", "");
            var request = new AiChatRequest
            {
                Model = model, Messages = [new AiChatMessage("user", "What is the weather in Paris right now? Use the tool, then tell me in one sentence.")], Think = thinks,
                Options = new AiGenerationOptions { Temperature = 0, MaxOutputTokens = 800 }, OnThinking = t => { thought += t; return Task.CompletedTask; },
            };
            var result = await engine.ChatStreamAsync(request, d => { streamed += d; return Task.CompletedTask; });
            var name = $"{model}{(thinks ? ", thinking" : "")}";
            foreach (var pass in passes) Console.WriteLine($"  {name} wrote: {pass.RawOutput.ReplaceLineEnding()}");
            Check(tool.Asked.Count == 1 && tool.Asked[0].Contains("Paris"), $"{name}: calls the tool: {string.Join(" ", tool.Asked)}");
            Check(result.ToolCalls.Count == 0 && result.Text.Contains("snow", StringComparison.OrdinalIgnoreCase), $"{name}: answers from what it said: \"{result.Text}\"");
            Check(streamed.EndsWith(result.Text) && !new[] { "get_weather", "tool_call", "TOOL_CALLS", "think>", "[ARGS]", "```" }.Any(streamed.Contains), $"{name}: the stream is the answer and nothing else: \"{streamed}\"");
            Check(thinks == thought.Length > 0 && !thought.Contains("think>") && !thought.Contains("tool_call>"), $"{name}: {thought.Length} characters of reasoning, apart from the answer");
            // The second prompt has the first reply as the model wrote it, so that what its template keeps of it is what it knows.
            Check(passes.Count == 2 && passes[1].RenderedPrompt.Contains("snow") && passes[1].RenderedPrompt.Contains("get_weather", StringComparison.Ordinal), $"{name}: {passes.Count} passes, the second one with the call and its result");
        }
        // Penalties that a client sends for its text must not reach into the JSON of a call, and still have to work on the text behind it.
        foreach (var model in new[] { "qwen3:1.7b", "qwen3:8b", "gemma4:e2b", "gemma4:12b" })
        {
            if (here.Find(model) == null) { Console.WriteLine($"NOT TESTED: {model} is not on this computer"); continue; }
            tested++;
            var tool = new Readings(); var tools = new AiToolRegistry(); tools.Register(tool);
            var passes = new List<AiChatPass>();
            var engine = new AiChatEngine(registry) { Tools = tools, PassObserver = passes.Add };
            foreach (var (repetition, presence, seed) in new[] { (1f, 0f, 0), (1.3f, 1.5f, 0), (1.3f, 0f, 1), (1.3f, 0f, 2), (1.3f, 1.5f, 3), (1f, 2f, 4), (1.5f, 0f, 0), (2f, 0f, 0) })
            {
                tool.Asked.Clear(); passes.Clear();
                var result = await engine.ChatAsync(new AiChatRequest
                {
                    Model = model, Think = false,
                    Messages = [new AiChatMessage("user", "Store these readings, all in degrees celsius, in one call and in this order: " + string.Join(", ", Readings.All.Select(r => $"{r.Station} {r.Temperature}")) + ". When they are stored, write a report of about 150 words on them.")],
                    Options = new AiGenerationOptions { Temperature = seed == 0 ? 0 : 0.8f, Strategy = "top_p", TopP = 0.95f, Seed = seed, MaxOutputTokens = 600, RepetitionPenalty = repetition, PresencePenalty = presence, RepeatLastN = 256 },
                });
                var fault = tool.Asked.Count == 1 ? Readings.Fault(tool.Asked[0]) : $"{tool.Asked.Count} calls";
                if (fault != null) foreach (var pass in passes) Console.WriteLine($"  {model} wrote: {pass.RawOutput.ReplaceLineEnding()}");
                var words = result.Text.ToLowerInvariant().Split([' ', '\n', '.', ',', ':', '*', '(', ')'], StringSplitOptions.RemoveEmptyEntries);
                Console.WriteLine($"  {model}, {repetition}, {presence}, seed {seed}: {words.Length} words behind the call, {100.0 * words.Distinct().Count() / Math.Max(1, words.Length):F0}% of them different: {result.Text.ReplaceLineEnding()}");
                Check(fault == null, $"{model}, repetition penalty {repetition}, presence penalty {presence}{(seed == 0 ? "" : $", temperature 0.8, seed {seed}")}: eight readings in one call{(fault == null ? "" : ": " + fault)}");
            }
        }
        if (tested == 0) Check(false, "none of the models is on this computer");
        Console.WriteLine($"RESULTS: Failed: {failures}");
        return failures == 0 ? 0 : 1;
    }

    static string ReplaceLineEnding(this string text) => text.ReplaceLineEndings("\\n");
}
