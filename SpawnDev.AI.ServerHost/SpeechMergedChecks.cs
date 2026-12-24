using ILGPU.Runtime;
using SpawnDev.AI.Server;
using SpawnDev.ILGPU.ML;

/// <summary>
/// `speech-merged-test [cuda|opencl|cpu]`: AiSpeechEngine on Whisper's MERGED decoder (<c>decoder_model_merged.onnx</c>, ML 5.8.53+)
/// against the two-file pair (<c>decoder_model</c> + <c>decoder_with_past_model</c>), on the Demo's known-text fixture
/// (<c>test-audio/librivox-public-domain.wav</c>, "All LibriVox recordings are in the public domain."). The merged engine must
/// REALLY be on the merged decoder (a silent fallback to the pair keeps working, so only this check sees it), both must keep the
/// KV cache, and the two transcripts must be identical (ML measured the logits bitwise identical; a different transcript means
/// the engine wired the merged decoder wrongly). Transcribed twice on the merged engine: deterministic.
/// </summary>
internal static class SpeechMergedChecks
{
    private const string Fixture = "SpawnDev.AI.Demo/wwwroot/test-audio/librivox-public-domain.wav";
    internal const string KnownText = "All LibriVox recordings are in the public domain.";

    public static async Task<int> RunAsync(string[] args)
    {
        var which = args.Length > 1 ? args[1] : "cuda";
        int failures = 0;
        void Check(bool ok, string what) { Console.WriteLine($"TEST: {what}|{(ok ? "PASS" : "FAIL")}"); if (!ok) failures++; }

        var path = FindFixture();
        var (samples, rate) = ReadWav16(path);
        Console.WriteLine($"fixture: {path} ({samples.Length} samples at {rate} Hz)");

        using var context = MLContext.Create().ToContext();
        using var acc = which switch
        {
            "opencl" => context.Devices.First(d => d.AcceleratorType == AcceleratorType.OpenCL).CreateAccelerator(context),
            "cpu" => MLContext.CreateCpuAccelerator(context),
            _ => context.Devices.First(d => d.AcceleratorType == AcceleratorType.Cuda).CreateAccelerator(context),
        };
        Console.WriteLine($"accelerator: {acc.Name} ({acc.AcceleratorType})");
        using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        var source = new SpawnDev.ILGPU.ML.Hub.HttpClientModelSource(http, SpawnDev.ILGPU.ML.Hub.FileModelStore.Default());

        string merged1, merged2, pair;
        using (var engine = new AiSpeechEngine(source, http, acc))
        {
            await engine.EnsureReadyAsync();
            Check(engine.UsesMergedDecoder, $"{engine.ModelRepo}: the engine loaded the MERGED decoder (UsesMergedDecoder {engine.UsesMergedDecoder})");
            Check(engine.UsesKVCache, $"merged: KV cache on (UsesKVCache {engine.UsesKVCache})");
            var t1 = await engine.TranscribeAsync(samples, rate);
            var t2 = await engine.TranscribeAsync(samples, rate);
            merged1 = t1.Text; merged2 = t2.Text;
            Console.WriteLine($"merged : '{merged1}' ({t1.InferenceMs:F0} ms, then {t2.InferenceMs:F0} ms)");
            Check(merged1 == merged2, $"merged: transcribing twice gives the same text ('{merged2}')");
        }
        using (var engine = new AiSpeechEngine(source, http, acc) { PreferMergedDecoder = false })
        {
            await engine.EnsureReadyAsync();
            Check(!engine.UsesMergedDecoder && engine.UsesKVCache, $"pair: the two-file decoder with its KV cache (merged {engine.UsesMergedDecoder}, kvcache {engine.UsesKVCache})");
            var t = await engine.TranscribeAsync(samples, rate);
            pair = t.Text;
            Console.WriteLine($"pair   : '{pair}' ({t.InferenceMs:F0} ms)");
        }
        Check(merged1 == pair, $"the merged decoder's transcript is IDENTICAL to the two-file pair's ('{merged1}' vs '{pair}')");
        // The Demo's AiSpeechTests.TranscribesKnownAudio criterion: whisper-tiny hears "LibriVox" as "legal box", so the sentence's
        // content words must survive and the word error rate must stay within 40%.
        var heard = Normalize(merged1).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var wer = WordErrorRate(Normalize(KnownText).Split(' ', StringSplitOptions.RemoveEmptyEntries), heard);
        Check(new[] { "recordings", "public", "domain" }.All(heard.Contains) && wer <= 0.40,
            $"the transcript matches the fixture's known text '{KnownText}' (content words kept, WER {wer:P1} <= 40%)");

        Console.WriteLine($"RESULTS: Failed: {failures}");
        return failures;
    }

    /// <summary>Word-level edit distance over the reference length (0 = perfect).</summary>
    internal static double WordErrorRate(string[] reference, string[] hypothesis)
    {
        var d = new int[reference.Length + 1, hypothesis.Length + 1];
        for (int i = 0; i <= reference.Length; i++) d[i, 0] = i;
        for (int j = 0; j <= hypothesis.Length; j++) d[0, j] = j;
        for (int i = 1; i <= reference.Length; i++)
            for (int j = 1; j <= hypothesis.Length; j++)
                d[i, j] = Math.Min(Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1), d[i - 1, j - 1] + (reference[i - 1] == hypothesis[j - 1] ? 0 : 1));
        return reference.Length == 0 ? 0 : (double)d[reference.Length, hypothesis.Length] / reference.Length;
    }

    internal static string Normalize(string s) => new string(s.ToLowerInvariant().Where(c => char.IsLetterOrDigit(c) || c == ' ').ToArray()).Trim();

    internal static string FindFixture()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, Fixture);
            if (File.Exists(candidate)) return candidate;
        }
        throw new FileNotFoundException($"{Fixture} not found above {AppContext.BaseDirectory}");
    }

    /// <summary>A 16-bit PCM mono WAV as floats in [-1, 1].</summary>
    internal static (float[] Samples, int Rate) ReadWav16(string path)
    {
        var b = File.ReadAllBytes(path);
        if (b.Length < 44 || b[0] != (byte)'R' || b[8] != (byte)'W') throw new InvalidDataException("not a RIFF/WAVE file");
        int pos = 12, rate = 0, channels = 0, bits = 0;
        while (pos + 8 <= b.Length)
        {
            var id = System.Text.Encoding.ASCII.GetString(b, pos, 4);
            int len = BitConverter.ToInt32(b, pos + 4);
            if (id == "fmt ") { channels = BitConverter.ToInt16(b, pos + 10); rate = BitConverter.ToInt32(b, pos + 12); bits = BitConverter.ToInt16(b, pos + 22); }
            else if (id == "data")
            {
                if (channels != 1 || bits != 16) throw new InvalidDataException($"expected 16-bit mono, got {bits}-bit x{channels}");
                var n = Math.Min(len, b.Length - pos - 8) / 2;
                var s = new float[n];
                for (int i = 0; i < n; i++) s[i] = BitConverter.ToInt16(b, pos + 8 + 2 * i) / 32768f;
                return (s, rate);
            }
            pos += 8 + len + (len & 1);
        }
        throw new InvalidDataException("no data chunk");
    }
}
