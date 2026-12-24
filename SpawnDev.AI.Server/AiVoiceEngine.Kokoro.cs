using ILGPU.Runtime;
using SpawnDev.ILGPU.ML.Pipelines;

namespace SpawnDev.AI.Server;

/// <summary>
/// The BUILT-IN voices: Kokoro-82M, which speaks a named voice instead of cloning one.
/// </summary>
/// <remarks>
/// <para>
/// 🔴 WHY THERE ARE TWO VOICE MODELS. ZipVoice CLONES - it is the only thing here that can speak in a
/// voice the user recorded - and it is <b>3.6x SLOWER than realtime</b> (MEASURED: 73.0 s of compute for
/// 20.4 s of audio; its flow decoder is 8,621 nodes and runs four times per utterance). That is the pause
/// between spoken chunks, and no amount of chunking or pipelining can close a gap that is the renderer.
/// Kokoro renders the same sentence <b>faster than realtime in a browser</b> (MEASURED on WebGPU, real
/// RTX 4070: 1.84 s for 2.27 s of audio, RTF 0.81x) because it is 1,885 nodes in ONE pass.
/// </para>
/// <para>
/// So: Kokoro is the default and handles every ordinary reply; ZipVoice stays for the opt-in case of
/// speaking in a voice somebody actually recorded. They are alternatives, not a fallback chain - a
/// built-in voice never silently becomes a clone, and a clone never silently becomes a built-in.
/// </para>
/// <para>
/// ⚠️ They COEXIST rather than evicting each other: dropping one to load the other makes a user who
/// switches voices pay a full model load per switch, and ZipVoice only loads at all if a cloned voice is
/// picked, which most sessions never do. The pair is registered with the model residency as one "voice" kind
/// sized for BOTH (see ServerHost/Program.cs) - so the budget still sees what is actually held.
/// </para>
/// </remarks>
public sealed partial class AiVoiceEngine
{
    /// <summary>Marks a voice id as a built-in Kokoro voice rather than a clone.</summary>
    /// <remarks>
    /// The prefix shares a namespace with prepared clones deliberately: one id space means the demo, the
    /// router and the wire all keep taking a single <c>voice_id</c>, and the engine decides what that id
    /// means. Nothing above this class had to learn a second concept.
    /// </remarks>
    public const string KokoroPrefix = "kokoro:";

    /// <summary>The built-in voices, for a host that asks before a download, or shows and deletes models: with a <see cref="HubModelProvider"/> that knows it, one pull brings the model and all of its English voices.</summary>
    public static readonly HubModelOption Kokoro = new("kokoro-82m", KokoroVoicePack.VoiceRepoId, "onnx/model.onnx", 340_154_952, "Reads aloud, in English.")
    {
        Speaks = true, MoreFiles = [.. KokoroVoicePack.EnglishVoiceNames.Select(KokoroVoicePack.VoicePath)],
    };

    /// <summary>What Kokoro takes on the chip while it speaks in parts of about 75 characters (<see cref="KokoroPartLimit"/>), for a host's budget. Measured on CUDA: 440 MB after a short sentence, 660 MB after long ones. A fast chip that says 180 in one go keeps 1 GB.</summary>
    public const long KokoroNeededBytes = 700_000_000;

    /// <summary>Friendly name reported back to callers for a built-in voice.</summary>
    public string KokoroModelName { get; set; } = "kokoro-82m";

    /// <summary>The voice ids this engine can speak without any preparation.</summary>
    public static IReadOnlyList<string> KokoroVoiceIds { get; } =
        KokoroVoicePack.EnglishVoiceNames.Select(n => KokoroPrefix + n).ToArray();

    /// <summary>The default built-in voice - what an unset voice means.</summary>
    public static string DefaultKokoroVoiceId { get; } = KokoroPrefix + KokoroVoicePack.DefaultVoiceName;

    /// <summary>Whether this id names a built-in voice.</summary>
    public static bool IsKokoroVoice(string? voiceId)
        => !string.IsNullOrEmpty(voiceId) && voiceId.StartsWith(KokoroPrefix, StringComparison.Ordinal)
           && KokoroVoicePack.EnglishVoiceNames.Contains(voiceId[KokoroPrefix.Length..]);

    /// <summary>The voice name inside a built-in id, e.g. <c>kokoro:af_heart</c> -> <c>af_heart</c>.</summary>
    public static string KokoroVoiceName(string voiceId)
        => voiceId.StartsWith(KokoroPrefix, StringComparison.Ordinal)
            ? voiceId[KokoroPrefix.Length..] : voiceId;

    /// <summary>The text-to-phoneme front end, built ONCE.</summary>
    /// <remarks>
    /// 🔴 NOT per call. <c>EmbeddedData.CreatePhonemizer()</c> gunzips and parses an embedded CMUdict AND
    /// a letter-to-sound table every time it is called - and a spoken reply is chunked per sentence, so
    /// "once per utterance" is really once per sentence, on the WASM heap, in front of the user. It is
    /// immutable once built and holds no device state, so one instance serves every call.
    /// </remarks>
    private static readonly Lazy<SpawnDev.Phonemizer.EnglishPhonemizer> _phonemizer =
        new(SpawnDev.Phonemizer.EmbeddedData.CreatePhonemizer, isThreadSafe: true);

    private KokoroPipeline? _kokoro;
    private readonly SemaphoreSlim _kokoroGate = new(1, 1);
    private readonly SemaphoreSlim _kokoroPackGate = new(1, 1);   // not the model's: an evict does not wait for a load, and would keep the model while a voice is fetched
    private readonly Dictionary<string, KokoroVoicePack> _kokoroPacks = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Whether the built-in voice model is resident.</summary>
    public bool IsKokoroLoaded => _kokoro != null;

    /// <summary>Speak in a built-in voice. Nothing to prepare - the voice is a name, not a recording.</summary>
    private async Task<AiSpeech> SpeakKokoroAsync(string text, string voiceId,
        int? maxSpokenCharacters, CancellationToken ct)
    {
        var name = KokoroVoiceName(voiceId);
        var pack = await LoadKokoroPackAsync(name, ct).ConfigureAwait(false);

        text = TrimToSpeakableLength(text, maxSpokenCharacters);
        var said = new List<AiSpeech>();
        for (var rest = text; ;)
        {
            var end = KokoroPartEnd(rest, KokoroPartLimit);
            var part = rest[..end].Trim();
            rest = rest[end..].Trim();
            // An emoji or a row of stars that is left over has no sound, which is an error of the model only when the whole text is like that.
            if (said.Count == 0 && rest.Length == 0 || KokoroHasSound(part))
                said.Add(await SpeakKokoroPartAsync(part, name, pack, ct).ConfigureAwait(false));
            if (rest.Length == 0) break;
        }
        if (said.Count == 1) return said[0];
        return new AiSpeech([.. said.SelectMany(s => s.Samples)], said[0].SampleRate, KokoroModelName, said.Sum(s => s.InferenceMs)) { SpokenText = text };
    }

    // More than the two tokens that every sequence begins and ends with.
    internal static bool KokoroHasSound(string part) => KokoroTokenizer.Encode(_phonemizer.Value.ToSymbols(part)).Tokens.Length > 2;

    // How many seconds the last part took for each second of its sound. 0: nothing was said yet. Not for each character: "Yes." lasts 1.4 s, and would make a chip look much slower than it is.
    private double _kokoroWorkPerSecond;

    /// <summary>
    /// How much is said in one go, in characters. Windows resets a graphics driver when one kernel runs longer than 2 s, and everything on the chip is lost. The kernels of the vocoder
    /// take longer the longer the text is. Measured on a GeForce 940MX (CUDA): 176 characters (29 s in all) went well, 240 were too much. So a part may take 15 s, by the speed of
    /// the one before it, and the first one, whose speed nobody knows, is short. A fast chip says everything in one go from then on: the model itself can take about 500.
    /// </summary>
    private int KokoroPartLimit => KokoroPartLimitAt(_kokoroWorkPerSecond);

    // 15 characters are about a second of sound.
    internal static int KokoroPartLimitAt(double workPerSecond) => workPerSecond <= 0 ? 80 : (int)Math.Clamp(15 / workPerSecond * 15, 40, 400);

    /// <summary>
    /// Where a part of at most <paramref name="limit"/> characters ends best: with a sentence, else at a comma, else between two words. A sentence that needs several parts
    /// gets parts of about the same length: one word left over at its end would be said like a sentence of its own.
    /// </summary>
    internal static int KokoroPartEnd(string text, int limit)
    {
        if (text.Length <= limit) return text.Length;
        var sentence = SentenceEndOffsets(text).LastOrDefault(e => e <= limit);
        if (sentence > 0) return sentence;

        var whole = SentenceEndOffsets(text).FirstOrDefault(e => e > limit, text.Length);
        var parts = (whole + limit - 1) / limit;
        var even = whole / parts;
        for (var i = limit - 1; i >= even / 2; i--)
            if (text[i] is ',' or ';' or ':' && char.IsWhiteSpace(text[i + 1]) && whole - i > even / 2) return i + 1;
        var gap = text.IndexOf(' ', even);
        if (gap < 0 || gap > limit) gap = text.LastIndexOf(' ', limit);
        return gap > 0 ? gap : (whole + parts - 1) / parts;
    }

    private async Task<AiSpeech> SpeakKokoroPartAsync(string text, string name, KokoroVoicePack pack, CancellationToken ct)
    {
        // ⚠️ The phonemizer runs OUTSIDE the inference gate. It is pure CPU string work and holding the
        // gate through it would serialise two callers on something that does not touch the device.
        var phonemes = _phonemizer.Value.ToSymbols(text);

        // One synthesis at a time, for the same reason the clone path does it: the pipelines share an
        // accelerator, a buffer pool and graph-capture state.
        await EngineGates.EnterAsync(_inferGate, EnsureKokoroLoadedAsync, () => _kokoro != null, ct).ConfigureAwait(false);
        try
        {
            // ── Where does the time go? ──
            // 🔴 The same split AiSpeechEngine prints, because the same question is open here: this
            // synthesis takes ~4.3 s in the demo WORKER and 1.8 s in PMT's page for the identical
            // utterance on the identical card, and publishing accounts for none of that. A wall-clock
            // number cannot distinguish "the GPU is slower here" from "we are paying round trips here",
            // and those need opposite fixes. Deltas, not absolutes: the counters are process-cumulative
            // and every other engine adds to them.
            var runs0 = SpawnDev.ILGPU.ML.Graph.GraphExecutor.CumulativeRunCount;
            var exec0 = SpawnDev.ILGPU.ML.Graph.GraphExecutor.CumulativeTotalMs;
            var rbMs0 = SpawnDev.ILGPU.ML.Graph.GraphExecutor.CumulativeReadbackMs;
            var rbN0 = SpawnDev.ILGPU.ML.Graph.GraphExecutor.CumulativeReadbackCount;
            var drMs0 = SpawnDev.ILGPU.ML.Graph.GraphExecutor.CumulativeSyncDrainMs;
            var drN0 = SpawnDev.ILGPU.ML.Graph.GraphExecutor.CumulativeSyncDrainCount;
            // 🔴 DEVICE ALLOCATIONS PER SYNTHESIS - the one number that separates the two live theories
            // for the worker gap. A warm pool REUSES; a warm pool under VRAM pressure from the other
            // models resident in this worker cannot hold its buckets and re-allocates, and every
            // re-allocation lands in the "residual (dispatch+CPU+alloc)" column looking exactly like
            // per-node dispatch cost. PMT's page has nothing else resident, which is precisely why it
            // cannot show this. Near-zero here means the pool is warm and the gap is per-crossing.
            var alloc0 = SpawnDev.ILGPU.ML.Tensors.BufferPool.TotalDeviceAllocations;
            var allocMs0 = SpawnDev.ILGPU.ML.Tensors.BufferPool.TotalDeviceAllocationMs;
            // 🔴 THE GARBAGE COLLECTOR, which no other counter here can see and which scales with what
            // ELSE is resident in this worker rather than with this model. .NET WASM's GC is
            // non-concurrent: a collection stops the orchestrator mid-graph, and its pause is a function
            // of the LIVE heap - the LLM's weights and KV cache, Whisper's buffers - not of Kokoro. That
            // is exactly the shape of the open gap, since PMT's page runs the identical graph on the
            // identical card with nothing else loaded and takes less than half as long.
            // ⚠️ GUARDED. GetTotalPauseDuration is .NET 7+ and its WASM support is not something to
            // discover by throwing on a user's spoken reply - a diagnostic that can break the feature it
            // measures is worse than no diagnostic. Zero here reads as "not available", not as "no pause".
            // 🔴 THE FOUR WEBGPU DISPATCH PHASES AND THE BIND-GROUP CACHE. Sharing the pool cut device
            // allocations 1,491 -> 589 on a new input shape and bought only ~6% of the time, so the
            // cold-shape cost is NOT the allocations - 2,911 ms of residual against 1,605 ms warm for the
            // identical graph. The bind-group cache key is (pipeline + the exact buffers bound), so new
            // buffers mean a CreateBindGroup per dispatch however they were obtained. These counters say
            // whether that is where the difference lives; nothing else on this path can.
            SpawnDev.ILGPU.WebGPU.Backend.WebGPUBackend.EnableDispatchProfiling = true;
            var phase0 = (SpawnDev.ILGPU.WebGPU.Backend.WebGPUBackend.ProfileCpuShaderResolveMs,
                          SpawnDev.ILGPU.WebGPU.Backend.WebGPUBackend.ProfileCpuArgBuildMs,
                          SpawnDev.ILGPU.WebGPU.Backend.WebGPUBackend.ProfileCpuBindGroupMs,
                          SpawnDev.ILGPU.WebGPU.Backend.WebGPUBackend.ProfileCpuEncodeMs);
            var wgpu = _kokoro!.Session.Accelerator as SpawnDev.ILGPU.WebGPU.WebGPUAccelerator;
            var bg0 = (Hits: wgpu?.BindGroupCacheHits ?? 0, Misses: wgpu?.BindGroupCacheMisses ?? 0);

            var gcAlloc0 = 0L; var gcPause0 = TimeSpan.Zero; var gcG0 = 0; var gcG2 = 0; var gcOk = true;
            try
            {
                gcAlloc0 = GC.GetTotalAllocatedBytes(false);
                gcPause0 = GC.GetTotalPauseDuration();
                gcG0 = GC.CollectionCount(0);
                gcG2 = GC.CollectionCount(2);
            }
            catch { gcOk = false; }

            var started = DateTime.UtcNow;
            var audio = await _kokoro!.SpeakAsync(phonemes, pack, ct: ct).ConfigureAwait(false);
            var ms = (DateTime.UtcNow - started).TotalMilliseconds;
            _kokoroWorkPerSecond = audio.Seconds > 0 ? ms / 1000 / audio.Seconds : 0;

            // ⚠️ UNCONDITIONAL, like AiSpeechEngine's. One line per spoken reply, and it is the only
            // thing that says WHERE a slow synthesis went - a number nobody can see is a number nobody
            // acts on, and this path has an open 2.4x that was invisible until it was printed.
            {
                var runs = SpawnDev.ILGPU.ML.Graph.GraphExecutor.CumulativeRunCount - runs0;
                var nodes = _kokoro!.Session.NodeCount;
                var execMs = SpawnDev.ILGPU.ML.Graph.GraphExecutor.CumulativeTotalMs - exec0;
                var rbMs = SpawnDev.ILGPU.ML.Graph.GraphExecutor.CumulativeReadbackMs - rbMs0;
                var rbN = SpawnDev.ILGPU.ML.Graph.GraphExecutor.CumulativeReadbackCount - rbN0;
                var drMs = SpawnDev.ILGPU.ML.Graph.GraphExecutor.CumulativeSyncDrainMs - drMs0;
                var drN = SpawnDev.ILGPU.ML.Graph.GraphExecutor.CumulativeSyncDrainCount - drN0;
                Console.WriteLine($"[voice] kokoro '{name}': {audio.Samples.Length} samples "
                    + $"({audio.Seconds:F2}s) in {ms:F0} ms, RTF "
                    + $"{ms / 1000.0 / Math.Max(audio.Seconds, 1e-6):F2}x, "
                    + $"{audio.Tokens} tokens, {audio.DroppedPhonemes} dropped | "
                    + $"{runs} graph runs, executor {execMs:F0}ms | readbacks {rbN} ({rbMs:F0}ms) | "
                    + $"drains {drN} ({drMs:F0}ms) | residual {execMs - rbMs - drMs:F0}ms "
                    + $"(dispatch+CPU+alloc) | outside the executor {ms - execMs:F0}ms"
                    // ⭐ ms PER NODE, because that is the number that identifies the open worker gap.
                    // The worker and PMT's page run the SAME graph on the SAME card - 3,889 ms vs 1,736 ms
                    // - so "which nodes" cannot be the answer and "how much does one dispatch cost here"
                    // can be. A residual that is 2x per node is a per-crossing cost (context, contention,
                    // interop); a residual that is 2x only in the heavy half is GPU pressure from the
                    // other models resident in this worker. One number tells them apart, and it is free.
                    + $" | {nodes} nodes = {(nodes > 0 ? (execMs - rbMs - drMs) / nodes : 0):F3} ms/node"
                    + $" | device allocations {SpawnDev.ILGPU.ML.Tensors.BufferPool.TotalDeviceAllocations - alloc0}"
                    + $" ({SpawnDev.ILGPU.ML.Tensors.BufferPool.TotalDeviceAllocationMs - allocMs0:F0}ms)"
                    + GcSummary(gcOk, gcAlloc0, gcPause0, gcG0, gcG2));
                var shaderMs = SpawnDev.ILGPU.WebGPU.Backend.WebGPUBackend.ProfileCpuShaderResolveMs - phase0.Item1;
                var argMs = SpawnDev.ILGPU.WebGPU.Backend.WebGPUBackend.ProfileCpuArgBuildMs - phase0.Item2;
                var bindMs = SpawnDev.ILGPU.WebGPU.Backend.WebGPUBackend.ProfileCpuBindGroupMs - phase0.Item3;
                var encMs = SpawnDev.ILGPU.WebGPU.Backend.WebGPUBackend.ProfileCpuEncodeMs - phase0.Item4;
                // ⚠️ "0 hits / 0 misses" WAS A NULL CAST REPORTING AS ZEROS, which reads as a working
                // cache with no traffic rather than as a number nobody collected. Say which it is: a
                // diagnostic that cannot tell "measured zero" from "not measured" is worse than absent,
                // because it gets quoted.
                var bgText = wgpu == null
                    ? " | bind-group cache: not available (this accelerator is not a WebGPUAccelerator)"
                    : $" | bind-group cache {wgpu.BindGroupCacheHits - bg0.Hits} hits / "
                      + $"{wgpu.BindGroupCacheMisses - bg0.Misses} misses";
                Console.WriteLine($"[voice] kokoro dispatch: shader-resolve {shaderMs:F0}ms, "
                    + $"arg-build {argMs:F0}ms, bind-group {bindMs:F0}ms, encode {encMs:F0}ms" + bgText);
                // 🔴 NAME THE READBACKS. A count says how much a round trip costs; only the NAMES say
                // which operator is asking for a value on the host, and that is the difference between
                // "the browser is slow" and "this node needs folding". MEASURED here: drains+readbacks
                // are 59% of a warm synthesis in the worker, while the residual alone already matches
                // PMT's whole page-context total - so these are the entire worker gap.
                var names = SpawnDev.ILGPU.ML.Graph.GraphExecutor.LastRunReadbackNames;
                if (names is { Count: > 0 })
                    Console.WriteLine($"[voice] kokoro readback nodes: {string.Join(", ", names)}");
            }
            return new AiSpeech(audio.Samples, audio.SampleRate, KokoroModelName, ms)
            {
                SpokenText = text,
            };
        }
        finally { _inferGate.Release(); }
    }

    /// <summary>Load the built-in voice model, once.</summary>
    /// <remarks>
    /// ⚠️ Through <c>IModelSource.OpenAsync</c> as a STREAM, never <c>FetchBytesAsync</c>. The fp32 export
    /// is ~326 MB and this runs in a browser worker: a byte[] of it lands on the .NET WASM managed heap,
    /// which is small, and the crossing IS the cost of filling it. The stream goes cache -> GPU with no
    /// managed copy of the weights in between.
    /// </remarks>
    private async Task EnsureKokoroLoadedAsync(CancellationToken ct)
    {
        if (_kokoro != null) return;
        await _kokoroGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_kokoro != null) return;
            if (EvictOtherKind != null) await EvictOtherKind().ConfigureAwait(false);

            OnLoadProgress?.Invoke("voice-model", 10);
            var stream = await _source.OpenAsync(KokoroVoicePack.VoiceRepoId, "onnx/model.onnx", ct)
                .ConfigureAwait(false);
            await using (stream)
            {
                if (stream.Length <= 0)
                    throw new Exception(
                        $"the hub returned a zero-length stream for {KokoroVoicePack.VoiceRepoId}/onnx/model.onnx");
                OnLoadProgress?.Invoke("voice-model", 60);
                _kokoro = await KokoroPipeline.CreateFromStreamAsync(_accelerator, stream, ct)
                    .ConfigureAwait(false);
            }
            OnLoadProgress?.Invoke("ready", 100);
            Console.WriteLine($"[AiVoiceEngine] {KokoroModelName} ready on {_accelerator.AcceleratorType} "
                + $"({_kokoro.Session.NodeCount} nodes)");
        }
        finally
        {
            // The end-of-load marker, in the finally for the same reason the clone path puts it there: a
            // load that threw must not leave a progress bar running forever.
            OnLoadProgress?.Invoke("idle", 100);
            _kokoroGate.Release();
        }
    }

    /// <summary>Fetch and cache one voice's style table.</summary>
    /// <remarks>
    /// ⚠️ <c>FetchBytesAsync</c> is right HERE and wrong for the model: a voice pack is 522,240 bytes -
    /// a 510x256 table - which is the KB-scale case that path exists for. It is also cached per name
    /// rather than per call: the table is identical for every line a voice speaks.
    /// </remarks>
    private async Task<KokoroVoicePack> LoadKokoroPackAsync(string name, CancellationToken ct)
    {
        if (_kokoroPacks.TryGetValue(name, out var cached)) return cached;

        // ⚠️ Under a gate. The desktop host serves real concurrent requests, so two first-time
        // calls for different voices would otherwise mutate this Dictionary at the same time - and a
        // torn Dictionary is a corrupted process, not a slow one. Re-checked inside, because the voice
        // may have been fetched while this call waited.
        await _kokoroPackGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_kokoroPacks.TryGetValue(name, out cached)) return cached;
            OnLoadProgress?.Invoke("voice", 80);
            var bytes = await _source
                .FetchBytesAsync(KokoroVoicePack.VoiceRepoId, KokoroVoicePack.VoicePath(name), ct)
                .ConfigureAwait(false);
            // FromBytes checks the length, which is what catches an error page or a truncated transfer
            // saved as a .bin - the realistic failure, and one that would otherwise be a wrong voice
            // rather than an error.
            var pack = KokoroVoicePack.FromBytes(name, bytes);
            _kokoroPacks[name] = pack;
            return pack;
        }
        finally
        {
            OnLoadProgress?.Invoke("idle", 100);
            _kokoroPackGate.Release();
        }
    }

    /// <summary>Free the model but keep the engine usable - what an EVICT means.</summary>
    /// <remarks>
    /// ⚠️ The voice packs survive. They are 522 KB each, they came over the network, and they are
    /// identical for every line a voice speaks - throwing them away to reclaim half a megabyte would buy
    /// nothing and cost a round trip on the next reply.
    /// </remarks>
    private void UnloadKokoro()
    {
        _kokoro?.Dispose();
        _kokoro = null;
    }

    private void DisposeKokoro()
    {
        UnloadKokoro();
        _kokoroPacks.Clear();
        _kokoroGate.Dispose();
        _kokoroPackGate.Dispose();
    }

    /// <summary>One line of GC accounting, or a stated absence - never a throw. See the capture above.</summary>
    private static string GcSummary(bool ok, long alloc0, TimeSpan pause0, int g0, int g2)
    {
        if (!ok) return " | gc not available on this runtime";
        try
        {
            return $" | gc {(GC.GetTotalAllocatedBytes(false) - alloc0) / 1048576.0:F1} MB alloc, "
                 + $"gen0 {GC.CollectionCount(0) - g0}, gen2 {GC.CollectionCount(2) - g2}, "
                 + $"pause {(GC.GetTotalPauseDuration() - pause0).TotalMilliseconds:F0} ms, "
                 + $"live heap {GC.GetTotalMemory(false) / 1048576.0:F0} MB";
        }
        catch { return " | gc not available on this runtime"; }
    }
}
