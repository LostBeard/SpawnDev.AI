using ILGPU.Runtime;
using SpawnDev.AI.Server;
using SpawnDev.ILGPU.ML;

/// <summary>
/// `speech-long-test [cuda|opencl|cpu]`: Whisper hears 30 s at a time and drops the rest without a word, so <see cref="AiSpeechEngine"/> cuts longer audio in pauses. Kokoro reads
/// seven sentences of a week (about 36 s), and every day has to be in the transcript, in order, with few other words wrong: a cut in the middle of a word would cost some.
/// Also: the sentences come with the times at which they are in the audio (`speech-long-test cuda parakeet` asks Parakeet too), the language reaches the model, and one it does not know is an error and not English in silence.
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
        var spoken = new List<(double Start, double End)>();
        var rate = 0;
        using (var voice = new AiVoiceEngine(source, http, acc))
        {
            foreach (var sentence in Week)
            {
                var said = await voice.SpeakWithVoiceAsync(sentence, AiVoiceEngine.DefaultKokoroVoiceId);
                rate = said.SampleRate;
                // When it is really heard: the voice leaves some silence before and after the words.
                var loud = said.Samples.Max(Math.Abs) / 50;
                spoken.Add(((samples.Count + Array.FindIndex(said.Samples, v => Math.Abs(v) > loud)) / (double)rate, (samples.Count + Array.FindLastIndex(said.Samples, v => Math.Abs(v) > loud)) / (double)rate));
                samples.AddRange(said.Samples);
                samples.AddRange(new float[rate]); // so that the last sentence begins after the first 30 s
            }
            await voice.EvictAsync();
        }
        var seconds = samples.Count / (double)rate;
        Check(seconds > 32, $"the audio is longer than one window ({seconds:F1} s)");

        if (args.FirstOrDefault(a => a.EndsWith(".wav", StringComparison.OrdinalIgnoreCase)) is { } wav) // to ask another program about the same audio
            File.WriteAllBytes(wav, Wav16(samples, rate));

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

        // The times: sentences of their own, each at most half a second from where it is in the audio, also after the cut at 30 s. Parakeet is asked where its files are (2.6 GB).
        string[] named = args.Contains("parakeet") ? [AiSpeechEngine.WhisperTiny.Name, AiSpeechEngine.Parakeet.Name, AiSpeechEngine.WhisperTiny.Name] : [AiSpeechEngine.WhisperTiny.Name];
        foreach (var name in named)
        {
            var timed = await engine.TranscribeAsync([.. samples], rate, new AiTranscribeOptions { Times = true, Model = name });
            foreach (var s in timed.Sentences) Console.WriteLine($"  {s.Start,6:F2} - {s.End,6:F2} {s.Text}");
            Check(timed.Model == name && timed.Sentences.Count >= Week.Length, $"{name}: the sentences come with times ({timed.Sentences.Count}, model {timed.Model}, {timed.InferenceMs:F0} ms)");
            Check(timed.Sentences.All(s => s.End > s.Start) && timed.Sentences.Zip(timed.Sentences.Skip(1)).All(p => p.Second.Start >= p.First.End - 0.01), $"{name}: one after another");
            var off = new List<double>();
            foreach (var (day, at) in days.Zip(spoken))
            {
                var with = timed.Sentences.FirstOrDefault(s => SpeechMergedChecks.Normalize(s.Text).Split(' ').Contains(day));
                // A long sentence can come in two parts: its end is then that of the last part before the next day.
                var end = timed.Sentences.Where(s => with != null && s.Start >= with.Start && s.Start < at.End).Select(s => s.End).DefaultIfEmpty(-99).Last();
                off.Add(Math.Max(Math.Abs((with?.Start ?? -99) - at.Start), Math.Abs(end - at.End)));
            }
            Check(off.Max() <= 0.5, $"{name}: each begins and ends where it is heard (seconds off: {string.Join(", ", off.Select(o => o.ToString("F2")))})");
            var timedWords = SpeechMergedChecks.Normalize(timed.Text).Split(' ', StringSplitOptions.RemoveEmptyEntries);
            Check(timedWords.Where(days.Contains).SequenceEqual(days), $"{name}: and the text is whole");
        }
        Check((await engine.TranscribeAsync(first, rate)).Sentences.Count == 0, "without the option there are none");
        try { await engine.TranscribeAsync(first, rate, new AiTranscribeOptions { Model = "nobody" }); Check(false, "an unknown model is an error"); }
        catch (AiUnknownModelException ex) { Check(ex.Message.Contains("nobody") && ex.Message.Contains("whisper-tiny"), $"an unknown model is an error ({ex.Message})"); }
        Check((await engine.TranscribeAsync(first, rate)).Model == engine.ModelName, "and the next call hears with the first model again");

        Console.WriteLine($"RESULTS: Failed: {failures}");
        return failures;
    }

    private static byte[] Wav16(List<float> samples, int rate)
    {
        using var all = new MemoryStream();
        using var to = new BinaryWriter(all);
        to.Write("RIFF"u8); to.Write(36 + samples.Count * 2); to.Write("WAVEfmt "u8); to.Write(16); to.Write((short)1); to.Write((short)1);
        to.Write(rate); to.Write(rate * 2); to.Write((short)2); to.Write((short)16); to.Write("data"u8); to.Write(samples.Count * 2);
        foreach (var v in samples) to.Write((short)Math.Clamp(Math.Round(v * 32767), -32768, 32767));
        to.Flush();
        return all.ToArray();
    }
}
