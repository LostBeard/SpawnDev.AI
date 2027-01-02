using ILGPU.Runtime;
using SpawnDev.ILGPU.ML.GGUF;
using SpawnDev.ILGPU.ML.Kernels;
using SpawnDev.ILGPU.ML.Pipelines;

namespace SpawnDev.AI.Server;

/// <summary>
/// A small model that drafts the next tokens for a large one, a GGUF file of its own beside it (Google's for Gemma 4: mtp-*.gguf): which file it is, and whether it is loaded. The large model checks several drafts in one step and only its own
/// tokens are taken, so drafts change no answer, and it comes sooner (in a browser the model rounds the inputs of its smaller matrices, too, beside a draft model: there the two may differ): Gemma 4 E4B on an RTX 4070 124 tokens a second instead of 93, code more than twice as many, German none (Tuvok, 2026-12-29). Where drafts do not pay, the engine pauses them itself.
/// </summary>
internal static class DraftPart
{
    public static bool Is(string file) => Path.GetFileName(file) is var name && name.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase)
        && name.StartsWith("mtp", StringComparison.OrdinalIgnoreCase) && name.Length > 3 && name[3] is '-' or '_' or '.';

    /// <summary>Those that may be the model's, the best first. Q8_0 before the 16 bits: a draft is a guess that is checked, and the smaller file guesses faster.</summary>
    public static IEnumerable<string> InOrder(IEnumerable<string> files, string model)
        => VisionPart.InOrder(files.Where(Is), model, "mtp", quantization => quantization switch { "Q8_0" => 0, null => 1, "BF16" or "F16" => 3, _ => 2 });

    /// <summary>Whether there are such files for a model of this kind that the engine can use.</summary>
    public static bool HasUse(GGUFModel model) => model.Architecture.Equals("gemma4", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The file that belongs to the model, open at its start, or null: when there is none, where drafts bring nothing (<see cref="GgufGenerator.DraftModelServes"/>: they do on CUDA and in a browser on NVIDIA cards from the GTX 16 and RTX 20 on; the settings can ask for them all the same), with a LoRA adapter, which the small model does not
    /// know, and when the device would not have room for all of the model beside it: experts that have to be brought cost more than drafts save.
    /// </summary>
    /// <param name="modelBytes">The size of the model's file.</param>
    /// <param name="files">Each opens one.</param>
    public static async Task<Stream?> OpenAsync(GGUFModel model, long modelBytes, IReadOnlyList<Func<CancellationToken, Task<Stream?>>> files, Accelerator accelerator, int maxSeqLen, ModelSettings? settings, bool withAdapter, CancellationToken ct)
    {
        bool asked = settings?.Drafts == true;
        if (GGUFGraphBuilder.HasMtp(model)) return null;     // it drafts for itself: TellOwn
        if (!HasUse(model)) return Without($"the engine has no use for one with {model.Architecture}");
        if (files.Count == 0) return Without("there is no mtp-*.gguf beside it, the one kind the engine can use");
        if (settings?.Drafts == false) return Without("the settings say so");
        if (withAdapter) return Without("it does not know the adapter");
        if (!asked && !GgufGenerator.DraftModelServes(accelerator, model)) return Without("it brings nothing on this device");
        bool any = false;
        foreach (var open in files)
        {
            var file = await open(ct).ConfigureAwait(false);
            if (file == null) continue;
            any = true;
            string? why;
            try
            {
                why = GGUFGraphBuilder.WhyDraftModelDoesNotFit(await GGUFParser.ParseHeaderAsync(file, ct).ConfigureAwait(false), model);
                if (why == null && !asked) why = WhyNoRoom(model, modelBytes, file.Length, accelerator, maxSeqLen, settings);
                if (why == null)
                {
                    file.Seek(0, SeekOrigin.Begin);
                    Console.WriteLine($"[SpawnDev.AI] loaded with the small model that drafts for it ({file.Length >> 20:N0} MB)");
                    return file;
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or EndOfStreamException or InvalidDataException) { why = ex.Message; }     // no GGUF file: the model is fine without it
            catch { await file.DisposeAsync().ConfigureAwait(false); throw; }
            await file.DisposeAsync().ConfigureAwait(false);
            Without(why);
        }
        return any ? null : Without("there is none here");

        // one line for every load, so that a log says whether a speed was measured with drafts
        static Stream? Without(string why)
        {
            Console.WriteLine($"[SpawnDev.AI] loaded without a small model that drafts for it: {why}");
            return null;
        }
    }

    /// <summary>The same line for a model with a block of its own that drafts (Qwen4), after its load: whether that block was loaded.</summary>
    public static void TellOwn(GGUFModel model, GgufGenerator loaded, ModelSettings? settings)
    {
        if (!GGUFGraphBuilder.HasMtp(model)) return;
        Console.WriteLine(loaded.Engine == GgufEngine.Generator && loaded.Session.HasDrafts ? "[SpawnDev.AI] loaded with the model's own block that drafts for it"
            : $"[SpawnDev.AI] loaded without the model's own block that drafts for it: {(settings?.Drafts == false ? "the settings say so" : loaded.DraftsLeftOut ? "with it too few of the experts would be on the device" : "it brings nothing on this device")}");
    }

    private static string? WhyNoRoom(GGUFModel model, long modelBytes, long bytes, Accelerator accelerator, int maxSeqLen, ModelSettings? settings)
    {
        SpawnDev.ILGPU.ML.ModelNeeds needs;
        try { needs = SpawnDev.ILGPU.ML.ModelNeeds.Of(model, modelBytes, maxSeqLen, settings?.KvPrecision ?? KVCachePrecision.F16, drafts: false); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return null; }     // the load says what is wrong with it
        if (needs.ExpertBytes > 0 && settings?.ExpertCacheBytes is long limit && limit < needs.ExpertBytes) return "the settings leave room for a part of its experts only";
        return accelerator.TryGetFreeMemory(out long free) && free < needs.DeviceBytes + bytes ? $"both need {needs.DeviceBytes + bytes >> 20:N0} MB, the device has {free >> 20:N0} free" : null;
    }
}
