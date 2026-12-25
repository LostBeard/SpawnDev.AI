using System.Diagnostics;
using ILGPU.Runtime;
using SpawnDev.AI.Server;
using SpawnDev.ILGPU.ML;
using SpawnDev.ILGPU.ML.Hub;

/// <summary>
/// `own-voice-test [cuda|opencl|cpu]`: one pull brings all that a recorded voice needs (185 MB). It then says other words without a network, with the sound of the one who was recorded, also in a long text.
/// Nobody is recorded for it: two of Kokoro's voices stand in for the speakers. SPAWNDEV_AI_VOICE names a folder that keeps the downloads.
/// </summary>
internal static class OwnVoiceChecks
{
    private sealed class NoNetwork : HttpMessageHandler
    {
        public int Asked;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) { Interlocked.Increment(ref Asked); throw new HttpRequestException("no network in this test"); }
    }

    private const string Recorded = "This is my own voice, and I agree that this device may speak with it. The garden is quiet in the morning.";
    private const string Short = "The bread is ready, and the coffee is hot.";
    private const string Long = "Mix the flour with the water and a little salt, and let it rest for half an hour while you clean the table. Then fold the dough four times, cover it with a cloth, and leave it in a warm place. "
        + "When it has doubled in size, put it into the oven and bake it until the crust is brown. Let it cool down before you cut the first slice, and call the children.";

    public static async Task<int> RunAsync(string[] args)
    {
        var which = args.Length > 1 ? args[1] : "cuda";
        int failures = 0;
        void Check(bool ok, string what) { Console.WriteLine($"TEST: {what}|{(ok ? "PASS" : "FAIL")}"); if (!ok) failures++; }
        var kept = Environment.GetEnvironmentVariable("SPAWNDEV_AI_VOICE");
        var folder = kept is { Length: > 0 } ? Directory.CreateDirectory(kept).FullName : Directory.CreateTempSubdirectory("own-voice-").FullName;
        try
        {
            var model = AiVoiceEngine.ZipVoice;
            var store = new FileModelStore(folder);
            using (var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan })
            {
                var online = new HttpClientModelSource(http, store);
                var provider = new HubModelProvider(online, http, [model, AiVoiceEngine.Kokoro, AiSpeechEngine.WhisperTiny]);
                var told = new List<AiPullProgress>();
                await provider.PullAsync(model.Name, p => { told.Add(p); return Task.CompletedTask; });
                Check(told[^1].CompletedBytes == model.ApproxSizeBytes && told[^1].TotalBytes == model.ApproxSizeBytes, $"one pull, and the size is exact ({told[^1].CompletedBytes:N0} of {told[^1].TotalBytes:N0})");
                var (repo, file) = model.FilesElsewhere[0];
                await store.RemoveAsync(online.CacheKey(repo, file));
                Check(await provider.InstalledAsync(model.Name) == null, "without the file of the other repository it is not installed");
                await provider.PullAsync(model.Name, _ => Task.CompletedTask);
                Check((await provider.InstalledAsync(model.Name))?.SizeBytes == model.ApproxSizeBytes, "another pull brings it back");
                foreach (var other in new[] { AiVoiceEngine.Kokoro, AiSpeechEngine.WhisperTiny }) await provider.PullAsync(other.Name, _ => Task.CompletedTask);
                await (await online.OpenAsync("soniqo/ReDimNet2-B6-ONNX-FP32", "ReDimNet2B6.onnx")).DisposeAsync();
            }

            using var none = new NoNetwork();
            using var offline = new HttpClient(none);
            var source = new HttpClientModelSource(offline, store);
            using var context = MLContext.Create().ToContext();
            using var acc = which switch
            {
                "opencl" => context.Devices.First(d => d.AcceleratorType == AcceleratorType.OpenCL).CreateAccelerator(context),
                "cpu" => MLContext.CreateCpuAccelerator(context),
                _ => context.Devices.First(d => d.AcceleratorType == AcceleratorType.Cuda).CreateAccelerator(context),
            };
            string Free() => acc is ILGPU.Runtime.Cuda.CudaAccelerator cuda ? $"{cuda.GetFreeMemory() / 1e6:F0} MB free" : "free memory unknown";
            Console.WriteLine($"accelerator: {acc.Name} ({acc.AcceleratorType}), {Free()}");
            try { await SpeakAsync(); }
            catch (Exception ex) { Check(false, $"it broke: {ex}"); } // told here: after a driver reset, giving the chip back fails, too

            async Task SpeakAsync()
            {
                using var voice = new AiVoiceEngine(source, offline, acc);
                var (his, hers) = (await voice.SpeakWithVoiceAsync(Recorded, "kokoro:am_michael"), await voice.SpeakWithVoiceAsync(Recorded, "kokoro:af_heart"));
                await voice.EvictAsync();

                var clock = Stopwatch.StartNew();
                var before = Free();
                await voice.PrepareVoiceAsync("own", "The test", Recorded, his.Samples, his.SampleRate);
                Console.WriteLine($"prepared from {his.DurationSeconds:F1} s of sound after {clock.Elapsed.TotalSeconds:F1} s with loading; {before} before, {Free()} now");
                AiSpeech Told(string what, AiSpeech sound)
                {
                    Console.WriteLine($"{what}: {sound.DurationSeconds:F2} s of sound in {sound.InferenceMs / 1000:F1} s ({sound.InferenceMs / 1000 / sound.DurationSeconds:F1} for each second), the first step {sound.DecoderFirstStepMs / 1000:F1} s of {sound.DecoderMs / 1000:F1}, {Free()}");
                    return sound;
                }
                var first = Told("short", await voice.SpeakWithVoiceAsync(Short, "own", noiseSeed: 5));
                var again = Told("again", await voice.SpeakWithVoiceAsync(Short, "own", noiseSeed: 5));
                Check(first.Samples.AsSpan().SequenceEqual(again.Samples), "with the same seed the same sound");
                Check(first.WordErrorRate is null, "nobody listened unasked");

                Console.WriteLine($"after the short text: {Free()}");
                using var ears = new AiSpeechEngine(source, offline, acc);
                var listened = 0;
                async Task<string> HearAsync(float[] sound, int rate) { listened++; return (await ears.TranscribeAsync(sound, rate)).Text; }
                var longest = Told("long", await voice.SpeakWithVoiceAsync(Long, "own", maxSpokenCharacters: 2000, noiseSeed: 5, transcribe: HearAsync));
                Console.WriteLine($"after the long text, with the recogniser loaded: {Free()}");
                var heard = await HearAsync(longest.Samples, longest.SampleRate);
                Console.WriteLine($"heard: '{heard}'");
                Check(longest.WordErrorRate <= 0.2 && longest.SpokenText == Long && listened >= 3, $"a long text is said in parts, and each has its words ({longest.WordErrorRate:P0} wrong, listened {listened} times)");
                Check(longest.DurationSeconds is > 14 and < 40, $"at the pace of a person ({Long.Length / longest.DurationSeconds:F1} characters a second)");

                // One that never hears the right words: it is said three times, and still comes back.
                listened = 0;
                var deaf = await voice.SpeakWithVoiceAsync(Short, "own", noiseSeed: 5, transcribe: (_, _) => { listened++; return Task.FromResult("nothing like it"); });
                Check(listened == 3 && deaf.WordErrorRate > 0.5 && deaf.Samples.Length > 0, $"what is never understood is said three times, and the best one is kept ({listened}, {deaf.WordErrorRate:P0})");

                await ears.EvictAsync();
                using (var who = new AiSpeakerEngine(source, acc))
                {
                    async Task<float[]> PrintAsync(AiSpeech s) => await who.EmbedAsync(s.Samples, s.SampleRate);
                    static double Like(float[] a, float[] b) => a.Zip(b, (x, y) => (double)x * y).Sum() / Math.Sqrt(a.Sum(x => (double)x * x) * b.Sum(x => (double)x * x));
                    var (own, him, her) = (await PrintAsync(longest), await PrintAsync(his), await PrintAsync(hers));
                    Check(Like(own, him) > 0.5 && Like(own, him) > Like(own, her) + 0.3, $"it sounds like the one who was recorded ({Like(own, him):F2}), and not like another one ({Like(own, her):F2})");
                }

                var speaking = voice.SpeakWithVoiceAsync(Short, "own", noiseSeed: 5);
                await Task.Delay(300);
                await voice.EvictAsync();
                Check((await speaking).Samples.Length == first.Samples.Length && voice.HasVoice("own"), "one that is dropped while it speaks still finishes, and the voice is not forgotten");
                Check((await voice.SpeakWithVoiceAsync(Short, "own", noiseSeed: 5)).Samples.AsSpan().SequenceEqual(first.Samples), "after that it speaks as before");
                Check(voice.ForgetVoice("own") && !voice.HasVoice("own"), "a voice can be forgotten");
                Check(none.Asked == 0, $"nothing was asked of the network ({none.Asked} requests)");
                if (Environment.GetEnvironmentVariable("SPAWNDEV_AI_SOUNDS") is { Length: > 0 } sounds)
                    foreach (var (name, sound) in new[] { ("recorded", his), ("short", first), ("long", longest) }) await File.WriteAllBytesAsync(Path.Combine(sounds, $"own-voice-{name}.wav"), Wave(sound));
            }
        }
        catch (Exception ex) { Check(false, $"the end: {ex.Message}"); }
        finally
        {
            if (kept is not { Length: > 0 }) Directory.Delete(folder, true);
            Console.WriteLine($"RESULTS: Failed: {failures}");
        }
        return failures;
    }

    private static byte[] Wave(AiSpeech sound)
    {
        using var file = new MemoryStream();
        using var write = new BinaryWriter(file);
        write.Write("RIFF"u8); write.Write(36 + sound.Samples.Length * 2); write.Write("WAVEfmt "u8); write.Write(16); write.Write((short)1); write.Write((short)1);
        write.Write(sound.SampleRate); write.Write(sound.SampleRate * 2); write.Write((short)2); write.Write((short)16); write.Write("data"u8); write.Write(sound.Samples.Length * 2);
        foreach (var s in sound.Samples) write.Write((short)(Math.Clamp(s, -1, 1) * 32767));
        return file.ToArray();
    }
}
