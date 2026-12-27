using ILGPU.Runtime;
using SpawnDev.ILGPU.ML.GGUF;
using SpawnDev.ILGPU.ML.Preprocessing;
using SpawnDev.ILGPU.ML.Training;

namespace SpawnDev.AI.Server;

/// <summary>A part of an example as the model gets it. Special tokens are written out.</summary>
/// <param name="Learned">The model learns to say this.</param>
public sealed record AiTrainingPiece(string Text, bool Learned)
{
    /// <summary>The tokens of it.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<int> Ids { get; init; } = [];
}

/// <summary>An example as the model gets it.</summary>
/// <param name="Tokens">All of it.</param>
/// <param name="LearnedTokens">Those the model learns to say, the end of each answer included.</param>
/// <param name="Problem">Why nothing can be learned from it, for the user. Null: it is fine.</param>
public sealed record AiTrainingPreview(IReadOnlyList<AiTrainingPiece> Pieces, int Tokens, int LearnedTokens, string? Problem = null);

/// <summary>What the engine is doing for an adapter.</summary>
public enum AiTrainingStage
{
    /// <summary>The examples become tokens.</summary>
    Reading,
    /// <summary>The model goes to the chip.</summary>
    Loading,
    /// <summary>It answers the examples that were kept aside, to see how good it is.</summary>
    Checking,
    /// <summary>It learns.</summary>
    Learning,
}

/// <summary>How far the training is.</summary>
/// <param name="Round">Counts from 1. 0: before the first one.</param>
/// <param name="Done">How many examples of this stage, in this round, are done.</param>
/// <param name="Total">How many there are.</param>
/// <param name="Loss">Learning: of the last step, the mean of its examples. Checking: of all examples kept aside, when they are done. Lower is better.</param>
public readonly record struct AiTrainingProgress(AiTrainingStage Stage, int Round, int Rounds, int Done, int Total, double? Loss = null);

/// <summary>What to teach which model, and how.</summary>
/// <param name="Model">By the name that chats use.</param>
public sealed record AiTrainingRequest(string Model, IReadOnlyList<AiTrainingExample> Examples)
{
    /// <summary>Examples it does not learn from. They show whether it has learned something, or has only learned the others by heart. Null: every tenth of <see cref="Examples"/>, if there are ten or more.</summary>
    public IReadOnlyList<AiTrainingExample>? KeptAside { get; init; }

    /// <summary>What the adapter's file says it belongs to, for other programs: the model's repository. Null: <see cref="Model"/>.</summary>
    public string? BaseModel { get; init; }

    /// <summary>How often it goes through all examples.</summary>
    public int Rounds { get; init; } = 3;

    /// <summary>How much the adapter can hold. Its file grows with it.</summary>
    public int Rank { get; init; } = 16;

    /// <summary>How far each step goes.</summary>
    public float LearningRate { get; init; } = 2e-4f;

    /// <summary>After so many examples it takes a step.</summary>
    public int StepSize { get; init; } = 4;

    /// <summary>Longer examples are left out. Memory and time grow with the longest one.</summary>
    public int MaxTokens { get; init; } = 1024;

    /// <summary>For the order of the examples and the first values of the adapter.</summary>
    public int Seed { get; init; } = 1;

    /// <summary>An adapter to go on from. Its rank counts then, and not <see cref="Rank"/>. Null: a new one.</summary>
    public AiAdapterFiles? From { get; init; }

    /// <summary>
    /// An adapter that is in use now, of the same rank. It answers <see cref="KeptAside"/> once, before the training, so that <see cref="AiTrainedAdapter.Rival"/> shows whether the new one is better. That is
    /// a fair question only if it has not learned from them either.
    /// </summary>
    public AiAdapterFiles? Rival { get; init; }

    /// <summary>Told while it works, from the thread that does.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public Action<AiTrainingProgress>? Progress { get; init; }

    /// <summary>Ends the training after the current example. What was learned until then is returned.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public CancellationToken Enough { get; init; }
}

/// <summary>An adapter as PEFT writes it.</summary>
/// <param name="Weights">adapter_model.safetensors</param>
/// <param name="Config">adapter_config.json</param>
public sealed record AiAdapterFiles(byte[] Weights, string Config);

/// <summary>What came out.</summary>
/// <param name="Adapter">The best one that there was: by the examples kept aside, or the last one if there are none.</param>
/// <param name="Before">The loss of the examples kept aside before the training. Null: there were none.</param>
/// <param name="After">The same with the adapter.</param>
/// <param name="Round">After which round the adapter was taken. 0: it never got better than it was, so this is the one it began with.</param>
/// <param name="Steps">Taken until the end.</param>
/// <param name="LeftOut">Examples it could not learn from.</param>
public sealed record AiTrainedAdapter(AiAdapterFiles Adapter, double? Before, double? After, int Round, int Steps, int Learned, int LeftOut, double Milliseconds)
{
    /// <summary>The loss of the examples kept aside with <see cref="AiTrainingRequest.Rival"/>. Null: there was none, or no examples.</summary>
    public double? Rival { get; init; }
}

/// <summary>
/// Teaches a chat model with LoRA: the model stays as it is, and what it learns goes into an adapter of a few megabytes beside it. The examples become tokens with the same code as a chat, because
/// a model that is trained on other tokens than it sees later learns nothing useful. One training at a time.
/// </summary>
/// <param name="open">The GGUF file of a model, by its name. The engine closes it.</param>
/// <param name="accelerator">The chip that does it. The caller keeps it.</param>
public sealed class AiTrainingEngine(Func<string, CancellationToken, Task<Stream>> open, Accelerator accelerator) : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile bool _loaded;
    private long _needed;

    /// <summary>The kinds of models that it can teach, by what their files say (<c>general.architecture</c>).</summary>
    /// <remarks>Whoever adds one here should have seen that it learns: SpawnDev.ILGPU.ML checked the way back through the layers for these.</remarks>
    public IList<string> Architectures { get; } = [.. Known];

    /// <summary>What <see cref="Architectures"/> begins with.</summary>
    public static IReadOnlyList<string> Known { get; } = ["llama", "qwen3"];

    /// <summary>Whether a model is learning now. Nothing stays on the chip afterwards, and nothing can take it away before: whoever shares the chip has to wait, or to stop it.</summary>
    public bool IsLoaded => _loaded;

    /// <summary>What the training takes on the chip: an estimate, see <see cref="Estimate"/>.</summary>
    public long NeededBytes => Interlocked.Read(ref _needed);

    /// <summary>Called before a model is loaded, so that others make room. No-op if null.</summary>
    public Func<Task>? EvictOtherKind { get; set; }

    /// <summary>Examples as the model gets them, for the user to look at before a training. It needs no chip and reads no weights.</summary>
    /// <param name="file">The model's GGUF file. The caller keeps it.</param>
    public static async Task<IReadOnlyList<AiTrainingPreview>> PreviewAsync(Stream file, IReadOnlyList<AiTrainingExample> examples, int maxTokens = 1024, CancellationToken ct = default)
    {
        var (header, tokens) = await ReadAsync(file, ct).ConfigureAwait(false);
        return [.. examples.Select(e =>
        {
            ct.ThrowIfCancellationRequested();
            var (parts, problem) = Tokens(header, tokens, e, maxTokens);
            var pieces = new List<AiTrainingPiece>();
            foreach (var part in parts)
                for (int at = 0, end; at < part.Ids.Length; at = end)
                {
                    // What is learned at a position is the token after it.
                    bool Learned(int i) => i > 0 && part.Labels[i - 1] != Ignore;
                    for (end = at + 1; end < part.Ids.Length && Learned(end) == Learned(at); end++) { }
                    pieces.Add(new(tokens.Decode(part.Ids[at..end]), Learned(at)) { Ids = part.Ids[at..end] });
                }
            return new AiTrainingPreview(pieces, parts.Sum(p => p.Ids.Length), parts.Sum(p => p.Labels.Count(l => l != Ignore)), problem);
        })];
    }

    /// <summary>Teaches a model.</summary>
    /// <exception cref="ArgumentException">Nothing can be learned from this. The message says why.</exception>
    /// <exception cref="NotSupportedException">This model cannot be taught.</exception>
    public async Task<AiTrainedAdapter> TrainAsync(AiTrainingRequest request, CancellationToken ct = default)
    {
        if (request.Rounds is < 1 or > 1000 || request.Rank is < 1 or > 256 || request.StepSize < 1 || request.MaxTokens < 16 || !(request.LearningRate is > 0 and < 1))
            throw new ArgumentException("a training has 1 to 1000 rounds, a rank of 1 to 256, steps of at least one example, examples of at least 16 tokens and a learning rate between 0 and 1.");
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            void Tell(AiTrainingStage stage, int round, int done, int total, double? loss = null) => request.Progress?.Invoke(new(stage, round, request.Rounds, done, total, loss));

            Tell(AiTrainingStage.Reading, 0, 0, request.Examples.Count);
            await using var file = await open(request.Model, ct).ConfigureAwait(false);
            var (header, tokens) = await ReadAsync(file, ct).ConfigureAwait(false);
            if (!Architectures.Contains(header.Architecture)) throw new NotSupportedException($"\"{request.Model}\" cannot be taught yet: it is of the kind \"{header.Architecture}\". Those that can are of the kind {string.Join(", ", Architectures)}.");
            var (learn, aside, leftOut) = (new List<Sequence>(), new List<Sequence>(), 0);
            foreach (var (examples, to) in Split(request))
                foreach (var example in examples)
                {
                    ct.ThrowIfCancellationRequested();
                    var (parts, problem) = Tokens(header, tokens, example, request.MaxTokens);
                    if (problem == null) to(learn, aside).AddRange(parts); else leftOut++;
                }
            if (learn.Count == 0) throw new ArgumentException("there is nothing to learn from: every example is empty, has no answer, or is too long.");

            Tell(AiTrainingStage.Loading, 0, 0, 1);
            var (rank, alpha, values) = request.From is { } from ? Read(from) : (request.Rank, 2f * request.Rank, null);
            var rival = request.Rival is { } other ? Read(other) : default;
            if (rival.Values != null && (rival.Rank, rival.Alpha) != (rank, alpha)) throw new ArgumentException($"the adapter to compare with has the rank {rival.Rank}, and the new one {rank}. Both have to be of one size.");
            Interlocked.Exchange(ref _needed, Estimate(file.Length, header, tokens.VocabSize, rank, learn.Concat(aside).Max(s => s.Ids.Length), learn.Concat(aside).Max(s => s.Labels.Count(l => l != Ignore))));
            if (EvictOtherKind != null) await EvictOtherKind().ConfigureAwait(false);
            _loaded = true;
            using var trainer = await CreateAsync(file, new LoraOptions
            {
                Targets = ["attn_q", "attn_k", "attn_v", "attn_output"], Rank = rank, Alpha = alpha, LearningRate = request.LearningRate, Seed = request.Seed,
                CheckpointLayers = true, LossOnLabeledPositionsOnly = true, IgnoreIndex = Ignore, Initial = values,
            }, ct).ConfigureAwait(false);

            var before = await CheckAsync(0).ConfigureAwait(false);
            double? others = null;
            if (rival.Values != null && aside.Count > 0)
            {
                var own = await trainer.GetAdaptersAsync().ConfigureAwait(false);
                await trainer.SetAdaptersAsync(rival.Values).ConfigureAwait(false);
                others = await CheckAsync(0, tell: false).ConfigureAwait(false);
                await trainer.SetAdaptersAsync(own).ConfigureAwait(false);
            }
            var (best, bestRound, kept, order) = (before, 0, await FilesAsync().ConfigureAwait(false), new Random(request.Seed));
            for (var round = 1; round <= request.Rounds && !request.Enough.IsCancellationRequested; round++)
            {
                var (all, sum, count) = (learn.ToArray(), 0.0, 0);
                order.Shuffle(all);
                for (var i = 0; i < all.Length; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    if (i == 0) Tell(AiTrainingStage.Learning, round, 0, all.Length);
                    sum += Good(await trainer.AccumulateAsync(all[i].Ids, all[i].Labels).ConfigureAwait(false));
                    count++;
                    var enough = request.Enough.IsCancellationRequested;
                    if (count == request.StepSize || i == all.Length - 1 || enough)
                    {
                        await trainer.ApplyAsync().ConfigureAwait(false);
                        Tell(AiTrainingStage.Learning, round, i + 1, all.Length, sum / count);
                        (sum, count) = (0, 0);
                    }
                    else Tell(AiTrainingStage.Learning, round, i + 1, all.Length);
                    if (enough) break;
                }
                var now = await CheckAsync(round).ConfigureAwait(false);
                if (now == null || now < best) (best, bestRound, kept) = (now, round, await FilesAsync().ConfigureAwait(false));
            }
            return new(kept, before, best, bestRound, trainer.Step, learn.Count, leftOut, clock.Elapsed.TotalMilliseconds) { Rival = others };

            async Task<double?> CheckAsync(int round, bool tell = true)
            {
                if (aside.Count == 0) return null;
                var sum = 0.0;
                Tell(AiTrainingStage.Checking, round, 0, aside.Count);
                for (var i = 0; i < aside.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    sum += Good(await trainer.StepAsync(aside[i].Ids, aside[i].Labels, update: false).ConfigureAwait(false));
                    Tell(AiTrainingStage.Checking, round, i + 1, aside.Count, tell && i == aside.Count - 1 ? sum / aside.Count : null);
                }
                return sum / aside.Count;
            }

            async Task<AiAdapterFiles> FilesAsync()
            {
                var (weights, config) = await trainer.SaveAdaptersAsync(request.BaseModel ?? request.Model).ConfigureAwait(false);
                return new(weights, config);
            }
        }
        finally
        {
            _loaded = false;
            _gate.Release();
        }
    }

    /// <summary>A loss that is no number means that the adapter is broken. It is better to say so than to go on.</summary>
    private static double Good(float loss) => float.IsFinite(loss) ? loss : throw new InvalidOperationException("the training went wrong: its loss is not a number any more. A smaller learning rate may help.");

    /// <summary>
    /// What a training takes on the chip: the model, the adapter with what the optimizer remembers of it, a fixed part, what every layer keeps until it is its turn on the way back, and three times the
    /// scores of the whole vocabulary for every token that is learned at once, in buffers of a power of two. Measured with SmolLM2 360M on a GeForce 940MX: 906 MB for 42 tokens, 1,109 MB for 222 and
    /// 1,360 MB for 422, where this says 1,076, 1,309 and 1,559. (Later ones of the same chip took less: it gives back what it can when it gets full.) Qwen3 0.6B took 1,242 MB for short answers of many
    /// lengths, where this says 1,356: buffers of several sizes stay until the end. On an RTX 4070, whose driver keeps more for itself, SmolLM2 360M took 1,003 MB for 42 tokens, 1,044 MB for 222,
    /// 1,118 MB for 422 and 1,374 MB for 1,622; with examples of many lengths 1,043 MB, where this says 1,081.
    /// </summary>
    internal static long Estimate(long model, GGUFModel header, int vocabulary, int rank, int longest, int learned)
        => model + model / 20 + 600_000_000 + 12L * rank * header.BlockCount * 8 * header.EmbeddingLength + 4L * longest * header.EmbeddingLength * (header.BlockCount + 32)
            + 3L * (long)System.Numerics.BitOperations.RoundUpToPowerOf2((ulong)(4L * learned * vocabulary));

    private static IEnumerable<(IReadOnlyList<AiTrainingExample> Examples, Func<List<Sequence>, List<Sequence>, List<Sequence>> To)> Split(AiTrainingRequest request)
    {
        if (request.KeptAside is { } aside) return [(request.Examples, (learn, _) => learn), (aside, (_, kept) => kept)];
        if (request.Examples.Count < 10) return [(request.Examples, (learn, _) => learn)];
        return [([.. request.Examples.Where((_, i) => i % 10 != 9)], (learn, _) => learn), ([.. request.Examples.Where((_, i) => i % 10 == 9)], (_, kept) => kept)];
    }

    private const int Ignore = -100;

    /// <param name="Labels">For each position the token that has to follow it, or <see cref="Ignore"/>.</param>
    private sealed record Sequence(int[] Ids, int[] Labels);

    /// <summary>
    /// For each answer, what the model sees before it says it, and what it is to say. If the next answer's conversation begins with exactly that, both are one sequence. It is not so for a model whose
    /// template writes the past otherwise than the present, as Qwen3's does with its reasoning.
    /// </summary>
    private static (List<Sequence> Parts, string? Problem) Tokens(GGUFModel header, SentencePieceTokenizer tokens, AiTrainingExample example, int maxTokens)
    {
        var (parts, ids, labels) = (new List<Sequence>(), new List<int>(), new List<int>());
        for (var at = 0; at < example.Messages.Count; at++)
        {
            var message = example.Messages[at];
            if (message.Role != "assistant" || example.OnlyShown.Contains(at)) continue;
            var answer = message.Content.Trim();
            if (answer.Length == 0) return ([], "One of its answers is empty.");
            if (at == 0 || example.Messages.Take(at).All(m => m.Role == "system")) return ([], "It begins with an answer. There has to be a question before it.");
            var (prompt, stops) = ChatTemplates.BuildChatPrompt(header, tokens, [.. example.Messages.Take(at).Select((m, i) => (m.Role, m.Role == "assistant" && !example.OnlyShown.Contains(i) ? m.Content.Trim() : m.Content))],
                thinking: example.Think, toolsJson: example.ToolsJson);
            if (!example.Think) prompt = AiChatEngine.WithThinkingSuppressed(prompt, tokens, out _); // as a chat does it
            var end = stops.Length > 0 ? stops[0] : tokens.EosId; // a chat stops at either
            if (end < 0) return ([], "This model does not say how it ends an answer.");
            if (!prompt.AsSpan().StartsWith(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(ids))) Finish();
            ids.AddRange(prompt.Skip(ids.Count));
            var said = tokens.Encode(answer);
            ids.AddRange(said);
            while (labels.Count < prompt.Length - 1) labels.Add(Ignore);
            labels.AddRange(said);
            labels.Add(end);
        }
        Finish();
        if (parts.Count == 0) return ([], "There is no answer in it.");
        return parts.Max(p => p.Ids.Length) is var longest && longest > maxTokens ? (parts, $"It is too long: {longest:N0} tokens, and {maxTokens:N0} is the most.") : (parts, null);

        void Finish()
        {
            if (ids.Count > 0) parts.Add(new([.. ids], [.. labels]));
            ids.Clear();
            labels.Clear();
        }
    }

    private static async Task<(GGUFModel, SentencePieceTokenizer)> ReadAsync(Stream file, CancellationToken ct)
    {
        file.Seek(0, SeekOrigin.Begin);
        var header = await GGUFParser.ParseHeaderAsync(file, ct).ConfigureAwait(false);
        return (header, SentencePieceTokenizer.FromGGUF(header) ?? throw new NotSupportedException("this model's file does not say how it cuts words into tokens."));
    }

    private async Task<GgufLoraTrainer> CreateAsync(Stream file, LoraOptions options, CancellationToken ct)
        => file is FileStream { Name: var path } ? await GgufLoraTrainer.CreateFromFileAsync(accelerator, path, options, ct).ConfigureAwait(false)
            : throw new NotSupportedException("a model can only be taught from a file on a disk so far, not in a browser.");

    private static (int Rank, float Alpha, IReadOnlyDictionary<string, float[]>? Values) Read(AiAdapterFiles adapter)
    {
        using var config = System.Text.Json.JsonDocument.Parse(adapter.Config);
        return (config.RootElement.GetProperty("r").GetInt32(), config.RootElement.GetProperty("lora_alpha").GetSingle(), LoraAdapterFile.ReadSafeTensors(adapter.Weights));
    }

    /// <inheritdoc/>
    public void Dispose() => _gate.Dispose();
}
