using SpawnDev.ILGPU.ML.GGUF;
using SpawnDev.ILGPU.ML.Kernels;
using SpawnDev.ILGPU.ML.Pipelines;

namespace SpawnDev.AI.Server;

/// <summary>
/// How a host wants a chat model loaded (<see cref="ModelRegistry.SettingsFor"/>). Everything that is null is automatic. None of it is a condition: a setting that a model or the engine it runs on
/// does not have changes nothing, and <see cref="ModelRunInfo"/> says what a loaded model really runs with.
/// </summary>
public sealed record ModelSettings
{
    /// <summary>Prompt and answer together, in tokens. The whole store for them is made at the load. The model's own limit still caps it. Null: the registry's length.</summary>
    public int? ContextLength { get; init; }

    /// <summary>What the store of keys and values holds: 16 bits a value, or 32 at twice the memory. Null: <see cref="KVCachePrecision.F16"/>.</summary>
    public KVCachePrecision? KvPrecision { get; init; }

    /// <summary>For a mixture of experts: device memory for its experts. The ones that are not there are read while the model answers. Null: as much as there is room for.</summary>
    public long? ExpertCacheBytes { get; init; }

    /// <summary>Whether a model that can draft its own next tokens (Qwen4's MTP block) does so. Null: where that changes nothing but the speed.</summary>
    public bool? Drafts { get; init; }

    /// <summary>
    /// Whether a model that can see is loaded with the part that does it, a file of its own (mmproj) with 0.6 to 1 GB for most models. Null: where the device has room for both. False: the memory is for other things, and
    /// pictures are refused.
    /// </summary>
    public bool? Pictures { get; init; }
}

/// <summary>What a loaded chat model runs with: what became of its <see cref="ModelSettings"/>.</summary>
/// <param name="Engine">The decoder that <see cref="GgufGenerator.CreateAsync"/> chose.</param>
/// <param name="ContextLength">Tokens of prompt and answer together.</param>
/// <param name="KvPrecision">What the store of keys and values holds. The batch decoder keeps F16 when BF16 was asked for; both have the same size.</param>
/// <param name="Drafts">Whether the model drafts its next tokens.</param>
/// <param name="LastDrafts">The last answer's steps with drafts, the tokens that were drafted for them, and how many of those were right. Null when it was written one token at a time.</param>
/// <param name="ExpertMemoryBytes">Device memory for the experts of a mixture of experts when not all of them are there. Null for other models, and when every expert is on the device.</param>
/// <param name="ExpertMisses">How many experts a token wanted that were not on the device, since the load. Null as above.</param>
/// <param name="ExpertsStayInFile">Whether those experts are read from the model's file while it answers, because host memory had no room for them at the load: much slower on the desktop, so worth telling the user. In a browser they always are.</param>
public sealed record ModelRunInfo(GgufEngine Engine, int ContextLength, KVCachePrecision? KvPrecision, bool Drafts, (int Steps, int Drafted, int Right)? LastDrafts,
    long? ExpertMemoryBytes, long? ExpertMisses, bool ExpertsStayInFile)
{
    /// <summary>Whether it can be shown pictures (<see cref="AiChatMessage.Pictures"/>).</summary>
    public bool Pictures { get; init; }
    /// <summary>Why not, when another setting or a file that is missing would change it.</summary>
    public string? NoPicturesBecause { get; init; }

    internal static ModelRunInfo Of(LoadedModel model) => new(model.Generator.Engine, model.ContextLength, model.Generator.KvPrecision,
        model.Session?.HasMtp == true && model.Generator.UseDrafts, model.Generator.LastDrafts,
        model.Generator.ExpertMemoryBytes, model.Generator.ExpertMisses, model.Generator.ExpertsStayInFile) { Pictures = model.Generator.Vision != null, NoPicturesBecause = model.BlindBecause };
}

/// <summary>
/// Settings that a client gave for each model (<c>POST /ai/models/settings</c>, <see cref="AiApiRouter.Settings"/>), for a host that hands them on as <see cref="ModelRegistry.SettingsFor"/>.
/// They live as long as this object: a client that sends them before each question needs nothing else after a restart, and the same ones again load nothing.
/// </summary>
public sealed class ModelSettingsTable
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, ModelSettings> _of = new(StringComparer.Ordinal);
    /// <summary>The settings of a model, by its canonical name. Null: none were given.</summary>
    public ModelSettings? this[string canonical]
    {
        get => _of.GetValueOrDefault(canonical);
        set { if (value == null) _of.TryRemove(canonical, out _); else _of[canonical] = value; }
    }
}

internal static class ModelSize
{
    /// <summary>
    /// What a model is expected to hold on the device, from its complete header: its weights and what it works with (<see cref="SpawnDev.ILGPU.ML.ModelNeeds"/>). Of a mixture of experts with a limit for
    /// them only that much. For a model that is not built here, its file and its keys and values: the load says what is wrong with it.
    /// </summary>
    /// <param name="visionBytes">The file of the part that sees, when there is one: it counts when it will be loaded.</param>
    public static long Estimate(GGUFModel header, long fileBytes, int maxSeqLen, ModelSettings? settings, long visionBytes = 0)
        => Alone(header, fileBytes, maxSeqLen, settings) + VisionPart.Bytes(header, visionBytes, settings);

    /// <summary>
    /// Whether the part that sees fits beside a model that fits. True when nobody can say (WebGPU without a budget), when not even the model alone would (then it is tried, and this file decides nothing), and for a mixture of
    /// experts: it keeps fewer of them on the device.
    /// </summary>
    public static bool HasRoomFor(GGUFModel header, long fileBytes, int maxSeqLen, ModelSettings? settings, long visionBytes, global::ILGPU.Runtime.Accelerator accelerator)
    {
        if (!accelerator.TryGetFreeMemory(out long free)) return true;
        long alone = Alone(header, fileBytes, maxSeqLen, settings);
        try { if (SpawnDev.ILGPU.ML.ModelNeeds.Of(header, fileBytes, maxSeqLen, settings?.KvPrecision ?? KVCachePrecision.F16, drafts: settings?.Drafts != false).CanRunInPart) return true; }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return true; }
        return alone > free || alone + visionBytes + visionBytes / 4 <= free;     // (a quarter: what a tower works with)
    }

    private static long Alone(GGUFModel header, long fileBytes, int maxSeqLen, ModelSettings? settings)
    {
        int length = header.ContextLength > 0 ? (int)Math.Min(header.ContextLength, maxSeqLen) : maxSeqLen;
        try
        {
            // (the automatic choice loads the block for drafts on CUDA)
            var needs = SpawnDev.ILGPU.ML.ModelNeeds.Of(header, fileBytes, length, settings?.KvPrecision ?? KVCachePrecision.F16, drafts: settings?.Drafts != false);
            return settings?.ExpertCacheBytes is long limit && needs.CanRunInPart ? Math.Clamp(needs.DeviceBytes - needs.ExpertBytes + limit, needs.LeastDeviceBytes, needs.DeviceBytes) : needs.DeviceBytes;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return fileBytes + ModelRegistry.EstimateKvBytes(header, maxSeqLen); }
    }
}
