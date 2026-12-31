using System.Text.Json;
using SpawnDev.AI.Server;
using SpawnDev.ILGPU.ML.GGUF;
using SpawnDev.ILGPU.ML.Hub;
using SpawnDev.ILGPU.ML.Pipelines;

namespace SpawnDev.AI.Demo.Tests;

/// <summary>
/// The small model that drafts for Gemma 4, in a browser whose graphics card gains from it: a pull brings its file, the worker uses it by itself, and once the model is ready a program comes faster from the first answer on.
/// E4B Q4_K_M of Unsloth: 5 GB, and with the part that sees and the drafts about 1.1 GB more.
/// </summary>
public sealed class DraftModelTests(IModelSource source, HttpClient http, AiWorkerServerOptions own)
{
    private const string Model = "drafted-for", Repo = "unsloth/gemma-4-E4B-it-GGUF", File = "gemma-4-E4B-it-Q4_K_M.gguf";
    private static readonly (string What, string Text)[] Asks =
    [
        ("a program", "Write a Python program that reads a CSV file and prints the average of every numeric column. Give me only the code."),
        ("a text", "Tell a short story about a lighthouse keeper who finds a letter."),
    ];

    /// <summary>
    /// Pulled, loaded with drafts by default, and a program comes faster. Every question is asked three times. The second answer reads no prompt again, so its last word runs on another kernel than in the first one and the two may differ;
    /// the third is the second, whichever rounds had drafts. They are not compared with the model loaded without drafts: that one takes its inputs in
    /// 16 bits and may word an answer differently (that drafts change no token is tested in SpawnDev.ILGPU.ML, Gemma4E4B_Drafts_SameTokens_Benchmark).
    /// </summary>
    [AiTest(Heavy = true, Timeout = 1_800_000)]
    public async Task APullBringsIt_AndAProgramComesFaster()
    {
        var options = new AiWorkerServerOptions { VramBudgetBytes = own.VramBudgetBytes, MaxSeqLen = 2048, HuggingFace = new HuggingFaceModels(http) };
        options.Models.Add(new(Model, Repo, File, 4_980_000_000));
        await using var server = new AiWorkerServer(source, http, options);

        async Task<JsonElement> Call(string method, string path, object? body = null)
        {
            string all = "", problem = "";
            await server.HandleRequestAsync(method, path, body == null ? "" : JsonSerializer.Serialize(body), f =>
            {
                var frame = AiWireFrame.FromJson(f);
                if (frame.Status >= 400 || frame.T == "error") problem = $"{frame.Status}: {frame.Data}";
                all += frame.Data;
            }, default);
            if (problem.Length > 0) throw new Exception($"{method} {path}: {problem}");
            return JsonDocument.Parse(all).RootElement;
        }

        await Call("GET", "/api/tags");      // the worker starts with the first request
        if (!GgufGenerator.DraftModelServes(server.Inside!.Value.Device, new GGUFModel())) throw new SkipTestException("this graphics card gains nothing from drafts in a browser");
        await Call("POST", "/api/pull", new { model = Model, stream = false });

        async Task<(bool Drafts, List<(string Text, double[] Speeds, string Last)> Said)> Run(bool? drafts)
        {
            await Call("POST", "/ai/models/settings", new { name = Model, contextLength = 2048, drafts });
            var warm = await Call("POST", "/api/warm", new { kinds = new[] { "chat" }, model = Model });      // as an app does while the user types
            if (warm.GetProperty("failed").GetArrayLength() > 0) throw new Exception($"not made ready: {warm}");
            var said = new List<(string, double[], string)>(); JsonElement running = default;
            foreach (var (what, text) in Asks)
            {
                JsonElement[] answers = new JsonElement[3];
                for (int time = 0; time < 3; time++)
                    answers[time] = await Call("POST", "/api/chat", new { model = Model, stream = false, think = false, options = new { num_predict = 192, temperature = 0 }, messages = new[] { new { role = "user", content = text } } });
                string Said(int k) => answers[k].GetProperty("message").GetProperty("content").GetString()!;
                double Speed(int k) => (answers[k].GetProperty("eval_count").GetInt32() - 1) / (answers[k].GetProperty("eval_duration").GetInt64() / 1e9);
                Console.WriteLine($"[DraftModelTests] {what}, drafts {drafts?.ToString() ?? "by default"}: {Speed(0):F1}, {Speed(1):F1}, {Speed(2):F1} tokens a second; the first two answers are {(Said(0) == Said(1) ? "the same" : "different")}");
                if (Said(1) != Said(2)) throw new Exception($"{what} is another one the third time:\n{Said(1)}\n---\n{Said(2)}");
                running = (await Call("GET", $"/ai/models/settings?name={Model}")).GetProperty("running");
                said.Add((Said(0), [Speed(0), Speed(1), Speed(2)], running.GetProperty("lastDrafts").ToString()));
            }
            return (running.GetProperty("drafts").GetBoolean(), said);
        }

        var without = await Run(false);
        if (without.Drafts) throw new Exception("switched off in the settings, and still there are drafts");
        var with = await Run(null);
        for (int i = 0; i < Asks.Length; i++)
            Console.WriteLine($"BENCH: browser Gemma 4 E4B, {Asks[i].What}: {without.Said[i].Speeds[0]:F1} tokens a second without and {with.Said[i].Speeds[0]:F1} with drafts {with.Said[i].Last}");
        if (!with.Drafts) throw new Exception("after a pull the draft model is not in use by itself");
        // Measured with this program: RTX 4070 97 -> 142 for the first answer. RTX 2060 62 -> 58 to 64 for the first answer, 71 to 75 for the next two: there a step that checks four drafts takes 2.5 times as long as a single one, on the RTX 4070 1.5 times.
        string chip = (server.Inside!.Value.Device.Device as global::SpawnDev.ILGPU.WebGPU.WebGPUILGPUDevice)?.NativeDevice.Architecture ?? "";
        var (answer, times) = chip is "lovelace" or "blackwell" ? (0, 1.3) : (2, 1.05);
        double alone = without.Said[0].Speeds[answer], drafted = with.Said[0].Speeds[answer];
        if (drafted < alone * times) throw new Exception($"a program is not {times} times as fast with drafts on \"{chip}\", answer {answer + 1}: {alone:F1} and {drafted:F1} tokens a second");
    }
}
