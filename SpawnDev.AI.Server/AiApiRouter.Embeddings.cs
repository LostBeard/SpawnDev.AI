using System.Buffers.Binary;
using System.Text.Json;

namespace SpawnDev.AI.Server;

public sealed partial class AiApiRouter
{
    /// <summary>Serves <c>/api/embed</c>, <c>/api/embeddings</c> and <c>/v1/embeddings</c>. Null: these routes do not exist.</summary>
    public AiEmbeddingEngine? Embeddings { get; set; }

    private sealed class EmbeddingRefused(string message, int status) : Exception(message) { public int Status { get; } = status; }

    private async Task<(AiEmbeddings Made, string Model)> EmbedAsync(JsonElement req, IReadOnlyList<string> texts, bool truncate, IAiServerTransport t)
    {
        string name = ModelName(req);
        var served = await ServedAsync(name, t.Aborted) ?? throw new EmbeddingRefused($"model '{name}' not found", 404);
        // another provider's model may have the same name
        var model = (served.Capabilities.Contains("embedding") ? Embeddings!.Find(name) : null) ?? throw new EmbeddingRefused($"\"{name}\" does not support embeddings", 400);
        int numbers = req.TryGetProperty("dimensions", out var d) && d.ValueKind == JsonValueKind.Number ? d.GetInt32() : 0;
        if (numbers < 0) throw new EmbeddingRefused("dimensions must be positive", 400);
        try
        {
            var made = await Embeddings!.EmbedAsync(model, texts, truncate, t.Aborted);
            if (IsUnload(req)) await Embeddings.ReleaseAsync(model);
            return (numbers == 0 || numbers >= model.Embedding!.Dimension ? made : made with { Vectors = [.. made.Vectors.Select(v => SpeakerRegistry.Normalize(v[..numbers]))] }, name);
        }
        catch (AiPromptTooLongException) { throw new EmbeddingRefused("the input length exceeds the context length", 400); }
    }

    /// <summary>One text or a list of them. Anything else, such as the token numbers of another model, means nothing to this one.</summary>
    private static List<string> Texts(JsonElement req, string property)
    {
        if (!req.TryGetProperty(property, out var input)) return [];
        if (input.ValueKind == JsonValueKind.String) return input.GetString() is { Length: > 0 } text ? [text] : [];
        if (input.ValueKind != JsonValueKind.Array || input.EnumerateArray().Any(e => e.ValueKind != JsonValueKind.String)) throw new EmbeddingRefused("invalid input type: a text or a list of texts is expected", 400);
        return [.. input.EnumerateArray().Select(e => e.GetString()!)];
    }

    // POST /api/embed: Ollama's route for one text or many.
    private async Task ApiEmbed(JsonElement req, IAiServerTransport t)
    {
        try
        {
            bool truncate = !(req.TryGetProperty("truncate", out var cut) && cut.ValueKind == JsonValueKind.False);
            var (made, model) = await EmbedAsync(req, Texts(req, "input"), truncate, t);
            await t.WriteJsonAsync(200, new
            {
                model,
                embeddings = made.Vectors,
                total_duration = Nanoseconds(made.Time),
                load_duration = Nanoseconds(made.LoadTime),
                prompt_eval_count = made.Tokens,
            });
        }
        catch (EmbeddingRefused ex) { await OllamaError(t, ex.Message, ex.Status); }
    }

    // POST /api/embeddings: the older route, one text only.
    private async Task ApiEmbeddings(JsonElement req, IAiServerTransport t)
    {
        try
        {
            var (made, _) = await EmbedAsync(req, Texts(req, "prompt"), true, t);
            await t.WriteJsonAsync(200, new { embedding = made.Vectors.Count > 0 ? made.Vectors[0] : [] });
        }
        catch (EmbeddingRefused ex) { await OllamaError(t, ex.Message, ex.Status); }
    }

    // POST /v1/embeddings. OpenAI's own libraries ask for base64: the numbers as little-endian 32-bit floats.
    private async Task V1Embeddings(JsonElement req, IAiServerTransport t)
    {
        try
        {
            var texts = Texts(req, "input");
            if (texts.Count == 0) throw new EmbeddingRefused("input must not be empty", 400);
            var (made, model) = await EmbedAsync(req, texts, true, t);
            bool packed = GetString(req, "encoding_format") == "base64";
            await t.WriteJsonAsync(200, new
            {
                @object = "list",
                data = made.Vectors.Select((v, index) => new { @object = "embedding", index, embedding = packed ? (object)Packed(v) : v }),
                model,
                usage = new { prompt_tokens = made.Tokens, total_tokens = made.Tokens },
            });
        }
        catch (EmbeddingRefused ex) { await OpenAiError(t, ex.Message, ex.Status); }
    }

    private static string Packed(float[] numbers)
    {
        var bytes = new byte[numbers.Length * 4];
        for (int i = 0; i < numbers.Length; i++) BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(i * 4), numbers[i]);
        return Convert.ToBase64String(bytes);
    }

    private static long Nanoseconds(TimeSpan time) => time.Ticks * TimeSpan.NanosecondsPerTick;
}
