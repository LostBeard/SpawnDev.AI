using System.Text.Json;
using SpawnDev.AI.Server;
using SpawnDev.ILGPU.ML.Hub;

namespace SpawnDev.AI.Demo.Tests;

/// <summary>
/// A chat that grows question by question with a model that just fits on an iPhone, as a user has it (Worf, BrainSpawn, 2027-01-01: the page froze at the fourth question on an iPhone 17 Pro). On a phone it shows whether the page lives,
/// elsewhere it shows the memory: <see cref="AiWorkerServerOptions.LikeAPhone"/>.
/// </summary>
public sealed class PhoneEdgeTests(IModelSource source, HttpClient http)
{
    /// <summary>Qwen2.5 1.5B Q4_K_M, 1.1 GB.</summary>
    [AiTest(Heavy = true, Timeout = 900_000)] public Task AModelAtTheEdge() => GrowAsync("Qwen/Qwen2.5-1.5B-Instruct-GGUF", "qwen2.5-1.5b-instruct-q4_k_m.gguf", 1_117_320_736);

    /// <summary>Qwen3 0.6B Q8_0, which works there.</summary>
    [AiTest(Heavy = true, Timeout = 900_000)] public Task AModelThatFits() => GrowAsync("Qwen/Qwen3-0.6B-GGUF", "Qwen3-0.6B-Q8_0.gguf", 639_446_688);

    private async Task GrowAsync(string repo, string file, long bytes)
    {
        var options = new AiWorkerServerOptions { VramBudgetBytes = 980L << 20, LikeAPhone = true }; options.Models.Add(new("edge", repo, file, bytes));
        await using var server = new AiWorkerServer(source, http, options); var talk = new List<object>(); long highest = 0;
        SpawnDev.ILGPU.WebGPU.WebGPUBufferAccounting.ResetPeak(); SpawnDev.ILGPU.WebGPU.WebGPUBufferAccounting.CaptureCreationSites = true; Dictionary<string, long> before = [];
        foreach (int sentences in new[] { 0, 60, 110, 110, 160, 20 })
        {
            string question = sentences == 0 ? "Why is the sky blue?" : string.Join(' ', Enumerable.Range(1, sentences).Select(n => $"Item {n} is a small box of {n * 7 % 90} copper nails from the old harbour shop.")) + " How many items did I name?";
            talk.Add(new { role = "user", content = question }); Console.WriteLine($"[PhoneEdge] asks with {sentences} sentences");
            var (status, answer) = await Send(server, "POST", "/api/chat", new { model = "edge", stream = false, think = false, options = new { num_predict = 48, temperature = 0 }, messages = talk });
            if (status != 200) throw new Exception($"{sentences} sentences: {status} {answer}");
            talk.Add(new { role = "assistant", content = answer.GetProperty("message").GetProperty("content").GetString() });
            var told = (await Send(server, "GET", "/ai/models/settings?name=edge", null)).Body; var b = told.GetProperty("budget"); long Mb(string name) => b.GetProperty(name) is { ValueKind: JsonValueKind.Number } v ? v.GetInt64() >> 20 : -1;
            highest = Math.Max(highest, Mb("highest"));
            var sites = SpawnDev.ILGPU.WebGPU.WebGPUBufferAccounting.TopCreationSites(200);
            foreach (var (site, count, held) in sites.Where(x => x.Bytes - before.GetValueOrDefault(x.Site) >= 1 << 20)) Console.WriteLine($"[PhoneEdge]    {(held - before.GetValueOrDefault(site)) / 1048576.0:F1} MB more in {count}: {site}");
            before = sites.ToDictionary(x => x.Site, x => x.Bytes);
            Console.WriteLine($"[PhoneEdge] {answer.GetProperty("prompt_eval_count").GetInt32()} tokens read: held {Mb("allocated")} MB, highest {Mb("highest")}, still held {Mb("stillHeld")}, needs {Mb("needs")} of {Mb("most")}; {told.GetProperty("length")}");
        }
        if (highest > options.PhoneBytes >> 20) throw new Exception($"{highest} MB at one time, and a phone gives {options.PhoneBytes >> 20}");
    }

    private static async Task<(int Status, JsonElement Body)> Send(AiWorkerServer server, string method, string path, object? body)
    {
        int status = 0; string text = "";
        await server.HandleRequestAsync(method, path, body == null ? null : JsonSerializer.Serialize(body), f => { var frame = AiWireFrame.FromJson(f); if (frame.Status != 0) status = frame.Status; text += frame.Data; }, default);
        return (status, JsonDocument.Parse(text).RootElement);
    }
}
