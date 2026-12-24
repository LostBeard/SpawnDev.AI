using ILGPU.Runtime;
using SpawnDev.ILGPU.ML;
using SpawnDev.ILGPU.ML.Hub;
using SpawnDev.ILGPU.ML.Pipelines;
using Float32Array = SpawnDev.SpawnJS.JSObjects.Float32Array;

namespace SpawnDev.AI.Server;

/// <summary>The result of transcribing one utterance.</summary>
/// <param name="Text">The transcript.</param>
/// <param name="Model">Which speech model produced it.</param>
/// <param name="InferenceMs">Wall time for encode + decode, excluding model load.</param>
public sealed record AiTranscription(string Text, string Model, double InferenceMs)
{
    /// <summary>Where the time went, or null if the executor did not report.</summary>
    /// <remarks>
    /// ⚠️ Carried back to the CALLER on purpose. The engine runs in a shared worker, whose console is not
    /// the page console - so a `Console.WriteLine` split here is invisible to the window, to a Playwright
    /// gate, and to anyone with DevTools open on the page. A number nobody can read does not count as
    /// instrumentation.
    /// </remarks>
    public AiInferenceSplit? Split { get; init; }

    /// <summary>The language the model was told to expect, as a short code ("en"). Null when it finds out by itself (Parakeet).</summary>
    public string? Language { get; init; }
}

/// <summary>Executor-internal attribution for one logical inference (which may be many graph runs).</summary>
/// <param name="GraphRuns">How many <c>RunAsync</c> calls the operation took.</param>
/// <param name="ExecutorMs">Summed executor-internal wall time.</param>
/// <param name="ReadbackCount">Mid-graph GPU-to-host readbacks (each a round trip).</param>
/// <param name="ReadbackMs">Wall time in those readbacks.</param>
/// <param name="DrainCount">Command-buffer sync drains.</param>
/// <param name="DrainMs">Wall time in those drains.</param>
/// <param name="OutsideExecutorMs">Total minus executor time: mel, tokenizer, host glue.</param>
/// <param name="MelMs">
/// Log-mel preprocess wall time (<c>WhisperMelPreprocessor</c> on GPU for the 16 kHz path). ⚠️ Broken out
/// of <paramref name="OutsideExecutorMs"/> because it is a FIXED per-call cost: the audio is padded to a
/// flat 30 s before the STFT runs, so a four-word turn pays exactly what a full half-minute does. That is
/// precisely why endpointing shortened the recording without shortening the transcription.
/// </param>
public sealed record AiInferenceSplit(int GraphRuns, double ExecutorMs, int ReadbackCount, double ReadbackMs,
    int DrainCount, double DrainMs, double OutsideExecutorMs, double MelMs)
{
    /// <summary>Executor time that is neither readback nor drain: dispatch, CPU work, allocation.</summary>
    public double ResidualMs => ExecutorMs - ReadbackMs - DrainMs;

    /// <summary>WHY the encoder's dispatch-plan capture is or is not live.</summary>
    /// <remarks>
    /// ⚠️ The residual above is exactly what a recorded plan removes, so a reading of it is uninterpretable
    /// without knowing whether a plan was replaying. MEASURED 2026-09-03: transcription did not move after
    /// the encoder capture was wired in, and with no status there was no way to tell "capture engaged and
    /// did not help" from "capture never engaged" - which call for opposite work.
    /// </remarks>
    public string EncoderCaptureStatus { get; init; } = "";

    /// <summary>Encoder / prefill / decode-steps split, in ms, plus the step count.</summary>
    /// <remarks>
    /// ⚠️ The encoder is ONE fixed-shape run and is capturable; each decode step grows its past-K/V by a
    /// position, so no recorded plan is valid twice. They are different problems, so an executor total
    /// across all runs cannot say which to work on next.
    /// </remarks>
    public double EncoderMs { get; init; }
    public double PrefillMs { get; init; }
    public double DecodeStepsMs { get; init; }
    public int DecodeSteps { get; init; }
    public int EncoderNodeCount { get; init; }
    public int DecoderNodeCount { get; init; }
    public double DecodeSetupMs { get; init; }
    public double DecodeGraphMs { get; init; }
    public double DecodeArgmaxMs { get; init; }
}

/// <summary>
/// Speech-to-text for the AI server: Whisper on the same accelerator the chat and image engines use.
/// </summary>
/// <remarks>
/// Follows <see cref="AiImageEngine"/>'s shape deliberately - one resident model, a load gate, and an
/// <see cref="EvictOtherKind"/> hook - because the GPU is shared and per-kind residency is a hard rule in
/// this repo.
/// <para>
/// ⚠️ Two things this does differently from the working reference implementation in
/// <c>SpawnDev.ILGPU.ML.Demo/Pages/WhisperPage.razor</c>, and both matter:
/// </para>
/// <list type="number">
/// <item><description>It loads through a LAZY-HASH torrent (<see cref="OpenModelStreamAsync"/>), not
/// <c>hub.LoadAsync</c>. That reference pulls each ONNX file into a <c>byte[]</c> - in the browser, onto the
/// single-threaded WASM heap - and re-fetches it on every reload. Lazy-hash exists so anything reachable by
/// URL is streamable WITH RANDOM ACCESS, cached to OPFS, restored on reload with zero re-download, and
/// seeded to peers.</description></item>
/// <item><description>It decodes with a KV cache. Without one every decode step re-feeds the WHOLE token
/// sequence and recomputes every previous position's K/V - quadratic, and it materialises full-sequence logits
/// (~13 MB) per step. MEASURED by the ML repo at ~3.5x in the browser (84.3s -> 22.9s). The cache comes from
/// the MERGED decoder (<c>decoder_model_merged.onnx</c>, ML 5.8.53+) when the repo has one: one file, one copy
/// of the weights, where the two-file pair (<c>decoder_model</c> + <c>decoder_with_past_model</c>) downloads
/// and keeps the same ~113 MB of weights twice (whisper-tiny). ML MEASURED it bitwise identical to the pair at
/// the same step time. A repo without the merged file falls back to the pair.</description></item>
/// </list>
/// </remarks>
public sealed class AiSpeechEngine : IDisposable
{
    /// <summary>What this engine loads by itself, for a host that asks before a download, or shows and deletes models: with a <see cref="HubModelProvider"/> that knows it, one pull brings all of its files.</summary>
    public static readonly HubModelOption WhisperTiny = new("whisper-tiny", ModelHub.KnownModels.WhisperTiny, "onnx/decoder_model_merged.onnx", 153_939_285, "Writes down what is said.")
    {
        Hears = true, MoreFiles = ["tokenizer.json", "onnx/encoder_model.onnx"],
    };

    private readonly IModelSource _source;
    private readonly HttpClient _http;
    private readonly Accelerator _accelerator;
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>Serialises INFERENCE on the pipeline, which <see cref="_gate"/> (a LOAD gate) does not.</summary>
    /// <remarks>
    /// ⚠️ Same exposure as <c>AiVoiceEngine._inferGate</c>, and it arrived the same way: warming this model
    /// in the background while the conversation runs lets the warm forward pass and a real transcription
    /// execute CONCURRENTLY on one pipeline. <c>_gate</c> is released as soon as the model is resident, so
    /// it has never covered inference - once loaded, <see cref="EnsureLoadedAsync"/> returns without
    /// acquiring anything. A <c>SpeechRecognitionPipeline</c> owns device buffers and a KV cache; two
    /// overlapping calls are unsound, not just slow.
    /// </remarks>
    private readonly SemaphoreSlim _inferGate = new(1, 1);

    private SpeechRecognitionPipeline? _pipeline;
    private ParakeetTdtPipeline? _parakeet;
    private InferenceSession? _encoder;
    private InferenceSession? _decoder;
    private InferenceSession? _decoderWithPast;
    private InferenceSession? _pre;
    private string? _residentModel;

    /// <summary>New instance.</summary>
    /// <param name="source">Model delivery - plain HTTP through the hub, cached in OPFS.</param>
    /// <param name="http">Shared HTTP client (unused by the HTTP OPFS path; kept for host symmetry).</param>
    /// <param name="accelerator">The shared accelerator.</param>
    public AiSpeechEngine(IModelSource source, HttpClient http, Accelerator accelerator)
    {
        _source = source;
        _http = http;
        _accelerator = accelerator;
    }

    /// <summary>HuggingFace repo of the speech model. Whisper tiny is the interactive-speed default.</summary>
    public string ModelRepo { get; set; } = ModelHub.KnownModels.WhisperTiny;

    /// <summary>
    /// The language Whisper is told to expect when a call names none, as a short code ("en", "de", ...). It does not find out by itself: with the wrong one it
    /// writes nonsense or a translation. Parakeet needs none.
    /// </summary>
    public string Language { get; set; } = "en";

    /// <summary>Friendly name reported back to callers.</summary>
    public string ModelName { get; set; } = "whisper-tiny";

    /// <summary>
    /// Which family of speech model <see cref="ModelRepo"/> is. Detected from the repo name unless set: a repo with
    /// "parakeet" in it is a Parakeet TDT export (files at the repo root: <c>nemo128.onnx</c>, <c>encoder-model.onnx</c>
    /// with its <c>.onnx.data</c>, <c>decoder_joint-model.onnx</c>, <c>vocab.txt</c>), anything else is Whisper.
    /// </summary>
    /// <remarks>
    /// MEASURED on LibriSpeech test-clean (60 utterances, RTX 4070, idle): Parakeet TDT 0.6B v3 3.75% WER at 168 ms median,
    /// Whisper tiny 11.53% at 177 ms, base.en 7.51% at 260 ms, small.en 7.51% at 633 ms. Parakeet also prints punctuation
    /// and capitals, and does not pad to 30 s: a short turn costs a short time.
    /// </remarks>
    public SpeechModelFamily? Family { get; set; }

    /// <summary>The family in use: <see cref="Family"/>, or detected from <see cref="ModelRepo"/>.</summary>
    public SpeechModelFamily EffectiveFamily => Family
        ?? (ModelRepo.Contains("parakeet", StringComparison.OrdinalIgnoreCase) ? SpeechModelFamily.ParakeetTdt : SpeechModelFamily.Whisper);

    /// <summary>
    /// Keep a Parakeet encoder's weights as fp16 on the device (compute stays fp32). MEASURED (RTX 4070, 60 LibriSpeech utterances): the same
    /// 3.75% WER, 2,012 MiB loaded instead of 3,012 MiB, 197 ms instead of 163 ms median (the low-precision linear decodes its weights on load).
    /// Honoured for external-data models only from SpawnDev.ILGPU.ML 5.3.9-local.2; before that the setting changed nothing.
    /// Off by default until its accuracy has been measured against fp32 on the same audio.
    /// </summary>
    public bool HalfWeights { get; set; }

    /// <summary>
    /// Device memory a host has to make room for before this engine loads. Measured: whisper-tiny holds 485 MB when loaded and 490 at most (GeForce 940MX on CUDA and HD Graphics 620 on
    /// OpenCL, 12 s of speech), Parakeet TDT 0.6B 3,012 MiB, or 2,012 with <see cref="HalfWeights"/>. A larger Whisper takes more than this says.
    /// </summary>
    public long NeededBytes => EffectiveFamily == SpeechModelFamily.ParakeetTdt ? (HalfWeights ? 2_012L : 3_012L) << 20 : 500_000_000;

    /// <summary>Reports load progress as (stage, percent).</summary>
    public Action<string, int>? OnLoadProgress { get; set; }

    /// <summary>
    /// Called before this engine takes GPU memory, so the host can evict the resident model of another
    /// kind. Per-kind residency is a hard rule here - chat, image and speech must not silently coexist.
    /// </summary>
    public Func<Task>? EvictOtherKind { get; set; }

    /// <summary>Whether a speech model is currently resident.</summary>
    public bool IsLoaded => _pipeline != null || _parakeet != null;

    /// <summary>Whether the loaded pipeline uses the O(n) with-past decode path.</summary>
    public bool UsesKVCache => _pipeline?.UsesKVCache ?? false;

    /// <summary>True when the loaded Whisper decoder is the MERGED export (one file serving prefill and cached steps).</summary>
    public bool UsesMergedDecoder => _pipeline?.UsesMergedDecoder ?? false;

    /// <summary>
    /// Load <c>decoder_model_merged.onnx</c> when the repo has it (default true). False forces the two-file pair: for A/B checks
    /// only (the speech-merged-test gate compares the two). Takes effect at the next load.
    /// </summary>
    public bool PreferMergedDecoder { get; set; } = true;

    /// <summary>
    /// Transcribe PCM samples. Loads the model on first use.
    /// </summary>
    /// <param name="samples">Mono PCM in [-1, 1].</param>
    /// <param name="sampleRate">Sample rate of <paramref name="samples"/>; resampled to 16 kHz internally.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="language">What is spoken, as a short code. Null: <see cref="Language"/>.</param>
    /// <returns>The transcript. Whisper hears 30 s at a time, so longer audio is cut in pauses and put together again.</returns>
    /// <remarks>
    /// ⚠️ IN A BROWSER, prefer <see cref="TranscribeAsync(Float32Array, int, CancellationToken)"/> when
    /// samples arrive as a transferable typed array — that path uploads JS→GPU with no managed-heap
    /// crossing for the waveform (at 16 kHz).
    /// </remarks>
    public Task<AiTranscription> TranscribeAsync(float[] samples, int sampleRate,
        CancellationToken ct = default, string? language = null)
    {
        ArgumentNullException.ThrowIfNull(samples);
        if (samples.Length == 0)
            throw new ArgumentException("no audio samples supplied", nameof(samples));
        if (sampleRate <= 0)
            throw new ArgumentOutOfRangeException(nameof(sampleRate), sampleRate, "sample rate must be positive");

        return TranscribeCoreAsync(sampleRate, samples.Length,
            () => _parakeet != null ? _parakeet.TranscribeAsync(samples, sampleRate)
                : InWindowsAsync(samples.Length, sampleRate, (start, count) => samples[start..(start + count)],
                    (start, count) => _pipeline!.TranscribeAsync(count == samples.Length ? samples : samples[start..(start + count)], sampleRate), ct), language, ct);
    }

    /// <summary>
    /// Browser path: PCM as a JS <see cref="Float32Array"/> — uploaded to the device, mel stays on-GPU.
    /// </summary>
    /// <remarks>
    /// No managed-heap crossing for the waveform at 16 kHz (<see cref="SpeechRecognitionPipeline.TranscribeAsync(Float32Array, int)"/>).
    /// Prefer this over JSON-encoding the utterance on the wire, and over converting to <c>float[]</c> first.
    /// </remarks>
    public Task<AiTranscription> TranscribeAsync(Float32Array samples, int sampleRate,
        CancellationToken ct = default, string? language = null)
    {
        ArgumentNullException.ThrowIfNull(samples);
        if (samples.Length == 0)
            throw new ArgumentException("no audio samples supplied", nameof(samples));
        if (sampleRate <= 0)
            throw new ArgumentOutOfRangeException(nameof(sampleRate), sampleRate, "sample rate must be positive");

        var length = (int)samples.Length;
        return TranscribeCoreAsync(sampleRate, length,
            () => _parakeet != null ? _parakeet.TranscribeAsync(samples, sampleRate)
                : InWindowsAsync(length, sampleRate, (start, count) => { using var few = samples.Slice(start, start + count); return few.ToArray(); }, async (start, count) =>
                {
                    if (count == length) return await _pipeline!.TranscribeAsync(samples, sampleRate).ConfigureAwait(false);
                    using var window = samples.Slice(start, start + count);
                    return await _pipeline!.TranscribeAsync(window, sampleRate).ConfigureAwait(false);
                }, ct), language, ct);
    }

    /// <summary>What Whisper hears at a time. Its preprocessing pads shorter audio to this, and DROPS what comes after it without a word.</summary>
    private const int WindowSeconds = 30;

    /// <summary>
    /// Where to cut audio that is longer than one window: in the quietest quarter of a second of the window's last ten seconds, most often a pause between words.
    /// </summary>
    /// <param name="read">Copies (start, count) samples. It is asked for 10 ms out of every 50, so that a waveform that lives in JS stays there.</param>
    internal static List<(int Start, int Count)> Windows(int length, int sampleRate, Func<int, int, float[]> read)
    {
        const int Together = 5; // 10 ms may be quiet in the middle of a word, a quarter of a second hardly ever is
        int window = WindowSeconds * sampleRate, probe = Math.Max(1, sampleRate / 100), step = probe * 5;
        var windows = new List<(int, int)>();
        var start = 0;
        while (length - start > window)
        {
            // At least a second is left for the last window: a model makes words up when it gets next to nothing.
            var (from, to) = (start + window - 10 * sampleRate, Math.Min(start + window, length - sampleRate));
            var loud = new List<double>();
            for (var at = from; at + probe <= to; at += step) loud.Add(read(at, probe).Sum(s => (double)s * s));
            var (best, quietest) = (0, double.MaxValue);
            for (var i = 0; i + Together <= loud.Count; i++)
                if (loud.Skip(i).Take(Together).Sum() is var sum && sum <= quietest) (best, quietest) = (i, sum); // of equal ones the last, for as few windows as possible
            var cut = from + (best * step) + (Together * step / 2);
            windows.Add((start, cut - start));
            start = cut;
        }
        windows.Add((start, length - start));
        return windows;
    }

    private static async Task<SpawnDev.ILGPU.ML.Preprocessing.TranscriptionResult> InWindowsAsync(int length, int sampleRate, Func<int, int, float[]> read,
        Func<int, int, Task<SpawnDev.ILGPU.ML.Preprocessing.TranscriptionResult>> transcribe, CancellationToken ct)
    {
        var windows = Windows(length, sampleRate, read);
        if (windows.Count == 1) return await transcribe(0, length).ConfigureAwait(false);
        var heard = new List<SpawnDev.ILGPU.ML.Preprocessing.TranscriptionResult>();
        foreach (var (start, count) in windows)
        {
            ct.ThrowIfCancellationRequested();
            heard.Add(await transcribe(start, count).ConfigureAwait(false));
        }
        return new()
        {
            Text = string.Join(' ', heard.Select(h => h.Text?.Trim()).Where(t => t is { Length: > 0 })),
            Language = heard[0].Language, EncoderCaptureStatus = heard[^1].EncoderCaptureStatus,
            EncoderNodeCount = heard[^1].EncoderNodeCount, DecoderNodeCount = heard[^1].DecoderNodeCount,
            InferenceTimeMs = heard.Sum(h => h.InferenceTimeMs), MelTimeMs = heard.Sum(h => h.MelTimeMs), EncoderMs = heard.Sum(h => h.EncoderMs), PrefillMs = heard.Sum(h => h.PrefillMs),
            DecodeStepsMs = heard.Sum(h => h.DecodeStepsMs), DecodeSteps = heard.Sum(h => h.DecodeSteps), DecodeSetupMs = heard.Sum(h => h.DecodeSetupMs),
            DecodeGraphMs = heard.Sum(h => h.DecodeGraphMs), DecodeArgmaxMs = heard.Sum(h => h.DecodeArgmaxMs),
        };
    }

    private async Task<AiTranscription> TranscribeCoreAsync(
        int sampleRate,
        int sampleCount,
        Func<Task<SpawnDev.ILGPU.ML.Preprocessing.TranscriptionResult>> runPipeline,
        string? language,
        CancellationToken ct)
    {
        // ⚠️ CUMULATIVE, not LastRun*. A transcription is ONE encoder pass plus N decoder steps, and every
        // LastRun* field is overwritten by the next RunAsync - so reading them afterwards reports the final
        // decode step and makes a 13-second transcription look like a 40 ms one. That is a measurement that
        // invites the wrong conclusion, which is worse than having none.
        // One inference at a time - see _inferGate. The cumulative counters are static and per-process, so
        // this gate is ALSO what makes them meaningful: two overlapping runs would interleave their
        // readback and drain totals into one meaningless sum.
        while (true)
        {
            await EnsureLoadedAsync(ct).ConfigureAwait(false);
            await _inferGate.WaitAsync(ct).ConfigureAwait(false);
            if (IsLoaded) break;
            _inferGate.Release(); // it was dropped for another model just now: load it again
        }
        double inferenceMs;
        SpawnDev.ILGPU.ML.Preprocessing.TranscriptionResult result;
        try
        {
            SpawnDev.ILGPU.ML.Graph.GraphExecutor.CumulativeReset();
            var started = DateTime.UtcNow;
            if (_pipeline != null) _pipeline.Language = string.IsNullOrWhiteSpace(language) ? Language : language; // inside the gate: the pipeline is shared
            result = await runPipeline().ConfigureAwait(false);
            inferenceMs = (DateTime.UtcNow - started).TotalMilliseconds;
        }
        finally { _inferGate.Release(); }

        // ── Where did the time go? ──
        // Whisper pads its input to a FIXED 30 s (AudioPipelines: PadOrTrim to WhisperSampleRate * 30), so
        // the encoder cost does not shrink when the utterance does - endpointing cannot make this number
        // smaller and only this split says what would. MEASURED in the browser demo: 46.9 s for a 30 s
        // buffer, 38.8 s for a 3.7 s one, then 13.6 s once a warm forward pass had compiled the kernels.
        // The residual (total minus readback minus drain) is dispatch + CPU + allocation.
        AiInferenceSplit? split = null;
        try
        {
            var runs = SpawnDev.ILGPU.ML.Graph.GraphExecutor.CumulativeRunCount;
            var execMs = SpawnDev.ILGPU.ML.Graph.GraphExecutor.CumulativeTotalMs;
            var rbMs = SpawnDev.ILGPU.ML.Graph.GraphExecutor.CumulativeReadbackMs;
            var rbN = SpawnDev.ILGPU.ML.Graph.GraphExecutor.CumulativeReadbackCount;
            var drainMs = SpawnDev.ILGPU.ML.Graph.GraphExecutor.CumulativeSyncDrainMs;
            var drainN = SpawnDev.ILGPU.ML.Graph.GraphExecutor.CumulativeSyncDrainCount;
            split = new AiInferenceSplit(runs, execMs, rbN, rbMs, drainN, drainMs, inferenceMs - execMs, result.MelTimeMs)
                {
                    EncoderCaptureStatus = result.EncoderCaptureStatus,
                    EncoderMs = result.EncoderMs,
                    PrefillMs = result.PrefillMs,
                    DecodeStepsMs = result.DecodeStepsMs,
                    DecodeSteps = result.DecodeSteps,
                    EncoderNodeCount = result.EncoderNodeCount,
                    DecoderNodeCount = result.DecoderNodeCount,
                    DecodeSetupMs = result.DecodeSetupMs,
                    DecodeGraphMs = result.DecodeGraphMs,
                    DecodeArgmaxMs = result.DecodeArgmaxMs,
                };

            var seconds = sampleCount / (double)sampleRate;
            Console.WriteLine($"[AiSpeechEngine] {seconds:F2}s of audio in {inferenceMs:F0}ms "
                + $"({(seconds > 0 ? inferenceMs / 1000.0 / seconds : 0):F1}x realtime) | "
                + $"{runs} graph runs, executor {execMs:F0}ms | "
                + $"readbacks {rbN} ({rbMs:F0}ms) | drains {drainN} ({drainMs:F0}ms) | "
                + $"residual {split.ResidualMs:F0}ms (dispatch+CPU+alloc) | "
                + $"outside the executor {split.OutsideExecutorMs:F0}ms, of which GPU mel "
                + $"{split.MelMs:F0}ms (FIXED - audio padded to 30s before the STFT, so this costs "
                + "the same for four words as for half a minute)");
        }
        catch { /* a diagnostic must never fail a request */ }

        return new AiTranscription(result.Text ?? "", ModelName, inferenceMs) { Split = split, Language = result.Language };
    }

    /// <summary>
    /// Load the model AND run one forward pass, so the first real request does not pay for either.
    /// </summary>
    /// <remarks>
    /// <para>
    /// ⚠️ Loading the bytes is not being ready. Every kernel in this graph is compiled on its FIRST
    /// execution, not at load, so a "warm" that only downloads weights leaves the whole compile inside the
    /// first transcription - where the user is sitting waiting for it. MEASURED in the demo: 38.8 s to
    /// transcribe a 3.7 s utterance, against 46.9 s for a 30 s one. Whisper pads its input to a fixed 30 s
    /// (AudioPipelines: PadOrTrim to WhisperSampleRate * 30), so shortening the recording could not have
    /// accounted for that gap and the per-utterance cost is very nearly constant - which is exactly the
    /// shape of a one-off compile plus a fixed-size graph.
    /// </para>
    /// <para>
    /// One second of silence is enough: the encoder always sees the same padded 30 s tensor, so every
    /// encoder kernel compiles regardless, and Whisper answers silence in a handful of decode steps.
    /// </para>
    /// <para>
    /// ⚠️ The warm pass is TIMED and logged. If the first real transcription is still slow afterwards then
    /// the cost is the graph itself rather than compilation, and that is a different problem needing
    /// per-node attribution - not more warming. Printing the number is what makes those two separable
    /// instead of a guess.
    /// </para>
    /// </remarks>
    public async Task EnsureReadyAsync(CancellationToken ct = default)
    {
        await EnsureLoadedAsync(ct).ConfigureAwait(false);
        if (_warmed) return;
        _warmed = true;

        var clock = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            // Under _inferGate, so a real transcription arriving mid-warm WAITS instead of racing it.
            await _inferGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                // Silence: enough to compile every kernel. Parakeet sizes its encoder to the audio, so each NEW length
                // still costs a shape recompile (a millisecond or so), not a kernel compile.
                if (_parakeet != null) await _parakeet.TranscribeAsync(new float[16000], 16000).ConfigureAwait(false);
                else await _pipeline!.TranscribeAsync(new float[16000], 16000).ConfigureAwait(false);
            }
            finally { _inferGate.Release(); }
            Console.WriteLine($"[AiSpeechEngine] warm forward pass: {clock.Elapsed.TotalSeconds:F1}s "
                            + "(kernel compilation; a real transcription after this should be much faster - "
                            + "if it is not, the cost is the graph, not the compile)");
        }
        catch (Exception ex)
        {
            // Never fatal: warming is an optimisation and the lazy path still works.
            Console.WriteLine($"[AiSpeechEngine] warm pass failed ({ex.GetType().Name}: {ex.Message}); "
                            + "the first real transcription will pay for compilation instead.");
        }
    }

    private bool _warmed;

    private async Task EnsureLoadedAsync(CancellationToken ct)
    {
        if (IsLoaded && _residentModel == ModelRepo) return;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (IsLoaded && _residentModel == ModelRepo) return;
            if (EvictOtherKind != null) await EvictOtherKind().ConfigureAwait(false);
            DisposeSessions();

            if (EffectiveFamily == SpeechModelFamily.ParakeetTdt)
            {
                await LoadParakeetAsync(ct).ConfigureAwait(false);
                return;
            }

            OnLoadProgress?.Invoke("encoder", 10);
            _encoder = await LoadSessionAsync("onnx/encoder_model.onnx", ct).ConfigureAwait(false);

            // The merged decoder first: one download of the decoder weights instead of two (see the remarks).
            OnLoadProgress?.Invoke("decoder", 45);
            _decoder = PreferMergedDecoder ? await TryLoadSessionAsync("onnx/decoder_model_merged.onnx", ct).ConfigureAwait(false) : null;
            if (_decoder == null)
            {
                _decoder = await LoadSessionAsync("onnx/decoder_model.onnx", ct).ConfigureAwait(false);

                // Optional: absence costs speed, not correctness, so a repo without it still works.
                OnLoadProgress?.Invoke("decoder-with-past", 70);
                _decoderWithPast = await TryLoadSessionAsync("onnx/decoder_with_past_model.onnx", ct).ConfigureAwait(false);
                if (_decoderWithPast == null)
                    Console.WriteLine("[AiSpeechEngine] no merged or with-past decoder; decode will be quadratic. "
                                    + "This costs speed, not correctness.");
            }

            OnLoadProgress?.Invoke("tokenizer", 90);
            var tokenizerJson = await LoadTextAsync("tokenizer.json", ct).ConfigureAwait(false);

            var pipeline = new SpeechRecognitionPipeline(_encoder!, _decoder!, _accelerator, _decoderWithPast);
            pipeline.LoadTokenizer(tokenizerJson);
            _pipeline = pipeline;
            _residentModel = ModelRepo;

            OnLoadProgress?.Invoke("ready", 100);
            Console.WriteLine($"[AiSpeechEngine] {ModelName} ready on {_accelerator.AcceleratorType} "
                            + $"(kvcache: {(pipeline.UsesMergedDecoder ? "on, merged decoder" : pipeline.UsesKVCache ? "on, with-past decoder" : "off")})");
        }
        finally
        {
            // The end-of-load marker. Without it a load that THROWS leaves its last stage standing, and a
            // progress UI shows a frozen "decoder 45%" over a request that already failed - worse than the
            // silence the progress channel replaced.
            OnLoadProgress?.Invoke("idle", 100);
            _gate.Release();
        }
    }

    /// <summary>
    /// Loads a Parakeet TDT export: the log-mel preprocessor, the FastConformer encoder (graph + external weights) and the
    /// transducer's prediction/joint network, then the vocabulary.
    /// </summary>
    private async Task LoadParakeetAsync(CancellationToken ct)
    {
        OnLoadProgress?.Invoke("preprocessor", 5);
        _pre = await LoadSessionAsync("nemo128.onnx", ct).ConfigureAwait(false);

        OnLoadProgress?.Invoke("encoder", 15);
        // The encoder's weights live beside the graph in encoder-model.onnx.data (2.4 GB fp32): a SEEKABLE second stream.
        await using (var graph = await OpenModelStreamAsync("encoder-model.onnx", ct).ConfigureAwait(false))
        await using (var weights = await OpenModelStreamAsync("encoder-model.onnx.data", ct).ConfigureAwait(false))
            _encoder = await InferenceSession.CreateFromOnnxStreamAsync(_accelerator, graph, externalDataStream: weights, ct: ct,
                weightStorage: HalfWeights ? WeightStorage.Half : WeightStorage.Source).ConfigureAwait(false);

        OnLoadProgress?.Invoke("decoder", 85);
        _decoder = await LoadSessionAsync("decoder_joint-model.onnx", ct).ConfigureAwait(false);

        OnLoadProgress?.Invoke("vocabulary", 95);
        var vocabulary = ParakeetTdtPipeline.ParseVocabulary(await LoadTextAsync("vocab.txt", ct).ConfigureAwait(false));

        _parakeet = new ParakeetTdtPipeline(_pre!, _encoder!, _decoder!, _accelerator, vocabulary);
        _residentModel = ModelRepo;
        OnLoadProgress?.Invoke("ready", 100);
        Console.WriteLine($"[AiSpeechEngine] {ModelName} (Parakeet TDT, {(HalfWeights ? "fp16" : "fp32")} weights) ready on {_accelerator.AcceleratorType}");
    }

    /// <summary>
    /// Open a repo file as a SEEKABLE stream and build a session from it.
    /// </summary>
    /// <summary>
    /// Loads an OPTIONAL repo file: null when it cannot be loaded (a repo without it), with the reason logged. Cancellation
    /// still throws. Callers fall back to another file, so a missing optional file never fails the load.
    /// </summary>
    private async Task<InferenceSession?> TryLoadSessionAsync(string filename, CancellationToken ct)
    {
        try
        {
            return await LoadSessionAsync(filename, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Console.WriteLine($"[AiSpeechEngine] {filename} not loaded ({ex.GetType().Name}: {ex.Message})");
            return null;
        }
    }

    private async Task<InferenceSession> LoadSessionAsync(string filename, CancellationToken ct)
    {
        var stream = await OpenModelStreamAsync(filename, ct).ConfigureAwait(false);
        await using (stream)
            return await InferenceSession.CreateFromOnnxStreamAsync(_accelerator, stream, ct: ct)
                .ConfigureAwait(false);
    }

    /// <summary>
    /// Open a repo file as a seekable stream via the hub.
    /// </summary>
    /// <remarks>
    /// Plain HTTP into OPFS through <see cref="IModelSource"/>. Seekable is a hard requirement:
    /// <c>CreateFromOnnxStreamAsync</c> seeks to each weight.
    /// </remarks>
    /// <param name="filename">Path within the repo, e.g. <c>onnx/encoder_model.onnx</c>.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A seekable stream over the model file.</returns>
    private async Task<Stream> OpenModelStreamAsync(string filename, CancellationToken ct)
    {
        // Plain HTTP into OPFS. Seekable, resumable, cached across reloads.
        var stream = await _source.OpenAsync(ModelRepo, filename, ct).ConfigureAwait(false);
        if (stream.Length <= 0)
            throw new Exception($"hub returned a zero-length stream for {ModelRepo}/{filename}");
        return stream;
    }

    /// <summary>
    /// Fetch a small text file (the tokenizer) from the same hub path.
    /// </summary>
    /// <remarks>
    /// Read fully into a string on purpose: a tokenizer is a few hundred KB of JSON, and the
    /// "bulk bytes stay out of the managed heap" rule is about model WEIGHTS. Going through the hub keeps
    /// one delivery path rather than two.
    /// </remarks>
    private async Task<string> LoadTextAsync(string filename, CancellationToken ct)
    {
        var stream = await OpenModelStreamAsync(filename, ct).ConfigureAwait(false);
        await using (stream)
        using (var reader = new StreamReader(stream))
            return await reader.ReadToEndAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Release the resident speech model, once it has finished what it is hearing. One that is just being loaded stays: somebody waits for it.</summary>
    public async Task EvictAsync()
    {
        await _inferGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!await _gate.WaitAsync(0).ConfigureAwait(false)) return; // never wait for a load here: it may be waiting for the room this eviction is to make
            try { DisposeSessions(); }
            finally { _gate.Release(); }
        }
        finally { _inferGate.Release(); }
    }

    private void DisposeSessions()
    {
        _pipeline?.Dispose();
        _pipeline = null;
        _parakeet?.Dispose();    // owns its three sessions
        _parakeet = null;
        _pre = null;
        _encoder?.Dispose(); _encoder = null;
        _decoder?.Dispose(); _decoder = null;
        _decoderWithPast?.Dispose(); _decoderWithPast = null;
        _residentModel = null;
    }

    /// <summary>Disposes the resident sessions. Never disposes the accelerator - the app owns it.</summary>
    public void Dispose()
    {
        DisposeSessions();
        _gate.Dispose();
    }
}

/// <summary>The kind of speech-to-text model <see cref="AiSpeechEngine"/> runs.</summary>
public enum SpeechModelFamily
{
    /// <summary>OpenAI Whisper (encoder + autoregressive decoder, 30 s window).</summary>
    Whisper,
    /// <summary>NVIDIA Parakeet TDT (FastConformer encoder + token-and-duration transducer).</summary>
    ParakeetTdt,
}
