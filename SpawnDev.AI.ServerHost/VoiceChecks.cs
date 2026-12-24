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

        AiSpeech speech;
        using (var voice = new AiVoiceEngine(source, http, accelerator))
            speech = await voice.SpeakAsync(Line, SpeechMergedChecks.KnownText, reference, rate, noiseSeed: 12345);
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
}
