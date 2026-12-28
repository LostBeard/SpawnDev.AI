using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using ILGPU;
using ILGPU.Runtime;
using SpawnDev.AI.Server;
using SpawnDev.ILGPU.ML;
using SpawnDev.ILGPU.ML.Hub;

/// <summary>
/// `video-test [none|ltx-video] [cuda|opencl|cpu] [folder]`: <see cref="AiVideoEngine"/> says what a model cannot make, makes the same video from the same seed, begins and ends with the pictures it
/// is given, tells how far it is, can be stopped, and leaves nothing on the chip. `none` needs no download and checks what comes before a model. The folder gets some frames as PNG files.
/// </summary>
internal static class VideoChecks
{
    private const string Words = "A red fox walks slowly through fresh snow at the edge of a forest, soft morning light, the camera follows it.";

    /// <summary>A file without any codec: the frames as bytes, three for each pixel. So two videos can be compared, and looked into.</summary>
    private sealed class Raw : IAiVideoEncoder
    {
        public Action? OnFrames;

        public async Task<AiVideoFile> EncodeAsync(AiVideoFrames frames, CancellationToken ct)
        {
            var bytes = new List<byte>();
            foreach (var part in frames.Parts) bytes.AddRange((await SpawnDev.ILGPU.SpawnDevContextExtensions.CopyToHostAsync(part)).Select(v => (byte)Math.Clamp(v * 255f + 0.5f, 0, 255)));
            OnFrames?.Invoke();
            ct.ThrowIfCancellationRequested();
            return new("video/raw", [.. bytes]);
        }
    }

    public static async Task<int> RunAsync(string[] args)
    {
        var what = args.ElementAtOrDefault(1) ?? "none";
        var failures = 0;
        void Check(bool ok, string name) { Console.WriteLine($"TEST: {name}|{(ok ? "PASS" : "FAIL")}"); if (!ok) failures++; }
        try { await RunAsync(what, args.ElementAtOrDefault(2) ?? "cuda", args.ElementAtOrDefault(3), Check); }
        catch (Exception ex) { Check(false, $"it runs to its end ({ex})"); }
        Console.WriteLine($"RESULTS: Failed: {failures}");
        return failures;
    }

    private static async Task RunAsync(string what, string chip, string? folder, Action<bool, string> check)
    {
        if (folder != null) Directory.CreateDirectory(folder);
        using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        using var context = MLContext.Create().ToContext();
        using var acc = chip switch
        {
            "opencl" => context.Devices.First(d => d.AcceleratorType == AcceleratorType.OpenCL).CreateAccelerator(context),
            "cpu" => MLContext.CreateCpuAccelerator(context),
            _ => context.Devices.First(d => d.AcceleratorType == AcceleratorType.Cuda).CreateAccelerator(context),
        };
        var source = new HttpClientModelSource(http, Environment.GetEnvironmentVariable("SPAWNDEV_AI_MODELS") is { Length: > 0 } models ? new FileModelStore(models) : FileModelStore.Default());
        var raw = new Raw();
        using var engine = new AiVideoEngine(source, acc, raw);
        var rooms = new List<string>();
        engine.EvictOtherKind = () => { rooms.Add($"{engine.NeededBytes} {(engine.IsLoaded ? "there" : "to load")}"); return Task.CompletedTask; };
        var option = engine.Resolve(null)!;

        // What is refused before anything is loaded.
        async Task<string> RefusedBy(AiVideoEngine one, AiVideoRequest request) { try { await one.GenerateAsync(request); return "nothing"; } catch (Exception ex) { return $"{ex.GetType().Name}: {ex.Message}"; } }
        Task<string> Refused(AiVideoRequest request) => RefusedBy(engine, request);
        foreach (var (width, height) in new[] { (700, 480), (704, 470), (224, 480), (1280, 704) })
        {
            var why = await Refused(new(Words) { Width = width, Height = height });
            check(why.StartsWith("ArgumentException") && why.Contains($"{width}x{height}"), $"a size it cannot make ({why})");
        }
        foreach (var frames in new[] { 1, 10, 129 })
        {
            var why = await Refused(new(Words) { Frames = frames });
            check(why.StartsWith("ArgumentException") && why.Contains($"{frames} frames"), $"a length it cannot make ({why})");
        }
        check((await Refused(new(Words) { Model = "nobody" })).StartsWith("FileNotFoundException"), "a model that is not there");
        using (var bare = new AiVideoEngine(source, acc, null))
        {
            var why = await RefusedBy(bare, new(Words));
            check(why.StartsWith("NotSupportedException") && why.Contains("AddSingleton<IAiVideoEncoder"), $"without an encoder it says what is missing ({why})");
        }
        check(new[] { 0.1, 1, 2, 4, 5, 60 }.Select(option.FramesFor).SequenceEqual([9, 25, 49, 97, 121, 121]), "seconds become a number of frames that it can make");

        var huge = await Refused(new(Words) { First = new(4096, 4097, []) { Put = _ => { } } });
        check(huge.StartsWith("ArgumentException") && huge.Contains("4096x4097"), $"a picture that is too large ({huge})");
        check(rooms.Count == 0, "and no other model had to make room for any of these");

        // Files that are not there: the engine is free again afterwards, and the second try leaves no more than the first.
        engine.Models.Add(option with { Name = "elsewhere", RepoId = "toy/nothing", NeededBytes = 1234 });
        var before = 0L;
        var picture = Picture(320, 200);
        for (var i = 0; i < 2; i++)
        {
            var why = await Refused(new(Words) { Model = "elsewhere", Width = 256, Height = 256, Frames = 9, First = picture });
            if (i == 0) before = acc.AllocatedDeviceBytes - acc.ReclaimableDeviceBytes();
            check(!why.StartsWith("nothing") && !why.StartsWith("ArgumentException"), $"files that are not there ({why.ReplaceLineEndings(" ")[..Math.Min(why.Length, 160)]})");
        }
        check(!engine.IsLoaded && acc.AllocatedDeviceBytes - acc.ReclaimableDeviceBytes() <= before, $"nothing is left of it on the chip ({before:N0} bytes after the first try, {acc.AllocatedDeviceBytes - acc.ReclaimableDeviceBytes():N0} after the second)");
        check(rooms.SequenceEqual(Enumerable.Repeat("1234 to load", 2)), $"room is asked for each time, for the model that comes ({string.Join(", ", rooms)})");
        if (what == "none") return;

        async Task<AiGeneratedVideo> Make(string name, AiVideoRequest request)
        {
            var clock = Stopwatch.StartNew();
            var made = await engine.GenerateAsync(request with { Width = 256, Height = 256, Frames = 9, Seed = 7 });
            Console.WriteLine($"{name}: {made.Width}x{made.Height}, {made.Frames} frames after {clock.Elapsed.TotalSeconds:F1} s");
            if (folder != null) foreach (var at in new[] { 0, 4, 8 }) await File.WriteAllBytesAsync(Path.Combine(folder, $"{what}-{name}-{at}.png"), PngEncoder.EncodeRgba(Rgba(Frame(made, at)), made.Width, made.Height));
            return made;
        }
        var stages = new List<AiVideoProgress>();
        var first = await Make("first", new(Words) { Progress = stages.Add });
        check((first.Width, first.Height, first.Frames, first.FrameRate, first.Seed, first.File.Bytes.Length) == (256, 256, 9, 24, 7, 256 * 256 * 9 * 3), "it makes a video");
        check(first.File.Bytes.Chunk(3).Select(p => (p[0], p[1], p[2])).Distinct().Count() > 1000, "which has many colours");
        check(Off(Frame(first, 0), Frame(first, 8)) > 0.5, $"and moves ({Off(Frame(first, 0), Frame(first, 8)):F1} of 255 between the first and the last frame)");
        check(stages.Where(s => s.Stage == AiVideoStage.Drawing).Select(s => s.Step).Distinct().SequenceEqual(Enumerable.Range(1, 7)) && stages[0].Stage == AiVideoStage.Reading && stages[^1].Stage == AiVideoStage.Writing, $"it tells how far it is ({string.Join(", ", stages.Select(s => $"{s.Stage} {s.Step}").Distinct())})");
        // ML's kernels keep placeholders of 4 and 260 bytes that the garbage collector gives back, those of the last model or two a little later. It does not grow: always below 2,000 bytes, over 60 stopped videos, too (ML 5.8.87).
        const long Placeholders = 4096;
        long InUse() { GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); return acc.AllocatedDeviceBytes - acc.ReclaimableDeviceBytes(); }
        var held = InUse();
        check(Same(await Make("again", new(Words)), first), "the same seed makes the same video");
        check(!Same(await Make("other-words", new("Waves roll onto a sandy beach at sunset, seen from above.")), first), "other words another one");

        // It begins with one picture and ends with the other: closer to its own than to the other one.
        var (red, blue) = (Picture(256, 256), Picture(256, 256, swap: true));
        var between = await Make("between", new("The ball changes its colour.") { First = red, Last = blue });
        double At(int frame, AiImageInput one) => Off(Frame(between, frame), Rgb(one));
        check(At(0, red) < At(0, blue) / 3 && At(8, blue) < At(8, red) / 3, $"it begins with the first picture and ends with the last ({At(0, red):F1} and {At(8, blue):F1} away from them, {At(0, blue):F1} and {At(8, red):F1} from the other one)");
        var put = new AiImageInput(256, 256, []) { Put = there => there.CopyFromCPU(MemoryMarshal.Cast<byte, int>(red.Rgba).ToArray()) };
        check(Same(await Make("put", new("The ball changes its colour.") { First = put, Last = blue }), between), "pixels that are put on the chip are the same as bytes");

        var wrong = new List<string>();
        foreach (var stop in stages.Select(s => (s.Stage, s.Step)).Distinct().Where(s => s.Step is 0 or 1 or 4))
        {
            using var cancel = new CancellationTokenSource();
            try { await engine.GenerateAsync(new(Words) { Width = 256, Height = 256, Frames = 9, Seed = 7, First = red, Progress = p => { if ((p.Stage, p.Step) == stop) cancel.Cancel(); } }, cancel.Token); wrong.Add($"at {stop} it went on"); }
            catch (OperationCanceledException) { }
        }
        check(wrong.Count == 0, $"it can be stopped ({string.Join("; ", wrong)})");
        bool gone = true;
        raw.OnFrames = () => { var drop = engine.EvictAsync(); Thread.Sleep(300); gone = drop.IsCompleted; };
        check(Same(await Make("dropped", new(Words)), first) && !gone, "and makes the same video afterwards, which nothing else can disturb until its file is written");
        var after = InUse();
        check(!engine.IsLoaded && after <= held + Placeholders, $"nothing of it all is left on the chip ({held:N0} bytes in use after the first, {after:N0} now)");
        if (folder == null) return;
        // As an app asks for it, for somebody to look at: at 256x256 this model draws poorly.
        raw.OnFrames = null;
        var whole = Stopwatch.StartNew();
        var full = await engine.GenerateAsync(new(Words) { Seed = 7 });
        Console.WriteLine($"full size: {full.Width}x{full.Height}, {full.Frames} frames after {whole.Elapsed.TotalSeconds:F1} s with loading");
        foreach (var at in new[] { 0, 32, 64, 96 }) await File.WriteAllBytesAsync(Path.Combine(folder, $"{what}-full-{at}.png"), PngEncoder.EncodeRgba(Rgba(Frame(full, at)), full.Width, full.Height));
        check((full.Width, full.Height, full.Frames) == (704, 480, 97), "a video of the size that is made when nothing else is asked for");
    }

    /// <summary>A ball in front of a wall.</summary>
    private static AiImageInput Picture(int width, int height, bool swap = false)
    {
        var rgba = new byte[4 * width * height];
        for (var i = 0; i < width * height; i++)
        {
            var (x, y) = (i % width - width / 2, i / width - height / 2);
            var ball = x * x + y * y < height * height / 12;
            var (r, g, b) = ball == swap ? ((byte)30, (byte)70, (byte)200) : ((byte)200, (byte)60, (byte)30);
            (rgba[4 * i], rgba[4 * i + 1], rgba[4 * i + 2], rgba[4 * i + 3]) = (r, g, b, 255);
        }
        return new(width, height, rgba);
    }

    private static byte[] Frame(AiGeneratedVideo video, int at) => video.File.Bytes.AsSpan(at * video.Width * video.Height * 3, video.Width * video.Height * 3).ToArray();
    private static byte[] Rgb(AiImageInput picture) => [.. picture.Rgba.Where((_, i) => i % 4 < 3)];
    private static byte[] Rgba(byte[] rgb) => [.. rgb.Chunk(3).SelectMany(p => new byte[] { p[0], p[1], p[2], 255 })];
    private static double Off(byte[] one, byte[] other) => one.Zip(other, (a, b) => Math.Abs(a - b)).Average();
    private static bool Same(AiGeneratedVideo one, AiGeneratedVideo other) => SHA256.HashData(one.File.Bytes).AsSpan().SequenceEqual(SHA256.HashData(other.File.Bytes));
}
