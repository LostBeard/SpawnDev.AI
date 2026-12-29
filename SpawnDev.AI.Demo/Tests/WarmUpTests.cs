using System.Text.Json;
using SpawnDev.AI.Server;

namespace SpawnDev.AI.Demo.Tests;

/// <summary>What making a model ready leaves for the first answer in a browser: nothing that takes long.</summary>
public sealed class WarmUpTests
{
    // Not one of llama's or Qwen3's kind: those are written by the batch decoder, which does not tell
    private const string Model = "step-recorded";
    private readonly AiWorkerClient _client;

    /// <summary>New instance.</summary>
    public WarmUpTests(AiWorkerClient client) => _client = client;

    /// <summary>The step that writes a token is recorded by then. It was not until 2026-12-29: the generator records only with enough tokens to come, and the warm-up asked for one too few.</summary>
    [AiTest(Heavy = true, Timeout = 600_000)]
    public async Task AModelMadeReadyHasItsStepRecorded()
    {
        await _client.RequestJsonAsync("POST", "/ai/models", JsonSerializer.Serialize(new { name = Model, repo = "unsloth/Qwen3.5-0.8B-GGUF", file = "Qwen3.5-0.8B-Q4_K_M.gguf", sizeBytes = 533_000_000 }));
        await _client.RequestJsonAsync("POST", "/ai/models/settings", JsonSerializer.Serialize(new { name = Model, contextLength = 1536 }));      // so that it is loaded anew, whatever ran before
        try
        {
            var (_, failed) = await _client.WarmAsync(["chat"], Model);
            if (failed.Length > 0) throw new Exception($"it was not made ready: {failed[0].Error}");
            var running = JsonDocument.Parse(await _client.RequestJsonAsync("GET", $"/ai/models/settings?name={Uri.EscapeDataString(Model)}")).RootElement.GetProperty("running");
            Console.WriteLine($"[WarmUpTests] {running}");
            if (running.GetProperty("contextLength").GetInt32() != 1536 || running.GetProperty("engine").GetString() != "Generator") throw new Exception($"not the load or the engine that this is about: {running}");
            if (!running.GetProperty("stepRecorded").GetBoolean()) throw new Exception("it is ready, but its step is not recorded: the first answer has to do it");
        }
        finally { await _client.RequestJsonAsync("POST", "/ai/models/settings", JsonSerializer.Serialize(new { name = Model })); }
    }
}
