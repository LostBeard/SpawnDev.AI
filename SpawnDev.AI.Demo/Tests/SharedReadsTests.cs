using SpawnDev.AI.Server;
using SpawnDev.SpawnJS.Toolbox;
using SpawnDev.SpawnJS.WebWorkers;

namespace SpawnDev.AI.Demo.Tests;

/// <summary>The shared worker reads model files with the workers of a tab (<see cref="IAiWorkerApi.BorrowReadersAsync"/>), and without them when the tab is gone. A model of 30 GB reads its experts this way for every token.</summary>
public sealed class SharedReadsTests(WebWorkerService workers)
{
    /// <summary>A shared worker of its own, so that no other tab or test lends it anything.</summary>
    [AiTest(Timeout = 60_000)]
    public async Task ATabReadsForTheSharedWorker()
    {
        if (!workers.SharedWebWorkerSupported) throw new SkipTestException("no shared workers here");
        using var worker = await workers.GetSharedWebWorker($"shared-reads-{Guid.NewGuid():N}") ?? throw new Exception("no shared worker");
        Task<double> Measure() => worker.Run<IAiWorkerApi, double>(s => s.BenchmarkReadsAsync(10));
        double before = await Measure();
        double with, after;
        using (var lent = await OPFSRangeReader.LendWorkersAsync() ?? throw new Exception("this tab lends no workers"))
        {
            await worker.Run<IAiWorkerApi>(s => s.BorrowReadersAsync(lent.Port, lent.Lock));
            with = await Measure();
        }
        await Task.Delay(500);
        after = await Measure();
        Console.WriteLine($"[SharedReadsTests] 40 ranges of 0.45 MB, isolated: {SpawnDev.SpawnJS.SpawnJSRuntime.Instance!.Get<bool>("crossOriginIsolated")}: slices {-before:F1} ms, a tab's workers {with:F1}, slices again {-after:F1}");
        if (before > 0 || after > 0) throw new Exception($"nobody lent workers, and it says that it read with some: {before}, {after}");
        if (with < 0) throw new Exception($"it did not use the tab's workers: {with}");
    }
}
