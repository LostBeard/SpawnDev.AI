using System.Text.Json;
using SpawnDev.AI.Server;
using SpawnDev.ILGPU.ML.Hub;

namespace SpawnDev.AI.Demo.Tests;

/// <summary>
/// Work for a profiler: long prompts, one after the other, each new to the model, through the route an app uses. Run by name only, in a Chrome that Nsight Graphics started
/// (<c>_DevComms/tools/nsight-webgpu</c>): <c>?tests=1&amp;heavy=1&amp;filter=PromptLoopTests.Small</c>.
/// </summary>
public sealed class PromptLoopTests(IModelSource source, HttpClient http)
{
    /// <summary>Qwen3 0.6B Q8_0.</summary>
    [AiTest(Heavy = true, Timeout = 900_000)] public Task Small() => LoopAsync("Qwen/Qwen3-0.6B-GGUF", "Qwen3-0.6B-Q8_0.gguf", 639_000_000);

    /// <summary>Qwen3 4B Q4_K_M, 2.5 GB.</summary>
    [AiTest(Heavy = true, Timeout = 1_800_000)] public Task Large() => LoopAsync("Qwen/Qwen3-4B-GGUF", "Qwen3-4B-Q4_K_M.gguf", 2_500_000_000);

    private async Task LoopAsync(string repo, string file, long bytes)
    {
        if (AiTestSuiteRunner.FilterFromLocation()?.Contains("PromptLoop", StringComparison.OrdinalIgnoreCase) != true) throw new SkipTestException("work for a profiler: run it by its name");
        var options = new AiWorkerServerOptions { MaxSeqLen = 8192, SettingsFor = _ => new() { ContextLength = 8192 } }; options.Models.Add(new("loop", repo, file, bytes));
        await using var server = new AiWorkerServer(source, http, options);
        string[] words = ["morning", "the", "ferry", "crossed", "a", "quiet", "harbour", "while", "gulls", "followed", "its", "wake", "and", "someone", "sang", "about", "distant", "mountains"];
        var clock = System.Diagnostics.Stopwatch.StartNew(); double ready = 0;
        for (int round = 0; round < 3 || clock.Elapsed.TotalSeconds < ready + 90; round++)
        {
            string text = $"Round {round}. " + string.Join(' ', Enumerable.Range(0, 3900).Select(i => words[(i * 7 + round * 5 + i / 11) % words.Length])), answer = ""; int status = 0;
            await server.HandleRequestAsync("POST", "/api/chat", JsonSerializer.Serialize(new { model = "loop", stream = false, think = false, options = new { num_predict = 2, temperature = 0 }, messages = new[] { new { role = "user", content = text } } }),
                f => { var frame = AiWireFrame.FromJson(f); if (frame.Status != 0) status = frame.Status; answer += frame.Data; }, default);
            if (status != 200) throw new Exception($"{status} {answer}");
            var said = JsonDocument.Parse(answer).RootElement; int tokens = said.GetProperty("prompt_eval_count").GetInt32(); double ms = said.GetProperty("prompt_eval_duration").GetInt64() / 1e6;
            if (round == 1) { ready = clock.Elapsed.TotalSeconds; Console.WriteLine("[PromptLoop] ready"); }
            Console.WriteLine($"[PromptLoop] {clock.Elapsed.TotalSeconds:F1} s: {tokens} tokens in {ms:F0} ms, {tokens * 1000 / ms:F0} a second");
        }
    }
}
