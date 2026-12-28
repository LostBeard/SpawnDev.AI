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
        if (tested == 0) Check(false, "none of the models is on this computer");
        Console.WriteLine($"RESULTS: Failed: {failures}");
        return failures == 0 ? 0 : 1;
    }

    static string ReplaceLineEnding(this string text) => text.ReplaceLineEndings("\\n");
}
