using ILGPU.Runtime;
using SpawnDev.AI.Server;
using SpawnDev.ILGPU.ML;
using SpawnDev.ILGPU.ML.Hub;

/// <summary>
/// `voice-test [cuda|opencl|cpu]`: AiVoiceEngine on a desktop. It clones the voice of the Demo's known recording, says a sentence with it, and Whisper writes down what it
/// hears. Only the browser suite had spoken until 2026-12-23, so nobody noticed that the hub had stopped serving the vocoder.
/// </summary>
internal static class VoiceChecks
{
    private const string Line = "The weather is nice today, and the children are playing in the garden.";

    public static async Task<int> RunAsync(string[] args)
    {
        int failures = 0;
        void Check(bool ok, string what) { Console.WriteLine($"TEST: {what}|{(ok ? "PASS" : "FAIL")}"); if (!ok) failures++; }
        var (reference, rate) = SpeechMergedChecks.ReadWav16(SpeechMergedChecks.FindFixture());
        using var context = MLContext.Create().ToContext();
        using var accelerator = args.ElementAtOrDefault(1) switch
        {
            "opencl" => context.Devices.First(d => d.AcceleratorType == AcceleratorType.OpenCL).CreateAccelerator(context),
            "cpu" => MLContext.CreateCpuAccelerator(context),
            _ => context.Devices.First(d => d.AcceleratorType == AcceleratorType.Cuda).CreateAccelerator(context),
        };
        using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        var source = new HttpClientModelSource(http, FileModelStore.Default());

        await GateChecksAsync(Check);

        AiSpeech speech;
        using (var voice = new AiVoiceEngine(source, http, accelerator))
        {
            speech = await voice.SpeakAsync(Line, SpeechMergedChecks.KnownText, reference, rate, noiseSeed: 12345);
            // A chat that needs the room drops the voice, at any moment. What is being said then has to be finished, or begun anew.
            await DroppedChecksAsync(voice, speech, () => voice.SpeakAsync(Line, SpeechMergedChecks.KnownText, reference, rate, noiseSeed: 12345), Check);
            const string built = "The weather is nice today.";
            Task<AiSpeech> Kokoro() => voice.SpeakWithVoiceAsync(built, AiVoiceEngine.DefaultKokoroVoiceId);
            await DroppedChecksAsync(voice, await Kokoro(), Kokoro, Check);
        }
        double peak = speech.Samples.Max(v => Math.Abs(v)), rms = Math.Sqrt(speech.Samples.Average(v => (double)v * v));
        Check(peak > 0.01 && rms > 0.005 && speech.DurationSeconds is > 1.5 and < 15,
            $"{speech.Model} speaks in the voice of the recording: {speech.DurationSeconds:F1} s in {speech.InferenceMs:F0} ms, peak {peak:F2}, rms {rms:F3}");

        using var ears = new AiSpeechEngine(source, http, accelerator);
        var heard = (await ears.TranscribeAsync(speech.Samples, speech.SampleRate)).Text;
        string[] Words(string s) => SpeechMergedChecks.Normalize(s).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var wrong = SpeechMergedChecks.WordErrorRate(Words(Line), Words(heard));
        Check(wrong <= 0.25, $"Whisper understands it: '{heard}' ({wrong:P0} of the words wrong)");
        Console.WriteLine($"RESULTS: Failed: {failures}");
        return failures;
    }

    private static async Task DroppedChecksAsync(AiVoiceEngine voice, AiSpeech whole, Func<Task<AiSpeech>> speak, Action<bool, string> check)
    {
        var wrong = new List<string>();
        foreach (var wait in new[] { 0, 1, 50, 400, (int)whole.InferenceMs / 2 })
            try
            {
                var speaking = speak();
                await Task.Delay(wait);
                await voice.EvictAsync();
                if (voice.IsLoaded && speaking.IsCompleted) wrong.Add($"after {wait} ms it is still loaded");
                var said = await speaking;
                if (said.Samples.Length != whole.Samples.Length || said.Samples.Zip(whole.Samples, (a, b) => Math.Abs(a - b)).Max() > 0.02) wrong.Add($"after {wait} ms: other audio");
            }
            catch (Exception ex) { wrong.Add($"after {wait} ms: {ex.GetType().Name} {ex.Message}"); }
        check(wrong.Count == 0, $"{whole.Model} dropped while it speaks still says all of it ({string.Join("; ", wrong)})");
    }

    /// <summary>The gates all engines share, with a model that is only a flag.</summary>
    private static async Task GateChecksAsync(Action<bool, string> check)
    {
        SemaphoreSlim run = new(1, 1), load = new(1, 1);
        bool model = false;
        int loads = 0;
        TaskCompletionSource? holdLoad = null;
        async Task Load(CancellationToken ct)
        {
            if (model) return;
            await load.WaitAsync(ct);
            try { if (!model) { if (holdLoad != null) await holdLoad.Task; loads++; model = true; } }
            finally { load.Release(); }
        }
        Task Enter() => EngineGates.EnterAsync(run, Load, () => model, default);
        Task Evict() => EngineGates.EvictAsync(run, load, () => model = false);

        await Enter();
        var evict = Evict();
        await Task.Delay(20);
        check(!evict.IsCompleted && model, "an eviction waits for the run");
        var second = Enter();
        run.Release();
        await Task.WhenAll(evict, second).WaitAsync(TimeSpan.FromSeconds(5));
        check(model && loads == 2, $"a run that waited while the model was dropped loads it again ({loads} loads)");
        run.Release();
        await Evict();
        check(!model, "an idle model is dropped at once");
        holdLoad = new();
        var loading = Enter();
        await Evict().WaitAsync(TimeSpan.FromSeconds(5));
        check(!loading.IsCompleted, "an eviction does not wait for a load");
        holdLoad.SetResult();
        await loading.WaitAsync(TimeSpan.FromSeconds(5));
        check(model && loads == 3, "and the load goes on");
        run.Release();
    }
}
