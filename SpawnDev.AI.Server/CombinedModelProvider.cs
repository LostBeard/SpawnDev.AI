using ILGPU.Runtime;

namespace SpawnDev.AI.Server;

/// <summary>
/// Several providers as one: a server's own downloads and the models other programs have on the same disk, for example. Of two with a model of the same name, the one that
/// has it on this device serves it, otherwise the first.
/// </summary>
public sealed class CombinedModelProvider(params IReadOnlyList<IAiModelProvider> providers) : IAiModelProvider
{
    private async Task<IAiModelProvider?> OfAsync(string name, CancellationToken ct)
    {
        IAiModelProvider? first = null;
        foreach (var p in providers)
        {
            if (await p.ResolveAsync(name, ct).ConfigureAwait(false) == null) continue;
            if (await p.InstalledAsync(name, ct).ConfigureAwait(false) != null) return p;
            first ??= p;
        }
        return first;
    }

    private async Task<IAiModelProvider> NeedAsync(string name, CancellationToken ct)
        => await OfAsync(name, ct).ConfigureAwait(false) ?? throw new FileNotFoundException($"There is no model '{name}' here.");

    public async Task<IReadOnlyList<AiModelInfo>> ListAsync(CancellationToken ct = default)
    {
        var all = new Dictionary<string, AiModelInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in providers)
            foreach (var m in await p.ListAsync(ct).ConfigureAwait(false))
                if (!all.ContainsKey(m.Name) || await OfAsync(m.Name, ct).ConfigureAwait(false) == p) all[m.Name] = m;
        return [.. all.Values];
    }

    public async Task<AiModelInfo?> ShowAsync(string name, CancellationToken ct = default)
        => await OfAsync(name, ct).ConfigureAwait(false) is { } p ? await p.ShowAsync(name, ct).ConfigureAwait(false) : null;

    public async Task<string?> ResolveAsync(string name, CancellationToken ct = default)
        => await OfAsync(name, ct).ConfigureAwait(false) is { } p ? await p.ResolveAsync(name, ct).ConfigureAwait(false) : null;

    public async Task<bool> ChatsAsync(string name, CancellationToken ct = default)
        => await OfAsync(name, ct).ConfigureAwait(false) is not { } p || await p.ChatsAsync(name, ct).ConfigureAwait(false);

    public async Task<AiInstalledModel?> InstalledAsync(string name, CancellationToken ct = default)
        => await OfAsync(name, ct).ConfigureAwait(false) is { } p ? await p.InstalledAsync(name, ct).ConfigureAwait(false) : null;

    public async Task<IReadOnlyList<string>> ListCachedAsync(CancellationToken ct = default)
    {
        var all = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in providers) all.UnionWith(await p.ListCachedAsync(ct).ConfigureAwait(false));
        return [.. all];
    }

    public async Task<long> EstimateDeviceBytesAsync(string name, int maxSeqLen, CancellationToken ct = default)
        => await OfAsync(name, ct).ConfigureAwait(false) is { } p ? await p.EstimateDeviceBytesAsync(name, maxSeqLen, ct).ConfigureAwait(false) : 0;

    public async Task<long> EstimateDeviceBytesAsync(string name, int maxSeqLen, ModelSettings? settings, CancellationToken ct = default)
        => await OfAsync(name, ct).ConfigureAwait(false) is { } p ? await p.EstimateDeviceBytesAsync(name, maxSeqLen, settings, ct).ConfigureAwait(false) : 0;

    public async Task<(SpawnDev.ILGPU.ML.GGUF.GGUFModel Header, long FileBytes)?> ReadHeaderAsync(string name, CancellationToken ct = default)
        => await OfAsync(name, ct).ConfigureAwait(false) is { } p ? await p.ReadHeaderAsync(name, ct).ConfigureAwait(false) : null;

    public async Task<(SpawnDev.ILGPU.ML.GGUF.GGUFModel Header, long FileBytes)?> PeekHeaderAsync(string name, CancellationToken ct = default)
        => await OfAsync(name, ct).ConfigureAwait(false) is { } p ? await p.PeekHeaderAsync(name, ct).ConfigureAwait(false) : null;

    public async Task<LoadedModel> LoadAsync(string name, Accelerator accelerator, int maxSeqLen, bool enableWebGPUDecodeCapture, CancellationToken ct = default)
        => await (await NeedAsync(name, ct).ConfigureAwait(false)).LoadAsync(name, accelerator, maxSeqLen, enableWebGPUDecodeCapture, ct).ConfigureAwait(false);

    public async Task<LoadedModel> LoadAsync(string name, Accelerator accelerator, int maxSeqLen, bool enableWebGPUDecodeCapture, SpawnDev.ILGPU.ML.Training.LoraAdapterSet? lora, CancellationToken ct = default)
        => await (await NeedAsync(name, ct).ConfigureAwait(false)).LoadAsync(name, accelerator, maxSeqLen, enableWebGPUDecodeCapture, lora, ct).ConfigureAwait(false);

    public async Task<LoadedModel> LoadAsync(string name, Accelerator accelerator, int maxSeqLen, bool enableWebGPUDecodeCapture, SpawnDev.ILGPU.ML.Training.LoraAdapterSet? lora, ModelSettings? settings, CancellationToken ct = default)
        => await (await NeedAsync(name, ct).ConfigureAwait(false)).LoadAsync(name, accelerator, maxSeqLen, enableWebGPUDecodeCapture, lora, settings, ct).ConfigureAwait(false);

    public async Task<AiModelUpdate?> CheckUpdateAsync(string name, CancellationToken ct = default)
        => await OfAsync(name, ct).ConfigureAwait(false) is { CanChangeModels: true } p ? await p.CheckUpdateAsync(name, ct).ConfigureAwait(false) : null;    // another program's models are updated there

    public async Task<IReadOnlyList<AiModelUpdate>> CheckUpdatesAsync(IReadOnlyList<string> names, CancellationToken ct = default)
    {
        Dictionary<IAiModelProvider, List<string>> of = [];
        foreach (var name in names)
            if (await OfAsync(name, ct).ConfigureAwait(false) is { CanChangeModels: true } p) (of.TryGetValue(p, out var its) ? its : of[p] = []).Add(name);
        List<AiModelUpdate> all = [];
        foreach (var (p, its) in of) all.AddRange(await p.CheckUpdatesAsync(its, ct).ConfigureAwait(false));
        return all;
    }

    public async Task<AiModelUpdate?> CheckStoredAsync(string name, Func<AiPullProgress, Task> report, CancellationToken ct = default)
        => await OfAsync(name, ct).ConfigureAwait(false) is { CanChangeModels: true } p ? await p.CheckStoredAsync(name, report, ct).ConfigureAwait(false) : null;

    public bool CanChangeModels => providers.Any(p => p.CanChangeModels);

    /// <summary>A model that is here already, whoever has it, is not downloaded again. Otherwise the first provider that downloads is asked, which also says what it does not know.</summary>
    public async Task PullAsync(string name, Func<AiPullProgress, Task> report, CancellationToken ct = default)
    {
        if (await InstalledAsync(name, ct).ConfigureAwait(false) is { } here) { await report(new(here.Digest is { } sha ? "sha256:" + sha : name, here.SizeBytes, here.SizeBytes)).ConfigureAwait(false); return; }
        var p = providers.FirstOrDefault(p => p.CanChangeModels) ?? throw new NotSupportedException("This server does not download models.");
        await p.PullAsync(name, report, ct).ConfigureAwait(false);
    }

    /// <summary>Only from a provider that owns its files. A model of another program is refused with a <see cref="NotSupportedException"/>: deleting it here would break it there.</summary>
    public async Task<bool> DeleteAsync(string name, CancellationToken ct = default)
    {
        if (await OfAsync(name, ct).ConfigureAwait(false) is not { } p) return false;
        if (!p.CanChangeModels) throw new NotSupportedException($"'{name}' belongs to another program on this computer. Delete it there.");
        return await p.DeleteAsync(name, ct).ConfigureAwait(false);
    }
}
