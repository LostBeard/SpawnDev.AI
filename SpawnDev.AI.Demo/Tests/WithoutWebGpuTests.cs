using System.Diagnostics;
using System.Text.Json;
using SpawnDev.AI.Server;
using SpawnDev.SpawnJS;
using SpawnDev.SpawnJS.WebWorkers;

namespace SpawnDev.AI.Demo.Tests;

/// <summary>Browsers that give no WebGPU adapter (some Android phones, computers without a graphics chip): a worker of the page's own answers with WebGL, or without that on the processor.</summary>
public sealed class WithoutWebGpuTests(WebWorkerService workers)
{
    /// <summary>Runs in the worker.</summary>
    public static void Take(bool webGl) => SpawnJSRuntime.Instance.CallVoid("eval", "if (self.GPU) GPU.prototype.requestAdapter = () => Promise.resolve(null);" + (webGl ? " OffscreenCanvas.prototype.getContext = () => null;" : "") + " 0");

    /// <summary>The same question to both. They say the same as far as their rounding allows, so only what is asked for is looked at; the times are told, to decide which of the two comes first.</summary>
    [AiTest(Heavy = true, Timeout = 900_000)]
    public async Task WebGlAndTheProcessor_Answer()
    {
        if (!SpawnJSRuntime.Instance.Get<bool?>("crossOriginIsolated").GetValueOrDefault()) throw new SkipTestException("the processor is only used in a cross-origin isolated page");
        List<string> told = [];
        foreach (bool processor in new[] { false, true })
        {
            var client = new AiWorkerClient(workers) { PreferSharedWorker = false, BeforeOwnWorkerStarts = w => w.Run(() => Take(processor)) };
            try
            {
                string status = await client.InitAsync(), wanted = processor ? "(Wasm)" : "(WebGL)"; if (!status.Contains(wanted)) throw new Exception($"{wanted} was expected: {status}");
                string long0 = string.Join(" ", Enumerable.Range(1, 60).Select(i => $"Apple number {i} is red.")); string line = status.Split('|')[1].Trim();
                foreach (string question in new[] { "What is the capital of France? Answer in one short sentence.", "What is the capital of France? Answer in one short sentence, please.", long0 + " What color are the apples?" })
                {
                    var clock = Stopwatch.StartNew(); double first = 0, last = 0; int parts = 0; var text = new System.Text.StringBuilder(); string end = "";
                    await client.SendAsync("POST", "/api/chat", JsonSerializer.Serialize(new { model = "smollm2:360m-instruct-q8_0", stream = true, options = new { num_predict = 12, temperature = 0 }, messages = new[] { new { role = "user", content = question } } }), f =>
                    {
                        if (f.T == "error") throw new Exception($"{wanted}: {f.Name} {f.Data}");
                        if (f.Data is not { Length: > 0 } data || !data.TrimStart().StartsWith('{')) return;
                        using var json = JsonDocument.Parse(data); if (json.RootElement.TryGetProperty("done", out var done) && done.GetBoolean()) { end = data; return; }
                        if (json.RootElement.TryGetProperty("message", out var m) && m.GetProperty("content").GetString() is { Length: > 0 } said) { last = clock.Elapsed.TotalSeconds; if (parts++ == 0) first = last; text.Append(said); }
                    });
                    string asked = question.StartsWith("Apple", StringComparison.Ordinal) ? "red" : "Paris"; if (!text.ToString().Contains(asked, StringComparison.OrdinalIgnoreCase)) throw new Exception($"{wanted}: {asked} was expected: {text}");
                    line += $"; {(end.Length > 0 && JsonDocument.Parse(end).RootElement.TryGetProperty("prompt_eval_count", out var n) ? n.GetInt32() : 0)} tokens: first word {first:F1} s, then {(parts > 1 ? (parts - 1) / (last - first) : 0):F1} a second";
                }
                told.Add(line);
            }
            finally { client.Worker?.Dispose(); }
        }
        foreach (string line in told) Console.WriteLine("[without WebGPU] " + line);
    }
}
