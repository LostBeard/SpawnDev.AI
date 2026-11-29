using ILGPU.Runtime;
using SpawnDev.AI;
using SpawnDev.AI.Server;
using SpawnDev.ILGPU.ML;

/// <summary>
/// `warm-test [modelA] [modelB] [cuda|opencl|cpu]`: AiChatEngine.EnsureReadyAsync warms the model that is resident NOW. Until
/// 2026-11-29 it remembered only the model's name, so a model evicted by another engine (the image engine freeing VRAM, or a hive
/// Unload) or swapped away and back (A -> B -> A) was taken as warm and the warm-up was skipped. ModelRegistry.LoadGeneration
/// changes with every load, swap, eviction and adapter change, and the engine compares it. Checks on real models:
/// warm -> evict -> warm reloads; A -> B -> A re-warms A; a repeat warm with nothing changed does not decode again.
/// </summary>
internal static class WarmChecks
{
    public static async Task<int> RunAsync(string[] args)
    {
        var modelA = args.Length > 1 ? args[1] : "smollm2:360m-instruct-q8_0";
        var modelB = args.Length > 2 ? args[2] : "qwen3:1.7b";
        var which = args.Length > 3 ? args[3] : "cuda";
        int failures = 0;
        void Check(bool ok, string what) { Console.WriteLine($"TEST: {what}|{(ok ? "PASS" : "FAIL")}"); if (!ok) failures++; }

        using var context = MLContext.Create().ToContext();
        using var acc = which switch
        {
            "opencl" => context.Devices.First(d => d.AcceleratorType == AcceleratorType.OpenCL).CreateAccelerator(context),
            "cpu" => MLContext.CreateCpuAccelerator(context),
            _ => context.Devices.First(d => d.AcceleratorType == AcceleratorType.Cuda).CreateAccelerator(context),
        };
        Console.WriteLine($"accelerator: {acc.Name} ({acc.AcceleratorType}), models {modelA} / {modelB}");
        await using var registry = new ModelRegistry(new OllamaCacheModelProvider(new OllamaModelStore()), acc);
        var chat = new AiChatEngine(registry);
        int warmDecodes = 0;
        chat.PerfLog = line => { if (line.Contains("warm decode")) warmDecodes++; Console.WriteLine(line); };

        await chat.EnsureReadyAsync(modelA);
        Check(registry.IsLoaded && warmDecodes == 1, $"first warm of {modelA} decodes and leaves it resident (decodes {warmDecodes})");

        await chat.EnsureReadyAsync(modelA);
        Check(warmDecodes == 1, $"a repeat warm with nothing changed is free (decodes {warmDecodes})");

        await registry.EvictAsync();
        await chat.EnsureReadyAsync(modelA);
        Check(registry.IsLoaded && warmDecodes == 2, $"warm after an eviction reloads and warms again (resident {registry.IsLoaded}, decodes {warmDecodes})");

        await chat.EnsureReadyAsync(modelB);
        await chat.EnsureReadyAsync(modelA);
        Check(registry.IsLoaded && warmDecodes == 4, $"A -> B -> A warms A again (resident {registry.IsLoaded}, decodes {warmDecodes})");

        Console.WriteLine($"RESULTS: Failed: {failures}");
        return failures;
    }
}
