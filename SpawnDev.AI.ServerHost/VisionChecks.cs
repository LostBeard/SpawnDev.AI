using System.Text.Json;
using ILGPU.Runtime;
using SpawnDev.AI;
using SpawnDev.AI.Server;
using SpawnDev.Codecs.Images.Jpeg;
using SpawnDev.Codecs.Images.WebP;
using SpawnDev.ILGPU.ML;
using SpawnDev.ILGPU.ML.Hub;
using SpawnDev.ILGPU.ML.Preprocessing;

/// <summary>
/// Pictures in a chat, with a real model that sees: `vision-test [cuda|opencl|cpu] [folder]`, a folder with a model and its mmproj file. Without a folder only what needs no model. The pictures are drawn here: a circle in a
/// known colour, all of one size, so that a mix-up of two pictures shows.
/// </summary>
static class VisionChecks
{
    const int Side = 256;

    public static async Task<int> RunAsync(string[] args)
    {
        var failures = 0;
        void Check(bool ok, string what) { Console.WriteLine($"TEST: {what}|{(ok ? "PASS" : "FAIL")}"); if (!ok) failures++; }

        byte[] red = Circle(220, 20, 20), blue = Circle(20, 40, 220), green = Circle(20, 160, 40);
        string id = AiChatPicture.IdOf(red);
        Check(AiChatPicture.FromFile(red).Id == id && AiChatPicture.IsId(id) && AiChatPicture.IdOf(blue) != id && !AiChatPicture.IsId(Convert.ToBase64String(red)) && !AiChatPicture.IsId(id[..^1]) && !AiChatPicture.IsId(id[..^1] + "g")
            && AiChatPicture.FromId(id.ToUpperInvariant().Replace("SHA256", "sha256")).Id == id, $"a picture's id is that of its file: {id}");
        using var context = MLContext.Create().ToContext();
        using var accelerator = args.ElementAtOrDefault(1) switch
        {
            "cuda" => context.Devices.First(d => d.AcceleratorType == AcceleratorType.Cuda).CreateAccelerator(context),
            "opencl" => context.Devices.First(d => d.AcceleratorType == AcceleratorType.OpenCL).CreateAccelerator(context),
            _ => MLContext.CreateCpuAccelerator(context),
        };

        // Photos: turned as the camera was held, and damaged ones are told from good ones
        using var photos = new PhotoDecoder(accelerator);
        photos.Install();
        var pixels = PictureDecoder.Decode(red)!.Rgba;
        using var toJpeg = new JpegEncoderGpu(accelerator);
        using var toWebP = new WebPLosslessEncoderGpu(accelerator);
        const int High = 96;     // of the upper part of the picture, so that a turn shows in the size
        byte[] jpeg = await toJpeg.EncodeAsync(pixels, Side, Side, new JpegEncodeOptions { Quality = 90 }), lying = await toJpeg.EncodeAsync(pixels.AsMemory(0, Side * High * 4), Side, High, new JpegEncodeOptions { Quality = 90, ExifOrientation = 6 }),
            webp = await toWebP.EncodeAsync(pixels, Side, Side, new WebPEncodeOptions());
        var (straight, turned, exact) = (await PictureDecoder.DecodeAsync(jpeg), await PictureDecoder.DecodeAsync(lying), await PictureDecoder.DecodeAsync(webp));
        if (straight != null && exact != null) Console.WriteLine($"JPEG: at most {straight.Rgba.Zip(pixels).Max(p => Math.Abs(p.First - p.Second))} off, {straight.Rgba.Zip(pixels).Average(p => Math.Abs(p.First - p.Second)):F2} on average, {straight.Rgba.Zip(pixels).Count(p => Math.Abs(p.First - p.Second) > 40)} of {pixels.Length} by more than 40; WebP {exact.Width} x {exact.Height}, {exact.Rgba.Zip(pixels).Count(p => p.First != p.Second)} different");
        Check(straight is { Width: Side, Height: Side } && straight.Rgba.Zip(pixels).Average(p => Math.Abs(p.First - p.Second)) < 1 && exact is { Width: Side, Height: Side } && exact.Rgba.AsSpan().SequenceEqual(pixels), "JPEG and WebP are read");
        Check(turned is { Width: High, Height: Side }, $"a photo taken with the camera on its side is turned: {turned?.Width} x {turned?.Height}");
        Check(await photos.DecodeAsync(jpeg[..200]) == null, "a damaged photo is no picture");

        if (args.ElementAtOrDefault(2) is not { } folder) { Console.WriteLine($"RESULT: {failures} failed (no folder with a model was given)"); return failures; }
        var found = LocalModels.FindFolder(folder).Where(m => m.VisionFiles.Count > 0).ToList();
        Check(found.Count > 0, $"models with a file that sees in {folder}: {string.Join(", ", found.Select(m => $"{m.Name} ({string.Join(", ", m.VisionFiles.Select(Path.GetFileName))})"))}");
        if (found.Count == 0) return failures;
        var name = found[0].Name;
        ModelSettings settings = new() { ContextLength = 4096 };
        var registry = new ModelRegistry(new LocalModelProvider(() => found), accelerator, 4096) { SettingsFor = _ => settings };
        List<string> log = [];
        var engine = new AiChatEngine(registry) { PerfLog = log.Add, SuppressThinking = true };
        var router = new AiApiRouter(engine);

        async Task<(int Status, string Body)> Ask(string path, object body)
        {
            var to = new Recorder();
            await router.TryHandleAsync("POST", path, JsonSerializer.SerializeToElement(body), to);
            return (to.Status, to.Body);
        }
        const int Room = 400;     // for models that think first and cannot be told not to
        async Task<string> Say(params AiChatMessage[] messages)
        {
            log.Clear();
            return (await engine.ChatAsync(new AiChatRequest { Model = name, Messages = messages, Options = new() { Temperature = 0, MaxOutputTokens = Room } })).Text.Trim().ReplaceLineEndings(" ");
        }
        string Seen() => log.FirstOrDefault(l => l.StartsWith("pictures:")) ?? "none";
        bool Is(string answer, string colour) => answer.Contains(colour, StringComparison.OrdinalIgnoreCase);
        AiChatMessage Show(byte[] picture, string text) => new("user", text) { Pictures = [AiChatPicture.FromFile(picture)] };
        const string Which = "What colour is the circle in this picture? Answer with one word.";
        const string Text = "Name the capital of France. Answer with one word.";

        long before = accelerator.AllocatedDeviceBytes;
        var words = await Say(new AiChatMessage("user", Text));
        Check(Is(words, "Paris"), $"a chat without pictures: {words}");
        var run = registry.RunInfo(name);
        Check(run is { Pictures: true, NoPicturesBecause: null } && (await registry.Provider.ShowAsync(name))!.Capabilities.Contains("vision"), $"the model says that it sees, engine {run?.Engine}");

        // The part that sees is loaded with the first picture, not before. Its file can hold one that hears, too (Gemma 4: 583 of 941 MB), which is not loaded.
        static async Task<long> SeeingBytes(string path)
        {
            await using var file = File.OpenRead(path);
            var header = await SpawnDev.ILGPU.ML.GGUF.GGUFParser.ParseHeaderAsync(file);
            var parts = header.Tensors.OrderBy(t => t.DataOffset).ToArray();   // each one ends where the next one begins
            long all = file.Length - header.GetTensorDataOffset(parts[0]), sum = 0;
            for (int i = 0; i < parts.Length; i++)
                if (!parts[i].Name.StartsWith("a.") && !parts[i].Name.StartsWith("mm.a."))
                    sum += (i + 1 < parts.Length ? (long)parts[i + 1].DataOffset : (long)parts[0].DataOffset + all) - (long)parts[i].DataOffset;
            return sum;
        }
        long without = accelerator.AllocatedDeviceBytes, eye = await SeeingBytes(found[0].VisionFiles[0]);
        foreach (var (picture, colour) in new[] { (red, "red"), (blue, "blue"), (green, "green") })
        {
            var answer = await Say(Show(picture, Which));
            Check(Is(answer, colour) && Seen().Contains("1 of them new"), $"a {colour} circle: {answer} ({Seen()})");
            if (picture == red) Check(accelerator.AllocatedDeviceBytes - without >= eye, $"the first picture brought the part that sees: {(accelerator.AllocatedDeviceBytes - without) >> 20} MB more on the device, its tensors have {eye >> 20}");
        }

        // An answer is stopped while a question with a picture waits for its turn (Worf's chat, 2026-12-29), and then the question itself is stopped while it waits
        foreach (bool both in new[] { false, true })
        {
            using CancellationTokenSource stop = new(), stopQuestion = new();
            var writes = new TaskCompletionSource();
            var story = engine.ChatStreamAsync(new AiChatRequest { Model = name, Messages = [new("user", "Tell a very long story about a lighthouse.")], Options = new() { Temperature = 0, MaxOutputTokens = 1500 } }, _ => { writes.TrySetResult(); return Task.CompletedTask; }, stop.Token);
            await writes.Task.WaitAsync(TimeSpan.FromSeconds(60));
            var waiting = engine.ChatAsync(new AiChatRequest { Model = name, Messages = [Show(blue, Which)], Options = new() { Temperature = 0, MaxOutputTokens = Room } }, stopQuestion.Token);
            await Task.Delay(300);
            bool waited = !waiting.IsCompleted && !story.IsCompleted;
            if (both) stopQuestion.Cancel();
            stop.Cancel();
            string ended = "", answered = "";
            try { ended = (await story.WaitAsync(TimeSpan.FromSeconds(30))).Stop.ToString(); } catch (Exception ex) { ended = ex.GetType().Name; }
            try { answered = (await waiting.WaitAsync(TimeSpan.FromSeconds(60))).Text.Trim().ReplaceLineEndings(" "); } catch (Exception ex) { answered = ex.GetType().Name; }
            var next = await Say(Show(green, Which)).WaitAsync(TimeSpan.FromSeconds(60));
            Check(waited && ended is "Cancelled" or "OperationCanceledException" or "TaskCanceledException" && (both ? answered.EndsWith("CanceledException") : Is(answered, "blue")) && Is(next, "green"),
                $"an answer is stopped ({ended}) while a picture waits{(both ? ", which is stopped too" : "")}: {answered}, and the next one: {next}");
        }

        // CUDA records its step with pictures too (since SpawnDev.ILGPU.ML 5.8.89), so nothing changes there. On OpenCL the generator gives up recording its step with the first try, which stands for a browser where a picture is the reason: switched on again without one, and only then
        async Task<(bool On, bool Noted)> Recording(bool? set = null)
        {
            await using var lease = await registry.AcquireAsync(name);
            if (set is { } on) lease.Model.Generator.EnableWebGPUDecodeCapture = on;
            return (lease.Model.Generator.EnableWebGPUDecodeCapture, lease.Model.NotRecordedForPictures);
        }
        if (registry.RunInfo(name)!.Engine == SpawnDev.ILGPU.ML.Pipelines.GgufEngine.Generator)
        {
            await Recording(true);
            const string Ask2 = "Which colour is it, and what shape? Answer in a whole sentence.";
            await Say(Show(red, Ask2));
            var seen1 = await Recording();
            await Say(Show(blue, Ask2));
            var seen2 = await Recording();
            await Say(new AiChatMessage("user", "Name three rivers of France."));
            var seen3 = await Recording();
            await Say(new AiChatMessage("user", "Name three rivers of Spain."));
            var seen4 = await Recording();
            bool cuda = accelerator.AcceleratorType == AcceleratorType.Cuda;
            Check(cuda ? seen1 == (true, false) && seen2 == seen1 && seen3 == seen1 && seen4 == seen1 : seen1 == (false, true) && seen2 == (false, true) && seen3 == (false, false) && seen4 == (false, false), $"a picture ends the recording only until an answer without one: {seen1} {seen2} {seen3} {seen4}");
        }

        // A conversation: each turn has all pictures again, and none is read twice.
        var said = await Say(Show(red, Which));
        Check(Is(said, "red") && Seen().Contains("0 of them new"), $"the red one again: {said} ({Seen()})");
        var second = await Say(Show(red, Which), new("assistant", said), Show(blue, "And in this one? Answer with one word."));
        Check(Is(second, "blue") && Seen().StartsWith("pictures: 2, 0 of them new"), $"a second picture: {second} ({Seen()})");
        foreach (var (question, colour) in new[] { ("What colour was the circle in the first picture? Answer with one word.", "red"), ("What colour was the circle in the second picture? Answer with one word.", "blue") })
        {
            var answer = await Say(Show(red, Which), new("assistant", said), Show(blue, "And in this one? Answer with one word."), new("assistant", second), new("user", question));
            Check(Is(answer, colour), $"{question} {answer}");
        }

        foreach (var (what, photo) in new[] { ("JPEG", jpeg), ("WebP", webp) })
        {
            var answer = await Say(Show(photo, Which));
            Check(Is(answer, "red") && Seen().Contains("1 of them new"), $"a red circle as {what}: {answer}");
        }

        // By its id
        var known = await Say(new AiChatMessage("user", Which) { Pictures = [AiChatPicture.FromId(AiChatPicture.IdOf(green))] });
        Check(Is(known, "green") && Seen().Contains("0 of them new"), $"a picture by its id: {known}");
        await registry.EvictAsync();
        Check(accelerator.AllocatedDeviceBytes <= before + (1 << 20), $"unloaded with its pictures: {accelerator.AllocatedDeviceBytes - before} bytes more than before the load");
        var forgotten = await Ask("/api/chat", new { model = name, stream = false, messages = new[] { new { role = "user", content = Which, images = new[] { id } } } });
        Check(forgotten.Status == 400 && forgotten.Body.Contains("unknown picture") && forgotten.Body.Contains(id), $"after it the id is unknown: {forgotten.Status} {forgotten.Body}");

        // Each protocol, streamed and not
        string b64 = Convert.ToBase64String(blue), url = "data:image/png;base64," + b64;
        foreach (var stream in new[] { false, true })
            foreach (var (path, body) in new (string, object)[]
            {
                ("/api/chat", new { model = name, stream, options = new { temperature = 0, num_predict = Room }, messages = new[] { new { role = "user", content = Which, images = new[] { b64 } } } }),
                ("/api/generate", new { model = name, stream, options = new { temperature = 0, num_predict = Room }, prompt = Which, images = new[] { b64 } }),
                ("/v1/chat/completions", new { model = name, stream, temperature = 0, max_tokens = Room, messages = new[] { new { role = "user", content = new object[] { new { type = "text", text = Which }, new { type = "image_url", image_url = new { url } } } } } }),
                ("/v1/responses", new { model = name, stream, temperature = 0, max_output_tokens = Room, input = new[] { new { role = "user", content = new object[] { new { type = "input_text", text = Which }, new { type = "input_image", image_url = url } } } } }),
                ("/v1/messages", new { model = name, stream, temperature = 0, max_tokens = Room, messages = new[] { new { role = "user", content = new object[] { new { type = "image", source = new { type = "base64", media_type = "image/png", data = b64 } }, new { type = "text", text = Which } } } } }),
                ("/v1/messages", new { model = name, stream, temperature = 0, max_tokens = Room, tools = new[] { new { name = "view_file", description = "Shows a file.", input_schema = new { type = "object", properties = new { path = new { type = "string" } }, required = new[] { "path" } } } }, messages = new object[] { new { role = "user", content = "Look at the file circle.png. What colour is the circle in it? Answer with one word." },
                    new { role = "assistant", content = new[] { new { type = "tool_use", id = "t1", name = "read", input = new { file = "circle.png" } } } },
                    new { role = "user", content = new[] { new { type = "tool_result", tool_use_id = "t1", content = new[] { new { type = "image", source = new { type = "base64", media_type = "image/png", data = b64 } } } } } } } }),
            })
            {
                log.Clear();
                var (status, answer) = await Ask(path, body);
                // Gemma 3 4B asks for the file once more with the tool it is offered. The picture has to have been in its prompt all the same.
                bool asksAgain = answer.Contains("view_file") && Seen().StartsWith("pictures: 1");
                if (stream) answer = string.Concat(System.Text.RegularExpressions.Regex.Matches(answer, "\"(?:content|response|delta|text)\":\"((?:[^\"\\\\]|\\\\.)*)\"").Select(m => m.Groups[1].Value));     // (a word can come in pieces)
                Check(status == 200 && (Is(answer, "blue") || asksAgain), $"{path}{(stream ? ", streamed" : "")}: {status} {(asksAgain ? "(the tool once more) " : "")}{answer[..Math.Min(answer.Length, 160)].ReplaceLineEndings(" ")}");
            }

        // What is refused, and says why
        foreach (var (what, image, why) in new[] { ("an address", "https://example.com/a.png", "not fetched"), ("no base64", "!!!", "no valid base64"), ("no picture", Convert.ToBase64String("hello, no picture"u8), "no picture file"),
            ("half a file", Convert.ToBase64String(red.AsSpan(0, red.Length / 2)), "damaged"), ("the start of a photo", Convert.ToBase64String(jpeg.AsSpan(0, 200)), "damaged JPEG"), ("nothing", "", "no data") })
        {
            var no = await Ask("/api/chat", new { model = name, stream = false, messages = new[] { new { role = "user", content = Which, images = new[] { image } } } });
            Check(no.Status == 400 && no.Body.Contains(why), $"{what}: {no.Status} {no.Body}");
        }
        var assistants = await Ask("/api/chat", new { model = name, stream = false, messages = new object[] { new { role = "assistant", content = "Look.", images = new[] { b64 } }, new { role = "user", content = Which } } });
        Check(assistants.Status == 400 && assistants.Body.Contains("only messages of the user"), $"a picture of the assistant's: {assistants.Status} {assistants.Body}");

        // A picture is not cut
        settings = settings with { ContextLength = 64 };
        var tight = await Ask("/api/chat", new { model = name, stream = false, messages = new[] { new { role = "user", content = Which, images = new[] { b64 } } } });
        Check(tight.Status == 400 && (tight.Body.Contains("too long") || tight.Body.Contains("are too few")), $"a context too short for it: {tight.Status} {tight.Body}");

        // Without the part that sees
        settings = new() { ContextLength = 4096, Pictures = false };
        var blind = await Ask("/api/chat", new { model = name, stream = false, messages = new[] { new { role = "user", content = Which, images = new[] { b64 } } } });
        Check(blind.Status == 400 && blind.Body.Contains("cannot see pictures") && blind.Body.Contains("settings") && registry.RunInfo(name) is { Pictures: false, NoPicturesBecause.Length: > 0 }, $"switched off: {blind.Status} {blind.Body}");
        var same = await Say(new AiChatMessage("user", Text));
        Check(same == words, $"its text is the same with and without that part: {same}");
        var tool = await Ask("/v1/messages", new { model = name, temperature = 0, max_tokens = 60, messages = new object[] { new { role = "user", content = "Look at the file circle.png." }, new { role = "assistant", content = "I look." },
            new { role = "user", content = new[] { new { type = "tool_result", tool_use_id = "t1", content = new[] { new { type = "image", source = new { type = "base64", media_type = "image/png", data = b64 } } } } } } } });
        Check(tool.Status == 200, $"a tool's picture does not end the conversation of a model that cannot see: {tool.Status} {tool.Body}");

        await registry.EvictAsync();

        // In a browser: a pull brings the part that sees while the model loads, whether the list knew of that file before or the pull found it
        foreach (var listed in new[] { true, false })
        {
            var source = new LateEye(folder, Path.GetFileName(found[0].VisionFiles[0]));
            HubModelOption blindOne = new("late", "a/b", Path.GetFileName(found[0].Path), new FileInfo(found[0].Path).Length), seeing = blindOne with { VisionFile = source.Eye, VisionBytes = eye };
            using var web = new HttpClient();
            var hub = new HubModelProvider(source, web, [listed ? seeing : blindOne]);
            hub.OnLoadProgress = (stage, _) => { if (stage != "fetch" && !source.Came) { source.Came = true; hub.Add(seeing); } };
            await using var late = new ModelRegistry(hub, accelerator, 4096) { SettingsFor = _ => new() { ContextLength = 4096 } };
            int loads = 0;
            late.AfterLoad = (_, _, _) => loads++;
            var asks = new AiChatEngine(late) { SuppressThinking = true };
            // What an app is told before the load: with the memory for the chat, and without what stays off the device (two thirds of Gemma 4 E2B)
            var fit = await late.CanFitAsync(new ModelRef("late"));
            long longer = await hub.EstimateDeviceBytesAsync("late", 8192), missing = await hub.EstimateDeviceBytesAsync("nobody", 8192);
            await using (await late.AcquireAsync("late")) { }
            long held = late.Loaded().Single().Bytes;
            Check(fit.BytesSource == AiHiveFitBytesSource.Estimate && fit.Bytes >= held && fit.Bytes < 1.3 * held + (100 << 20) && longer > fit.Bytes && missing == 0,
                $"before the load it is expected to hold {fit.Bytes:N0} bytes (its file has {blindOne.ApproxSizeBytes:N0}), and it holds {held:N0}; with twice the length {longer:N0} are expected");
            bool cameInTime = source.Came;
            string saw;
            try { saw = (await asks.ChatAsync(new AiChatRequest { Model = "late", Messages = [Show(red, Which)], Options = new() { Temperature = 0, MaxOutputTokens = Room } })).Text.Trim().ReplaceLineEndings(" "); }
            catch (Exception ex) { saw = ex.Message; }
            Check(cameInTime && Is(saw, "red"), $"its part that sees came while it loaded ({(listed ? "known before" : "found by the pull")}), and is used: {saw}");
            await using (await late.AcquireAsync("late")) { }
            Check(loads == 2, $"for that it is loaded once more, not with every question: {loads} loads");
        }

        Console.WriteLine($"RESULT: {failures} failed");
        return failures;
    }

    /// <summary>A folder as a browser's storage, in which the part that sees is not there until <see cref="Came"/>.</summary>
    sealed class LateEye(string folder, string eye) : ICachingModelSource, IModelStore
    {
        public string Eye => eye;
        public volatile bool Came;
        public IModelStore Store => this;
        public string CacheKey(string repoId, string filePath) => filePath;
        public IReadOnlyList<ActiveModelDownload> ActiveDownloads => [];
        bool Has(string file) => (file != eye || Came) && File.Exists(Path.Combine(folder, file));
        public Task<Stream> OpenAsync(string repoId, string filePath, CancellationToken cancellationToken = default) => Has(filePath) ? Task.FromResult<Stream>(File.OpenRead(Path.Combine(folder, filePath))) : throw new FileNotFoundException(filePath);
        public Task<byte[]> FetchBytesAsync(string repoId, string filePath, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> ExistsAsync(string key, CancellationToken cancellationToken = default) => Task.FromResult(Has(key));
        public async Task<Stream?> OpenReadAsync(string key, CancellationToken cancellationToken = default) => Has(key) ? await OpenAsync("", key, cancellationToken) : null;
        public Task<IReadOnlyList<ModelStoreEntry>> ListAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ModelStoreEntry>>([.. new DirectoryInfo(folder).GetFiles().Where(f => Has(f.Name)).Select(f => new ModelStoreEntry(f.Name, f.Length, true))]);
        public async Task<long> GetTotalSizeAsync(CancellationToken cancellationToken = default) => (await ListAsync(cancellationToken)).Sum(e => e.SizeBytes);
        // The models of the user are never written here
        public Task PutAsync(string key, Stream source, IProgress<ModelDownloadProgress>? progress = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task RemoveAsync(string key, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task ClearAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    internal static byte[] Circle(byte r, byte g, byte b)
    {
        var rgba = new byte[Side * Side * 4];
        for (var y = 0; y < Side; y++)
            for (var x = 0; x < Side; x++)
            {
                bool inside = (x - Side / 2) * (x - Side / 2) + (y - Side / 2) * (y - Side / 2) < 80 * 80;
                var at = (y * Side + x) * 4;
                (rgba[at], rgba[at + 1], rgba[at + 2], rgba[at + 3]) = inside ? (r, g, b, (byte)255) : ((byte)255, (byte)255, (byte)255, (byte)255);
            }
        return SpawnDev.AI.Server.PngEncoder.EncodeRgba(rgba, Side, Side);
    }

    internal sealed class Recorder : IAiServerTransport
    {
        public int Status; public string Body = "";
        public CancellationToken Aborted => default;
        public Task WriteJsonAsync(int statusCode, object payload) => WriteTextAsync(statusCode, JsonSerializer.Serialize(payload));
        public Task WriteTextAsync(int statusCode, string text) { (Status, Body) = (statusCode, text); return Task.CompletedTask; }
        public Task StartEventStreamAsync(AiEventStreamKind kind) { Status = 200; return Task.CompletedTask; }
        public Task WriteEventAsync(string? eventName, object payload) { Body += JsonSerializer.Serialize(payload) + "\n"; return Task.CompletedTask; }
        public Task WriteRawAsync(string text) => Task.CompletedTask;
    }
}
