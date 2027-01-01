using System.Text.Json;
using SpawnDev.AI.Server;
using ILGPU.Runtime;
using SpawnDev.ILGPU.ML.Hub;

namespace SpawnDev.AI.Demo.Tests;

/// <summary>Embeddings in the worker: the right numbers on a real browser's device, beside a chat model that stays loaded whatever happens. all-MiniLM-L6-v2 (46 MB) and Qwen3 0.6B.</summary>
public sealed class WorkerEmbeddingTests
{
    private const string Model = "qwen3:0.6b-q8_0", Mini = "all-minilm";
    private static readonly string[] Texts = ["That is a happy person", "That is a happy dog", "That is a very happy person", "Today is a sunny day"];
    private static readonly double[] Near = [0.6946, 0.9429, 0.2569];      // the first text and each of the others, as Hugging Face shows them for this model
    private readonly IModelSource _source;
    private readonly HttpClient _http;
    private readonly AiWorkerServerOptions _options;
    private readonly AiWorkerClient _client;

    /// <summary>New instance.</summary>
    public WorkerEmbeddingTests(IModelSource source, HttpClient http, AiWorkerServerOptions options, AiWorkerClient client) => (_source, _http, _options, _client) = (source, http, options, client);

    private static async Task<(int Status, JsonElement Said)> AskAsync(AiWorkerServer server, string method, string path, object? body = null)
    {
        AiWireFrame? last = null;
        await server.HandleRequestAsync(method, path, body is null ? null : JsonSerializer.Serialize(body), f => { var frame = AiWireFrame.FromJson(f); if (frame.T is "json" or "text" or "error") last = frame; }, default);
        return (last?.Status ?? 0, last?.Data is { Length: > 0 } text && text[0] == '{' ? JsonDocument.Parse(text).RootElement : default);
    }

    private static async Task ChatAsync(AiWorkerServer server)
    {
        var (status, said) = await AskAsync(server, "POST", "/api/chat", new
        {
            model = Model, stream = false, think = false, options = new { num_predict = 24, temperature = 0 },
            messages = new[] { new { role = "user", content = "What is the capital of France? Answer with one word." } },
        });
        if (status != 200 || !said.GetProperty("message").GetProperty("content").GetString()!.Contains("Paris")) throw new Exception($"the chat: {status} {said}");
    }

    private static void Right(IReadOnlyList<float[]> made, string where)
    {
        if (made.Count != Texts.Length || made.Any(v => v.Length != 384)) throw new Exception($"{where}: {made.Count} embeddings of {string.Join(", ", made.Select(v => v.Length))} numbers");
        static double Dot(float[] a, float[] b) => a.Zip(b, (x, y) => (double)x * y).Sum();
        var near = made.Skip(1).Select(v => Dot(made[0], v)).ToArray();
        if (made.Any(v => Math.Abs(Dot(v, v) - 1) > 1e-4) || near.Zip(Near, (a, b) => Math.Abs(a - b)).Max() > 0.001) throw new Exception($"{where}: {string.Join(", ", near.Select(n => n.ToString("F4")))} instead of {string.Join(", ", Near)}");
    }

    private static float[][] Made(JsonElement said) => said.GetProperty("embeddings").Deserialize<float[][]>()!;

    /// <summary>A budget that is too small for the chat model is measured anew, with room for the embeddings: both stay. Where there is no room, the embeddings are refused and the chat model stays.</summary>
    [AiTest(Heavy = true, Timeout = 900_000)]
    public async Task TheChatModelStaysBesideTheEmbeddings()
    {
        var options = new AiWorkerServerOptions { VramBudgetBytes = 300_000_000, MaxSeqLen = 2048 };
        options.Models.AddRange(_options.Models);
        await using var server = new AiWorkerServer(_source, _http, options);
        if ((await AskAsync(server, "POST", "/api/pull", new { model = Mini, stream = false })).Status != 200) throw new Exception("the pull failed");
        await server.GetStatusAsync();
        var (device, models) = server.Inside!.Value;
        int loads = 0; var after = models.AfterLoad; models.AfterLoad = (name, run, bytes) => { loads++; after?.Invoke(name, run, bytes); };
        await ChatAsync(server);
        long chat = device.AllocatedDeviceBytes;

        // No room: the page's other models are left alone.
        long? budget = device.DeviceMemoryBudgetBytes;
        device.ReclaimDeviceMemory(long.MaxValue);
        device.DeviceMemoryBudgetBytes = device.AllocatedDeviceBytes + 20_000_000;
        var refused = await AskAsync(server, "POST", "/api/embed", new { model = Mini, input = Texts });
        if (refused.Status != 409 || refused.Said.GetProperty("code").GetString() != AiRequestException.NoRoom) throw new Exception($"without room: {refused.Status} {refused.Said}");
        if (!models.IsLoaded) throw new Exception("without room: the chat model is gone");
        device.DeviceMemoryBudgetBytes = budget;

        // With the room that was measured.
        for (int i = 0; i < 3; i++)
        {
            var (status, said) = await AskAsync(server, "POST", "/api/embed", new { model = Mini, input = Texts });
            if (status != 200) throw new Exception($"beside the chat model: {status} {said}");
            Right(Made(said), $"round {i}");
            if (said.GetProperty("load_duration").GetInt64() > 0 != (i == 0)) throw new Exception($"round {i}: loaded in {said.GetProperty("load_duration")} ns");
            await ChatAsync(server);
            if (loads != 1) throw new Exception($"round {i}: the chat model was loaded {loads} times");
        }
        long both = device.AllocatedDeviceBytes;
        if ((await AskAsync(server, "DELETE", "/api/delete", new { model = Mini })).Status != 200) throw new Exception("the delete failed");
        device.ReclaimDeviceMemory(long.MaxValue);
        if (device.AllocatedDeviceBytes > both - 40_000_000) throw new Exception($"deleted, but still on the device: {both >> 20} MB before, {device.AllocatedDeviceBytes >> 20} MB after");
        Console.WriteLine($"[WorkerEmbeddingTests] the chat model {chat >> 20} MB, both {both >> 20} MB, budget {budget >> 20} MB");
    }

    /// <summary>A chat model that was not here is announced with the size of its file, and holds more: the room for the embeddings is beside what it holds. A toy of 1 MB.</summary>
    [AiTest(Heavy = true, Timeout = 300_000)]
    public async Task ADownloadedChatModelLeavesTheRoom()
    {
        const string toy = "tinystories:260k";
        var options = new AiWorkerServerOptions { VramBudgetBytes = 1_000_000, MaxSeqLen = 512 };
        options.Models.Add(new(toy, "ggml-org/models", "tinyllamas/stories260K.gguf", 1_185_376, "A toy."));
        options.Models.Add(AiEmbeddingEngine.AllMiniLm);
        await using var server = new AiWorkerServer(_source, _http, options);
        await AskAsync(server, "DELETE", "/api/delete", new { model = toy });      // (404 when it was not here)
        var (device, models) = server.Inside!.Value;
        long held = 0, left = 0; var after = models.AfterLoad; models.AfterLoad = (name, run, bytes) => { after?.Invoke(name, run, bytes); held = device.AllocatedDeviceBytes; left = (server.VramBudget ?? 0) - held; };
        var (status, said) = await AskAsync(server, "POST", "/api/chat", new { model = toy, stream = false, options = new { num_predict = 4 }, messages = new[] { new { role = "user", content = "Once upon a time" } } });
        if (status != 200) throw new Exception($"the chat: {status} {said}");
        if (held <= 1_185_376) throw new Exception($"the model holds {held} bytes, no more than its file: this test proves nothing");
        if (left < AiEmbeddingEngine.AllMiniLm.ApproxSizeBytes * 3 / 2) throw new Exception($"the model holds {held} bytes, and {left} are left for the embeddings");
    }

    /// <summary>A page asks through its client. A model that is not on the device is not downloaded for it, and it is not among the models to chat with.</summary>
    [AiTest(Heavy = true, Timeout = 900_000)]
    public async Task ThePageGetsEmbeddings()
    {
        await _client.InitAsync();
        await _client.RequestJsonAsync("POST", "/api/pull", JsonSerializer.Serialize(new { model = Mini, stream = false }));
        Right(await _client.EmbedAsync(Mini, Texts), "through the client");
        if ((await _client.GetModelCatalogueAsync()).Where(m => !m.CanChat).Select(m => m.Name).ToArray() is not [Mini]) throw new Exception("the list does not tell which model cannot chat");
        await _client.RequestJsonAsync("DELETE", "/api/delete", JsonSerializer.Serialize(new { model = Mini }));
        foreach (var (model, status) in new[] { (Mini, 404), ("nobody-has-this", 404), (Model, 400) })
            try { await _client.EmbedAsync(model, Texts); throw new Exception($"{model}: answered"); }
            catch (AiRequestException ex) when ((int?)ex.StatusCode == status) { }
        if ((await _client.GetModelCatalogueAsync()).First(m => m.Name == Mini).CachedFraction > 0) throw new Exception("a request for embeddings downloaded the model");
    }
}
