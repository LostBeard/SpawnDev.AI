using System.Diagnostics;
using ILGPU.Runtime;
using SpawnDev.AI.Server;
using SpawnDev.ILGPU.ML;
using SpawnDev.ILGPU.ML.Hub;

/// <summary>
/// `voice-pull-test [cuda|opencl|cpu|parts]` (parts: only where a long text is cut, without a model): Kokoro and its 28 English voices are one pull into an empty folder (340 MB, from the real hub). The engine then speaks without a network, no list offers
/// the model for chat, one that is dropped while it speaks still finishes, and a delete leaves nothing behind.
/// </summary>
internal static class VoicePullChecks
{
    private sealed class NoNetwork : HttpMessageHandler
    {
        public int Asked;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) { Interlocked.Increment(ref Asked); throw new HttpRequestException("no network in this test"); }
    }

    private const string Long = "Mix the flour with the water and a little salt, and let it rest for half an hour while you clean the table. Then fold the dough four times, cover it with a cloth, and leave it in a warm place until it is twice as large as it was before you began.";

    /// <summary>Where a long text is cut: nothing is lost, no part is too long, and no sentence leaves a word or two behind.</summary>
    private static void CheckParts(Action<bool, string> check)
    {
        var wrong = new List<string>();
        foreach (var text in new[] { Long, "Yes. " + Long, "No comma stands anywhere in this one long sentence that goes on and on until nobody remembers how it began or why it was said at all.", new string('a', 300), "One, two." })
            for (var limit = 40; limit <= 400; limit++)
            {
                var parts = new List<string>();
                for (var rest = text; rest.Length > 0; rest = rest[AiVoiceEngine.KokoroPartEnd(rest, limit)..]) parts.Add(rest[..AiVoiceEngine.KokoroPartEnd(rest, limit)]);
                if (string.Concat(parts) != text) wrong.Add($"at {limit} something is lost");
                if (parts.Any(p => p.Length > limit)) wrong.Add($"at {limit} a part has {parts.Max(p => p.Length)} characters");
                // A short sentence of its own is fine, a short rest of one is not.
                for (var i = 0; i < parts.Count; i++)
                    if (parts[i].Trim().Length < 15 && !(parts[i].Trim()[^1] is '.' && (i == 0 || parts[i - 1].Trim()[^1] is '.'))) wrong.Add($"at {limit} '{parts[i].Trim()}' is alone");
            }
        check(wrong.Count == 0, $"a long text is cut where a reader would breathe ({wrong.Count} wrong{string.Concat(wrong.Distinct().Take(4).Select(w => "; " + w))})");
        // What is left over at the end of a chat's answer. The model refuses to say nothing, and the answer would be lost.
        check(!AiVoiceEngine.KokoroHasSound("\U0001F44D") && AiVoiceEngine.KokoroHasSound("Yes."), "an emoji of its own is no part to say");
        // Measured on a GeForce 940MX: three seconds of work for each second, for "Yes." as for a long sentence.
        check((AiVoiceEngine.KokoroPartLimitAt(0), AiVoiceEngine.KokoroPartLimitAt(3), AiVoiceEngine.KokoroPartLimitAt(0.2)) == (80, 75, 400), "a slow chip gets short parts, a fast one long ones");
    }

    public static async Task<int> RunAsync(string[] args)
    {
        var which = args.Length > 1 ? args[1] : "cuda";
        int failures = 0;
        void Check(bool ok, string what) { Console.WriteLine($"TEST: {what}|{(ok ? "PASS" : "FAIL")}"); if (!ok) failures++; }
        const string Text = "Good morning. The bread is ready.";
        CheckParts(Check);
        if (which == "parts") { Console.WriteLine($"RESULTS: Failed: {failures}"); return failures; }

        // SPAWNDEV_AI_VOICE keeps the download for the next run.
        var kept = Environment.GetEnvironmentVariable("SPAWNDEV_AI_VOICE");
        var folder = kept is { Length: > 0 } ? Directory.CreateDirectory(kept).FullName : Directory.CreateTempSubdirectory("voice-pull-").FullName;
        try
        {
            var model = AiVoiceEngine.Kokoro;
            var store = new FileModelStore(folder);
            using (var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan })
            {
                var provider = new HubModelProvider(new HttpClientModelSource(http, store), http, [model]);
                var told = new List<AiPullProgress>();
                await provider.PullAsync(model.Name, p => { told.Add(p); return Task.CompletedTask; });
                Check(told[^1].CompletedBytes == model.ApproxSizeBytes && told[^1].TotalBytes == model.ApproxSizeBytes, $"one pull, and the size is exact ({told[^1].CompletedBytes:N0} of {told[^1].TotalBytes:N0})");
                var lost = new HttpClientModelSource(http, store).CacheKey(model.Repo, model.MoreFiles[^1]);
                await store.RemoveAsync(lost);
                Check(await provider.InstalledAsync(model.Name) == null, "without one of its files it is not installed");
                await provider.PullAsync(model.Name, _ => Task.CompletedTask);
                Check(await store.ExistsAsync(lost) && (await provider.InstalledAsync(model.Name))?.SizeBytes == model.ApproxSizeBytes, "another pull brings the file that was missing");
                Check((await provider.ListAsync()).Count == 0 && await provider.ShowAsync(model.Name) == null, "no list offers it to be asked");
                Check(await provider.InstalledAsync(model.Name) != null, "it is installed");
            }

            using var none = new NoNetwork();
            using var offline = new HttpClient(none);
            var source = new HttpClientModelSource(offline, store);
            using (var context = MLContext.Create().ToContext())
            using (var acc = which switch
            {
                "opencl" => context.Devices.First(d => d.AcceleratorType == AcceleratorType.OpenCL).CreateAccelerator(context),
                "cpu" => MLContext.CreateCpuAccelerator(context),
                _ => context.Devices.First(d => d.AcceleratorType == AcceleratorType.Cuda).CreateAccelerator(context),
            })
            using (var engine = new AiVoiceEngine(source, offline, acc))
            {
                string Free() => acc is ILGPU.Runtime.Cuda.CudaAccelerator cuda ? $"{cuda.GetFreeMemory() / 1e6:F0} MB free" : "free memory unknown";
                Console.WriteLine($"before: {Free()}");
                var clock = Stopwatch.StartNew();
                var first = await engine.SpeakWithVoiceAsync(Text, AiVoiceEngine.DefaultKokoroVoiceId);
                Console.WriteLine($"first: {first.DurationSeconds:F2} s of sound after {clock.Elapsed.TotalSeconds:F1} s, {Free()}");
                clock.Restart();
                var second = await engine.SpeakWithVoiceAsync(Text, AiVoiceEngine.DefaultKokoroVoiceId);
                Console.WriteLine($"again: {second.DurationSeconds:F2} s of sound after {clock.Elapsed.TotalSeconds:F1} s, {Free()}");
                clock.Restart();
                var longest = await engine.SpeakWithVoiceAsync(Long, AiVoiceEngine.DefaultKokoroVoiceId);
                Console.WriteLine($"{Long.Length} characters: {longest.DurationSeconds:F2} s of sound after {clock.Elapsed.TotalSeconds:F1} s, {Free()}");
                // In one go this was too much for a slow chip: Windows reset its driver, and nothing worked any more.
                Check(longest.DurationSeconds is > 10 and < 25 && longest.SpokenText == Long, $"a long text is said to its end ({longest.DurationSeconds:F2} s)");
                var loud = Math.Sqrt(first.Samples.Average(s => (double)s * s));
                Check(first.DurationSeconds is > 1.5 and < 5 && loud > 0.01, $"it speaks without a network ({first.DurationSeconds:F2} s, {loud:F3} rms)");
                foreach (var voice in AiVoiceEngine.KokoroVoiceIds.Where(v => v != AiVoiceEngine.DefaultKokoroVoiceId).Take(2))
                    Check((await engine.SpeakWithVoiceAsync("Good morning.", voice)).Samples.Length > 0, $"{voice} speaks, too");
                // A chat that needs the room drops the voice, at any moment. What is being spoken then has to be finished, or begun anew.
                var wrong = new List<string>();
                foreach (var wait in new[] { 0, 1, 50, 400, 1500 })
                    try
                    {
                        var speaking = engine.SpeakWithVoiceAsync(Text, AiVoiceEngine.DefaultKokoroVoiceId);
                        await Task.Delay(wait);
                        await engine.EvictAsync();
                        if (engine.IsLoaded && speaking.IsCompleted) wrong.Add($"after {wait} ms it is still loaded");
                        if ((await speaking).Samples.Length != first.Samples.Length) wrong.Add($"after {wait} ms: another length");
                    }
                    catch (Exception ex) { wrong.Add($"after {wait} ms: {ex.GetType().Name} {ex.Message}"); }
                Check(wrong.Count == 0, $"a voice that is dropped while it speaks still finishes ({string.Join("; ", wrong)})");
            }
            Check(none.Asked == 0, $"nothing was asked of the network ({none.Asked} requests)");
            if (kept is { Length: > 0 }) return failures;
            var again = new HubModelProvider(source, offline, [model]);
            Check(await again.DeleteAsync(model.Name) && Directory.GetFiles(folder).Length == 0, $"a delete leaves nothing behind ({Directory.GetFiles(folder).Length} files)");
        }
        finally
        {
            if (kept is not { Length: > 0 }) Directory.Delete(folder, true);
            Console.WriteLine($"RESULTS: Failed: {failures}");
        }
        return failures;
    }
}
