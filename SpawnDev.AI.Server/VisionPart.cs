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

    // The words with which chat templates say that a picture comes
    private static readonly string[] Marks = ["<start_of_image>", "<end_of_image>", "<|image|>", "<|vision_start|>", "<|image_pad|>", "<|vision_end|>"];

    // What the templates write in a picture's place, one token each (SpawnDev.ILGPU.ML's GGUFGraphBuilder.PictureToken)
    private static readonly string[] Places = ["<|image|>", "<start_of_image>", "<|image_pad|>", "[IMG]", "<|patch|>", "<|unused_200054|>"];

    /// <summary>Where the last picture of a prompt stands, before the generator gives it its places; -1 when it has none, or one that is not known here.</summary>
    public static int LastPicture(SpawnDev.ILGPU.ML.Preprocessing.SentencePieceTokenizer tokenizer, int[] ids)
    {
        List<int> places = [];
        foreach (var place in Places) if (tokenizer.TryGetId(place, out int id)) places.Add(id);
        return Array.FindLastIndex(ids, places.Contains);
    }

    /// <summary>
    /// Puts right what a file says of these words, before its tokenizer is made. Ollama's Gemma 3 has them as ordinary text (token type 1), so that the one its own chat template writes was cut into letters, and the prompt had no place for the
    /// picture (found 2026-12-29). What somebody writes in a message stays text all the same.
    /// </summary>
    public static void MarkTokens(GGUFModel model)
    {
        const int Ordinary = 1, Control = 3;
        if (!GGUFGraphBuilder.TakesPictures(model) || model.GetMetadataStringArray("tokenizer.ggml.tokens") is not { } tokens || model.GetMetadataIntArray("tokenizer.ggml.token_type") is not { } types) return;
        bool changed = false;
        foreach (var mark in Marks)
            if (Array.IndexOf(tokens, mark) is >= 0 and var at && at < types.Length && types[at] == Ordinary) { types[at] = Control; changed = true; }
        if (changed) model.Metadata["tokenizer.ggml.token_type"] = types;
    }

    /// <summary>The bytes it adds to the model's, or 0: for a model that takes no pictures, or when the settings leave it out.</summary>
    public static long Bytes(GGUFModel model, long fileBytes, ModelSettings? settings) => settings?.Pictures != false && GGUFGraphBuilder.TakesPictures(model) ? fileBytes : 0;

    /// <summary>
    /// The file that belongs to the model, open at its start, or why there is none (null: the model never takes pictures). The files are tried in their order until one belongs to the model. Whether the device has room for it is not
    /// asked: it is loaded when the first picture comes (<see cref="LoadedModel.SeeingAsync"/>), and that says so if it does not fit.
    /// </summary>
    /// <param name="files">Each opens one.</param>
    public static async Task<(Stream? File, Func<CancellationToken, Task<Stream?>>? Again, string? Blind)> OpenAsync(GGUFModel model, IReadOnlyList<Func<CancellationToken, Task<Stream?>>> files, GgufEngine engine, ModelSettings? settings, CancellationToken ct)
    {
        if (!GGUFGraphBuilder.TakesPictures(model)) return (null, null, null);
        if (settings?.Pictures == false) return (null, null, "its settings leave out the part that sees");
        if (engine == GgufEngine.BatchDecoder) return (null, null, "the batch decoder, which this server is set to, takes no pictures");
        string? another = null;
        foreach (var open in files)
        {
            var file = await open(ct).ConfigureAwait(false);
            if (file == null) continue;
            try
            {
                another = GGUFGraphBuilder.WhyTowerDoesNotFit(await GGUFParser.ParseHeaderAsync(file, ct).ConfigureAwait(false), model);
                if (another == null)
                {
                    file.Seek(0, SeekOrigin.Begin);
                    return (file, open, null);
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or EndOfStreamException or InvalidDataException) { another = ex.Message; }    // no GGUF file: the model is fine without it
            catch { await file.DisposeAsync().ConfigureAwait(false); throw; }
            await file.DisposeAsync().ConfigureAwait(false);
        }
        return (null, null, another != null ? $"the file beside it (mmproj) is not for this model: {another}" : "the part that sees, a file of its own (mmproj), is not there. Pull the model again to get it");
    }
}
