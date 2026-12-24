using ILGPU.Runtime;
using SpawnDev.AI.Server;
using SpawnDev.ILGPU.ML;
using SpawnDev.ILGPU.ML.Hub;

/// <summary>
/// `speech-pull-test [cuda|opencl|cpu]`: whisper-tiny is three files. One pull into an empty folder brings them all (154 MB, from the real hub) with one progress that only grows, the
/// engine then hears without a network, no list offers the model for chat, a second pull asks nobody, and a delete leaves nothing behind.
/// </summary>
internal static class SpeechPullChecks
{
    private sealed class NoNetwork : HttpMessageHandler
    {
        public int Asked;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) { Interlocked.Increment(ref Asked); throw new HttpRequestException("no network in this check: " + request.RequestUri); }
    }

    public static async Task<int> RunAsync(string[] args)
    {
        var which = args.Length > 1 ? args[1] : "cuda";
        int failures = 0;
        void Check(bool ok, string what) { Console.WriteLine($"TEST: {what}|{(ok ? "PASS" : "FAIL")}"); if (!ok) failures++; }

        var folder = Directory.CreateTempSubdirectory("speech-pull-").FullName;
        try
        {
            var model = AiSpeechEngine.WhisperTiny;
            var store = new FileModelStore(folder);
            using (var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan })
            {
                var provider = new HubModelProvider(new HttpClientModelSource(http, store), http, [model]);
                long asked = 0;
                provider.RefusePull = (_, missing, _) => { asked = missing; return Task.FromResult<string?>(null); };
                var told = new List<AiPullProgress>();
                await provider.PullAsync(model.Name, p => { told.Add(p); return Task.CompletedTask; });
                Check(asked == model.ApproxSizeBytes, $"the host is asked about the whole size ({asked:N0})");
                Check(told.Zip(told.Skip(1)).All(p => p.First.CompletedBytes <= p.Second.CompletedBytes) && told.Count > 3, $"the progress only grows ({told.Count} reports)");
                Check(told.All(p => p.TotalBytes == model.ApproxSizeBytes) && told[^1].CompletedBytes == model.ApproxSizeBytes, $"of one total, which is the exact size ({told[^1].CompletedBytes:N0} of {string.Join(", ", told.Select(p => p.TotalBytes).Distinct())})");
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
            using (var engine = new AiSpeechEngine(source, offline, acc))
            {
                var (samples, rate) = SpeechMergedChecks.ReadWav16(SpeechMergedChecks.FindFixture());
                var heard = await engine.TranscribeAsync(samples, rate);
                Check(heard.Text.Contains("public domain") && engine.UsesMergedDecoder && none.Asked == 0, $"the engine hears without a network ('{heard.Text}', {none.Asked} requests)");
                // A chat that needs the room drops the speech model, at any moment. What is being heard then has to be finished, or begun anew.
                var wrong = new List<string>();
                foreach (var wait in new[] { 0, 1, 50, 400, 1500 })
                    try
                    {
                        var hearing = engine.TranscribeAsync(samples, rate);
                        await Task.Delay(wait);
                        await engine.EvictAsync();
                        if (engine.IsLoaded && hearing.IsCompleted) wrong.Add($"after {wait} ms it is still loaded");
                        if ((await hearing).Text != heard.Text) wrong.Add($"after {wait} ms: another text");
                    }
                    catch (Exception ex) { wrong.Add($"after {wait} ms: {ex.GetType().Name} {ex.Message}"); }
                Check(wrong.Count == 0, $"a model that is dropped while it hears still answers ({string.Join("; ", wrong)})");
                // Another model takes its place: the host is asked for room when the first one is gone, or it would count the kind as loaded and make none. The other
                // one is not there (no network), so its load fails after that, and the first one has to come back.
                var there = new List<bool>();
                await engine.TranscribeAsync(samples, rate);
                engine.EvictOtherKind = () => { there.Add(engine.IsLoaded); return Task.CompletedTask; };
                engine.ModelRepo = "nobody/whisper-larger";
                var failed = false;
                try { await engine.TranscribeAsync(samples, rate); } catch (Exception) { failed = true; }
                engine.ModelRepo = ModelHub.KnownModels.WhisperTiny;
                Check(failed && there.Count > 0 && !there.Contains(true) && (await engine.TranscribeAsync(samples, rate)).Text == heard.Text, $"room for another model is asked for once the first one is gone ({string.Join(", ", there)})");
            }
            var before = none.Asked; // the larger model above was asked for in vain
            var again = new HubModelProvider(source, offline, [model]);
            await again.PullAsync(model.Name, _ => Task.CompletedTask);
            Check(none.Asked == before, $"nor does a second pull need one ({none.Asked - before} requests)");
            Check(await again.DeleteAsync(model.Name) && Directory.GetFiles(folder).Length == 0, $"a delete leaves nothing behind ({string.Join(", ", Directory.GetFiles(folder).Select(Path.GetFileName))})");
            Check(!await again.DeleteAsync(model.Name), "and there is nothing to delete after that");
        }
        finally { Directory.Delete(folder, true); }
        Console.WriteLine($"RESULTS: Failed: {failures}");
        return failures;
    }
}
