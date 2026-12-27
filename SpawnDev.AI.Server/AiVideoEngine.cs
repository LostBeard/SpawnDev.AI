using ILGPU;
using ILGPU.Runtime;
using SpawnDev.ILGPU.ML.Hub;
using SpawnDev.ILGPU.ML.Ltx;
using SpawnDev.ILGPU.ML.Wan;
using SpawnDev.SpawnJS.JSObjects;

namespace SpawnDev.AI.Server;

/// <summary>A video model the engine can serve (hub coordinates).</summary>
public sealed record VideoModelOption(string Name, string RepoId, string Note = "")
{
    /// <summary>What /api/pull fetches for it, if the host offers that (<see cref="HubModelProvider"/>). Null: its files come when they are needed for the first time.</summary>
    public HubModelOption? Download { get; init; }

    /// <summary>The licence, in the words of the model's card.</summary>
    public string License { get; init; } = "";

    /// <summary>Graphics memory it takes at its peak. Other models make room for that much.</summary>
    public long NeededBytes { get; init; }

    /// <summary>The frames for each second that it was made for.</summary>
    public int FrameRate { get; init; } = 24;

    /// <summary>The most frames of one video.</summary>
    public int MostFrames { get; init; } = 121;

    /// <summary>The most pixels of one frame.</summary>
    public int MostPixels { get; init; } = 704 * 480;

    /// <summary>What is wrong with this size, or null when the model can make it.</summary>
    public string? WrongSize(int width, int height)
        => width % 32 != 0 || height % 32 != 0 || Math.Min(width, height) < 256 || (long)width * height > MostPixels ? $"both sides have to be multiples of 32 and at least 256, with {MostPixels:N0} pixels together at most" : null;

    /// <summary>What is wrong with this number of frames, or null when the model can make so many.</summary>
    public string? WrongLength(int frames) => frames < 9 || frames > MostFrames || frames % 8 != 1 ? $"it has to be 8 times something and 1 more, from 9 to {MostFrames}" : null;

    /// <summary>The number of frames that comes closest to this many seconds.</summary>
    public int FramesFor(double seconds) => 8 * Math.Clamp((int)Math.Round((seconds * FrameRate - 1) / 8), 1, (MostFrames - 1) / 8) + 1;
}

/// <summary>What the engine is doing for a video.</summary>
public enum AiVideoStage
{
    /// <summary>Reads the words, and the pictures if there are any.</summary>
    Reading,
    /// <summary>Loads the part of the model that comes next.</summary>
    Loading,
    /// <summary>Draws, step by step. All frames get clearer together.</summary>
    Drawing,
    /// <summary>Turns the result into pixels.</summary>
    Finishing,
    /// <summary>Makes a file of them.</summary>
    Writing,
}

/// <summary>How far a video is. <paramref name="Step"/> counts from 1 while it draws, and is 0 in the other stages.</summary>
public readonly record struct AiVideoProgress(AiVideoStage Stage, int Step, int Steps);

/// <summary>The finished frames on the chip: buffers of whole frames, one after the other, each [frames, height, width, 3] from 0 to 1.</summary>
public sealed record AiVideoFrames(Accelerator Chip, IReadOnlyList<ArrayView1D<float, Stride1D.Dense>> Parts, int Width, int Height, int Frames, int FrameRate);

/// <summary>A video as a file: in .NET, or in a browser outside of it.</summary>
/// <param name="MediaType">Such as "video/webm".</param>
/// <param name="Bytes">Empty if it is <paramref name="Outside"/>.</param>
/// <param name="Outside">Whoever gets it disposes it.</param>
public sealed record AiVideoFile(string MediaType, byte[] Bytes, ArrayBuffer? Outside = null);

/// <summary>
/// Makes a file of frames. This library has no codec, so an app that wants videos brings one: <c>services.AddSingleton&lt;IAiVideoEncoder, ...&gt;()</c>, which the browser's worker finds, too.
/// SpawnDev.Codecs' VideoFileEncoderGpu takes the frames as they are.
/// </summary>
public interface IAiVideoEncoder
{
    /// <summary>Called while the engine is held for this video. The frames are gone once the task ends, and so should be whatever it has put on the chip for them.</summary>
    Task<AiVideoFile> EncodeAsync(AiVideoFrames frames, CancellationToken ct);
}

/// <summary>What the video should show.</summary>
public sealed record AiVideoRequest(string Prompt)
{
    /// <summary>One of <see cref="AiVideoEngine.Models"/>, by name. Null: the default.</summary>
    public string? Model { get; init; }

    /// <summary>A multiple of 32.</summary>
    public int Width { get; init; } = 704;

    /// <summary>A multiple of 32.</summary>
    public int Height { get; init; } = 480;

    /// <summary>8 times something and 1 more. See <see cref="VideoModelOption.FramesFor"/>.</summary>
    public int Frames { get; init; } = 97;

    /// <summary>The same seed makes the same video again. Null: any.</summary>
    public int? Seed { get; init; }

    /// <summary>The picture that the video begins with. It is scaled to cover the video, and cut in its middle.</summary>
    public AiImageInput? First { get; init; }

    /// <summary>The picture that the video ends with.</summary>
    public AiImageInput? Last { get; init; }

    /// <summary>Told as the video gets on.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public Action<AiVideoProgress>? Progress { get; init; }
}

/// <summary>A finished video.</summary>
public sealed record AiGeneratedVideo(AiVideoFile File, int Width, int Height, int Frames, int FrameRate, int Seed, string Model, double InferenceMs);

/// <summary>
/// Makes videos from words, and from pictures that they begin or end with. Its models come in parts that are on the chip one after the other, so nothing stays there between two videos. One video
/// at a time; the others wait.
/// </summary>
/// <param name="source">Where the files of the models come from.</param>
/// <param name="accelerator">The chip that does it. The caller keeps it.</param>
/// <param name="encoder">Makes the file. Null: the engine says that it cannot make videos.</param>
public sealed class AiVideoEngine(IModelSource source, Accelerator accelerator, IAiVideoEncoder? encoder) : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly PixelKernels _pixels = new(accelerator);
    private LtxPipeline? _pipe;
    private VideoModelOption? _last; // whose files _pipe reads. It keeps the last prompts it has read, and no weights
    private volatile VideoModelOption? _current;
    private volatile bool _loaded;

    /// <summary>LTX-Video 2B with 8-bit weights as one download, with the part that reads pictures.</summary>
    public static HubModelOption LtxVideo { get; } = Ltx();

    private static HubModelOption Ltx()
    {
        var files = Files;
        return new("ltx-video", LtxPipeline.DefaultRepo, files.Dit, LtxBytes, "Makes videos of a few seconds from words and pictures.")
        {
            Draws = true, MoreFiles = [files.Tokenizer, files.TextEncoder, files.Vae, files.VaeEncoder!],
        };
    }

    // The sizes that the hub gives for these five files.
    private const long LtxBytes = 10_020_108_923;

    private static LtxPaths Files => LtxPaths.InRepo(LtxPaths.DitFile("q8"));

    /// <summary>The video models this library knows.</summary>
    public static IReadOnlyList<VideoModelOption> Known { get; } =
    [
        new(LtxVideo.Name, LtxVideo.Repo, "LTX-Video 2B 0.9.8 distilled, seven steps, up to five seconds")
        {
            // ML's measurement on CUDA for 97 frames of 704x480: 4.5 GB while the pixels are made, and those take 0.4 GB as floats.
            Download = LtxVideo, License = "LTXV Open Weights License 0.X", NeededBytes = 4_900_000_000,
        },
    ];

    /// <summary>The models that requests can name: at first those of <see cref="Known"/>.</summary>
    public List<VideoModelOption> Models { get; } = [.. Known];

    /// <summary>The model used when a request names none.</summary>
    public string DefaultModel { get; set; } = "ltx-video";

    /// <summary>Whether a video is being made: only then something is on the chip.</summary>
    public bool IsLoaded => _loaded;

    /// <summary>Graphics memory that the model takes which is at work.</summary>
    public long NeededBytes => (_current ?? Resolve(null) ?? Models[0]).NeededBytes;

    /// <summary>Called before a video is made, so that other models make room. No-op if null.</summary>
    public Func<Task>? EvictOtherKind { get; set; }

    /// <summary>The model of this name; null: the default one. Null if there is none.</summary>
    public VideoModelOption? Resolve(string? name)
    {
        name = string.IsNullOrWhiteSpace(name) ? DefaultModel : name;
        return Models.FirstOrDefault(m => string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Makes one video.</summary>
    /// <exception cref="FileNotFoundException">There is no such model in <see cref="Models"/>.</exception>
    /// <exception cref="ArgumentException">The model cannot make this. The message says why.</exception>
    /// <exception cref="NotSupportedException">Nothing here makes a file of the frames.</exception>
    public async Task<AiGeneratedVideo> GenerateAsync(AiVideoRequest request, CancellationToken ct = default)
    {
        var option = Resolve(request.Model) ?? throw new FileNotFoundException($"Video model '{request.Model}' is not in the video model list.");
        if (option.WrongSize(request.Width, request.Height) is { } size) throw new ArgumentException($"{option.Name} cannot make {request.Width}x{request.Height}: {size}.");
        if (option.WrongLength(request.Frames) is { } length) throw new ArgumentException($"{option.Name} cannot make {request.Frames} frames: {length}.");
        if (new[] { request.First, request.Last }.FirstOrDefault(p => p != null && (long)p.Width * p.Height > AiImageInput.MaxPixels) is { } large) throw new ArgumentException($"a picture of {large.Width}x{large.Height} is too large: {AiImageInput.MaxPixels:N0} pixels at most");
        if (encoder == null) throw new NotSupportedException("Nothing here makes a file of a video's frames. The app has to bring that: services.AddSingleton<IAiVideoEncoder, ...>() in its Program.cs.");
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        var given = new List<MemoryBuffer1D<float, Stride1D.Dense>>();
        try
        {
            if (_pipe == null || _last != option)
            {
                _pipe?.Dispose();
                (_pipe, _last) = (null, null); // if there is no new one, the old one is not used again
                (_pipe, _last) = (new(accelerator, source, option.RepoId, Files), option);
            }
            // Room is made for this one, and before it counts as loaded: for one that does, none would be made.
            _current = option;
            if (EvictOtherKind != null) await EvictOtherKind().ConfigureAwait(false);
            _loaded = true;
            var seed = request.Seed ?? Random.Shared.Next();
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var pictures = new List<LtxCondition>();
            foreach (var (picture, at) in new[] { (request.First, 0), (request.Last, request.Frames - 1) })
                if (picture != null) pictures.Add(LtxCondition.Device((await PutAsync(picture, given).ConfigureAwait(false)).View, picture.Width, picture.Height, frameIndex: at));
            ct.ThrowIfCancellationRequested();
            using var video = await _pipe.GenerateAsync(new LtxRequest
            {
                Prompt = request.Prompt, Width = request.Width, Height = request.Height, Frames = request.Frames, FrameRate = option.FrameRate, Seed = seed, DeviceFrames = true,
                Conditions = pictures.Count == 0 ? null : pictures,
            }, new Told(request.Progress), ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            request.Progress?.Invoke(new(AiVideoStage.Writing, 0, LtxSampler.DistilledFirstPass.Length));
            var file = await encoder.EncodeAsync(new(accelerator, [.. video.DeviceFrameParts!.Select(p => p.View)], video.Width, video.Height, video.Frames, option.FrameRate), ct).ConfigureAwait(false);
            return new(file, video.Width, video.Height, video.Frames, option.FrameRate, seed, option.Name, clock.Elapsed.TotalMilliseconds);
        }
        finally
        {
            // After a failure the chip may still be at work on them. If it is the chip that failed, that is said already.
            if (given.Count > 0) try { await accelerator.SynchronizeAsync().ConfigureAwait(false); } catch (Exception) { }
            foreach (var picture in given) picture.Dispose();
            (_loaded, _current) = (false, null);
            _gate.Release();
        }
    }

    /// <summary>The picture as the pipeline takes it: three floats for each pixel, on the chip.</summary>
    private async Task<MemoryBuffer1D<float, Stride1D.Dense>> PutAsync(AiImageInput picture, List<MemoryBuffer1D<float, Stride1D.Dense>> given)
    {
        var pixels = (long)picture.Width * picture.Height;
        using var packed = accelerator.Allocate1D<int>(pixels);
        if (picture.Put != null) picture.Put(packed);
        else
            {
                var words = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, int>(picture.Rgba.AsSpan());
                if (words.Length != packed.Length) throw new ArgumentException($"a picture of {picture.Width}x{picture.Height} has {packed.Length * 4:N0} bytes, and {picture.Rgba.Length:N0} came.");
                packed.View.CopyFromCPU(ref System.Runtime.InteropServices.MemoryMarshal.GetReference(words), words.Length);
            }
        given.Add(accelerator.Allocate1D<float>(3 * pixels));
        _pixels.Unpack(packed.View, given[^1].View);
        await accelerator.SynchronizeAsync().ConfigureAwait(false); // the ints go here
        return given[^1];
    }

    /// <summary>Waits for the video that is being made. Nothing stays on the chip after it.</summary>
    public async Task EvictAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        _gate.Release();
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        _pipe?.Dispose();
        _pixels.Dispose();
        _gate.Dispose();
    }

    /// <summary>What the pipeline says, in the words of this engine. Not Progress: that one would tell it later, and in any order.</summary>
    private sealed class Told(Action<AiVideoProgress>? tell) : IProgress<WanProgress>
    {
        private static readonly int Steps = LtxSampler.DistilledFirstPass.Length;

        public void Report(WanProgress now) => tell?.Invoke(now switch
        {
            { Stage: "denoise", Fraction: 0 } when now.Message.StartsWith("loading", StringComparison.Ordinal) => new(AiVideoStage.Loading, 0, Steps),
            // It speaks of a step when that is done, and of the first one when it begins.
            { Stage: "denoise" } => new(AiVideoStage.Drawing, Math.Min(Steps, (int)Math.Round(now.Fraction * Steps) + 1), Steps),
            { Stage: "decode" } => new(AiVideoStage.Finishing, 0, Steps),
            _ => new(AiVideoStage.Reading, 0, Steps),
        });
    }
}
