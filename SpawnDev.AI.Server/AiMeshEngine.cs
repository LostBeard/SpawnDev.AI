using ILGPU;
using ILGPU.Runtime;
using SpawnDev.ILGPU.ML;
using SpawnDev.ILGPU.ML.Hub;
using SpawnDev.ILGPU.ML.Pipelines;
using SpawnDev.ILGPU.ML.Trellis2;

namespace SpawnDev.AI.Server;

/// <summary>A model that makes 3D objects.</summary>
public sealed record MeshModelOption(string Name, string Note = "")
{
    /// <summary>What /api/pull fetches for it, if the host offers that (<see cref="HubModelProvider"/>). Null: its files come when they are needed for the first time.</summary>
    public HubModelOption? Download { get; init; }

    /// <summary>The licences of its parts.</summary>
    public string License { get; init; } = "";

    /// <summary>Graphics memory it takes at its peak. Other models make room for that much.</summary>
    public long NeededBytes { get; init; }
}

/// <summary>What the engine is doing for a 3D object, in this order.</summary>
public enum AiMeshStage
{
    /// <summary>Finds the object in the picture.</summary>
    CuttingOut,
    /// <summary>Looks at it.</summary>
    Looking,
    /// <summary>Works out where in space there is something.</summary>
    Roughing,
    /// <summary>Works out the surface.</summary>
    Shaping,
    /// <summary>Works out what each place looks like.</summary>
    Colouring,
    /// <summary>Makes a file of triangles and textures.</summary>
    Finishing,
}

/// <summary>What the 3D object is made from.</summary>
/// <param name="Picture">One whole object. If some of the picture is see-through, that is its background; otherwise the engine cuts the object out.</param>
public sealed record AiMeshRequest(AiImageInput Picture)
{
    /// <summary>One of <see cref="AiMeshEngine.Models"/>, by name. Null: the default.</summary>
    public string? Model { get; init; }

    /// <summary>The same seed makes the same object again. Null: any.</summary>
    public int? Seed { get; init; }

    /// <summary>About how many triangles the file has at most. Below 50,000, thin parts get holes.</summary>
    public int MostTriangles { get; init; } = 150_000;

    /// <summary>The side of the textures, in dots.</summary>
    public int TextureSize { get; init; } = 2048;

    /// <summary>Told when a stage begins.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public Action<AiMeshStage>? Progress { get; init; }
}

/// <summary>A finished 3D object.</summary>
/// <param name="Glb">A glTF file in one piece (GLB): triangles, colours, and how metallic and rough each place is.</param>
public sealed record AiGeneratedMesh(byte[] Glb, int Seed, string Model, double InferenceMs);

/// <summary>
/// Makes 3D objects from pictures. Its models are on the chip one after the other, so nothing stays there between two objects. One object at a time; the others wait.
/// </summary>
/// <param name="source">Where the files of the models come from.</param>
/// <param name="accelerator">The chip that does it. The caller keeps it.</param>
public sealed class AiMeshEngine(IModelSource source, Accelerator accelerator) : IDisposable
{
    private const string CutOutRepo = "briaai/RMBG-1.4", CutOutFile = "onnx/model.onnx", TrellisRepo = "microsoft/TRELLIS.2-4B";

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly PixelKernels _pixels = new(accelerator);
    private Trellis2ImageTo3D? _trellis; // its kernels, and no weights
    private volatile MeshModelOption? _current;
    private volatile bool _loaded;

    /// <summary>TRELLIS.2 and the model that cuts objects out, as one download.</summary>
    public static HubModelOption Trellis2 { get; } = OneDownload();

    private static HubModelOption OneDownload()
    {
        // A .json file lies beside each checkpoint. The part that looks at pictures has none that is read.
        (string Repo, string File)[] files = [(TrellisRepo, "pipeline.json"), .. Trellis2Weights.HubWeightFiles().SelectMany(f =>
            f.Path.StartsWith("ckpts/", StringComparison.Ordinal) ? new[] { f, (f.Repo, Path.ChangeExtension(f.Path, ".json")) } : [f]), (CutOutRepo, CutOutFile)];
        var own = files.Where(f => f.Repo == TrellisRepo).Select(f => f.File).ToList();
        return new("trellis2", TrellisRepo, own[0], TrellisBytes, "Makes a 3D object from a picture.") { Draws = true, MoreFiles = [.. own.Skip(1)], FilesElsewhere = [.. files.Where(f => f.Repo != TrellisRepo)] };
    }

    // The sizes that the hub gives for these files.
    private const long TrellisBytes = 11_186_924_550;

    /// <summary>The 3D models this library knows.</summary>
    public static IReadOnlyList<MeshModelOption> Known { get; } =
    [
        new(Trellis2.Name, "TRELLIS.2 4B, at 512 steps for each side")
        {
            // ML's measurement on CUDA (RTX 4070): 3 GB at the peak.
            Download = Trellis2, NeededBytes = 3_300_000_000,
            License = "MIT (TRELLIS.2), DINOv3 License (the part that looks at pictures), BRIA RMBG-1.4 (the part that cuts out, not for commercial use)",
        },
    ];

    /// <summary>The models that requests can name: at first those of <see cref="Known"/>.</summary>
    public List<MeshModelOption> Models { get; } = [.. Known];

    /// <summary>The model used when a request names none.</summary>
    public string DefaultModel { get; set; } = "trellis2";

    /// <summary>Whether an object is being made: only then something is on the chip.</summary>
    public bool IsLoaded => _loaded;

    /// <summary>Graphics memory that the model takes which is at work.</summary>
    public long NeededBytes => (_current ?? Resolve(null) ?? Models[0]).NeededBytes;

    /// <summary>Called before an object is made, so that other models make room. No-op if null.</summary>
    public Func<Task>? EvictOtherKind { get; set; }

    /// <summary>The model of this name; null: the default one. Null if there is none.</summary>
    public MeshModelOption? Resolve(string? name)
    {
        name = string.IsNullOrWhiteSpace(name) ? DefaultModel : name;
        return Models.FirstOrDefault(m => string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Makes one 3D object.</summary>
    /// <exception cref="FileNotFoundException">There is no such model in <see cref="Models"/>.</exception>
    /// <exception cref="ArgumentException">Nothing can be made of this picture. The message says why.</exception>
    public async Task<AiGeneratedMesh> GenerateAsync(AiMeshRequest request, CancellationToken ct = default)
    {
        var option = Resolve(request.Model) ?? throw new FileNotFoundException($"3D model '{request.Model}' is not in the 3D model list.");
        var (width, height) = (request.Picture.Width, request.Picture.Height);
        if ((long)width * height > AiImageInput.MaxPixels) throw new ArgumentException($"a picture of {width}x{height} is too large: {AiImageInput.MaxPixels:N0} pixels at most.");
        if (request.MostTriangles < 1000 || request.TextureSize is < 256 or > 8192) throw new ArgumentException("it takes at least 1,000 triangles, and textures of 256 to 8192 dots.");
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        MemoryBuffer1D<int, Stride1D.Dense>? picture = null;
        try
        {
            // Room is made for this one, and before it counts as loaded: for one that does, none would be made.
            _current = option;
            if (EvictOtherKind != null) await EvictOtherKind().ConfigureAwait(false);
            _loaded = true;
            var seed = request.Seed ?? Random.Shared.Next();
            var clock = System.Diagnostics.Stopwatch.StartNew();
            picture = accelerator.Allocate1D<int>((long)width * height);
            if (request.Picture.Put != null) request.Picture.Put(picture);
            else
            {
                var words = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, int>(request.Picture.Rgba.AsSpan());
                if (words.Length != picture.Length) throw new ArgumentException($"a picture of {request.Picture.Width}x{request.Picture.Height} has {picture.Length * 4:N0} bytes, and {request.Picture.Rgba.Length:N0} came.");
                picture.View.CopyFromCPU(ref System.Runtime.InteropServices.MemoryMarshal.GetReference(words), words.Length);
            }

            var (clear, solid) = await _pixels.LookAsync(picture.View).ConfigureAwait(false);
            if (clear == 0)
            {
                request.Progress?.Invoke(AiMeshStage.CuttingOut);
                var whole = picture;
                picture = await CutOutAsync(whole, width, height, ct).ConfigureAwait(false);
                whole.Dispose();
                (_, solid) = await _pixels.LookAsync(picture.View).ConfigureAwait(false);
            }
            if (solid < 64) throw new ArgumentException("no object stands out from the background of this picture.");

            request.Progress?.Invoke(AiMeshStage.Looking);
            _trellis ??= new(accelerator, Trellis2Weights.FromModelSource(source));
            _trellis.StageDone = (done, _) => { if (After(done) is { } next) request.Progress?.Invoke(next); };
            var glb = await _trellis.GenerateGlbAsync(picture.View, width, height, new() { Seed = seed, MaxFaces = request.MostTriangles, TextureSize = request.TextureSize }, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return new(glb, seed, option.Name, clock.Elapsed.TotalMilliseconds);
        }
        finally
        {
            // After a failure the chip may still be at work on it. If it is the chip that failed, that is said already.
            if (picture != null) try { await accelerator.SynchronizeAsync().ConfigureAwait(false); } catch (Exception) { }
            picture?.Dispose();
            (_loaded, _current) = (false, null);
            _gate.Release();
        }
    }

    // The model leaves a breath of the background, up to 13 of 255 where a shadow lies on the ground. It is no part of the object.
    private const int Faint = 26;

    /// <summary>The picture with a see-through background. The caller disposes it.</summary>
    internal async Task<MemoryBuffer1D<int, Stride1D.Dense>> CutOutAsync(MemoryBuffer1D<int, Stride1D.Dense> picture, int width, int height, CancellationToken ct)
    {
        await using var file = await source.OpenAsync(CutOutRepo, CutOutFile, ct).ConfigureAwait(false);
        // It goes after each use: its working memory is larger than what comes next can spare.
        using var cutter = new BackgroundRemovalPipeline(await InferenceSession.CreateFromStreamAsync(accelerator, file).ConfigureAwait(false), accelerator);
        ct.ThrowIfCancellationRequested();
        var cut = await cutter.RemoveBackgroundToDeviceAsync(picture.View, width, height).ConfigureAwait(false);
        _pixels.Clear(cut.View, Faint);
        await accelerator.SynchronizeAsync().ConfigureAwait(false);
        return cut;
    }

    /// <summary>What begins when the pipeline has done this.</summary>
    internal static AiMeshStage? After(string done) =>
        done.StartsWith("dinov3", StringComparison.Ordinal) ? AiMeshStage.Roughing
        : done.StartsWith("ss decode", StringComparison.Ordinal) ? AiMeshStage.Shaping
        : done.StartsWith("shape decode +", StringComparison.Ordinal) ? AiMeshStage.Colouring
        : done.StartsWith("tex decode", StringComparison.Ordinal) ? AiMeshStage.Finishing
        : null;

    /// <summary>Waits for the object that is being made. Nothing stays on the chip after it.</summary>
    public async Task EvictAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        _gate.Release();
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        _trellis?.Dispose();
        _pixels.Dispose();
        _gate.Dispose();
    }
}
