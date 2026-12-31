using System.Text.Json;
using SpawnDev.AI.Server;
using SpawnDev.ILGPU.ML.Hub;
using SpawnDev.ILGPU.ML.Pipelines;
using SpawnDev.SpawnJS;
using SpawnDev.SpawnJS.JSObjects;

namespace SpawnDev.AI.Demo.Tests;

/// <summary>
/// One line of the table that says whether the engines are fast enough (SpawnDev.ILGPU.ML, Plans/fast-enough-2026-12-29.md), for a model that the address names, in a browser.
/// </summary>
/// <remarks>
/// <para><c>speed=owner/repo/file.gguf</c>, and optional <c>read=256,4000</c> (tokens of the prompts), <c>write=128</c>, <c>context=32768</c>, <c>rounds=3</c>, <c>drafts=0</c>, <c>packed=0</c> (rows of Q4_K without 16-bit inputs), <c>set=GGUF_NAME:value,...</c> (switches of the library), <c>store=30000</c> (ms that the shader store waits before it saves), <c>ahead=0</c> (wait for each token before the next step is queued). Without <c>speed</c> there is nothing to measure and
/// the test is skipped.</para>
/// <para>Every prompt begins with another number: a prompt that begins like the last one is not read again, and its reading speed would be a fairy tale.</para>
/// <para>With <c>TestRunner --probe tools/browser-probes/token_times.js</c> it also prints where a written token's time goes, kernel by kernel, and the same for the reading of each prompt.</para>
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

    private sealed record Turn(string Answer, int Prompt, int Written, double PromptMs, double WriteMs, double FirstMs, List<double> At, string Collected)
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

        // Which kernel the rows of a written token get is chosen when they first run: before the model loads.
        if (AiTestSuiteRunner.QueryValue("packed") is { } packed) SpawnDev.ILGPU.ML.Kernels.FusedDequantMatMul.PackedRows = packed is "1" or "true";

        // How long the shader store waits before it saves what this page generated (store=30000): what it costs an answer that is written meanwhile.
        if (AiTestSuiteRunner.QueryValue("store") is { } quiet) SpawnDev.ILGPU.ML.ShaderCacheStore.FirstExportQuietMs = int.Parse(quiet);

        // The library's own switches, as set=GGUF_PLE_ON_DEVICE:1,GGUF_ATTN_SHORT_KEYS:8192. It reads them when it first needs them: before the model loads.
        foreach (var one in (AiTestSuiteRunner.QueryValue("set") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var pair = one.Split(':'); if (pair.Length != 2 || !pair[0].StartsWith("GGUF_")) throw new ArgumentException($"set={one}: expected GGUF_NAME:value");
            Environment.SetEnvironmentVariable(pair[0], pair[1]);
        }

        var options = new AiWorkerServerOptions
        {
            VramBudgetBytes = _options.VramBudgetBytes, MaxSeqLen = context,
            SettingsFor = _ => new() { ContextLength = context, Drafts = AiTestSuiteRunner.QueryValue("drafts") is { } d ? d is "1" or "true" : null },
        };
        options.Models.Add(new(Model, $"{at[0]}/{at[1]}", at[2], 0));
        await using var server = new AiWorkerServer(_source, _http, options);

        int most = write;      // tokens of the next answer
        List<(double Patch, double Replay, double Sync)> steps = [];      // the host's side of the written tokens (Generator engine)
        GgufGenerator? generator = null;
        async Task<Turn> Ask(params object[] messages)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            double first = 0;
            string answer = "", problem = "";
            List<double> pieces = [];      // when each piece of the answer came, ms
            int[] collected = [GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2)]; var paused = GC.GetTotalPauseDuration();
            JsonElement? done = null;
            var body = JsonSerializer.Serialize(new { model = Model, stream = true, options = new { num_predict = most, temperature = 0 }, messages });
            await server.HandleRequestAsync("POST", "/api/chat", body, f =>
            {
                if (generator?.LastDecodeCaptureStepMs is { } step && (steps.Count == 0 || steps[^1] != step)) steps.Add(step);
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
                        if (said.Length > 0) pieces.Add(watch.Elapsed.TotalMilliseconds);
                        answer += c.ValueKind == JsonValueKind.String ? c.GetString() : "";
                    }
                    if (e.TryGetProperty("done", out var d) && d.GetBoolean()) done = e;
                }
            }, default);
            if (problem.Length > 0 || done is not { } end) throw new Exception($"no complete answer: {problem}");
            double Ms(string name) => end.TryGetProperty(name, out var v) ? v.GetInt64() / 1e6 : throw new Exception($"the last frame has no {name}: {end}");
            return new(answer, end.GetProperty("prompt_eval_count").GetInt32(), end.GetProperty("eval_count").GetInt32(), Ms("prompt_eval_duration"), Ms("eval_duration"), first, pieces, $"{string.Join("/", collected.Select((n, i) => GC.CollectionCount(i) - n))} collections, {(GC.GetTotalPauseDuration() - paused).TotalMilliseconds:F0} ms");
        }
        static object User(string text) => new { role = "user", content = text };
        string Text(int words, int number) => $"{number}. " + string.Join(' ', Enumerable.Range(0, words).Select(i => Words[(i * 7 + i / 16 + number) % Words.Length]))
            + ". These words have no meaning. Write a long story for children about a lighthouse, and do not stop early.";
        static double Median(IEnumerable<double> of) { var s = of.Order().ToArray(); return s.Length % 2 == 1 ? s[s.Length / 2] : (s[s.Length / 2 - 1] + s[s.Length / 2]) / 2; }

        // The warm-up: the download, the kernels, the recording. Two lengths say how many tokens a word has and how many the rest of the prompt.
        int number = 100;
        var load = System.Diagnostics.Stopwatch.StartNew();
        var a = await Ask(User(Text(40, number++)));
        Console.WriteLine($"[ModelSpeedTests] {speed}: first answer {load.Elapsed.TotalSeconds:F1} s after the start; the shader store waits {SpawnDev.ILGPU.ML.ShaderCacheStore.FirstExportQuietMs} ms and has saved {SpawnDev.ILGPU.ML.ShaderCacheStore.LastExportBytes >> 10} KB");
        var b = await Ask(User(Text(140, number++)));
        // The page has the probe from the first recorded step on, when ILGPU loads the script that it is appended to.
        bool probed;
        using (var probe = SpawnJSRuntime.Instance!.Get<Function?>("ilgpuTokenTimesText")) probed = probe is not null;
        bool ahead = AiTestSuiteRunner.QueryValue("ahead") is not ("0" or "false");
        await using (var lease = await server.Inside!.Value.Models.AcquireAsync(Model)) generator = lease.Model.Generator;      // stays where it is: this server has one model
        generator.StepsAhead = ahead;
        double each = (b.Prompt - a.Prompt) / 100.0, rest = a.Prompt - 40 * each;
        if (each <= 0) throw new Exception($"140 words are {b.Prompt} tokens and 40 are {a.Prompt}");

        foreach (int length in lengths)
        {
            if (length + write + 64 > context) { Console.WriteLine($"[ModelSpeedTests] {length} tokens do not fit into a context of {context}"); continue; }
            int words = Math.Max(1, (int)((length - rest) / each));
            List<Turn> news = [], seconds = [];
            await Ask(User(Text(words, number++)));      // this length once without counting
            steps.Clear();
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
            foreach (var turn in news)      // a slow round: one long wait, or every token a little later?
            {
                var gaps = turn.At.Zip(turn.At.Skip(1), (x, y) => y - x).ToList(); double usual = Median(gaps); var late = gaps.Select((g, i) => (Ms: g, At: i + 1)).Where(g => g.Ms > 1.5 * usual).ToList();
                Console.WriteLine($"[Gaps] {turn.WritesPerSecond:F1} tok/s: {gaps.Count} gaps, median {usual:F2} ms, quarters of the answer {string.Join(" / ", Enumerable.Range(0, 4).Select(q => (gaps.Skip(q * gaps.Count / 4).Take((q + 1) * gaps.Count / 4 - q * gaps.Count / 4).Average()).ToString("F2")))}, "
                    + $"{late.Count} long ones with {late.Sum(g => g.Ms - usual):F0} ms more: {string.Join(", ", late.OrderByDescending(g => g.Ms).Take(6).Select(g => $"{g.Ms:F0} at {g.At}"))}; {turn.Collected}");
            }
            if (steps.Count > 0)
                Console.WriteLine($"[StepTimes] {length} read, medians of {steps.Count} steps on the host, ms: changes {Median(steps.Select(s => s.Patch)):F2}, replay {Median(steps.Select(s => s.Replay)):F2}, wait {Median(steps.Select(s => s.Sync)):F2}; "
                    + $"the last one's changes: {generator!.LastDecodeCapturePatchSplitMs}, how many: {generator.DecodeCaptureInfo}");
        }
        if (probed)
        {
            // Every launch in a pass of its own, so the whole is somewhat slower than the reading above. Answers of one token: nothing is recorded for them.
            most = 1;
            foreach (int length in lengths.Where(l => l + write + 64 <= context))
            {
                using var measured = server.Inside!.Value.Device.MeasureLaunches();
                var turn = await Ask(User(Text(Math.Max(1, (int)((length - rest) / each)), number++)));
                var report = await measured.TakeAsync();
                var rows = report.Launches.GroupBy(l => (l.Kernel, l.Grid, l.Group)).Select(g => (g.Key, Count: g.Count(), Ms: g.Sum(l => l.Duration.TotalMilliseconds))).OrderByDescending(r => r.Ms).ToList();
                Console.WriteLine($"[PromptTimes] {speed}: {turn.Prompt} tokens read in {turn.PromptMs:F0} ms, {report.Launches.Count} launches with {rows.Sum(r => r.Ms):F1} ms on the device");
                foreach (var kernel in rows.GroupBy(r => r.Key.Kernel).Select(g => (g.Key, Count: g.Sum(r => r.Count), Ms: g.Sum(r => r.Ms))).OrderByDescending(k => k.Ms).Take(12)) Console.WriteLine($"[PromptTimes]   {kernel.Ms,9:F2} ms {kernel.Count,6} x  {kernel.Key}");
                foreach (var r in rows.Take(24)) Console.WriteLine($"[PromptTimes]     {r.Ms,9:F2} ms {r.Count,6} x {r.Ms / r.Count * 1000,9:F1} us  {r.Key.Grid} of {r.Key.Group.X}  {r.Key.Kernel}");
            }
            most = write;
            await Ask(User(Text(Math.Max(1, (int)((lengths[^1] - rest) / each)), number++)));      // the recorded step again, for the probe below
        }
        AiWireFrame? settings = null;
        await server.HandleRequestAsync("GET", $"/ai/models/settings?name={Model}", null, f => { var frame = AiWireFrame.FromJson(f); if (frame.T is "json") settings = frame; }, default);
        Console.WriteLine($"[ModelSpeedTests] {settings?.Data}");

        // The probe's own test ends here: what it replays writes over the last token's place in the memory of this chat, and the server goes away with it.
        var js = SpawnJSRuntime.Instance!;
        if (!probed) return;
        var times = await js.CallAsync<int, int, string>("ilgpuTokenTimesText", 20, 5);
        for (int i = 0, part = 0; i < times.Length; i += 2000, part++) Console.WriteLine($"[TokenTimes {part}] {times.Substring(i, Math.Min(2000, times.Length - i))}");
    }
}
