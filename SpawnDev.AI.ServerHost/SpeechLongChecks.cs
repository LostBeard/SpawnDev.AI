using ILGPU.Runtime;
using SpawnDev.AI.Server;
using SpawnDev.ILGPU.ML;

/// <summary>
/// `speech-long-test [cuda|opencl|cpu]`: Whisper hears 30 s at a time and drops the rest without a word, so <see cref="AiSpeechEngine"/> cuts longer audio in pauses. Kokoro reads
/// seven sentences of a week (about 36 s), and every day has to be in the transcript, in order, with few other words wrong: a cut in the middle of a word would cost some.
/// Also: the language reaches the model, and one it does not know is an error and not English in silence.
/// </summary>
internal static class SpeechLongChecks
{
    private static readonly string[] Week =
    [
        "On Monday the baker opens the shop before the sun comes up.",
        "On Tuesday the children walk to the library and bring back their books.",
        "On Wednesday my neighbor washes all the windows of the house.",
        "On Thursday the train to the city leaves ten minutes later.",
        "On Friday we cook soup with carrots, onions and potatoes.",
        "On Saturday the market is full of flowers and fresh bread.",
        "On Sunday everybody sleeps longer and nobody goes to work.",
    ];

    public static async Task<int> RunAsync(string[] args)
    {
        var which = args.Length > 1 ? args[1] : "cuda";
        int failures = 0;
        void Check(bool ok, string what) { Console.WriteLine($"TEST: {what}|{(ok ? "PASS" : "FAIL")}"); if (!ok) failures++; }

        using var context = MLContext.Create().ToContext();
        using var acc = which switch
        {
            "opencl" => context.Devices.First(d => d.AcceleratorType == AcceleratorType.OpenCL).CreateAccelerator(context),
            "cpu" => MLContext.CreateCpuAccelerator(context),
            _ => context.Devices.First(d => d.AcceleratorType == AcceleratorType.Cuda).CreateAccelerator(context),
        };
        Console.WriteLine($"accelerator: {acc.Name} ({acc.AcceleratorType})");
        using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        var folder = Environment.GetEnvironmentVariable("SPAWNDEV_AI_MODELS");
        var source = new SpawnDev.ILGPU.ML.Hub.HttpClientModelSource(http, folder is { Length: > 0 } ? new(folder) : SpawnDev.ILGPU.ML.Hub.FileModelStore.Default());

        var samples = new List<float>();
        var rate = 0;
        using (var voice = new AiVoiceEngine(source, http, acc))
        {
            foreach (var sentence in Week)
            {
                var said = await voice.SpeakWithVoiceAsync(sentence, AiVoiceEngine.DefaultKokoroVoiceId);
                rate = said.SampleRate;
                samples.AddRange(said.Samples);
                samples.AddRange(new float[rate]); // so that the last sentence begins after the first 30 s
            }
            await voice.EvictAsync();
        }
        var seconds = samples.Count / (double)rate;
        Check(seconds > 32, $"the audio is longer than one window ({seconds:F1} s)");

        using var engine = new AiSpeechEngine(source, http, acc);
        var heard = await engine.TranscribeAsync([.. samples], rate);
        Console.WriteLine($"heard: '{heard.Text}' ({heard.InferenceMs:F0} ms)");
        var words = SpeechMergedChecks.Normalize(heard.Text).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        string[] days = ["monday", "tuesday", "wednesday", "thursday", "friday", "saturday", "sunday"];
        Check(words.Where(days.Contains).SequenceEqual(days), $"every day once and in order ({string.Join(' ', words.Where(days.Contains))})");
        var wer = SpeechMergedChecks.WordErrorRate(SpeechMergedChecks.Normalize(string.Join(' ', Week)).Split(' ', StringSplitOptions.RemoveEmptyEntries), words);
        Check(wer <= 0.10, $"few words are wrong (WER {wer:P1} <= 10%)");
        Check(heard.Language == "en", $"without a language it expects English ({heard.Language})");

        float[] first = [.. samples.Take(rate * 4)];
        Check((await engine.TranscribeAsync(first, rate, language: "de")).Language == "de", "a named language reaches the model");
        Check((await engine.TranscribeAsync(first, rate)).Language == "en", "and the next call without one expects English again");
        try { await engine.TranscribeAsync(first, rate, language: "xx"); Check(false, "an unknown language is an error"); }
        catch (Exception ex) { Check(ex.Message.Contains("xx"), $"an unknown language is an error ({ex.Message})"); }

        Console.WriteLine($"RESULTS: Failed: {failures}");
        return failures;
    }
}
