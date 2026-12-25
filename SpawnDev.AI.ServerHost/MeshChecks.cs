using System.Diagnostics;
using System.Text.Json;
using ILGPU;
using ILGPU.Runtime;
using SpawnDev.AI.Server;
using SpawnDev.ILGPU.ML;
using SpawnDev.ILGPU.ML.Hub;

/// <summary>
/// `mesh-test [none|cut|trellis2] [cuda|opencl|cpu] [folder] [picture.png]`: <see cref="AiMeshEngine"/> makes a 3D object from a picture. `none` needs no download and checks what comes before a
/// model; `cut` loads only the part that finds the object in its picture (176 MB); `trellis2` makes objects (11 GB). The folder gets the cut-out as a PNG file and the objects as GLB files.
/// Without a picture it takes one that is drawn here: a striped ball on a table.
/// </summary>
internal static class MeshChecks
{
    private const int Side = 512, Radius = 170;

    public static async Task<int> RunAsync(string[] args)
    {
        var failures = 0;
        void Check(bool ok, string name) { Console.WriteLine($"TEST: {name}|{(ok ? "PASS" : "FAIL")}"); if (!ok) failures++; }
        try { await RunAsync(args.ElementAtOrDefault(1) ?? "none", args.ElementAtOrDefault(2) ?? "cuda", args.ElementAtOrDefault(3), args.ElementAtOrDefault(4), Check); }
        catch (Exception ex) { Check(false, $"it runs to its end ({ex})"); }
        Console.WriteLine($"RESULTS: Failed: {failures}");
        return failures;
    }

    /// <summary>A ball with two stripes, lit from the upper left, on a grey ground with its shadow. Or without anything around it.</summary>
    private static AiImageInput Ball(bool alone)
    {
        var rgba = new byte[Side * Side * 4];
        for (var i = 0; i < Side * Side; i++)
        {
            double x = (i % Side - Side / 2) / (double)Radius, y = (i / Side - Side / 2) / (double)Radius, r = x * x + y * y;
            var (red, green, blue, alpha) = (205.0, 208.0, 212.0, alone ? 0 : 255);
            if (r < 1)
            {
                var z = Math.Sqrt(1 - r);
                var light = 0.25 + 0.75 * Math.Max(0, (-0.5 * x - 0.6 * y + 0.62 * z) / 1.0);
                (red, green, blue, alpha) = Math.Abs(y) is > 0.15 and < 0.4 ? (240 * light, 220 * light, 60 * light, 255) : (200 * light, 40 * light, 45 * light, 255);
            }
            else if (!alone && y > 0.7 && x * x / 1.2 + (y - 1) * (y - 1) * 14 < 1) (red, green, blue) = (150, 152, 156);
            (rgba[i * 4], rgba[i * 4 + 1], rgba[i * 4 + 2], rgba[i * 4 + 3]) = ((byte)Math.Min(red, 255), (byte)Math.Min(green, 255), (byte)Math.Min(blue, 255), (byte)alpha);
        }
        return new(Side, Side, rgba);
    }

    private static async Task RunAsync(string what, string chip, string? folder, string? file, Action<bool, string> check)
    {
        using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        using var context = MLContext.Create().ToContext();
        using var acc = chip switch
        {
            "opencl" => context.Devices.First(d => d.AcceleratorType == AcceleratorType.OpenCL).CreateAccelerator(context),
            "cpu" => MLContext.CreateCpuAccelerator(context),
            _ => context.Devices.First(d => d.AcceleratorType == AcceleratorType.Cuda).CreateAccelerator(context),
        };
        string Free() => acc is ILGPU.Runtime.Cuda.CudaAccelerator cuda ? $"{cuda.GetFreeMemory() / 1e6:F0} MB free" : "free memory unknown";
        Console.WriteLine($"accelerator: {acc.Name} ({acc.AcceleratorType}), {Free()}");
        var store = Environment.GetEnvironmentVariable("SPAWNDEV_AI_MODELS") is { Length: > 0 } models ? new FileModelStore(models) : FileModelStore.Default();
        using var engine = new AiMeshEngine(new HttpClientModelSource(http, store), acc);
        var rooms = new List<string>();
        engine.EvictOtherKind = () => { rooms.Add($"{engine.NeededBytes} {(engine.IsLoaded ? "there" : "to load")}"); return Task.CompletedTask; };
        async Task<string> Refused(AiMeshRequest request) { try { await engine.GenerateAsync(request); return "nothing"; } catch (Exception ex) { return $"{ex.GetType().Name}: {ex.Message}"; } }

        // What comes before a model.
        var files = AiMeshEngine.Trellis2;
        check(files.FilesElsewhere.Count == 4 && files.MoreFiles.Count == 10 && files.MoreFiles.Append(files.File).Concat(files.FilesElsewhere.Select(f => f.File)).Distinct().Count() == 15, $"one download of all its files ({files.MoreFiles.Count} more here, {files.FilesElsewhere.Count} elsewhere)");
        check((await Refused(new(Ball(true)) { Model = "nobody" })).StartsWith("FileNotFoundException"), "a model that is not there");
        check((await Refused(new(new(5000, 5000, []))) is var large) && large.StartsWith("ArgumentException") && large.Contains("5000x5000"), $"a picture that is too large ({large})");
        check((await Refused(new(Ball(true)) { MostTriangles = 3 })).StartsWith("ArgumentException"), "too few triangles");
        check(rooms.Count == 0, "no room was made for these");
        var empty = Ball(true);
        for (var i = 3; i < empty.Rgba.Length; i += 4) empty.Rgba[i] = 0;
        engine.Models.Add(AiMeshEngine.Known[0] with { Name = "another", NeededBytes = 1234 });
        check((await Refused(new(empty) { Model = "another" })) is var nothing && nothing.StartsWith("ArgumentException") && nothing.Contains("no object"), $"a picture with nothing in it, before a model is loaded ({nothing})");
        check(rooms is ["1234 to load"] && !engine.IsLoaded, $"room was made for that one, and it is free again ({string.Join(", ", rooms)})");
        using (var pixels = new PixelKernels(acc))
        foreach (var (name, picture) in new[] { ("alone", Ball(true)), ("on the table", Ball(false)), ("of 3 pixels", new AiImageInput(3, 1, [1, 2, 3, 255, 1, 2, 3, 128, 1, 2, 3, 127])) })
        {
            using var there = acc.Allocate1D(System.Runtime.InteropServices.MemoryMarshal.Cast<byte, int>(picture.Rgba).ToArray());
            var expected = (Enumerable.Range(0, picture.Rgba.Length / 4).Count(i => picture.Rgba[i * 4 + 3] < 255), Enumerable.Range(0, picture.Rgba.Length / 4).Count(i => picture.Rgba[i * 4 + 3] > 127));
            var got = await pixels.LookAsync(there.View);
            check(got == expected, $"what is see-through in a picture {name} is counted right ({got}, expected {expected})");
        }
        if (what == "none") return;

        // The object is found in its picture.
        var given = file is { Length: > 0 } ? AiImageInput.FromPng(await File.ReadAllBytesAsync(file)) : Ball(false);
        var clock = Stopwatch.StartNew();
        using (var whole = acc.Allocate1D(System.Runtime.InteropServices.MemoryMarshal.Cast<byte, int>(given.Rgba).ToArray()))
        using (var cut = await engine.CutOutAsync(whole, given.Width, given.Height, default))
        {
            var bytes = System.Runtime.InteropServices.MemoryMarshal.AsBytes<int>(await SpawnDev.ILGPU.SpawnDevContextExtensions.CopyToHostAsync(cut.View)).ToArray();
            Console.WriteLine($"cut out after {clock.Elapsed.TotalSeconds:F1} s with loading, {Free()}");
            if (folder is { Length: > 0 }) await File.WriteAllBytesAsync(Path.Combine(Directory.CreateDirectory(folder).FullName, $"cut-{chip}.png"), PngEncoder.EncodeRgba(bytes, given.Width, given.Height));
            var faint = Enumerable.Range(0, bytes.Length / 4).Count(i => bytes[i * 4 + 3] is > 0 and < 26);
            check(faint == 0, $"no faint rest of its shadow or the ground is left ({faint} pixels)");
            if (file is not { Length: > 0 })
            {
                var truth = Ball(true).Rgba;
                var right = Enumerable.Range(0, Side * Side).Count(i => truth[i * 4 + 3] > 127 == bytes[i * 4 + 3] > 127) / (double)(Side * Side);
                check(right > 0.97, $"the ball is cut out, without its shadow and the ground ({right:P1} of the pixels are right)");
                check(Enumerable.Range(0, Side * Side).All(i => bytes.AsSpan(i * 4, 3).SequenceEqual(given.Rgba.AsSpan(i * 4, 3))), "its colours stay as they are");
            }
        }
        if (what == "cut") return;

        // Objects.
        rooms.Clear();
        async Task<AiGeneratedMesh> MakeAsync(string name, AiMeshRequest request)
        {
            var stages = new List<AiMeshStage>();
            var made = await engine.GenerateAsync(request with { Progress = stages.Add });
            var (triangles, low, high, textures) = Look(made.Glb);
            Console.WriteLine($"{name}: {made.InferenceMs / 1000:F1} s, {made.Glb.Length / 1e6:F1} MB, {triangles:N0} triangles, {textures} textures, from ({string.Join(", ", low.Select(v => v.ToString("F2")))}) to ({string.Join(", ", high.Select(v => v.ToString("F2")))}), {Free()}");
            AiMeshStage[] all = request.Picture.Rgba.Where((_, i) => i % 4 == 3).Any(a => a < 255) ? [.. Enum.GetValues<AiMeshStage>().Skip(1)] : Enum.GetValues<AiMeshStage>();
            check(stages.SequenceEqual(all), $"{name}: each stage is told once, in order ({string.Join(", ", stages)})");
            check(triangles > 1000 && triangles <= request.MostTriangles * 1.1 && textures >= 2, $"{name}: a file with triangles and textures");
            if (folder is { Length: > 0 }) await File.WriteAllBytesAsync(Path.Combine(folder, $"{name}-{chip}.glb"), made.Glb);
            return made;
        }
        var ball = await MakeAsync(file is { Length: > 0 } ? "object" : "ball", new(given) { Seed = 7 });
        if (file is not { Length: > 0 })
        {
            var (_, low, high, _) = Look(ball.Glb);
            var sides = low.Zip(high, (a, b) => (double)b - a).ToArray();
            check(sides.Max() / sides.Min() < 1.25, $"the ball is round ({string.Join(" x ", sides.Select(s => s.ToString("F2")))})");
        }
        check(rooms is [var asked] && asked == $"{AiMeshEngine.Known[0].NeededBytes} to load" && !engine.IsLoaded, "room was made once, and nothing stays loaded");
        var again = await MakeAsync("ball-alone", new(Ball(true)) { Seed = 7, MostTriangles = 60_000, TextureSize = 1024 });
        check(again.Seed == 7 && again.Model == "trellis2" && again.Glb.Length < ball.Glb.Length, "with fewer triangles and smaller textures the file is smaller");

        using var stop = new CancellationTokenSource();
        clock.Restart();
        var stopped = false;
        try { await engine.GenerateAsync(new(Ball(true)) { Seed = 7, Progress = stage => { if (stage == AiMeshStage.Shaping) { clock.Restart(); stop.Cancel(); } } }, stop.Token); }
        catch (OperationCanceledException) { stopped = true; }
        check(stopped && !engine.IsLoaded, $"it can be stopped ({clock.Elapsed.TotalSeconds:F1} s later)");
        Console.WriteLine($"at the end: {Free()}");
    }

    /// <summary>What a GLB file says about itself: triangles, the corners of the box around them, and textures.</summary>
    private static (long Triangles, float[] Low, float[] High, int Textures) Look(byte[] glb)
    {
        if (!glb.AsSpan(0, 4).SequenceEqual("glTF"u8) || BitConverter.ToInt32(glb, 4) != 2 || BitConverter.ToInt32(glb, 8) != glb.Length) throw new InvalidDataException("this is no GLB file");
        using var said = JsonDocument.Parse(glb.AsMemory(20, BitConverter.ToInt32(glb, 12)));
        var root = said.RootElement;
        var accessors = root.GetProperty("accessors");
        var (triangles, low, high) = (0L, Array.Empty<float>(), Array.Empty<float>());
        foreach (var mesh in root.GetProperty("meshes").EnumerateArray())
        foreach (var part in mesh.GetProperty("primitives").EnumerateArray())
        {
            triangles += accessors[part.GetProperty("indices").GetInt32()].GetProperty("count").GetInt64() / 3;
            var places = accessors[part.GetProperty("attributes").GetProperty("POSITION").GetInt32()];
            (low, high) = ([.. places.GetProperty("min").EnumerateArray().Select(v => v.GetSingle())], [.. places.GetProperty("max").EnumerateArray().Select(v => v.GetSingle())]);
        }
        return (triangles, low, high, root.TryGetProperty("images", out var images) ? images.GetArrayLength() : 0);
    }
}
