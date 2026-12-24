namespace SpawnDev.AI.Server;

/// <summary>
/// What every engine with a resident model needs: two gates, one for loading and one for running. A model may be dropped at any moment, because another one needs
/// its room. On CUDA the process died when that happened in the middle of a run.
/// </summary>
internal static class EngineGates
{
    /// <summary>Loads the model and takes the gate for running. Until that is released, the model stays.</summary>
    /// <param name="run">The gate for running.</param>
    /// <param name="load">Loads the model unless it is there. Takes and releases the gate for loading.</param>
    /// <param name="loaded">Whether the model is there.</param>
    /// <param name="ct">Cancels the wait.</param>
    public static async Task EnterAsync(SemaphoreSlim run, Func<CancellationToken, Task> load, Func<bool> loaded, CancellationToken ct)
    {
        while (true)
        {
            await load(ct).ConfigureAwait(false);
            await run.WaitAsync(ct).ConfigureAwait(false);
            if (loaded()) return;
            run.Release(); // it was dropped for another model just now: load it again
        }
    }

    /// <summary>
    /// Drops a model once its run is over. One that is just being loaded stays: somebody waits for it, and its load may itself be waiting for the room this
    /// eviction is to make.
    /// </summary>
    public static async Task EvictAsync(SemaphoreSlim run, SemaphoreSlim load, Action drop)
    {
        await run.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!await load.WaitAsync(0).ConfigureAwait(false)) return;
            try { drop(); }
            finally { load.Release(); }
        }
        finally { run.Release(); }
    }

    /// <summary>Drops the model a load replaces, once its run is over. The caller holds the gate for loading.</summary>
    public static async Task ReplaceAsync(SemaphoreSlim run, Action drop, CancellationToken ct)
    {
        await run.WaitAsync(ct).ConfigureAwait(false);
        try { drop(); }
        finally { run.Release(); }
    }
}
