using System.Diagnostics;
using ILGPU;
using ILGPU.Runtime;
using SpawnDev.ILGPU;
using SpawnDev.ILGPU.ML;
using SpawnDev.ILGPU.ML.Hub;
using SpawnDev.ILGPU.ML.Pipelines;
using SpawnDev.ILGPU.ML.Preprocessing;

namespace SpawnDev.AI.Server;

/// <summary>What makes a <see cref="HubModelOption"/> a model for embeddings instead of one for chat: a GGUF file of a kind that <see cref="GgufEmbedder"/> reads, or a sentence encoder of the BERT kind as an ONNX file.</summary>
/// <param name="TokenizerFile">For an ONNX file: the <c>tokenizer.json</c> in the same repository. Null: a GGUF file, its words are in it.</param>
/// <param name="Dimension">How many numbers an embedding has.</param>
/// <param name="MaxTokens">The longest text it reads, the two marks around it included.</param>
public sealed record HubEmbedding(string? TokenizerFile, int Dimension, int MaxTokens);

/// <summary>Embeddings of several texts, each of unit length.</summary>
/// <param name="Vectors">One per text, in the order of the texts.</param>
/// <param name="Tokens">What the model read, all texts together.</param>
/// <param name="LoadTime">How long the model took to load. Zero when it was there already.</param>
/// <param name="Time">How long everything took.</param>
public sealed record AiEmbeddings(IReadOnlyList<float[]> Vectors, int Tokens, TimeSpan LoadTime, TimeSpan Time);

/// <summary>
/// Turns texts into numbers that are close together when the texts mean something similar: what other programs search documents with. The model shares the device's memory
/// with the chat models through their <see cref="ModelResidency"/>: it gives way when it is idle and room is needed.
/// </summary>
public sealed class AiEmbeddingEngine
{
    private const int AtOnce = 64; // texts between two reads: a long list neither fills the device nor keeps a caller who has left waiting
    private readonly IModelSource _source;
    private readonly Accelerator _accelerator;
    private readonly ModelResidency _residency;
    private readonly IReadOnlyList<HubModelOption> _models;

    /// <summary><c>all-minilm</c>, as Ollama calls it: all-MiniLM-L6-v2, 384 numbers, Apache 2.0. Ollama's own file, in 16 bits (the same bytes, 797b70c4edf8): half the memory of the ONNX file, for which an iPhone has no room beside a chat model (Worf, 2027-01-01).</summary>
    public static HubModelOption AllMiniLm { get; } = new("all-minilm", "leliuga/all-MiniLM-L6-v2-GGUF", "all-MiniLM-L6-v2.F16.gguf", 45_949_216, "Finds texts with a similar meaning, in English.")
    {
        Embedding = new(null, 384, 256),
    };

    /// <param name="source">Where the models come from.</param>
    /// <param name="accelerator">The shared accelerator. The app owns it.</param>
    /// <param name="residency">The one the chat models use.</param>
    /// <param name="models">Those with <see cref="HubModelOption.Embedding"/> count, the others are ignored.</param>
    public AiEmbeddingEngine(IModelSource source, Accelerator accelerator, ModelResidency residency, IEnumerable<HubModelOption> models)
    {
        (_source, _accelerator, _residency) = (source, accelerator, residency);
        _models = [.. models.Where(m => m.Embedding != null)];
    }

    /// <summary>The model of this name, with or without <c>:latest</c>. Null when there is none.</summary>
    public HubModelOption? Find(string name)
    {
        if (name.EndsWith(":latest", StringComparison.OrdinalIgnoreCase)) name = name[..^":latest".Length];
        return _models.FirstOrDefault(m => string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Says of each idle model, by its key in the <see cref="ModelResidency"/>, whether it may go when room is needed for a model of this engine. Null: any, the one that was used least recently first.
    /// When too little may go, <see cref="EmbedAsync"/> throws a <see cref="ModelNoRoomException"/> and everything stays as it was.
    /// </summary>
    public Func<string, bool>? MayDrop { get; set; }

    /// <summary>Told how many bytes a model will take, before it is loaded.</summary>
    internal Action<long>? BeforeLoad { get; set; }

    /// <summary>What the largest model of this engine holds on the device while it works, as a guess before it was there: its file, and half of that for what it computes.</summary>
    internal long MostBytes => _models.Count == 0 ? 0 : _models.Max(m => m.ApproxSizeBytes) * 3 / 2;

    /// <summary>What is in the device's memory now.</summary>
    public IEnumerable<(HubModelOption Model, long Bytes)> Loaded() =>
        from resident in _residency.Resident join model in _models on resident.Key equals Key(model) select (model, resident.Bytes);

    /// <summary>Lets go of a model, when no request uses it.</summary>
    public Task ReleaseAsync(HubModelOption model) => _residency.ReleaseAsync(Key(model));

    private static string Key(HubModelOption model) => "embedding:" + model.Name;

    /// <summary>The embeddings of <paramref name="texts"/>. Loads the model first, and downloads it when it is not here.</summary>
    /// <param name="model">One of <see cref="Find"/>.</param>
    /// <param name="texts">Each is read on its own.</param>
    /// <param name="truncate">Read only the beginning of a text that is too long. False: throws an <see cref="AiPromptTooLongException"/> before anything is read.</param>
    /// <param name="ct">Checked between texts.</param>
    /// <exception cref="ModelNoRoomException">There is not enough memory for the model.</exception>
    public async Task<AiEmbeddings> EmbedAsync(HubModelOption model, IReadOnlyList<string> texts, bool truncate = true, CancellationToken ct = default)
    {
        var how = model.Embedding ?? throw new ArgumentException($"{model.Name} makes no embeddings", nameof(model));
        var clock = Stopwatch.StartNew();
        var loading = TimeSpan.Zero;
        async Task<IEncoder> Load()
        {
            IEncoder loaded = how.TokenizerFile == null ? await GgufEncoder.LoadAsync(_source, _accelerator, model, how, ct).ConfigureAwait(false) : await OnnxEncoder.LoadAsync(_source, _accelerator, model, how.TokenizerFile, how, ct).ConfigureAwait(false);
            loading = clock.Elapsed;
            return loaded;
        }
        ModelLease<IEncoder> held;
        try
        {
            if (!_residency.Resident.Any(r => r.Key == Key(model))) BeforeLoad?.Invoke(model.ApproxSizeBytes * 9 / 8);      // (all-minilm: 50 MB of its file's 46)
            held = await (MayDrop is { } mayDrop ? _residency.AcquireAsync(Key(model), Load, model.ApproxSizeBytes, Key(model), mayDrop) : _residency.AcquireAsync(Key(model), Load, model.ApproxSizeBytes, Key(model))).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is ModelRoomException || ModelNoRoomException.Is(ex)) { throw new ModelNoRoomException(model.Name, ex); }
        await using var lease = held;
        var (vectors, tokens) = await lease.Model.EmbedAsync(texts, truncate, ct).ConfigureAwait(false);
        return new(vectors, tokens, loading, clock.Elapsed);
    }

    /// <summary>One model on the device.</summary>
    private interface IEncoder : IDisposable, IDeviceSized
    {
        Task<(List<float[]> Vectors, int Tokens)> EmbedAsync(IReadOnlyList<string> texts, bool truncate, CancellationToken ct);
    }

    private sealed class GgufEncoder(GgufEmbedder embedder) : IEncoder
    {
        public long DeviceBytes => embedder.Session.DeviceBytes;

        public static async Task<GgufEncoder> LoadAsync(IModelSource source, Accelerator accelerator, HubModelOption model, HubEmbedding how, CancellationToken ct)
        {
            await using var file = await source.OpenAsync(model.Repo, model.File, ct).ConfigureAwait(false);
            var embedder = await GgufEmbedder.CreateAsync(accelerator, file, maxTokens: how.MaxTokens, ct: ct).ConfigureAwait(false);
            if (embedder.Width == how.Dimension && !embedder.Ranks) return new(embedder);
            var (width, ranks) = (embedder.Width, embedder.Ranks);
            embedder.Dispose();
            throw new InvalidDataException($"{model.Name}: the file makes {(ranks ? "scores" : $"{width} numbers")}, not {how.Dimension} numbers");
        }

        public async Task<(List<float[]> Vectors, int Tokens)> EmbedAsync(IReadOnlyList<string> texts, bool truncate, CancellationToken ct)
        {
            int[] lengths = [.. texts.Select(t => embedder.Tokenizer.Encode(t).Length)];
            if (!truncate && lengths.FirstOrDefault(l => l > embedder.MaxTokens) is > 0 and var tooLong) throw new AiPromptTooLongException(tooLong, embedder.MaxTokens);
            var vectors = new List<float[]>(texts.Count);
            foreach (var some in texts.Chunk(AtOnce)) vectors.AddRange(await embedder.EmbedAsync(some, ct).ConfigureAwait(false));
            return (vectors, lengths.Sum(l => Math.Min(l, embedder.MaxTokens)));
        }

        public void Dispose() => embedder.Dispose();
    }

    private sealed class OnnxEncoder(InferenceSession session, LoadedTokenizer tokenizer, Accelerator accelerator, HubEmbedding how) : IEncoder
    {
        private readonly FeatureExtractionPipeline _pipeline = new(session, accelerator, how.MaxTokens, how.Dimension);
        private readonly SemaphoreSlim _one = new(1, 1); // the pipeline keeps its buffers between runs
        private MemoryBuffer1D<float, Stride1D.Dense>? _made;

        public long DeviceBytes => session.DeviceBytes;

        public static async Task<OnnxEncoder> LoadAsync(IModelSource source, Accelerator accelerator, HubModelOption model, string tokenizerFile, HubEmbedding how, CancellationToken ct)
        {
            LoadedTokenizer tokenizer;
            await using (var file = await source.OpenAsync(model.Repo, tokenizerFile, ct).ConfigureAwait(false))
            using (var reader = new StreamReader(file))
                tokenizer = TokenizerLoader.FromTokenizerJson(await reader.ReadToEndAsync(ct).ConfigureAwait(false));
            await using var weights = await source.OpenAsync(model.Repo, model.File, ct).ConfigureAwait(false);
            int[] shape = [1, how.MaxTokens];
            var session = await InferenceSession.CreateFromOnnxStreamAsync(accelerator, weights, inputShapes: new Dictionary<string, int[]>
            {
                ["input_ids"] = shape, ["attention_mask"] = shape, ["token_type_ids"] = shape, // all three: an input without a shape is a buffer nobody writes
            }, ct: ct).ConfigureAwait(false);
            return new(session, tokenizer, accelerator, how);
        }

        public async Task<(List<float[]> Vectors, int Tokens)> EmbedAsync(IReadOnlyList<string> texts, bool truncate, CancellationToken ct)
        {
            var read = texts.Select(Read).ToList();
            if (!truncate && read.Find(r => r.Length > how.MaxTokens) is { } tooLong) throw new AiPromptTooLongException(tooLong.Length, how.MaxTokens);
            for (int i = 0; i < read.Count; i++)
                if (read[i].Length > how.MaxTokens) read[i] = [.. read[i][..(how.MaxTokens - 1)], read[i][^1]]; // the end mark stays
            var vectors = new List<float[]>(read.Count);
            await _one.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                foreach (var some in read.Chunk(AtOnce))
                {
                    ct.ThrowIfCancellationRequested();
                    long numbers = (long)some.Length * how.Dimension;
                    if (_made == null || _made.Length < numbers) { _made?.Dispose(); _made = null; _made = accelerator.Allocate1D<float>(numbers); }
                    var view = _made.View.SubView(0, numbers);
                    await _pipeline.EmbedBatchAsync(some, view).ConfigureAwait(false);
                    vectors.AddRange((await view.CopyToHostAsync<float, Stride1D.Dense>().ConfigureAwait(false)).Chunk(how.Dimension));
                }
            }
            finally { _one.Release(); }
            return (vectors, read.Sum(r => r.Length));
        }

        /// <summary>The text as the model was trained to see it: between a start mark ([CLS]) and an end mark ([SEP]).</summary>
        private int[] Read(string text) => [tokenizer.BosTokenId >= 0 ? tokenizer.BosTokenId : 101, .. tokenizer.Encode(text), tokenizer.EosTokenId >= 0 ? tokenizer.EosTokenId : 102];

        public void Dispose()
        {
            _made?.Dispose();
            _pipeline.Dispose(); // and the session with it
        }
    }
}
