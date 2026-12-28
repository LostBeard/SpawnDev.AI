using System.Text.Json;
using SpawnDev.AI.Server;
using SpawnDev.ILGPU.ML.Hub;

namespace SpawnDev.AI.Demo.Tests;

/// <summary>
/// The memory of the worker's server on a real browser's device: a model that needs more than the budget has the device measured, and a page's settings for a model count.
/// </summary>
/// <remarks>
/// The server is made here and not taken from the page's worker: its budget has to be too small. Two servers never hold a model at the same time.
/// </remarks>
public sealed class WorkerMemoryTests
{
    private const string Model = "qwen3:0.6b-q8_0";
    private const long TooSmall = 300_000_000;
    private readonly IModelSource _source;
    private readonly HttpClient _http;
    private readonly AiWorkerServerOptions _options;

    /// <summary>New instance.</summary>
    public WorkerMemoryTests(IModelSource source, HttpClient http, AiWorkerServerOptions options) => (_source, _http, _options) = (source, http, options);

    private AiWorkerServer Server(long budget)
    {
        var options = new AiWorkerServerOptions { VramBudgetBytes = budget, MaxSeqLen = 2048 };
        options.Models.AddRange(_options.Models);
        return new(_source, _http, options);
    }

    private static async Task<JsonElement> AskAsync(AiWorkerServer server, string method, string path, object? body = null)
    {
        AiWireFrame? last = null;
        await server.HandleRequestAsync(method, path, body is null ? null : JsonSerializer.Serialize(body), f => { var frame = AiWireFrame.FromJson(f); if (frame.T is "json" or "text" or "error") last = frame; }, default);
        if (last is null || last.Status is < 200 or >= 300) throw new Exception($"{method} {path} -> {last?.Status}: {last?.Data}");
        return JsonDocument.Parse(string.IsNullOrEmpty(last.Data) ? "{}" : last.Data).RootElement;
    }

    private static async Task<string> ChatAsync(AiWorkerServer server)
    {
        var answer = await AskAsync(server, "POST", "/api/chat", new
        {
            model = Model, stream = false, think = false, options = new { num_predict = 24, temperature = 0 },
            messages = new[] { new { role = "user", content = "What is the capital of France? Answer with one word." } },
        });
        return answer.GetProperty("message").GetProperty("content").GetString() ?? "";
    }

    /// <summary>A budget that is too small for the model is not the end: the device is measured, the budget grows, and the model answers. The second question measures nothing.</summary>
    [AiTest(Heavy = true, Timeout = 900_000)]
    public async Task ABudgetTooSmallIsMeasuredAnew()
    {
        await using var server = Server(TooSmall);
        await server.GetStatusAsync();
        if (server.VramBudget != TooSmall) throw new Exception($"the first budget is {server.VramBudget}, not {TooSmall}: this test would prove nothing");
        // Two questions at once: both wait for one measurement and one load, and neither for the other for ever.
        var both = await Task.WhenAll(ChatAsync(server), ChatAsync(server));
        foreach (var text in both) if (!text.Contains("Paris")) throw new Exception($"no right answer: '{text}'");
        long? measured = server.VramBudget;
        if (!(measured > TooSmall)) throw new Exception($"the budget is still {measured}");
        if (!(await ChatAsync(server)).Contains("Paris") || server.VramBudget != measured) throw new Exception($"a loaded model was measured again: {measured} -> {server.VramBudget}");
        Console.WriteLine($"[WorkerMemoryTests] budget {TooSmall >> 20} -> {measured >> 20} MB");
    }

    /// <summary>A model that fits leaves the budget as it is.</summary>
    [AiTest(Heavy = true, Timeout = 900_000)]
    public async Task ABudgetThatIsEnoughStays()
    {
        await using var server = Server(_options.VramBudgetBytes);
        await server.GetStatusAsync();
        long? first = server.VramBudget;
        if (!(await ChatAsync(server)).Contains("Paris") || server.VramBudget != first) throw new Exception($"the budget went from {first} to {server.VramBudget}");
    }

    /// <summary>What the page says for a model over <c>/ai/models/settings</c> is what it runs with, on WebGPU too.</summary>
    [AiTest(Heavy = true, Timeout = 900_000)]
    public async Task SettingsOfThePageCount()
    {
        await using var server = Server(_options.VramBudgetBytes);
        string mine = $"/ai/models/settings?name={Uri.EscapeDataString(Model)}";
        foreach (var (length, precision) in new[] { (512, "F32"), (1024, "F16") })
        {
            await AskAsync(server, "POST", "/ai/models/settings", new { name = Model, contextLength = length, kvPrecision = precision });
            if (await ChatAsync(server) is var text && !text.Contains("Paris")) throw new Exception($"{length} {precision}: '{text}'");
            var running = (await AskAsync(server, "GET", mine)).GetProperty("running");
            if (running.GetProperty("contextLength").GetInt32() != length || running.GetProperty("kvPrecision").GetString() != precision) throw new Exception($"asked for {length} {precision}, it runs with {running}");
        }
    }
}
