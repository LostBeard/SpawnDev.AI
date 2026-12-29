using System.Text.Json;
using SpawnDev.AI.Server;
using SpawnDev.ILGPU.ML.Hub;
using SpawnDev.SpawnJS;

namespace SpawnDev.AI.Demo.Tests;

/// <summary>
/// One line of the table that says whether the engines are fast enough (SpawnDev.ILGPU.ML, Plans/fast-enough-2026-12-29.md), for a model that the address names, in a browser.
/// </summary>
/// <remarks>
/// <para><c>speed=owner/repo/file.gguf</c>, and optional <c>read=256,4000</c> (tokens of the prompts), <c>write=128</c>, <c>context=32768</c>, <c>rounds=3</c>, <c>drafts=0</c>. Without <c>speed</c> there is nothing to measure and
/// the test is skipped.</para>
/// <para>Every prompt begins with another number: a prompt that begins like the last one is not read again, and its reading speed would be a fairy tale.</para>
/// <para>With <c>TestRunner --probe tools/browser-probes/token_times.js</c> it also prints where a written token's time goes, kernel by kernel.</para>
/// </remarks>
public sealed class ModelSpeedTests
{
    private const string Model = "speed-of-this-one";
    private static readonly string[] Words = ["river", "stone", "window", "garden", "letter", "engine", "copper", "winter", "market", "bridge", "candle", "forest", "silver", "harbor", "pencil", "thunder"];
    private readonly IModelSource _source;
    private readonly HttpClient _http;
    private readonly AiWorkerServerOptions _options;

    /// <summary>New instance.</summary>
    public ModelSpeedTests(IModelSource source, HttpClient http, AiWorkerServerOptions options) => (_source, _http, _options) = (source, http, options);

    private sealed record Turn(string Answer, int Prompt, int Written, double PromptMs, double WriteMs, double FirstMs)
    {
        public double WritesPerSecond => (Written - 1) / (WriteMs / 1000);
        public double ReadsPerSecond => Prompt / (PromptMs / 1000);
    }

    /// <summary>Reads and writes with the named model and prints the medians.</summary>
    [AiTest(Heavy = true, Timeout = 3_600_000)]
    public async Task TheNamedModelIsMeasured()
    {
        if (AiTestSuiteRunner.QueryValue("speed") is not { Length: > 0 } speed) throw new SkipTestException("the address names no model (speed=owner/repo/file.gguf)");
        var at = speed.Split('/', 3);
        if (at.Length != 3) throw new Exception($"speed={speed}: owner/repo/file.gguf expected");
        int Number(string key, int otherwise) => AiTestSuiteRunner.QueryValue(key) is { } v ? int.Parse(v) : otherwise;
        int write = Number("write", 128), context = Number("context", 32768), rounds = Number("rounds", 3);
        var lengths = (AiTestSuiteRunner.QueryValue("read") ?? "256,4000").Split(',').Select(int.Parse).ToArray();

        var options = new AiWorkerServerOptions
        {
            VramBudgetBytes = _options.VramBudgetBytes, MaxSeqLen = context,
            SettingsFor = _ => new() { ContextLength = context, Drafts = AiTestSuiteRunner.QueryValue("drafts") is { } d ? d is "1" or "true" : null },
        };
        options.Models.Add(new(Model, $"{at[0]}/{at[1]}", at[2], 0));
        await using var server = new AiWorkerServer(_source, _http, options);

        async Task<Turn> Ask(params object[] messages)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            double first = 0;
            string answer = "", problem = "";
            JsonElement? done = null;
            var body = JsonSerializer.Serialize(new { model = Model, stream = true, options = new { num_predict = write, temperature = 0 }, messages });
            await server.HandleRequestAsync("POST", "/api/chat", body, f =>
            {
                var frame = AiWireFrame.FromJson(f);
                if (frame.Status >= 400 || frame.T == "error") problem = $"{frame.Status}: {frame.Data}";
                if (string.IsNullOrWhiteSpace(frame.Data) || !frame.Data.TrimStart().StartsWith('{')) return;
                foreach (var line in frame.Data.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                {
                    var e = JsonDocument.Parse(line).RootElement;
                    if (e.TryGetProperty("message", out var m))
                    {
                        var said = (m.TryGetProperty("content", out var c) ? c.GetString() : "") + (m.TryGetProperty("thinking", out var t) ? t.GetString() : "");
                        if (said.Length > 0 && first == 0) first = watch.Elapsed.TotalMilliseconds;
                        answer += c.ValueKind == JsonValueKind.String ? c.GetString() : "";
                    }
                    if (e.TryGetProperty("done", out var d) && d.GetBoolean()) done = e;
                }
            }, default);
            if (problem.Length > 0 || done is not { } end) throw new Exception($"no complete answer: {problem}");
            double Ms(string name) => end.TryGetProperty(name, out var v) ? v.GetInt64() / 1e6 : throw new Exception($"the last frame has no {name}: {end}");
            return new(answer, end.GetProperty("prompt_eval_count").GetInt32(), end.GetProperty("eval_count").GetInt32(), Ms("prompt_eval_duration"), Ms("eval_duration"), first);
        }
        static object User(string text) => new { role = "user", content = text };
        string Text(int words, int number) => $"{number}. " + string.Join(' ', Enumerable.Range(0, words).Select(i => Words[(i * 7 + i / 16 + number) % Words.Length]))
            + ". These words have no meaning. Write a long story for children about a lighthouse, and do not stop early.";
        static double Median(IEnumerable<double> of) { var s = of.Order().ToArray(); return s.Length % 2 == 1 ? s[s.Length / 2] : (s[s.Length / 2 - 1] + s[s.Length / 2]) / 2; }

        // The warm-up: the download, the kernels, the recording. Two lengths say how many tokens a word has and how many the rest of the prompt.
        int number = 100;
        var load = System.Diagnostics.Stopwatch.StartNew();
        var a = await Ask(User(Text(40, number++)));
        Console.WriteLine($"[ModelSpeedTests] {speed}: first answer {load.Elapsed.TotalSeconds:F1} s after the start");
        var b = await Ask(User(Text(140, number++)));
        double each = (b.Prompt - a.Prompt) / 100.0, rest = a.Prompt - 40 * each;
        if (each <= 0) throw new Exception($"140 words are {b.Prompt} tokens and 40 are {a.Prompt}");

        foreach (int length in lengths)
        {
            if (length + write + 64 > context) { Console.WriteLine($"[ModelSpeedTests] {length} tokens do not fit into a context of {context}"); continue; }
            int words = Math.Max(1, (int)((length - rest) / each));
            List<Turn> news = [], seconds = [];
            await Ask(User(Text(words, number++)));      // this length once without counting
            for (int r = 0; r < rounds; r++)
            {
                var text = Text(words, number++);
                var one = await Ask(User(text));
                if (one.Written < write) throw new Exception($"it stopped after {one.Written} of {write} tokens: that is too little to time, and not what the other side writes");
                news.Add(one);
                seconds.Add(await Ask(User(text), new { role = "assistant", content = one.Answer }, User("Now tell me how the story ends, at length.")));
            }
            Console.WriteLine($"BENCH: browser {speed}, context {context}, {news[0].Prompt} tokens read, {write} written, {rounds} rounds, medians: "
                + $"writes {Median(news.Select(t => t.WritesPerSecond)):F1} tok/s ({string.Join(", ", news.Select(t => t.WritesPerSecond.ToString("F1")))}), reads {Median(news.Select(t => t.ReadsPerSecond)):F0} tok/s, "
                + $"first word {Median(news.Select(t => t.FirstMs)):F0} ms; second question: first word {Median(seconds.Select(t => t.FirstMs)):F0} ms, writes {Median(seconds.Select(t => t.WritesPerSecond)):F1} tok/s");
        }
        AiWireFrame? settings = null;
        await server.HandleRequestAsync("GET", $"/ai/models/settings?name={Model}", null, f => { var frame = AiWireFrame.FromJson(f); if (frame.T is "json") settings = frame; }, default);
        Console.WriteLine($"[ModelSpeedTests] {settings?.Data}");

        // The probe's own test ends here: what it replays writes over the last token's place in the memory of this chat, and the server goes away with it.
        var js = SpawnJSRuntime.Instance!;
        if (js.Get<string?>("ilgpuTokenTimesText.name") is null) return;
        var times = await js.CallAsync<int, int, string>("ilgpuTokenTimesText", 20, 5);
        for (int i = 0, part = 0; i < times.Length; i += 2000, part++) Console.WriteLine($"[TokenTimes {part}] {times.Substring(i, Math.Min(2000, times.Length - i))}");
    }
}
