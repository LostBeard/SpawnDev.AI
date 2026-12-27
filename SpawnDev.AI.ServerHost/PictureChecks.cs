using ILGPU;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using ILGPU.Runtime;
using SpawnDev.AI;
using SpawnDev.AI.Server;
using SpawnDev.ILGPU.ML;
using SpawnDev.ILGPU.ML.Hub;
using SpawnDev.ILGPU.ML.Pipelines;

/// <summary>
/// `picture-test [toy|sd-turbo|flux2-klein|files] [cuda|opencl|cpu] [folder]`: <see cref="AiImageEngine"/> draws what the pipeline draws, tells how far it is, says what a model cannot do, can be stopped
/// and goes on after it, finishes when it is dropped meanwhile, and makes room for the model it is about to load. `toy` (default) needs no download and no room; `files` compares the sizes of the
/// downloads with Hugging Face. The pictures go to the folder, if one is given.
/// </summary>
internal static class PictureChecks
{
    private const string Words = "a photo of a red fox in the snow";

    private sealed class Answer : IAiServerTransport
    {
        public int Status; public JsonElement Body;
        public CancellationToken Aborted => default;
        public Task WriteJsonAsync(int statusCode, object payload) { Status = statusCode; Body = JsonSerializer.SerializeToElement(payload); return Task.CompletedTask; }
        public Task WriteTextAsync(int statusCode, string text) => throw new NotSupportedException();
        public Task StartEventStreamAsync(AiEventStreamKind kind) => throw new NotSupportedException();
        public Task WriteEventAsync(string? eventName, object payload) => throw new NotSupportedException();
        public Task WriteRawAsync(string text) => throw new NotSupportedException();
        public string Error => Body.TryGetProperty("error", out var error) ? error.GetProperty("message").GetString()! : "";
    }

    public static async Task<int> RunAsync(string[] args)
    {
        var (what, chip, folder) = (args.Length > 1 ? args[1] : "toy", args.Length > 2 ? args[2] : "cuda", args.Length > 3 ? Directory.CreateDirectory(args[3]).FullName : null);
        int failures = 0;
        void Check(bool ok, string name) { Console.WriteLine($"TEST: {name}|{(ok ? "PASS" : "FAIL")}"); if (!ok) failures++; }
        try
        {
            if (what == "files") await FilesAsync(Check);
            else await DrawAsync(what, chip, folder, Check);
        }
        catch (Exception ex) { Check(false, $"it runs to its end ({ex})"); }
        Console.WriteLine($"RESULTS: Failed: {failures}");
        return failures;
    }

    private static async Task FilesAsync(Action<bool, string> check)
    {
        using var http = new HttpClient();
        foreach (var model in new[] { AiImageEngine.SdTurbo, AiImageEngine.Flux2Klein })
        {
            using var told = JsonDocument.Parse(await http.GetStringAsync($"https://huggingface.co/api/models/{model.Repo}?blobs=true"));
            var sizes = told.RootElement.GetProperty("siblings").EnumerateArray().ToDictionary(f => f.GetProperty("rfilename").GetString()!, f => f.GetProperty("size").GetInt64());
            var sum = model.MoreFiles.Append(model.File).Sum(f => sizes.GetValueOrDefault(f, -1_000_000_000_000));
            check(sum == model.ApproxSizeBytes, $"{model.Name} is {model.ApproxSizeBytes:N0} bytes in {model.MoreFiles.Count + 1} files (there: {sum:N0})");
        }
    }

    /// <summary>Bytes to floats and back, on the chip: exactly what .NET makes of them, for every byte in every place.</summary>
    private static async Task PixelsAsync(Accelerator acc, Action<bool, string> check)
    {
        var bytes = new byte[4 * 40_000];
        new Random(7).NextBytes(bytes);
        for (var i = 0; i < 4 * 256; i++) bytes[i] = (byte)(i / 4);
        using var kernels = new PixelKernels(acc);
        using var packed = acc.Allocate1D(MemoryMarshal.Cast<byte, int>(bytes).ToArray());
        using var picture = acc.Allocate1D<float>(3 * packed.Length);
        using var back = acc.Allocate1D<int>(packed.Length);
        kernels.Unpack(packed.View, picture.View);
        kernels.Pack(picture.View, back.View);
        await acc.SynchronizeAsync();
        var floats = await picture.CopyToHostAsync<float>(0, picture.Length);
        check(floats.Select((v, i) => v == bytes[i / 3 * 4 + i % 3] / 255f).All(same => same), "pixels go to the chip exactly");
        var again = MemoryMarshal.AsBytes((await back.CopyToHostAsync<int>(0, back.Length)).AsSpan()).ToArray();
        check(again.Select((b, i) => b == (i % 4 == 3 ? 255 : bytes[i])).All(same => same), "and come back as they were, without what shone through");

        // What a model draws lies between the bytes, and beyond both ends. It becomes the byte that the pipelines make of it.
        var drawn = Enumerable.Range(0, 30_000).Select(i => (i - 1000) / 28_000f).ToArray();
        using var between = acc.Allocate1D(drawn);
        using var levels = acc.Allocate1D<int>(drawn.Length / 3);
        kernels.Pack(between.View, levels.View);
        await acc.SynchronizeAsync();
        var made = MemoryMarshal.AsBytes((await levels.CopyToHostAsync<int>(0, levels.Length)).AsSpan()).ToArray();
        var off = drawn.Select((v, i) => Math.Abs(made[i / 3 * 4 + i % 3] - Math.Clamp(v * 255.0, 0, 255))).Max();
        check(off < 0.501, $"what lies between two bytes becomes the nearer one ({off:F4} away at most)");
    }

    private static async Task DrawAsync(string what, string chip, string? folder, Action<bool, string> check)
    {
        var toy = what == "toy";
        var temporary = toy ? Directory.CreateTempSubdirectory("picture-test-").FullName : null;
        try
        {
            var store = temporary != null ? new FileModelStore(temporary) : FileModelStore.Default();
            using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
            var source = new HttpClientModelSource(http, store);
            if (toy) foreach (var (file, bytes) in ToyPainter.Files) await store.PutAsync(source.CacheKey(ToyPainter.Repo, file), new MemoryStream(bytes));

            using var context = MLContext.Create().ToContext();
            using var acc = chip switch
            {
                "opencl" => context.Devices.First(d => d.AcceleratorType == AcceleratorType.OpenCL).CreateAccelerator(context),
                "cpu" => MLContext.CreateCpuAccelerator(context),
                _ => context.Devices.First(d => d.AcceleratorType == AcceleratorType.Cuda).CreateAccelerator(context),
            };
            string Free() => acc.TryGetFreeMemory(out var free) ? $"{free / 1e6:F0} MB free" : "free memory unknown";
            Console.WriteLine($"{what} on {acc.Name}, {Free()}");

            // As it was drawn before there was a second family: the pipeline alone, one step, no guidance.
            byte[]? before = null;
            if (what != "flux2-klein")
                using (var pipe = await ImageGenerationPipeline.CreateAsync(acc, source, toy ? ToyPainter.Repo : ModelHub.KnownModels.SDTurbo))
                {
                    (pipe.NumInferenceSteps, pipe.GuidanceScale, pipe.Seed) = (1, 0f, 7);
                    before = (await pipe.RunAsync(new ImageGenerationInput { Prompt = Words })).ImageRGBA;
                }

            await PixelsAsync(acc, check);

            using var engine = new AiImageEngine(source, http, acc) { DefaultModel = what };
            if (toy) engine.Models.AddRange([new("toy", ToyPainter.Repo) { NeededBytes = 10_000_000 }, new("larger", ToyPainter.Repo) { NeededBytes = 20_000_000 }]);
            var rooms = new List<string>();
            engine.EvictOtherKind = () => { rooms.Add($"{engine.LoadingModel} {engine.NeededBytes} {(engine.IsLoaded ? "there" : "to load")}"); return Task.CompletedTask; };
            var option = engine.Resolve(what)!;

            async Task<AiGeneratedImage> Draw(string name, AiImageRequest request)
            {
                var clock = Stopwatch.StartNew();
                var made = await engine.GenerateAsync(request);
                Console.WriteLine($"{name}: {made.Width}x{made.Height} after {clock.Elapsed.TotalSeconds:F1} s ({made.InferenceMs / 1000:F1} s of it drawing), {Free()}");
                if (folder != null) await File.WriteAllBytesAsync(Path.Combine(folder, $"{what}-{name}.png"), PngEncoder.EncodeRgba(made.Rgba, made.Width, made.Height));
                return made;
            }

            var stages = new List<string>();
            var first = await Draw("first", new(Words) { Seed = 7, Progress = p => stages.Add($"{p.Stage} {p.Step}/{p.Steps}") });
            var steps = option.Steps;
            check((first.Width, first.Height, first.Rgba.Length, first.Seed, first.Model) == (512, 512, 512 * 512 * 4, 7, what), $"it draws a picture ({first.Width}x{first.Height}, seed {first.Seed}, {first.Model})");
            check(first.Rgba.Chunk(4).Select(p => (p[0], p[1], p[2])).Distinct().Count() > 1000, "which has many colours");
            if (before != null) check(before.AsSpan().SequenceEqual(first.Rgba), "byte for byte what the pipeline alone draws");
            check(stages.Where(s => s.StartsWith("Drawing")).SequenceEqual(Enumerable.Range(1, steps).Select(i => $"Drawing {i}/{steps}")) && stages[0] == $"Reading 0/{steps}" && stages[^1] == $"Finishing 0/{steps}", $"it tells how far it is ({string.Join(", ", stages)})");

            var again = await engine.GenerateAsync(Words, seed: 7);
            check(again.Rgba.AsSpan().SequenceEqual(first.Rgba), "the same seed draws the same picture, also through the older call");
            check(!(await Draw("seed-8", new(Words) { Seed = 8 })).Rgba.AsSpan().SequenceEqual(first.Rgba), "another seed another one");
            check(!(await Draw("other-words", new("two blue boats on a lake") { Seed = 7 })).Rgba.AsSpan().SequenceEqual(first.Rgba), "other words another one");
            var small = await Draw("256", new(Words) { Seed = 7, Width = 256, Height = 256 });
            check((small.Width, small.Height) == (256, 256), "a smaller size");
            check(rooms[0] == $"{what} {option.NeededBytes} to load" && rooms.Skip(1).All(r => r == $"{what} {option.NeededBytes} there"), $"room was asked for once, for the size of this model ({rooms[0]})");

            // Stopped at every point it tells of. The gate has to be free afterwards, and the pipeline sound.
            var wrong = new List<string>();
            foreach (var stop in stages.Distinct())
            {
                using var cancel = new CancellationTokenSource();
                try { await engine.GenerateAsync(new AiImageRequest(Words) { Seed = 7, Progress = p => { if ($"{p.Stage} {p.Step}/{p.Steps}" == stop) cancel.Cancel(); } }, cancel.Token); if (cancel.IsCancellationRequested) wrong.Add($"at {stop} it went on"); }
                catch (OperationCanceledException) { }
                if (!(await engine.GenerateAsync(new AiImageRequest(Words) { Seed = 7 })).Rgba.AsSpan().SequenceEqual(first.Rgba)) wrong.Add($"after {stop} the picture is another one");
            }
            check(wrong.Count == 0, $"it can be stopped, and draws the same picture afterwards ({stages.Distinct().Count()} points; {string.Join("; ", wrong)})");
            using (var cancel = new CancellationTokenSource())
            {
                var drawing = engine.GenerateAsync(new AiImageRequest(Words) { Seed = 7, Progress = p => { if (p.Stage == AiImageStage.Drawing) cancel.Cancel(); } });
                var waiting = engine.GenerateAsync(new AiImageRequest(Words) { Seed = 7 }, cancel.Token);
                var stopped = false;
                try { await waiting; } catch (OperationCanceledException) { stopped = true; }
                check(stopped && (await drawing).Rgba.AsSpan().SequenceEqual(first.Rgba), "one that waits can be stopped, and the one before it is finished");
            }

            // A chat that needs the room drops the model, at any moment.
            wrong.Clear();
            foreach (var wait in new[] { 0, 1, 20, 100, 400 })
                try
                {
                    var drawing = engine.GenerateAsync(new AiImageRequest(Words) { Seed = 7 });
                    await Task.Delay(wait);
                    await engine.EvictAsync();
                    if (!(await drawing).Rgba.AsSpan().SequenceEqual(first.Rgba)) wrong.Add($"after {wait} ms another picture");
                }
                catch (Exception ex) { wrong.Add($"after {wait} ms: {ex.GetType().Name} {ex.Message}"); }
            await engine.EvictAsync();
            check(wrong.Count == 0 && !engine.IsLoaded, $"dropped while it draws, it still finishes ({string.Join("; ", wrong)})");
            if (!toy)
            {
                // Is NeededBytes what it takes? Other models make room for that much, so less is an overflow, and much more drops them for nothing.
                acc.ReclaimDeviceMemory(long.MaxValue);
                long atRest = acc.AllocatedDeviceBytes, peak = 0;
                using var enough = new CancellationTokenSource();
                var look = Task.Factory.StartNew(() => { while (!enough.IsCancellationRequested) { peak = Math.Max(peak, acc.AllocatedDeviceBytes - atRest); Thread.Sleep(1); } }, TaskCreationOptions.LongRunning);
                for (int i = 0; i < 2; i++) await engine.GenerateAsync(new AiImageRequest(Words) { Seed = 7 });
                peak = Math.Max(peak, acc.AllocatedDeviceBytes - atRest);
                enough.Cancel();
                await look;
                check(peak <= engine.NeededBytes && peak > engine.NeededBytes * 0.8, $"it takes what it says: {peak:N0} bytes at most, and {engine.NeededBytes:N0} are asked for");
                await engine.EvictAsync();
            }

            async Task<string> Refused(AiImageRequest request) { try { await engine.GenerateAsync(request); return "nothing"; } catch (Exception ex) { return $"{ex.GetType().Name}: {ex.Message}"; } }
            var size = await Refused(new(Words) { Width = 300, Height = 300 });
            check(size.StartsWith("ArgumentException") && size.Contains("300x300"), $"a size it cannot draw ({size})");
            check((await Refused(new(Words) { Model = "nobody" })).StartsWith("FileNotFoundException"), "a model that is not there");
            // What it took on an RTX 4070, in MB (2026-12-27, SpawnDev.AI 1.6.0). The room must be enough, and not much more than that.
            var flux = AiImageEngine.Known.Single(m => m.Family == AiImageFamily.Flux2);
            var off = new List<string>();
            foreach (var (w, h, pictures, took) in new[] { (512, 512, 0, 5881), (768, 768, 0, 6369), (1024, 576, 0, 6369), (1024, 1024, 0, 7031), (512, 512, 1, 7995), (1024, 1024, 1, 10519), (1024, 1024, 3, 13184) })
            {
                var room = (flux.NeededBytes + flux.BeyondBytes(w, h, [.. Enumerable.Repeat(new AiImageInput(w, h, []), pictures)])) / 1e6;
                if (room < took || room > took * 1.1) off.Add($"{w}x{h} with {pictures} pictures: {room:F0} for {took}");
            }
            // The pipeline makes a picture of more than 1024x1024 pixels smaller first.
            var large = flux.BeyondBytes(0, 0, [new(4096, 2048, [])]) / (double)flux.BeyondBytes(1024, 1024, [new(1024, 1024, [])]);
            check(off.Count == 0 && flux.BeyondBytes(256, 256, []) == 0 && large is > 0.95 and <= 1, $"the room grows with the picture and with those to change ({string.Join("; ", off)})");
            var given = new AiImageInput(64, 64, new byte[64 * 64 * 4]);
            var many = await Refused(new(Words) { References = [.. Enumerable.Repeat(given, option.MaxReferences + 1)] });
            check(many.StartsWith("ArgumentException"), $"more pictures than it takes ({many})");
            engine.Models.Add(new("nowhere", ToyPainter.Repo) { Family = AiImageFamily.Flux2 }); // without its files, so nothing is downloaded if this fails
            var tooLarge = await Refused(new(Words) { Model = "nowhere", References = [new(4096, 4096, []) { Put = _ => { } }, new(16, 16, []) { Put = _ => { } }] });
            check(tooLarge.StartsWith("ArgumentException") && tooLarge.Contains((4096 * 4096 + 256).ToString("N0")), $"more pixels than should be on the chip beside a model ({tooLarge})");
            check(!engine.IsLoaded, "and none of these loaded a model");

            // Pictures that are on the chip, as the browser's worker has them.
            static Action<MemoryBuffer1D<int, Stride1D.Dense>> Put(byte[] rgba) => there => there.CopyFromCPU(MemoryMarshal.Cast<byte, int>(rgba).ToArray());
            byte[] taken = [];
            Func<MemoryBuffer1D<int, Stride1D.Dense>, Task> take = async there => taken = MemoryMarshal.AsBytes((await there.CopyToHostAsync<int>(0, there.Length)).AsSpan()).ToArray();
            if (option.Family == AiImageFamily.StableDiffusion)
            {
                var bytes = await engine.GenerateAsync(new AiImageRequest(Words) { Seed = 7, Take = take });
                check(taken.Length == 0 && bytes.Rgba.AsSpan().SequenceEqual(first.Rgba), "a pipeline that only hands out bytes does so when it is asked for the chip's");
                // The room is asked for before the files are looked for, so a model that is not there does for this.
                engine.Models.Add(option with { Name = "elsewhere", Family = AiImageFamily.Flux2 });
                rooms.Clear();
                await engine.EvictAsync();
                await Refused(new(Words) { Model = "elsewhere", Take = take, References = [new(1024, 512, []) { Put = Put([]) }, new(300, 200, []) { Put = Put([]) }, given] });
                var room = option.NeededBytes + 12 * (1024 * 512 + 300 * 200) + 4 * 1024 * 512 + 16 * 1024 * 1024
                    + engine.Resolve("elsewhere")!.BeyondBytes(0, 0, [new(1024, 512, []), new(300, 200, []), given]);
                check(rooms.SequenceEqual([$"elsewhere {room} to load"]) && engine.NeededBytes == engine.Resolve(null)!.NeededBytes, $"the room for the pictures on the chip is asked for with the model's ({string.Join(", ", rooms)}; {room})");
            }
            else
            {
                long Used() => acc.AllocatedDeviceBytes - acc.ReclaimableDeviceBytes();
                await engine.EvictAsync();
                var empty = Used();
                AiImageInput old = new(first.Width, first.Height, first.Rgba), there = new(first.Width, first.Height, []) { Put = Put(first.Rgba) };
                var plain = await engine.GenerateAsync(new AiImageRequest(Words) { Seed = 7, Take = take });
                check(plain.Rgba.Length == 0 && taken.AsSpan().SequenceEqual(first.Rgba), "taken from the chip, the picture is byte for byte the same");
                var bytes = await engine.GenerateAsync(new AiImageRequest("make the fox blue") { Seed = 7, References = [old] });
                Console.WriteLine($"on the chip: {empty / 1e6:F0} MB without the model, {Used() / 1e6:F0} MB after the first changed picture");
                taken = [];
                bool gone = true;
                await engine.GenerateAsync(new AiImageRequest("make the fox blue") { Seed = 7, References = [there], Take = async b => { var drop = engine.EvictAsync(); await Task.Delay(300); gone = drop.IsCompleted; await take(b); } });
                check(taken.AsSpan().SequenceEqual(bytes.Rgba), "and so is one that was changed, from a picture on the chip");
                check(!gone, "a model that is to be dropped stays until the pixels are taken");
                // What the model keeps for the next picture depends on what it did before, so only the second time through tells whether something is left behind each time.
                var used = new List<long>();
                var slowest = 0d;
                for (var round = 0; round < 3; round++)
                {
                    foreach (var stop in new[] { AiImageStage.Reading, AiImageStage.Drawing, AiImageStage.Finishing })
                    {
                        using var cancel = new CancellationTokenSource();
                        var since = Stopwatch.StartNew();
                        taken = [];
                        var stopped = false;
                        try { await engine.GenerateAsync(new AiImageRequest("make the fox blue") { Seed = 7, References = [there], Take = take, Progress = p => { if (p.Stage == stop && !cancel.IsCancellationRequested) { since.Restart(); cancel.Cancel(); } } }, cancel.Token); }
                        catch (OperationCanceledException) { stopped = true; }
                        Console.WriteLine($"  stopped at {stop}: {since.Elapsed.TotalSeconds:F2} s after it was asked to, {Used() / 1e6:F0} MB");
                        if (stop != AiImageStage.Finishing) slowest = Math.Max(slowest, since.Elapsed.TotalSeconds);
                        check(stopped && taken.Length == 0, $"stopped at {stop}, nothing is taken");
                    }
                    var failed = await Refused(new("make the fox blue") { References = [there with { Put = _ => throw new IOException("no pixels") }] });
                    check(failed.Contains("no pixels"), $"what goes wrong with the pixels is said ({failed})");
                    await engine.GenerateAsync(new AiImageRequest("make the fox blue") { Seed = 7, References = [there], Take = take });
                    check(taken.AsSpan().SequenceEqual(bytes.Rgba), "and the next one is drawn as before");
                    used.Add(Used());
                }
                check(slowest < 1, $"it stops soon after it is asked to ({slowest:F2} s at the most)");
                // At most two of a round's pictures reach the pixels. What SpawnDev.ILGPU.ML 5.8.86 leaves for each of them: see AiImageEngine.MostLeftBehind.
                var most = engine.MostLeftBehind;
                engine.MostLeftBehind = 1;
                await engine.GenerateAsync(new AiImageRequest(Words) { Seed = 7, Take = take });
                check(!engine.IsLoaded && Used() <= empty + 1_000_000 && taken.AsSpan().SequenceEqual(first.Rgba), "before too much of that is there the model goes");
                engine.MostLeftBehind = most;
                await engine.GenerateAsync(new AiImageRequest(Words) { Seed = 7, Take = take });
                check(engine.IsLoaded && taken.AsSpan().SequenceEqual(first.Rgba), "and it comes back for the next picture, which is the same");
                await engine.EvictAsync();
                check(used[2] - used[1] <= 2 * (4L << 20) && Used() <= empty + 1_000_000, $"nothing of what was stopped or failed is left on the chip ({string.Join(", ", used.Select(u => $"{u:N0}"))} bytes after each round; without the model {empty:N0} before, {Used():N0} after)");
            }

            if (toy)
            {
                rooms.Clear();
                await engine.GenerateAsync(new AiImageRequest(Words) { Seed = 7 });
                await engine.GenerateAsync(new AiImageRequest(Words) { Seed = 7, Model = "larger" });
                check(rooms.SequenceEqual(["toy 10000000 to load", "larger 20000000 to load"]), $"another model asks for its own room, once the first one is gone ({string.Join(", ", rooms)})");
            }
            else if (option.MaxReferences > 0)
            {
                var changed = await Draw("changed", new("make the fox blue") { Seed = 7, References = [new(first.Width, first.Height, first.Rgba)] });
                check((changed.Width, changed.Height) == (512, 512) && !changed.Rgba.AsSpan().SequenceEqual(first.Rgba), "it changes a picture");
                var wide = await Draw("wide", new(Words) { Seed = 7, Width = 1024, Height = 576 });
                check((wide.Width, wide.Height) == (1024, 576), "it draws a wide one");

                // A chat beside it, and a picture that is larger than the last one (Worf, 2026-12-27: 11,485 MB were taken with a budget of 10,444).
                await engine.EvictAsync();
                acc.ReclaimDeviceMemory(long.MaxValue);
                var others = acc.AllocatedDeviceBytes;
                await using (var residency = new ModelResidency(acc) { BudgetBytes = others + 10_450_000_000, Log = Console.WriteLine })
                {
                    MemoryBuffer1D<long, Stride1D.Dense>? chat = null;
                    residency.Register("chat", () => chat != null, () => 4_400_000_000, () => { chat?.Dispose(); chat = null; return Task.FromResult(true); });
                    residency.Register("image", () => engine.IsLoaded, () => engine.NeededBytes, async () => { await engine.EvictAsync(); return true; });
                    var hook = engine.EvictOtherKind;
                    var asked1 = new List<long>();
                    engine.EvictOtherKind = () => { asked1.Add(engine.MoreBytes); return residency.EnsureRoomForAsync("image", engine.MoreBytes); };
                    long most = 0;
                    using var done = new CancellationTokenSource();
                    var watch = Task.Factory.StartNew(() => { while (!done.IsCancellationRequested) { most = Math.Max(most, acc.AllocatedDeviceBytes - others); Thread.Sleep(1); } }, TaskCreationOptions.LongRunning);
                    chat = acc.Allocate1D<long>(4_400_000_000 / 8);
                    await engine.GenerateAsync(new AiImageRequest(Words) { Seed = 7 });
                    var both = chat != null;
                    await engine.GenerateAsync(new AiImageRequest(Words) { Seed = 7 });
                    both &= chat != null;
                    await engine.GenerateAsync(new AiImageRequest(Words) { Seed = 7, Width = 1024, Height = 1024 });
                    var gone = chat == null;
                    await engine.GenerateAsync(new AiImageRequest(Words) { Seed = 7, Width = 1024, Height = 1024 });
                    done.Cancel();
                    await watch;
                    check(both, "a chat stays beside a picture of the usual size");
                    check(gone && most <= 10_450_000_000, $"and makes room for a larger one: {most:N0} bytes at most with a budget of 10,450,000,000");
                    check(asked1.SequenceEqual([0, option.WorkingBytes, 1_170_000_000 + option.WorkingBytes, option.WorkingBytes]), $"it asks for what it does not have yet ({string.Join(", ", asked1)})");
                    chat?.Dispose();
                    engine.EvictOtherKind = hook;
                }
            }

            var provider = new HubModelProvider(source, http, [AiImageEngine.SdTurbo, AiImageEngine.Flux2Klein]);
            await using var registry = new ModelRegistry(provider, acc, 512);
            var router = new AiApiRouter(new AiChatEngine(registry)) { Images = engine };
            async Task<Answer> Ask(object body, string route = "/v1/images/generations") { var answer = new Answer(); await router.TryHandleAsync("POST", route, JsonSerializer.SerializeToElement(body), answer); return answer; }
            var asked = await Ask(new { prompt = Words, seed = 7, size = "512x512" });
            var png = asked.Status == 200 ? asked.Body.GetProperty("data")[0].GetProperty("b64_json").GetBytesFromBase64() : [];
            check(png.AsSpan().SequenceEqual(PngEncoder.EncodeRgba(first.Rgba, first.Width, first.Height)), $"POST /v1/images/generations answers with the same picture ({asked.Status} {asked.Error})");
            foreach (var (body, status, words) in new (object, int, string)[]
            {
                (new { prompt = Words, size = "300x300" }, 400, "300x300"), (new { prompt = Words, size = "large" }, 400, "512x512"), (new { prompt = "" }, 400, "prompt"), (new { prompt = Words, model = "nobody" }, 404, "nobody"),
            })
            {
                var answer = await Ask(body);
                check(answer.Status == status && answer.Error.Contains(words), $"{JsonSerializer.Serialize(body)}: {answer.Status} {answer.Error}");
            }
            check((await provider.ListAsync()).Count == 0, "no list offers it to be asked");

            // Changing pictures through the API. What is wrong with a request is said before a model is loaded, so any name will do for one that can.
            var changer = option.MaxReferences > 0 ? option : option with { Name = "changer", Family = AiImageFamily.Flux2 };
            if (changer != option) engine.Models.Add(changer);
            var drawn = PngEncoder.EncodeRgba(first.Rgba, first.Width, first.Height);
            var read = AiImageInput.FromPng(drawn);
            check((read.Width, read.Height) == (512, 512) && read.Rgba.AsSpan().SequenceEqual(first.Rgba), "a PNG file is read as it was written");
            var url = "data:image/png;base64," + Convert.ToBase64String(drawn);
            var huge = drawn.ToArray();
            (huge[16], huge[20]) = (0x7F, 0x7F);
            foreach (var (body, words) in new (object, string)[]
            {
                (new { prompt = Words, model = changer.Name }, "'images' is required"), (new { prompt = Words, model = changer.Name, images = new[] { new { image_url = "https://example.com/a.png" } } }, "not fetched"),
                (new { prompt = Words, model = changer.Name, image = "no base64!" }, "base64"), (new { prompt = Words, model = changer.Name, image = Convert.ToBase64String("GIF89a, or something else that is no PNG"u8) }, "PNG"),
                (new { prompt = Words, model = changer.Name, image = Convert.ToBase64String(drawn.AsSpan(0, drawn.Length / 2)) }, "PNG file"), (new { prompt = Words, model = changer.Name, image = Convert.ToBase64String(huge) }, "too large"),
                (new { prompt = Words, model = changer.Name, image = url, mask = url }, "'mask'"), (new { prompt = Words, model = changer.Name, image = Enumerable.Repeat(url, changer.MaxReferences).Append("no PNG") }, $"up to {changer.MaxReferences} pictures"), // counted before any is decoded
            })
            {
                var answer = await Ask(body, "/v1/images/edits");
                check(answer.Status == 400 && answer.Error.Contains(words), $"/v1/images/edits: {answer.Status} {answer.Error}");
            }
            if (option.MaxReferences == 0) check((await Ask(new { prompt = Words, model = what, image = url }, "/v1/images/edits")) is { Status: 400 } cannot && cannot.Error.Contains("cannot change"), "a model that cannot change pictures says so");
            check((await Ask(new { prompt = Words, model = "nobody", image = url }, "/v1/images/edits")).Status == 404, "a model that is not there");
            if (option.MaxReferences > 0)
            {
                var edited = await Ask(new { prompt = "make the fox blue", seed = 7, images = new[] { new { image_url = url } } }, "/v1/images/edits");
                var blue = await engine.GenerateAsync(new AiImageRequest("make the fox blue") { Seed = 7, References = [new(first.Width, first.Height, first.Rgba)] });
                check(edited.Status == 200 && edited.Body.GetProperty("data")[0].GetProperty("b64_json").GetBytesFromBase64().AsSpan().SequenceEqual(PngEncoder.EncodeRgba(blue.Rgba, blue.Width, blue.Height)), $"/v1/images/edits changes the picture as the engine does ({edited.Status} {edited.Error})");
            }

            // The form that OpenAI's clients send, through a real server.
            var web = WebApplication.CreateSlimBuilder();
            web.WebHost.UseUrls("http://127.0.0.1:0");
            web.Logging.ClearProviders();
            await using var app = web.Build();
            app.Run(async c => { var answer = new Answer(); await router.TryHandleAsync(c.Request.Method, c.Request.Path.Value!, await ImageForm.ToJsonAsync(c.Request), answer); c.Response.StatusCode = answer.Status; await c.Response.WriteAsync(answer.Error); });
            await app.StartAsync();
            using (var form = new MultipartFormDataContent { { new StringContent("make it blue"), "prompt" }, { new StringContent(changer.Name), "model" }, { new StringContent("2"), "n" } })
            {
                for (var i = 0; i <= changer.MaxReferences; i++) form.Add(new ByteArrayContent(drawn) { Headers = { ContentType = new("image/png") } }, "image[]", $"{i}.png");
                using var response = await http.PostAsync(app.Urls.First() + "/v1/images/edits", form);
                var said = await response.Content.ReadAsStringAsync();
                check((int)response.StatusCode == 400 && said.Contains("up to"), $"a form with {changer.MaxReferences + 1} files is understood ({(int)response.StatusCode} {said})"); // it got as far as counting them
            }
        }
        finally { if (temporary != null) Directory.Delete(temporary, true); }
    }
}
