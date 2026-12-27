using ILGPU;
using ILGPU.Runtime;
using SpawnDev.ILGPU.ML.Preprocessing;
using SpawnDev.ILGPU.ML.Flux2;
using SpawnDev.ILGPU.ML.Hub;
using SpawnDev.ILGPU.ML.Pipelines;

namespace SpawnDev.AI.Server;

/// <summary>Which of SpawnDev.ILGPU.ML's pipelines draws with a model.</summary>
public enum AiImageFamily
{
    /// <summary>An ONNX trio (text encoder, U-Net, VAE) such as SD-Turbo.</summary>
    StableDiffusion,
    /// <summary>FLUX.2 klein in SpawnDev.ILGPU.ML's own format. It can also change pictures it is given.</summary>
    Flux2,
}

/// <summary>An image model the engine can serve (hub coordinates).</summary>
public sealed record ImageModelOption(string Name, string RepoId, string Note = "")
{
    /// <summary>Which pipeline draws with it.</summary>
    public AiImageFamily Family { get; init; }

    /// <summary>What /api/pull fetches for it, if the host offers that (<see cref="HubModelProvider"/>). Null: its files come when it draws for the first time.</summary>
    public HubModelOption? Download { get; init; }

    /// <summary>The licence, in the words of the model's card.</summary>
    public string License { get; init; } = "";

    /// <summary>Graphics memory it takes while it draws 512x512 from words. Other models make room for that much, and for more when a picture is larger or there are pictures to change.</summary>
    public long NeededBytes { get; init; } = 6_760_000_000;

    /// <summary>The same in the browser (WebGPU), where a model can take less. Null: <see cref="NeededBytes"/>.</summary>
    public long? BrowserNeededBytes { get; init; }

    /// <summary>The part of <see cref="NeededBytes"/> that it only has while it draws. Between two pictures the chip counts it as idle, and whoever needs room can have it. Not in the browser: there
    /// the model keeps nearly all of it until it goes.</summary>
    public long WorkingBytes { get; init; }

    /// <summary>
    /// What a request takes beyond <see cref="NeededBytes"/>. Measured with FLUX.2 klein on an RTX 4070, the most that was allocated during two pictures: 5,881 MB for 512x512, 6,369 for 768x768 and
    /// for 1024x576, 7,031 for 1024x1024; with a picture to change of the same size 7,995 for 512x512 and 10,519 for 1024x1024, and 13,184 with three of them (this says 14,250).
    /// </summary>
    internal long BeyondBytes(int width, int height, IReadOnlyList<AiImageInput> references)
    {
        if (Family != AiImageFamily.Flux2) return 0;
        const double part = 512 * 512;
        var given = references.Select(p => Flux2ReferencePrep.PreparedSize(p.Width, p.Height)).ToArray();
        if (width == 0 && given.Length > 0) (width, height) = given[0];
        return (long)(390e6 * Math.Max(0, width * height / part - 1)) + (given.Length == 0 ? 0 : 1_660_000_000 + (long)(460e6 * given.Sum(g => g.Width * g.Height / part)));
    }

    /// <summary>The steps it was made for.</summary>
    public int Steps { get; init; } = 1;

    /// <summary>How many pictures it can be given to change or to combine. 0: it only draws from words.</summary>
    public int MaxReferences => Family == AiImageFamily.Flux2 ? Flux2Pipeline.MaxReferences : 0;

    /// <summary>What is wrong with this number of pictures, or null when the model takes so many. To be asked before they are decoded: a small file can hold a very large picture.</summary>
    public string? TooMany(int references) => references <= MaxReferences ? null : MaxReferences == 0 ? $"{Name} cannot change pictures." : $"{Name} takes up to {MaxReferences} pictures.";

    /// <summary>What is wrong with this size, or null when the model can draw it.</summary>
    public string? WrongSize(int width, int height) => Family == AiImageFamily.Flux2
        ? width % 16 != 0 || height % 16 != 0 || Math.Min(width, height) < 256 || Math.Max(width, height) > 1024 ? "both sides have to be multiples of 16 from 256 to 1024" : null
        : width != height || width is not (256 or 512) ? "supported are 256x256 and 512x512" : null;
}

/// <summary>A generated image.</summary>
public sealed record AiGeneratedImage(byte[] Rgba, int Width, int Height, int Seed, string Model, double InferenceMs);

/// <summary>A picture to change or to combine: four bytes for each pixel, row by row.</summary>
public sealed record AiImageInput(int Width, int Height, byte[] Rgba)
{
    /// <summary>
    /// Instead of <see cref="Rgba"/>, for pixels that are not in .NET: writes them to a buffer on the chip of the engine, one int for each pixel with red in its lowest byte. It is called once,
    /// when it is this picture's turn, and what it copies from has to stay until the picture is made. All such pictures of a request together have <see cref="MaxPixels"/> at most: they are on
    /// the chip in their full size, 12 bytes for each pixel, beside the model.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public Action<MemoryBuffer1D<int, Stride1D.Dense>>? Put { get; init; }

    /// <summary>The most pixels <see cref="FromPng"/> takes. A model shrinks larger ones than about a million anyway.</summary>
    public const int MaxPixels = 4096 * 4096;

    /// <summary>Reads a PNG file with 8 bits for each colour, not interlaced.</summary>
    /// <exception cref="ArgumentException">It is something else. The message says what.</exception>
    public static AiImageInput FromPng(byte[] file)
    {
        if (file.Length < 33 || !file.AsSpan(0, 8).SequenceEqual((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A])) throw new ArgumentException("a picture has to be a PNG file");
        var (width, height) = PngDecoder.GetDimensions(file);
        if (width < 1 || height < 1 || (long)width * height > MaxPixels) throw new ArgumentException($"a picture of {width}x{height} is too large: 4096x4096 at most");
        byte[]? pixels;
        try { pixels = PngDecoder.DecodePixels(file); }
        catch (Exception ex) when (ex is InvalidDataException or ArgumentException or IndexOutOfRangeException or OverflowException) { throw new ArgumentException("the PNG file is damaged", ex); }
        return new(width, height, pixels ?? throw new ArgumentException("this PNG file cannot be read: it is cut short, or not of the kind with 8 bits for each colour, no palette and no interlacing"));
    }
}

/// <summary>What <see cref="AiImageEngine"/> is doing for a picture.</summary>
public enum AiImageStage
{
    /// <summary>It takes in the words, and the pictures it was given.</summary>
    Reading,
    /// <summary>The part of the model that draws goes to the chip.</summary>
    Loading,
    /// <summary>It draws, step by step.</summary>
    Drawing,
    /// <summary>What it drew becomes pixels.</summary>
    Finishing,
}

/// <summary>How far a picture is. <paramref name="Step"/> counts from 1 while it draws, and is 0 in the other stages.</summary>
public readonly record struct AiImageProgress(AiImageStage Stage, int Step, int Steps);

/// <summary>What to draw.</summary>
public sealed record AiImageRequest(string Prompt)
{
    /// <summary>One of <see cref="AiImageEngine.Models"/>, by name. Null: the default.</summary>
    public string? Model { get; init; }

    /// <summary>Null: 512, or with <see cref="References"/> the shape of the first one.</summary>
    public int? Width { get; init; }

    /// <summary>Null: 512, or with <see cref="References"/> the shape of the first one.</summary>
    public int? Height { get; init; }

    /// <summary>The same seed draws the same picture again. Null: any.</summary>
    public int? Seed { get; init; }

    /// <summary>Null: as many as the model was made for.</summary>
    public int? Steps { get; init; }

    /// <summary>Pictures to change or to combine; <see cref="Prompt"/> says how. See <see cref="ImageModelOption.MaxReferences"/>.</summary>
    public IReadOnlyList<AiImageInput> References { get; init; } = [];

    /// <summary>Told as the picture gets on.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public Action<AiImageProgress>? Progress { get; init; }

    /// <summary>
    /// Takes the finished picture from the chip, one int for each pixel with red in its lowest byte, for a caller that wants the pixels somewhere else than in .NET. The buffer is gone once the
    /// task ends. <see cref="AiGeneratedImage.Rgba"/> is empty then. A model whose pipeline only hands out bytes (<see cref="AiImageFamily.StableDiffusion"/>) does not call it, and fills that.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public Func<MemoryBuffer1D<int, Stride1D.Dense>, Task>? Take { get; init; }

    /// <summary>Why these are more pictures than the chip should hold beside the model. Null: they are not.</summary>
    internal string? TooLarge()
    {
        var pixels = References.Where(p => p.Put != null).Sum(p => (long)p.Width * p.Height);
        return pixels <= AiImageInput.MaxPixels ? null : $"the pictures have {pixels:N0} pixels together, and {AiImageInput.MaxPixels:N0} is the most: make them smaller, a model works with about a million of each";
    }

    /// <summary>What the pictures take on the chip beside the model: those that are <see cref="AiImageInput.Put"/> there, and the finished one if it is taken from there.</summary>
    internal long DeviceBytes(int width, int height)
    {
        // Three floats for each pixel stay until the picture is made. The ints they come from go one picture after the other.
        var put = References.Where(p => p.Put != null).Select(p => (long)p.Width * p.Height).DefaultIfEmpty().ToArray();
        var made = Take == null ? 0 : width > 0 ? (long)width * height : 1024 * 1024;
        return 12 * put.Sum() + 4 * put.Max() + 16 * made;
    }
}

/// <summary>
/// The image-generation engine: its OWN residency slot (an image model lives alongside the LLM -
/// per-kind residency, one resident image pipeline, swap on demand) and its own generation gate.
/// Serves the /v1/images/generations endpoint, the generate_image tool, and the MCP surface.
/// Weights stream from the hub (HTTP into OPFS via <see cref="IModelSource"/>) on both desktop and browser.
/// </summary>
public sealed class AiImageEngine : IDisposable
{
    private readonly IModelSource _source;
    private readonly Accelerator _accelerator;
    private readonly SemaphoreSlim _loadGate = new(1, 1);
    private readonly SemaphoreSlim _runGate = new(1, 1);
    private Painter? _painter;
    // The one that is loaded, or that is being loaded: what NeededBytes speaks of.
    private volatile ImageModelOption? _current;
    // What the request that room is made for takes beyond the model's NeededBytes, or -1 while no room is made; and the most that a finished picture took since the model was loaded.
    private long _pictureBytes = -1, _mostBytes;

    /// <param name="source">Where the files of the models come from.</param>
    /// <param name="http">Not used: everything comes from <paramref name="source"/>.</param>
    /// <param name="accelerator">The chip that draws. The caller keeps it.</param>
    public AiImageEngine(IModelSource source, HttpClient http, Accelerator accelerator)
    {
        _source = source;
        _accelerator = accelerator;
    }

    /// <summary>SD-Turbo as one download: the files that <see cref="ImageGenerationPipeline"/> reads.</summary>
    public static HubModelOption SdTurbo { get; } = new("sd-turbo", ModelHub.KnownModels.SDTurbo, "unet/model.onnx", 2_515_502_262, "Draws small pictures in one step.")
    {
        Draws = true, MoreFiles = ["tokenizer/vocab.json", "tokenizer/merges.txt", "text_encoder/model.onnx", "vae_decoder/model.onnx"],
    };

    /// <summary>FLUX.2 klein 4B with 4-bit weights as one download, with the part that reads pictures it is to change.</summary>
    public static HubModelOption Flux2Klein { get; } = new("flux2-klein", ImageGenerator.Flux2Repo, Flux2Pipeline.TransformerFile, 4_718_766_885, "Draws pictures from words and changes pictures.")
    {
        Draws = true, MoreFiles = [Flux2Pipeline.TokenizerFile, Flux2Pipeline.NormFile, Flux2Pipeline.VaeFile, Flux2Pipeline.VaeEncoderFile, Flux2Pipeline.EncoderFile],
    };

    /// <summary>The image models this library knows. Verified-first: SD-Turbo is E2E-gated (WebGPU/CUDA/OpenCL);
    /// add candidates after they pass the inspector pre-flight + a generation gate.</summary>
    public static IReadOnlyList<ImageModelOption> Known { get; } =
    [
        new(SdTurbo.Name, SdTurbo.Repo, "verified - single-step 512x512, E2E-gated on WebGPU/CUDA/OpenCL")
        {
            Download = SdTurbo, License = "Stability AI Non-Commercial Research Community License",
            // Measured on an RTX 4070 (2026-12-27): at most 6,757 MB on CUDA and 6,688 on OpenCL, of which 4,800 and 4,712 stay in use between two pictures; in Chrome (WebGPU) 5,064, of which 4,740 stay.
            NeededBytes = 6_760_000_000, WorkingBytes = 1_960_000_000, BrowserNeededBytes = 5_100_000_000,
        },
        new(Flux2Klein.Name, Flux2Klein.Repo, "FLUX.2 klein 4B, four steps, up to 1024x1024, changes and combines pictures")
        {
            // Measured on an RTX 4070 (Tuvok): 2.4 GB of weights and 3.2 GB that the decoder keeps after a picture of 512x512, and the text's 0.2 GB. 4.3 GB of it are in use between two pictures.
            Family = AiImageFamily.Flux2, Download = Flux2Klein, License = "Apache License 2.0", Steps = 4, NeededBytes = 5_900_000_000, WorkingBytes = 1_600_000_000,
        },
    ];

    /// <summary>The models that requests can name: at first those of <see cref="Known"/>.</summary>
    public List<ImageModelOption> Models { get; } = [.. Known];

    /// <summary>The model used when a request names none.</summary>
    public string DefaultModel { get; set; } = "sd-turbo";

    /// <summary>Whether an image model currently holds GPU memory.</summary>
    /// <remarks>
    /// Exposed so the model residency (SpawnDev.ILGPU.ML ModelResidency) can decide whether anything actually needs evicting. Without
    /// it the budget has to assume the worst and evicts models that were never loaded.
    /// </remarks>
    public bool IsLoaded => _painter != null;

    /// <summary>The model that is loaded or being loaded, or empty.</summary>
    public string LoadingModel => _current?.Name ?? "";

    /// <summary>Graphics memory that the model takes which is loaded or being loaded. While <see cref="EvictOtherKind"/> runs, with the pictures that go to the chip beside it.</summary>
    public long NeededBytes => Needs(_current ?? Resolve(null) ?? Models[0]) + Math.Max(Interlocked.Read(ref _pictureBytes), Interlocked.Read(ref _mostBytes));

    private bool InBrowser => _accelerator.AcceleratorType == AcceleratorType.WebGPU;
    private long Needs(ImageModelOption option) => InBrowser ? option.BrowserNeededBytes ?? option.NeededBytes : option.NeededBytes;

    /// <summary>
    /// While <see cref="EvictOtherKind"/> runs with a model that is loaded: what it needs for this picture beside what it has. 0 for one that is not loaded, whose <see cref="NeededBytes"/> has all of
    /// it. With SpawnDev.ILGPU.ML's residency: <c>images.EvictOtherKind = () => residency.EnsureRoomForAsync("image", images.MoreBytes);</c>
    /// </summary>
    public long MoreBytes => _painter is { } p && Interlocked.Read(ref _pictureBytes) is >= 0 and var now ? Math.Max(0, now - Interlocked.Read(ref _mostBytes)) + (InBrowser ? 0 : p.Option.WorkingBytes) : 0;

    /// <summary>Progress callback while a model loads ((stage, pct)).</summary>
    public Action<string, int>? OnLoadProgress { get; set; }

    /// <summary>Called before a picture is drawn, to evict the OTHER model kind (the LLM)
    /// from the shared GPU before we load/run an image model - one large model resident per device. Prevents the
    /// LLM + image co-residence OOM / WebGPU device-loss (page crash). No-op if null.</summary>
    public Func<Task>? EvictOtherKind { get; set; }

    /// <summary>Resolve a requested name to a known option (null = unknown).</summary>
    public ImageModelOption? Resolve(string? name)
    {
        name = string.IsNullOrWhiteSpace(name) ? DefaultModel : name;
        return Models.FirstOrDefault(m => string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Generate one image (loads/swaps the resident model as needed; serialized).</summary>
    public Task<AiGeneratedImage> GenerateAsync(string prompt, string? model = null, int? seed = null, int? steps = null, CancellationToken ct = default)
        => GenerateAsync(new AiImageRequest(prompt) { Model = model, Seed = seed, Steps = steps }, ct);

    /// <summary>Draws one picture. One at a time; the others wait.</summary>
    /// <exception cref="FileNotFoundException">There is no such model in <see cref="Models"/>.</exception>
    /// <exception cref="ArgumentException">The model cannot draw this. The message says why.</exception>
    public async Task<AiGeneratedImage> GenerateAsync(AiImageRequest request, CancellationToken ct = default)
    {
        var option = Resolve(request.Model) ?? throw new FileNotFoundException($"Image model '{request.Model}' is not in the image model list.");
        if (option.TooMany(request.References.Count) is { } many) throw new ArgumentException(many);
        if (request.TooLarge() is { } large) throw new ArgumentException(large);
        // With pictures and no size, the pipeline takes the shape of the first one.
        var (width, height) = request.References.Count > 0 && request is { Width: null, Height: null } ? (0, 0) : (request.Width ?? request.Height ?? 512, request.Height ?? request.Width ?? 512);
        if (width > 0 && option.WrongSize(width, height) is { } wrong) throw new ArgumentException($"{option.Name} cannot draw {width}x{height}: {wrong}.");

        var beyond = option.Family == AiImageFamily.Flux2 ? request.DeviceBytes(width, height) + option.BeyondBytes(width, height, request.References) : 0;
        await EngineGates.EnterAsync(_runGate, token => EnsureLoadedAsync(option, beyond, token), () => _painter?.Option == option, ct).ConfigureAwait(false);
        try
        {
            ct.ThrowIfCancellationRequested();
            var seed = request.Seed ?? Random.Shared.Next();
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var (rgba, w, h) = await _painter!.DrawAsync(request, width, height, seed, Math.Max(1, request.Steps ?? option.Steps), ct).ConfigureAwait(false);
            Interlocked.Exchange(ref _mostBytes, Math.Max(beyond, Interlocked.Read(ref _mostBytes)));
            ct.ThrowIfCancellationRequested();
            return new AiGeneratedImage(rgba, w, h, seed, option.Name, clock.Elapsed.TotalMilliseconds);
        }
        finally
        {
            if (_painter?.LeftBehind > MostLeftBehind) Drop(); // the next picture loads it again
            _runGate.Release();
        }
    }

    private async Task EnsureLoadedAsync(ImageModelOption option, long pictures, CancellationToken ct)
    {
        async Task MakeRoomAsync()
        {
            if (EvictOtherKind == null) return;
            Interlocked.Exchange(ref _pictureBytes, pictures);
            try { await EvictOtherKind().ConfigureAwait(false); }
            finally { Interlocked.Exchange(ref _pictureBytes, -1); }
        }
        await _loadGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_painter?.Option == option)
            {
                // It is there: this says that it is in use, and MoreBytes how much more it needs for this picture than it holds.
                await MakeRoomAsync().ConfigureAwait(false);
                return;
            }
            // The one before goes first. While it is there, the kind counts as loaded, and no room would be made for a larger one.
            await EngineGates.ReplaceAsync(_runGate, Drop, ct).ConfigureAwait(false);
            _current = option;
            Interlocked.Exchange(ref _mostBytes, 0);
            try
            {
                await MakeRoomAsync().ConfigureAwait(false);
                _painter = option.Family == AiImageFamily.Flux2 ? await FluxPainter.LoadAsync(this, option).ConfigureAwait(false) : await DiffusionPainter.LoadAsync(this, option).ConfigureAwait(false);
            }
            finally
            {
                if (_painter == null) { _current = null; Interlocked.Exchange(ref _mostBytes, 0); }
                // The end-of-load marker - see AiSpeechEngine for why it is in a finally. The pipeline
                // does not emit one of its own, so a failed load would strand the last stage.
                OnLoadProgress?.Invoke("idle", 100);
            }
        }
        finally { _loadGate.Release(); }
    }

    /// <summary>Free the resident image pipeline from GPU memory (for the LLM registry to call before it
    /// loads a model). Safe when nothing is resident. It waits for the picture that is being drawn.</summary>
    public Task EvictAsync() => EngineGates.EvictAsync(_runGate, _loadGate, Drop);

    private void Drop()
    {
        _painter?.Dispose();
        _painter = null;
        Interlocked.Exchange(ref _mostBytes, 0);
        _current = null;
    }

    public void Dispose()
    {
        Drop();
        _loadGate.Dispose();
        _runGate.Dispose();
    }

    /// <summary>
    /// SpawnDev.ILGPU.ML 5.8.86 leaves 4 MiB on the chip for each picture that FLUX.2 draws, and as much for each part of a larger one, until the model goes (measured 2026-12-27). So it goes when that has
    /// become this much, which is 128 pictures of 512x512. To be removed with the version that gives it back.
    /// </summary>
    internal long MostLeftBehind { get; set; } = 512L << 20;

    /// <summary>A loaded model that draws.</summary>
    private abstract class Painter(ImageModelOption option) : IDisposable
    {
        public ImageModelOption Option => option;
        /// <summary>Bytes on the chip that only <see cref="Dispose"/> frees, and that become more with each picture.</summary>
        public long LeftBehind { get; protected set; }
        public abstract Task<(byte[] Rgba, int Width, int Height)> DrawAsync(AiImageRequest request, int width, int height, int seed, int steps, CancellationToken ct);
        public abstract void Dispose();
    }

    private sealed class DiffusionPainter(ImageModelOption option, ImageGenerationPipeline pipe) : Painter(option)
    {
        public static async Task<Painter> LoadAsync(AiImageEngine engine, ImageModelOption option)
            => new DiffusionPainter(option, await ImageGenerationPipeline.CreateAsync(engine._accelerator, engine._source, option.RepoId, onProgress: engine.OnLoadProgress).ConfigureAwait(false));

        public override async Task<(byte[], int, int)> DrawAsync(AiImageRequest request, int width, int height, int seed, int steps, CancellationToken ct)
        {
            (pipe.NumInferenceSteps, pipe.GuidanceScale, pipe.Seed, pipe.Width, pipe.Height) = (steps, 0f, seed, width, height);
            // It counts the text before the steps and the pixels after them.
            void Tell(int done, int _) => request.Progress?.Invoke(done == 0 ? new(AiImageStage.Reading, 0, steps) : done > steps ? new(AiImageStage.Finishing, 0, steps) : new(AiImageStage.Drawing, done, steps));
            pipe.OnProgress += Tell;
            try
            {
                var result = await pipe.RunAsync(new ImageGenerationInput { Prompt = request.Prompt }).ConfigureAwait(false);
                return (result.ImageRGBA, result.Width, result.Height);
            }
            finally { pipe.OnProgress -= Tell; }
        }

        public override void Dispose() => pipe.Dispose();
    }

    private sealed class FluxPainter(ImageModelOption option, Flux2Pipeline pipe, Accelerator chip) : Painter(option)
    {
        private readonly PixelKernels _pixels = new(chip);

        public static async Task<Painter> LoadAsync(AiImageEngine engine, ImageModelOption option)
        {
            var pipe = await Flux2Pipeline.CreateAsync(engine._accelerator, engine._source, option.RepoId, 512, engine.OnLoadProgress).ConfigureAwait(false);
            // ML 5.8.86 does not give back what the encoder makes of a picture that is changed: 0.5 MB for each one of 512x512, until the model goes. This way the next one takes its place.
            if (pipe.VaeEncoderFactory is { } encoder) pipe.VaeEncoderFactory = async (height, width) => { var session = await encoder(height, width).ConfigureAwait(false); session.OutputsLiveUntilNextRun = true; return session; };
            // The next picture then needs no load. EvictAsync frees it.
            pipe.KeepTransformerResident = true;
            return new FluxPainter(option, pipe, engine._accelerator);
        }

        public override async Task<(byte[], int, int)> DrawAsync(AiImageRequest request, int width, int height, int seed, int steps, CancellationToken ct)
        {
            var there = new List<MemoryBuffer1D<float, Stride1D.Dense>>();
            try
            {
                var references = new List<Flux2ReferenceImage>();
                foreach (var picture in request.References)
                {
                    if (picture.Put == null) { references.Add(new(picture.Width, picture.Height, picture.Rgba)); continue; }
                    ct.ThrowIfCancellationRequested();
                    using var packed = chip.Allocate1D<int>((long)picture.Width * picture.Height);
                    picture.Put(packed);
                    there.Add(chip.Allocate1D<float>(3 * packed.Length));
                    _pixels.Unpack(packed.View, there[^1].View);
                    await chip.SynchronizeAsync().ConfigureAwait(false); // the ints go here
                    references.Add(Flux2ReferenceImage.FromDevice(there[^1].View, picture.Width, picture.Height));
                }
                using var image = await RunAsync(request, references, width, height, seed, steps, ct).ConfigureAwait(false);
                // It draws in parts of 512x512 that lie 128 over each other.
                static int Parts(int side) => side <= 512 ? 1 : (side - 128 + 383) / 384;
                LeftBehind += (4L << 20) * Parts(image.Width) * Parts(image.Height);
                if (request.Take == null) return (image.Rgba, image.Width, image.Height);
                ct.ThrowIfCancellationRequested();
                using var pixels = chip.Allocate1D<int>((long)image.Width * image.Height);
                _pixels.Pack(image.DeviceImage!.View, pixels.View);
                await chip.SynchronizeAsync().ConfigureAwait(false);
                await request.Take(pixels).ConfigureAwait(false);
                return ([], image.Width, image.Height);
            }
            finally
            {
                // After a failure the chip may still be at work on them. If it is the chip that failed, that is said already.
                if (there.Count > 0) try { await chip.SynchronizeAsync().ConfigureAwait(false); } catch (Exception) { }
                foreach (var buffer in there) buffer.Dispose();
            }
        }

        private Task<Flux2Image> RunAsync(AiImageRequest request, List<Flux2ReferenceImage> references, int width, int height, int seed, int steps, CancellationToken ct)
            => pipe.RunAsync(new Flux2Request
            {
                Prompt = request.Prompt, Seed = seed, Steps = steps, Width = width, Height = height, DeviceImage = request.Take != null, Cancel = ct,
                References = references.Count == 0 ? null : references,
                Progress = (stage, step, _) => request.Progress?.Invoke(stage switch
                {
                    "transformer" => new(AiImageStage.Loading, 0, steps),
                    "vae" => new(AiImageStage.Finishing, 0, steps),
                    _ when stage.StartsWith("denoise", StringComparison.Ordinal) => new(AiImageStage.Drawing, step + 1, steps),
                    _ => new AiImageProgress(AiImageStage.Reading, 0, steps),
                }),
            });

        public override void Dispose() { pipe.Dispose(); _pixels.Dispose(); }
    }
}
