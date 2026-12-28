using ILGPU.Runtime;
using SpawnDev.ILGPU.ML.GGUF;
using SpawnDev.ILGPU.ML.Pipelines;

namespace SpawnDev.AI.Server;

/// <summary>The part of a model that sees, a GGUF file of its own beside it (mmproj-*.gguf): which file it is, and whether it is loaded.</summary>
internal static class VisionPart
{
    public static bool Is(string file) => Path.GetFileName(file).Contains("mmproj", StringComparison.OrdinalIgnoreCase) && file.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Those that may be the model's, the best first. One that has the model's name in its own comes before the others, as in a folder with several models. Then F16: BF16 has fewer digits for what a tower computes with, F32 takes
    /// twice the memory for the same answers, and a quantized one is the last choice.
    /// </summary>
    public static IEnumerable<string> InOrder(IEnumerable<string> files, string model)
    {
        var name = Bare(model);
        return files.Where(Is).OrderBy(f => Bare(f) is { Length: > 0 } its && (its.Contains(name, StringComparison.OrdinalIgnoreCase) || name.Contains(its, StringComparison.OrdinalIgnoreCase)) ? 0 : 1)
            .ThenBy(f => LocalModels.QuantizationOf(LocalModels.NameOf(f)) switch { "F16" => 0, "BF16" => 1, "F32" => 2, null => 3, _ => 4 }).ThenBy(f => f, StringComparer.Ordinal);

        // the name without the word, the quantization and what joined them
        static string Bare(string file)
        {
            var name = LocalModels.NameOf(file);
            if (LocalModels.QuantizationOf(name) is { } q) name = name.Replace(q, "", StringComparison.OrdinalIgnoreCase);
            return name.Replace("mmproj", "", StringComparison.OrdinalIgnoreCase).Replace("model", "", StringComparison.OrdinalIgnoreCase).Trim('-', '_', '.');
        }
    }

    /// <summary>
    /// How wide the rows are that it gives to the model, or 0 when this does not know its layers. Of the last layer, since the entry clip.vision.projection_dim is the width of an inner one in some files (Ministral 3: 9216, and
    /// the model's is 3072).
    /// </summary>
    private static long WidthOf(GGUFModel tower)
        => tower.Tensors.FirstOrDefault(t => t.Name is "mm.2.weight" or "mm.input_projection.weight") is { Dimensions: { Length: 2 } sides } ? sides[1] : 0;

    /// <summary>The bytes it adds to the model's, or 0: for a model that takes no pictures, or when the settings leave it out.</summary>
    public static long Bytes(GGUFModel model, long fileBytes, ModelSettings? settings) => settings?.Pictures != false && GGUFGraphBuilder.TakesPictures(model) ? fileBytes : 0;

    /// <summary>
    /// The file to load with the model, open at its start, or why there is none (null: the model never takes pictures). The files are tried in their order until one belongs to the model: a tower whose rows have another width
    /// belongs to another, and would make a model unusable that is fine without it.
    /// </summary>
    /// <param name="files">Each opens one.</param>
    /// <param name="modelBytes">The model's own file.</param>
    public static async Task<(Stream? File, string? Blind)> OpenAsync(GGUFModel model, long modelBytes, int maxSeqLen, IReadOnlyList<Func<Task<Stream?>>> files, Accelerator accelerator, GgufEngine engine, ModelSettings? settings, CancellationToken ct)
    {
        if (!GGUFGraphBuilder.TakesPictures(model)) return (null, null);
        if (settings?.Pictures == false) return (null, "its settings leave out the part that sees");
        if (engine == GgufEngine.BatchDecoder) return (null, "the batch decoder, which this server is set to, takes no pictures");
        bool another = false;
        foreach (var open in files)
        {
            var file = await open().ConfigureAwait(false);
            if (file == null) continue;
            try
            {
                var header = await GGUFParser.ParseHeaderAsync(file, ct).ConfigureAwait(false);
                long width = WidthOf(header);
                if (width > 0 && model.EmbeddingLength > 0 && width != model.EmbeddingLength) another = true;
                // Asked for: loaded, whatever an estimate says.
                else if (settings?.Pictures == null && !ModelSize.HasRoomFor(model, modelBytes, maxSeqLen, settings, file.Length, accelerator))
                {
                    await file.DisposeAsync().ConfigureAwait(false);
                    return (null, "the device has room for the model, but hardly for the part that sees as well. The setting \"pictures\": true loads it all the same");
                }
                else
                {
                    file.Seek(0, SeekOrigin.Begin);
                    return (file, null);
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or EndOfStreamException or InvalidDataException) { another = true; }    // no GGUF file: the model is fine without it
            catch { await file.DisposeAsync().ConfigureAwait(false); throw; }
            await file.DisposeAsync().ConfigureAwait(false);
        }
        return (null, another ? "the file beside it (mmproj) belongs to another model" : "the part that sees, a file of its own (mmproj), is not there. Pull the model again to get it");
    }
}
