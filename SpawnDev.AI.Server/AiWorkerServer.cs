using SpawnDev.SpawnJS.JSObjects;
using SpawnDev.SpawnJS.WebWorkers;
using System.Text.Json;
using ILGPU.Runtime;
using SpawnDev.ILGPU;
using SpawnDev.ILGPU.ML;
using SpawnDev.ILGPU.WebGPU;
using SpawnDev.ILGPU.ML.GGUF;
using SpawnDev.ILGPU.ML.Hub;
using SpawnDev.ILGPU.ML.Pipelines;

namespace SpawnDev.AI.Server;

/// <summary>The worker-side API surface (interface-only, per SpawnDev.BlazorJS.WebWorkers service
/// dispatch). Window-side code calls this through a worker proxy; frames stream back via the
/// marshalled <see cref="Action{String}"/> callback.</summary>
public interface IAiWorkerApi
{
    /// <summary>Readiness/status line (also warms the worker instance).</summary>
    Task<string> GetStatusAsync();

    /// <summary>Route one protocol request (same method/path/body as HTTP). Every response frame -
    /// including the single frame of buffered responses - arrives through <paramref name="onFrame"/>
    /// as <see cref="AiWireFrame"/> JSON; the task completes after the terminal frame.
    /// <para>
    /// <paramref name="ct"/> is marshalled across the worker boundary by SpawnJS.WebWorkers and becomes
    /// the request's <see cref="IAiServerTransport.Aborted"/>, so cancelling it in the window stops an
    /// in-flight generation in the worker. Do not remove it: without a token PARAMETER there is nothing
    /// for the dispatcher to register a <c>cancelToken</c> message against.
    /// </para></summary>
    Task HandleRequestAsync(string method, string path, string? bodyJson, Action<string> onFrame,
        CancellationToken ct = default);

    /// <summary>
    /// Synthesise speech and return the PCM as a TRANSFERRED buffer, with everything else as JSON
    /// through <paramref name="onMeta"/>.
    /// </summary>
    /// <remarks>
    /// 🔴 WHY THIS EXISTS ALONGSIDE <see cref="HandleRequestAsync"/>. Speech came back through the
    /// ordinary JSON route, which meant the PCM crossed as a JSON NUMBER ARRAY - every float rendered as
    /// a decimal string and parsed back. A five-second reply at 24 kHz is 120,000 floats, so roughly
    /// 1.4 MB of text serialised, posted and parsed, per chunk, on the path whose whole job is to start
    /// talking quickly. The audio then went straight back into a Float32Array to be played, so it began
    /// in JS and ended in JS having made a full lap through the managed heap for nothing.
    /// <para>
    /// <see cref="ArrayBuffer"/> is <c>[Transferable]</c>, so SpawnJS.WebWorkers moves it across the
    /// worker boundary by transfer rather than by copy - no serialisation at all.
    /// </para>
    /// <para>
    /// ⚠️ The buffer is float32 PCM and nothing else; the sample rate and the rest live in the metadata
    /// JSON. Do not try to infer the rate from the length.
    /// </para>
    /// <para>
    /// 🔴 <c>[return: WorkerTransfer(true)]</c> IS LOAD-BEARING. The dispatcher's default is
    /// <c>TransferRequired</c>, which transfers only types that DEMAND it (a MessagePort, a
    /// MediaStreamTrack). An <see cref="ArrayBuffer"/> is merely transfer-ABLE, so without this attribute
    /// it is structured-CLONED instead - the audio still arrives and every test still passes, it just
    /// costs a full copy of the buffer on a path whose whole point is not copying it. Nothing reports
    /// that; the only symptom is the cost you were trying to remove still being there.
    /// </para>
    /// <para>
    /// ⚠️ Transferring NEUTERS the buffer on the worker side. That is correct here - it is built for this
    /// return and never touched again - but it means the worker must not keep a reference to it.
    /// </para>
    /// </remarks>
    [return: WorkerTransfer(true)]
    Task<ArrayBuffer> SpeakPcmAsync(string bodyJson, Action<string> onMeta, CancellationToken ct = default);

    /// <summary>
    /// Prepare a recorded voice from transferable float32 PCM. Meta JSON: <c>{ voice_id, display_name?, reference_text, sample_rate }</c>.
    /// Gives how many seconds were recorded, and how many of them are speech, as <c>{ reference_seconds, reference_speech_seconds }</c>.
    /// </summary>
    Task<string> PrepareVoicePcmAsync([WorkerTransfer] ArrayBuffer samples, string metaJson, CancellationToken ct = default);

    /// <summary>Forget a recorded voice. False: there was none of that id.</summary>
    Task<bool> ForgetVoiceAsync(string voiceId);

    /// <summary>
    /// Draws a picture (<see cref="AiImageEngine"/>) and hands its pixels over, four bytes for each: the browser itself packs them into a file, with a canvas.
    /// </summary>
    /// <param name="pictures">The pixels of the pictures to change, one after the other. Empty without any.</param>
    /// <param name="bodyJson">An <see cref="AiImageRequest"/> as JSON: prompt, model, width, height, seed, steps, and the sizes of the pictures to change.</param>
    /// <param name="onTell">An <see cref="AiImageProgress"/> as JSON for each point it reaches, and at the end what was drawn: width, height, seed, model, inferenceMs.</param>
    /// <param name="ct">Stops it.</param>
    [return: WorkerTransfer(true)]
    Task<ArrayBuffer> DrawAsync([WorkerTransfer] ArrayBuffer pictures, string bodyJson, Action<string> onTell, CancellationToken ct = default);

    /// <summary>Makes a video (<see cref="AiVideoEngine"/>) and hands its file over. The app brings the <see cref="IAiVideoEncoder"/>.</summary>
    /// <param name="pictures">The pixels of the pictures it begins and ends with, one after the other. Empty without any.</param>
    /// <param name="bodyJson">An <see cref="AiVideoRequest"/> as JSON, with the sizes of these pictures.</param>
    /// <param name="onTell">An <see cref="AiVideoProgress"/> as JSON for each point it reaches, and at the end what was made: width, height, frames, frameRate, seed, model, inferenceMs, mediaType.</param>
    /// <param name="ct">Stops it.</param>
    [return: WorkerTransfer(true)]
    Task<ArrayBuffer> MakeVideoAsync([WorkerTransfer] ArrayBuffer pictures, string bodyJson, Action<string> onTell, CancellationToken ct = default);

    /// <summary>Makes a 3D object from a picture (<see cref="AiMeshEngine"/>) and hands its GLB file over.</summary>
    /// <param name="picture">The pixels of the picture, four bytes for each.</param>
    /// <param name="bodyJson">An <see cref="AiMeshRequest"/> as JSON, with the size of the picture.</param>
    /// <param name="onTell"><c>{ stage }</c> for each <see cref="AiMeshStage"/> that begins, and at the end what was made: seed, model, inferenceMs.</param>
    /// <param name="ct">Stops it, at the latest when the next part of the model would be loaded.</param>
    [return: WorkerTransfer(true)]
    Task<ArrayBuffer> MakeMeshAsync([WorkerTransfer] ArrayBuffer picture, string bodyJson, Action<string> onTell, CancellationToken ct = default);

    /// <summary>
    /// Feed VAD with transferable float32 PCM. Meta JSON: <c>{ reset?, flush? }</c>.
    /// Returns the same JSON shape as <c>POST /api/vad</c>.
    /// </summary>
    /// <remarks>
    /// Continuous hands-free used to JSON-encode every mic batch as a number array. Transferring the
    /// <see cref="ArrayBuffer"/> removes that tax; response spans stay tiny JSON.
    /// </remarks>
    Task<string> VadPcmAsync([WorkerTransfer] ArrayBuffer samples, string metaJson,
        CancellationToken ct = default);

    /// <summary>
    /// Transcribe transferable float32 PCM. Meta JSON: <c>{ sample_rate: int, language?: "en", times?: true, model?: "whisper-tiny" }</c>.
    /// Returns the same JSON shape as <c>POST /api/transcribe</c>.
    /// </summary>
    Task<string> TranscribePcmAsync([WorkerTransfer] ArrayBuffer samples, string metaJson,
        CancellationToken ct = default);

    /// <summary>
    /// Time a fixed, pure-.NET workload inside the worker. Diagnostic only - no GPU, no interop.
    /// </summary>
    /// <remarks>
    /// ⚠️ WHY THIS EXISTS. The demo hosts the engine in a worker; PlaywrightMultiTest runs it in the page.
    /// MEASURED 2026-09-03: the SAME compiled graph (Whisper decode, enc 227 / dec 374 nodes) costs 972 ms
    /// per step in the worker and 357 ms in the page - 2.67x, with the graph, the model and the WebGPU
    /// adapter flags all ruled out by measurement. Per-node cost in this engine is .NET-side bookkeeping,
    /// so the open question is whether the .NET WASM runtime itself is simply slower in a worker (trace
    /// JIT / jiterpreter warmup differing by scope would look exactly like this).
    /// <para>
    /// This runs the identical loop the caller can run on the window side, so the comparison isolates
    /// managed execution speed from anything GPU. A ratio near 1 exonerates the runtime and points at
    /// interop or contention; a ratio near 2.7 says the runtime IS the gap and no amount of graph work
    /// will close it.
    /// </para>
    /// </remarks>
    Task<double> BenchmarkManagedAsync(int iterations);

    /// <summary>
    /// Time N scheduler round-trips inside the worker. Diagnostic only.
    /// </summary>
    /// <remarks>
    /// ⚠️ The companion to <see cref="BenchmarkManagedAsync"/>, and the one that can see what a tight
    /// managed loop cannot. The executor awaits per node, and an await that actually yields lands on the
    /// host's task queue. In a WINDOW that queue is driven by the page's event loop; in a WORKER it is
    /// driven by the worker's, and a nested <c>setTimeout</c> is clamped there. The observed gap is
    /// ~1 ms per node across 601 nodes - the shape of a per-yield timer clamp, not of slower arithmetic.
    /// <para><paramref name="mode"/>: 0 = <c>Task.Yield</c> (queue microtask/continuation),
    /// 1 = <c>Task.Delay(0)</c> (timer path).</para>
    /// </remarks>
    Task<double> BenchmarkYieldAsync(int iterations, int mode);

    /// <summary>
    /// Time N .NET-&gt;JS-&gt;.NET round trips inside the worker. Diagnostic only.
    /// </summary>
    /// <remarks>
    /// ⚠️ The third leg of the triangulation. MEASURED 2026-09-03: managed execution is NOT the gap - the
    /// worker ran the same pure-.NET workload at 0.89x the window's time, i.e. slightly FASTER. Whatever
    /// costs ~1 ms per graph node in the worker and not in the page therefore leaves the managed heap, and
    /// every dispatch this engine makes crosses to JS. This measures that crossing alone: no GPU, no await.
    /// </remarks>
    Task<double> BenchmarkInteropAsync(int iterations);

    /// <summary>
    /// A page lends its workers for reading model files, because a shared worker can have none of its own: <see cref="SpawnDev.SpawnJS.Toolbox.OPFSRangeReader.BorrowWorkers"/>. <see cref="AiWorkerClient"/> does it for every tab; one of them is used, and
    /// when it is closed the next.
    /// </summary>
    Task BorrowReadersAsync([WorkerTransfer] MessagePort port, string lockName);

    /// <summary>
    /// Reads 40 ranges of 0.45 MB, as many as a token of a large mixture of experts can need, from a file it makes, and returns the median of <paramref name="rounds"/> in milliseconds. Negative: they were read as blob slices, without workers. Diagnostic only.
    /// </summary>
    Task<double> BenchmarkReadsAsync(int rounds);
}

/// <summary>Configuration for the in-browser (worker) AI server - register in DI in ALL scopes
/// (the same Program.cs runs in Window and Worker; only the worker instance touches the GPU).</summary>
public sealed class AiWorkerServerOptions
{
    /// <summary>Models the worker can serve (streamed from the hub, browser-cached).</summary>
    public List<HubModelOption> Models { get; } = new();
    /// <summary>
    /// When set, a pull looks up on Hugging Face which file belongs to the model for pictures (<see cref="HubModelOption.VisionFile"/>), and can bring models that are not in <see cref="Models"/>: see
    /// <see cref="HubModelProvider.HuggingFace"/>. Null (the default): a pull brings only the files that <see cref="Models"/> names.
    /// </summary>
    public HuggingFaceModels? HuggingFace { get; set; }
    /// <summary>Context cap per loaded model.</summary>
    public int MaxSeqLen { get; set; } = 4096;
    /// <summary>
    /// How each model is loaded, by its name, when the page has not said it for that model (<c>POST /ai/models/settings</c>): see <see cref="ModelRegistry.SettingsFor"/>. Null: all of it automatic.
    /// </summary>
    public Func<string, ModelSettings?>? SettingsFor { get; set; }
    /// <summary>
    /// What all models may hold on the GPU together, in bytes, before anything is measured. Not a limit: a chat model that needs more has the memory of the device measured first
    /// (<see cref="SpawnDev.ILGPU.ML.DeviceRoom"/>, some seconds), and what is there is the budget from then on. Safari gets less when less is known to be safe there.
    /// </summary>
    /// <remarks>
    /// A guess, and necessarily so: WebGPU reports buffer LIMITS, not free memory. The default holds a chat and SD-Turbo side by side (measured in Chrome, 2026-12-27: 1.1 + 5.1 GB at most), so that a
    /// talk with pictures does not load both again for every turn; a third model has to trade against them.
    /// </remarks>
    public long VramBudgetBytes { get; set; } = 6_300_000_000;
    /// <summary>
    /// What a chat model may hold on an iPhone, its memory for the chat included, in bytes: 1,152 MB, the least that any iPhone held that was measured (iPhone 17; an iPhone 14 held 1,792). There a page that takes too much freezes or is
    /// gone without an error, and nothing tells it which iPhone it runs on. So a model that needs more is refused (<see cref="ModelNoRoomException"/>, <c>model_room</c>), and a chat does not grow past it. More is a risk that an app can take.
    /// </summary>
    public long PhoneBytes { get; set; } = 1152L << 20;
    /// <summary>Tests: takes this browser for one on an iPhone.</summary>
    internal bool LikeAPhone { get; init; }
    /// <summary>When making a mixture of experts ready brings the experts that most texts use: <see cref="AiChatEngine.PopularExpertsFrom"/>.</summary>
    public double PopularExpertsFrom { get; set; } = 0.45;
    /// <summary>Server-wide output-token clamp.</summary>
    public int MaxOutputTokens { get; set; } = 1024;
    /// <summary>
    /// True (the default): the server brings its own tools, <c>generate_image</c> and <c>github_lookup</c>, and chats use them on their own.
    /// False: it has none, and a chat does nothing but generate text.
    /// </summary>
    /// <remarks>
    /// ⚠️ Set it to false in an app that asks before it downloads, and in one that is not about SpawnDev. With the tools, "draw me a cat" loads the
    /// image model whatever chat model was chosen and agreed to (MEASURED 2026-12-23 in BrainSpawn: 358 MB in the first 20 s after agreeing to a 1 MB
    /// model), and the first message fetches the SpawnDev digest from raw.githubusercontent.com. A client cannot decline them: an empty
    /// <c>tools</c> array in a request counts as not given.
    /// </remarks>
    public bool ServerTools { get; set; } = true;
}

/// <summary>
/// The in-browser AI server: lives in a (shared) web worker, owns the WebGPU accelerator + hub model
/// registry + <see cref="AiApiRouter"/>, and answers the same Ollama/OpenAI/Anthropic protocol as the
/// desktop HTTP host - over marshalled callback frames instead of sockets. Lazy: the GPU and model
/// registry initialize on the first request.
/// </summary>
public sealed class AiWorkerServer : IAiWorkerApi, IAsyncDisposable
{
    private readonly IModelSource _source;
    private readonly HttpClient _http;
    private readonly AiWorkerServerOptions _options;
    private readonly SemaphoreSlim _initGate = new(1, 1);
    private Accelerator? _accelerator;
    private ModelRegistry? _registry;
    /// <summary>For measurements: the device, and the models on it. Null until the server is ready.</summary>
    internal (Accelerator Device, ModelRegistry Models)? Inside => _accelerator is { } a && _registry is { } r ? (a, r) : null;
    private AiApiRouter? _router;
    private AiImageEngine? _images;
    private AiVideoEngine? _videos;
    private AiMeshEngine? _meshes;
    private readonly IAiVideoEncoder? _encoder;
    private readonly ModelSettingsTable _settings = new();
    private readonly SemaphoreSlim _measuring = new(1, 1);
    private bool _measured;      // the budget is no longer the one it began with
    private bool _full;          // and it is all that the device has
    private bool _phone;         // an iPhone: the budget is what is safe on every one of them, nothing measured

    // The budget on an iPhone is 15% below the 1,152 MB of AiWorkerServerOptions.PhoneBytes, to plan with (SpawnDev.ILGPU.ML's WebKitDevices, memory written with noise; the page was gone 128 MB later). Qwen3 0.6B with a chat of 4,096
    // tokens holds more than the budget already (1,091 MB, clean on an iPhone 17), and a small model may come beside it.

    /// <summary>What all models may hold on the GPU together now, in bytes: <see cref="AiWorkerServerOptions.VramBudgetBytes"/> at first, and what was measured after a model needed more. Null before the server has started.</summary>
    public long? VramBudget => _residency?.BudgetBytes;

    /// <summary>
    /// A chat model that needs more than the budget: everything idle goes, the device is measured, and what is there becomes the budget. ML measures nothing for a mixture of experts while an application
    /// has set a budget, so without this its experts got what the start value left (Worf, 2026-12-28: Qwen4 35B-A3B held 10 to 11 GB on ML's own page, and could not here).
    /// </summary>
    private async Task MeasureRoomAsync(string model, long need, CancellationToken ct)
    {
        NeedDevice();
        await _measuring.WaitAsync(ct).ConfigureAwait(false);
        long? before = _residency!.BudgetBytes;
        try
        {
            if (before is not long budget || need + _residency.ReserveBytes <= budget) return;
            if (_phone)
            {
                // Known, not measured. What does not fit at all was refused before, and a chat that is too long for it starts shorter (ModelRegistry.MostBytes).
                before = Math.Max(budget, Math.Min(need, _options.PhoneBytes) + _residency.ReserveBytes);
                Console.WriteLine($"[AiWorkerServer] {model} needs {need >> 20} MB; the budget was {budget >> 20} MB and is {before >> 20} MB now, of the {_options.PhoneBytes >> 20} that an iPhone gives");
                return;
            }
            // Idle models would make the measured room smaller than it is. (The budget stays until they are gone: it also bounds every allocation, those of a picture in work too)
            await _registry!.EvictAsync().ConfigureAwait(false);     // (the next chat model takes the place of this one)
            await _residency.EnsureRoomForAsync("chat", need).ConfigureAwait(false);
            _accelerator!.ReclaimDeviceMemory(long.MaxValue);
            _residency.BudgetBytes = null;
            long all = need + _residency.ReserveBytes + (_embeddings?.MostBytes ?? 0);     // (the model for embeddings works beside the chat's: a budget for the chat alone would shut it out)
            var found = await SpawnDev.ILGPU.ML.DeviceRoom.LimitAsync(_accelerator, all, ct).ConfigureAwait(false);
            before = found is { Full: true } && _accelerator.DeviceMemoryBudgetBytes is long there ? there : Math.Max(budget, _accelerator.AllocatedDeviceBytes + all);
            (_measured, _full) = (true, found is { Full: true });
            Console.WriteLine($"[AiWorkerServer] {model} needs {need >> 20} MB; the budget was {budget >> 20} MB and is {before >> 20} MB now, {_accelerator.AllocatedDeviceBytes >> 20} MB of it in use");
        }
        finally { _residency.BudgetBytes = before; _measuring.Release(); }
    }

    private void Loaded(string model, ModelRunInfo run, long bytes)
    {
        LogLoaded(model, run, bytes);
        // A model that was downloaded only now was announced with the size of its file, and the device measured for that and for the embeddings. It holds more, with the memory of its chat: what was meant for the embeddings would be gone,
        // and theirs may not push this one out. (Not where the measuring came to the end of the device.)
        if (_measured && !_full && _embeddings is { MostBytes: > 0 and var beside } && _residency is { BudgetBytes: long budget } residency && _accelerator is { } device && device.AllocatedDeviceBytes + residency.ReserveBytes + beside is var all && all > budget)
        {
            residency.BudgetBytes = all;
            Console.WriteLine($"[AiWorkerServer] {model} holds more than it was announced with: the budget is {all >> 20} MB now instead of {budget >> 20}");
        }
    }

    // The embeddings' model is small, and a chat asks for it again and again: on an iPhone it may go past the budget that was only assumed.
    private void RoomBeside(long bytes)
    {
        NeedDevice();
        if (!_phone || _residency is not { BudgetBytes: long budget } residency || _accelerator is not { } device) return;
        long all = device.AllocatedDeviceBytes + bytes;
        if (all + residency.ReserveBytes <= budget || all > _options.PhoneBytes) return;
        all += residency.ReserveBytes;
        residency.BudgetBytes = all;
        Console.WriteLine($"[AiWorkerServer] the budget is {all >> 20} MB now instead of {budget >> 20}, for {bytes >> 20} MB beside the chat model");
    }

    private static void LogLoaded(string model, ModelRunInfo run, long bytes) => Console.WriteLine($"[AiWorkerServer] {model} is loaded: {bytes >> 20} MB on the device, engine {run.Engine}, context {run.ContextLength}"
        + (run.ExpertMemoryBytes is long pool ? $", {pool >> 20} MB of it for experts (the others are read from {(run.ExpertsStayInFile ? "the file" : "the computer's memory")})" : ""));

    /// <summary>The first budget. In Safari ML knows what is safe without measuring, and more than that ends the page.</summary>
    private async Task<long> FirstBudgetAsync(Accelerator accelerator)
    {
        if (_options.LikeAPhone) { _phone = true; return _options.VramBudgetBytes; }
        if (!OperatingSystem.IsBrowser() || SpawnDev.SpawnJS.SpawnJSRuntime.Instance.Get<string?>("navigator.userAgent") is not string agent || !AiWorkerClient.InSafari(agent)) return _options.VramBudgetBytes;
        _phone = agent.Contains("(iPhone");
        await SpawnDev.ILGPU.ML.DeviceRoom.LimitAsync(accelerator, _options.VramBudgetBytes).ConfigureAwait(false);     // (nothing is allocated there)
        return Math.Min(_options.VramBudgetBytes, accelerator.DeviceMemoryBudgetBytes ?? long.MaxValue);
    }

    private AiSpeechEngine? _speech;
    private AiVoiceEngine? _voice;
    private AiVadEngine? _vad;
    private AiEmbeddingEngine? _embeddings;
    private SpawnDev.ILGPU.ML.ModelResidency? _residency;
    private AiToolRegistry? _tools;
    private AiProgressTracker? _progress;

    /// <param name="source">Model delivery - plain HTTP through the hub, cached in OPFS.</param>
    /// <param name="http">Shared HTTP client for engines that need it.</param>
    /// <param name="options">Worker catalogue and context caps.</param>
    /// <param name="encoder">Makes files of videos, if the app has registered one.</param>
    public AiWorkerServer(IModelSource source, HttpClient http, AiWorkerServerOptions options, IAiVideoEncoder? encoder = null)
    {
        _encoder = encoder;
        _source = source;
        _http = http;
        _options = options;
    }

    public async Task<string> GetStatusAsync()
    {
        await EnsureInitializedAsync().ConfigureAwait(false);
        return $"ready | accelerator: {(_noDevice is { } why ? $"{NoDevice}{why})" : $"{_accelerator!.Name} ({_accelerator.AcceleratorType})")} | models: {_options.Models.Count}";
    }

    /// <summary>Runs <see cref="ManagedBenchmark.Run"/> in the worker. See IAiWorkerApi for why.</summary>
    public Task<double> BenchmarkManagedAsync(int iterations) =>
        Task.FromResult(ManagedBenchmark.Run(iterations));

    /// <summary>Runs <see cref="ManagedBenchmark.YieldAsync"/> in the worker. See IAiWorkerApi for why.</summary>
    public Task<double> BenchmarkYieldAsync(int iterations, int mode) =>
        ManagedBenchmark.YieldAsync(iterations, mode);

    /// <summary>Runs <see cref="ManagedBenchmark.Interop"/> in the worker. See IAiWorkerApi for why.</summary>
    public Task<double> BenchmarkInteropAsync(int iterations) =>
        Task.FromResult(ManagedBenchmark.Interop(iterations));

    /// <inheritdoc/>
    public Task BorrowReadersAsync([WorkerTransfer] MessagePort port, string lockName)
    {
        SpawnDev.SpawnJS.Toolbox.OPFSRangeReader.BorrowWorkers(port, lockName);
        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public Task<double> BenchmarkReadsAsync(int rounds) => ManagedBenchmark.ReadsAsync(rounds);

    /// <inheritdoc/>
    [return: WorkerTransfer(true)]
    public async Task<ArrayBuffer> DrawAsync([WorkerTransfer] ArrayBuffer pictures, string bodyJson, Action<string> onTell, CancellationToken ct = default)
    {
        await EnsureDeviceAsync().ConfigureAwait(false);
        var wish = JsonSerializer.Deserialize<AiImageRequest>(bodyJson, Pictures) ?? throw new ArgumentException("There is nothing to draw.");
        // The pixels go from the page to the chip and back, and never into .NET.
        using var given = pictures;
        using var all = new Uint8Array(given);
        var references = Outside(all, wish.References);
        ArrayBuffer? drawn = null;
        try
        {
            var made = await _images!.GenerateAsync(wish with
            {
                References = references,
                Progress = p => onTell(JsonSerializer.Serialize(p, Pictures)),
                Take = async there =>
                {
                    using var pixels = await ((SpawnDev.ILGPU.IBrowserMemoryBuffer)there.Buffer).CopyToHostUint8ArrayAsync(0, 4 * there.Length).ConfigureAwait(false);
                    drawn = pixels.Buffer;
                },
            }, ct).ConfigureAwait(false);
            if (drawn == null) // a pipeline that only hands out bytes
            {
                using var pixels = new Uint8Array(made.Rgba);
                drawn = pixels.Buffer;
            }
            onTell(JsonSerializer.Serialize(new { made.Width, made.Height, made.Seed, made.Model, made.InferenceMs }, Pictures));
            return drawn;
        }
        catch
        {
            drawn?.Dispose();
            throw;
        }
    }

    /// <summary>These pictures with their pixels in <paramref name="all"/>, one after the other, which has to stay until they are used.</summary>
    private static List<AiImageInput> Outside(Uint8Array all, IReadOnlyList<AiImageInput> pictures)
    {
        if (pictures.Any(p => p.Width < 1 || p.Height < 1)) throw new ArgumentException("A picture has no size.");
        var bytes = pictures.Sum(p => 4L * p.Width * p.Height);
        if (all.ByteLength != bytes) throw new ArgumentException($"The pictures should be {bytes} bytes in all, and {all.ByteLength} came.");
        var at = 0L;
        var outside = new List<AiImageInput>();
        foreach (var p in pictures)
        {
            var from = at;
            at += 4L * p.Width * p.Height;
            var to = at;
            outside.Add(p with { Put = there => { using var one = all.SubArray(from, to); SpawnDev.ILGPU.ML.Preprocessing.MediaInterop.UploadToDevice(one, there); } });
        }
        return outside;
    }

    internal static readonly JsonSerializerOptions Pictures = new(JsonSerializerDefaults.Web);

    /// <inheritdoc/>
    [return: WorkerTransfer(true)]
    public async Task<ArrayBuffer> MakeVideoAsync([WorkerTransfer] ArrayBuffer pictures, string bodyJson, Action<string> onTell, CancellationToken ct = default)
    {
        await EnsureDeviceAsync().ConfigureAwait(false);
        var wish = JsonSerializer.Deserialize<AiVideoRequest>(bodyJson, Pictures) ?? throw new ArgumentException("There is nothing to make.");
        using var given = pictures;
        using var all = new Uint8Array(given);
        var ends = Outside(all, [.. new[] { wish.First, wish.Last }.OfType<AiImageInput>()]);
        AiGeneratedVideo? made = null;
        try
        {
            made = await _videos!.GenerateAsync(wish with
            {
                First = wish.First is null ? null : ends[0], Last = wish.Last is null ? null : ends[^1],
                Progress = p => onTell(JsonSerializer.Serialize(p, Pictures)),
            }, ct).ConfigureAwait(false);
            onTell(JsonSerializer.Serialize(new { made.Width, made.Height, made.Frames, made.FrameRate, made.Seed, made.Model, made.InferenceMs, made.File.MediaType }, Pictures));
            if (made.File.Outside is { } file) return file;
            using var bytes = new Uint8Array(made.File.Bytes);
            return bytes.Buffer;
        }
        catch
        {
            made?.File.Outside?.Dispose();
            throw;
        }
    }

    /// <inheritdoc/>
    [return: WorkerTransfer(true)]
    public async Task<ArrayBuffer> MakeMeshAsync([WorkerTransfer] ArrayBuffer picture, string bodyJson, Action<string> onTell, CancellationToken ct = default)
    {
        await EnsureDeviceAsync().ConfigureAwait(false);
        var wish = JsonSerializer.Deserialize<AiMeshRequest>(bodyJson, Pictures) ?? throw new ArgumentException("There is nothing to make.");
        using var given = picture;
        using var all = new Uint8Array(given);
        var made = await _meshes!.GenerateAsync(wish with { Picture = Outside(all, [wish.Picture])[0], Progress = stage => onTell(JsonSerializer.Serialize(new { stage }, Pictures)) }, ct).ConfigureAwait(false);
        onTell(JsonSerializer.Serialize(new { made.Seed, made.Model, made.InferenceMs }, Pictures));
        using var bytes = new Uint8Array(made.Glb);
        return bytes.Buffer;
    }

    /// <inheritdoc/>
    [return: WorkerTransfer(true)]
    public async Task<ArrayBuffer> SpeakPcmAsync(string bodyJson, Action<string> onMeta,
        CancellationToken ct = default)
    {
        await EnsureDeviceAsync().ConfigureAwait(false);
        using var doc = JsonDocument.Parse(bodyJson);
        var body = doc.RootElement;

        string Str(string name) => body.TryGetProperty(name, out var e) && e.ValueKind == JsonValueKind.String
            ? e.GetString() ?? "" : "";
        int Int(string name, int dflt) => body.TryGetProperty(name, out var e)
            && e.ValueKind == JsonValueKind.Number && e.TryGetInt32(out var v) ? v : dflt;

        // 🔴 ValueKind MUST be checked before TryGetInt32. TryGetProperty returns TRUE for a property that
        // is present with a NULL value, and TryGetInt32 on a Null element THROWS rather than returning
        // false - "JsonElementHasWrongType, Number, Null". The client serialises an absent option as
        // `null` rather than omitting it, so this fires on the ordinary case of not passing one.
        int? maxSpoken = body.TryGetProperty("max_spoken_characters", out var mEl)
            && mEl.ValueKind == JsonValueKind.Number && mEl.TryGetInt32(out var m) ? m : null;
        int? noiseSeed = body.TryGetProperty("noise_seed", out var nEl)
            && nEl.ValueKind == JsonValueKind.Number && nEl.TryGetInt32(out var n) ? n : null;

        // Both forms the JSON route accepts, so this is a change of WIRE SHAPE and nothing else. A
        // prepared voice is the one the app uses: the reference crosses once, at /api/voices, and a reply
        // carries only its text and a voice id.
        var voiceId = Str("voice_id");
        AiSpeech result;
        if (!string.IsNullOrWhiteSpace(voiceId))
        {
            if (!_voice!.HasVoice(voiceId))
                throw new InvalidOperationException(
                    $"voice '{voiceId}' is not prepared - prepare it before speaking in it.");
            // Listening to what a recorded voice has said takes a recogniser and its time, so only who asks for it gets it.
            var listens = _speech != null && !AiVoiceEngine.IsKokoroVoice(voiceId) && body.TryGetProperty("listen_back", out var lEl) && lEl.ValueKind == JsonValueKind.True;
            result = await _voice.SpeakWithVoiceAsync(Str("text"), voiceId, maxSpoken, noiseSeed,
                listens ? async (sound, rate) => (await _speech!.TranscribeAsync(sound, rate, ct).ConfigureAwait(false)).Text : null, ct).ConfigureAwait(false);
        }
        else
        {
            var reference = body.TryGetProperty("reference_samples", out var refEl)
                && refEl.ValueKind == JsonValueKind.Array
                ? refEl.EnumerateArray().Select(x => (float)x.GetDouble()).ToArray()
                : System.Array.Empty<float>();

            result = await _voice!.SpeakAsync(
                Str("text"), Str("reference_text"), reference, Int("sample_rate", 0), maxSpoken,
                // No read-back transcription here: this path exists to get audio to the speaker quickly,
                // and a verification pass would run Whisper over every reply before a word is heard.
                transcribe: null, noiseSeed, ct)
                .ConfigureAwait(false);
        }

        // Metadata first, so a caller that only wants the numbers does not wait on the copy below.
        onMeta(JsonSerializer.Serialize(new
        {
            sample_rate = result.SampleRate,
            model = result.Model,
            inference_ms = result.InferenceMs,
            duration_seconds = result.DurationSeconds,
            spoken_text = result.SpokenText,
            word_error_rate = result.WordErrorRate,
            samples = result.Samples.Length,
        }));

        // ⚠️ ONE copy, here, and it is the last one: float[] -> Float32Array puts the audio in JS, and the
        // ArrayBuffer underneath it is what gets TRANSFERRED to the page. The engine handing back a
        // float[] is the remaining .NET hop; fixing that means the GPU readback writing a typed array
        // directly, which is a change inside AiVoiceEngine rather than in the wire.
        using var typed = new Float32Array(result.Samples);
        return typed.Buffer;
    }

    /// <inheritdoc/>
    public async Task<string> PrepareVoicePcmAsync([WorkerTransfer] ArrayBuffer samples, string metaJson, CancellationToken ct = default)
    {
        await EnsureDeviceAsync().ConfigureAwait(false);
        var about = JsonSerializer.Deserialize<VoiceToPrepare>(metaJson, Voices) ?? throw new ArgumentException("what the voice is called and what it says is missing", nameof(metaJson));
        using var view = new Float32Array(samples);
        var voice = await _voice!.PrepareVoiceAsync(about.VoiceId, about.DisplayName ?? "", about.ReferenceText, view.ToArray(), about.SampleRate, ct).ConfigureAwait(false);
        return JsonSerializer.Serialize(new PreparedAbout(voice.ReferenceSeconds, voice.ReferenceSpeechSeconds), Voices);
    }

    /// <inheritdoc/>
    public async Task<bool> ForgetVoiceAsync(string voiceId)
    {
        await EnsureInitializedAsync().ConfigureAwait(false);
        return _voice!.ForgetVoice(voiceId);
    }

    internal static readonly JsonSerializerOptions Voices = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    internal sealed record VoiceToPrepare(string VoiceId, string? DisplayName, string ReferenceText, int SampleRate);
    internal sealed record PreparedAbout(double ReferenceSeconds, double ReferenceSpeechSeconds);

    /// <inheritdoc/>
    public async Task<string> VadPcmAsync([WorkerTransfer] ArrayBuffer samples, string metaJson,
        CancellationToken ct = default)
    {
        await EnsureDeviceAsync().ConfigureAwait(false);
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(metaJson) ? "{}" : metaJson);
        var body = doc.RootElement;
        bool reset = body.TryGetProperty("reset", out var rEl) && rEl.ValueKind == JsonValueKind.True;
        bool flush = body.TryGetProperty("flush", out var fEl) && fEl.ValueKind == JsonValueKind.True;

        // Transferred buffer → Float32Array view (still JS). Engine AcceptAsync(Float32Array) crosses once
        // for segment buffering; Silero itself can UploadToDevice when given aligned frames.
        using var view = new Float32Array(samples);
        if (_vad == null)
            return JsonSerializer.Serialize(new { error = "vad engine not configured" });

        try
        {
            if (reset)
            {
                await _vad.EnsureReadyAsync(ct).ConfigureAwait(false);
                await _vad.ResetStreamAsync(ct).ConfigureAwait(false);
            }

            AiVadUpdate update;
            if (view.Length > 0)
                update = await _vad.AcceptAsync(view, ct).ConfigureAwait(false);
            else
                update = new AiVadUpdate(false, _vad.LastProbability, System.Array.Empty<AiSpeechSpan>(), 0);

            // Keep vad at the front of the LRU so a later EnsureRoomForAsync("speech") cannot treat it as
            // never-used (LastUsedUtc default) and dispose Silero under an open microphone.
            // the endpointer is not in the residency table (see where the table is built): nothing to touch

            if (flush)
            {
                var tail = await _vad.FlushAsync(ct).ConfigureAwait(false);
                if (tail.Spans.Count > 0)
                    update = update with { Spans = update.Spans.Concat(tail.Spans).ToArray() };
            }

            return JsonSerializer.Serialize(new
            {
                speech_active = update.SpeechActive,
                probability = update.Probability,
                spans = update.Spans.Select(s => new { start = s.StartSample, length = s.Length }).ToArray(),
                frame_ms = update.FrameMs,
                mean_frame_ms = _vad.MeanFrameMs,
                model = _vad.ModelName,
            });
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new
            {
                error = $"{ex.GetType().Name}: {ex.Message}",
                detail = ex.ToString().Length > 2000 ? ex.ToString()[..2000] : ex.ToString(),
            });
        }
    }

    /// <inheritdoc/>
    public async Task<string> TranscribePcmAsync([WorkerTransfer] ArrayBuffer samples, string metaJson,
        CancellationToken ct = default)
    {
        await EnsureDeviceAsync().ConfigureAwait(false);
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(metaJson) ? "{}" : metaJson);
        var body = doc.RootElement;
        int sampleRate = body.TryGetProperty("sample_rate", out var srEl) && srEl.TryGetInt32(out var sr)
            ? sr : 16000;

        using var view = new Float32Array(samples);
        if (view.Length == 0)
            return JsonSerializer.Serialize(new { error = "'samples' was empty" });

        if (_speech == null)
            return JsonSerializer.Serialize(new { error = "speech engine not configured" });

        try
        {
            var options = new AiTranscribeOptions
            {
                Language = body.TryGetProperty("language", out var spoken) && spoken.ValueKind == JsonValueKind.String ? spoken.GetString() : null,
                Times = body.TryGetProperty("times", out var times) && times.ValueKind == JsonValueKind.True,
                Model = body.TryGetProperty("model", out var named) && named.ValueKind == JsonValueKind.String ? named.GetString() : null,
            };
            return JsonSerializer.Serialize((await _speech.TranscribeAsync(view, sampleRate, options, ct).ConfigureAwait(false)).Wire(options.Times));
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new
            {
                error = $"{ex.GetType().Name}: {ex.Message}",
                detail = ex.ToString().Length > 2000 ? ex.ToString()[..2000] : ex.ToString(),
            });
        }
    }

    public async Task HandleRequestAsync(string method, string path, string? bodyJson, Action<string> onFrame,
        CancellationToken ct = default)
    {
        // The shared frame serving (AiWireFrameTransport.ServeAsync): the hive host answers through the same code, so the unknown-route 404,
        // the FileNotFoundException 404 and the error frame are one mapping for both.
        for (bool again = false; ; again = true)
        {
            var (transport, device) = await ServeOnceAsync(method, path, bodyJson, onFrame, again, ct).ConfigureAwait(false);
            // A question that failed before anything of its answer was passed on is asked once more, on a new device, if the old one was the reason.
            if (transport.HoldsFault && !ct.IsCancellationRequested && device != null && await IsLostAsync(device).ConfigureAwait(false))
            {
                Console.WriteLine($"[AiWorkerServer] {method} {path} failed with its graphics device, and is done again on a new one");
                continue;
            }
            transport.Release();
            return;
        }
    }

    private async Task<(FrameTransport Transport, Accelerator? Device)> ServeOnceAsync(string method, string path, string? bodyJson, Action<string> onFrame, bool again, CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var transport = new FrameTransport(onFrame, stop.Token, holds: !again);
        var on = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
        Accelerator? device = null;
        var served = AiWireFrameTransport.ServeAsync(transport, async () =>
        {
            await EnsureInitializedAsync().ConfigureAwait(false);
            device = _accelerator; on.TrySetResult(_lost.Task);
            if (Hold is { } hold) await hold.ConfigureAwait(false);
            return _router!;
        }, method, path, () => AiWireFrameTransport.ParseBody(bodyJson));
        // What waits for a lost device may wait for ever (iPhone 17, Worf, 2026-12-31): the request ends, whatever becomes of its work.
        var gone = await Task.WhenAny(served, on.Task).ConfigureAwait(false) == on.Task ? await on.Task.ConfigureAwait(false) : null;
        if (gone != null && await Task.WhenAny(served, gone).ConfigureAwait(false) != served && await Task.WhenAny(served, Task.Delay(2_000, CancellationToken.None)).ConfigureAwait(false) != served)
        {
            await transport.GiveUpAsync("The browser took the graphics device away from this page. The next question gets a new one.").ConfigureAwait(false);
            stop.Cancel();
            _ = served.ContinueWith(t => _ = t.Exception, TaskScheduler.Default);
        }
        else await served.ConfigureAwait(false);
        if (transport.Failed) _doubtful = true;
        return (transport, device);
    }

    // Whether a request that ran on this device failed because of it. The browser may say so a moment later, or not at all, and another request may have left the device meanwhile.
    private async Task<bool> IsLostAsync(Accelerator device)
    {
        bool Gone() => !ReferenceEquals(device, _accelerator) || ReferenceEquals(device, _lostDevice);
        if (Gone()) return true;
        var said = _lost.Task; var works = WorksAsync(device);
        if (await Task.WhenAny(works, said).ConfigureAwait(false) == works && await works.ConfigureAwait(false) && !Gone()) { _doubtful = false; return false; }
        if (!Gone()) _lostDevice = device;
        return true;
    }

    // ---- a lost device ----
    // The browser can take the graphics device away from a page: the driver starts anew, or a phone ends the process that owns the device to get its memory back. Nothing on that device works again, but a new one does.

    private TaskCompletionSource _lost = new(TaskCreationOptions.RunContinuationsAsynchronously);      // ends with the device that is there now
    private Accelerator? _lostDevice;       // of the engine that is there now: the next request gets a new one
    private bool _doubtful, _ended;         // a request failed: the device is tried before the next one

    /// <summary>How often a lost device was replaced.</summary>
    public int DevicesReplaced { get; private set; }
    /// <summary>Tests: false = the browser says nothing of a lost device, and only a failed request leads to it.</summary>
    internal bool WatchesDevice { get; set; } = true;

    /// <summary>Tests: every request waits for this, as one that waits for an answer of a lost device in Safari, which never comes.</summary>
    internal Task? Hold { get; set; }
    /// <summary>Tests: as after a failed request.</summary>
    internal void Doubt() => _doubtful = true;

    private async Task WatchAsync(Accelerator device)
    {
        if (!WatchesDevice || device is not WebGPUAccelerator { NativeAccelerator.NativeDevice: { } gpu }) return;
        try
        {
            var info = await gpu.Lost.ConfigureAwait(false);
            if (_ended || !ReferenceEquals(device, _accelerator)) return;
            _lostDevice = device; _lost.TrySetResult();
            Console.WriteLine($"[AiWorkerServer] the browser took the graphics device away ({info.Reason}: {info.Message}); the next request gets a new one");
        }
        catch (Exception ex) { Console.WriteLine($"[AiWorkerServer] the graphics device is not watched: {ex.Message}"); }
    }

    private bool _webGpu;       // this server had a WebGPU device

    // Why this browser offers nothing to compute on. Then lists, downloads, deleting and the check for newer versions work all the same, and whatever needs a model on the device says this; the call after it asks the browser again (_doubtful).
    // Chrome on a Galaxy S24 (Xclipse 940) has navigator.gpu and gives no adapter, and a shared worker has no workers of its own for the other backends (Worf, 2027-01-02): every request failed with "pathInfo.target is not a constructor".
    private string? _noDevice;
    internal const string NoDevice = "none (";        // in the status: AiWorkerClient reads it
    private void NeedDevice() { if (_noDevice is not { } why) return; _doubtful = true; throw new AiNoDeviceException($"This browser gives the page no graphics device, so no model can run here. Models can still be downloaded and deleted. ({why})"); }
    private async Task EnsureDeviceAsync() { await EnsureInitializedAsync().ConfigureAwait(false); NeedDevice(); }

    private bool _none;         // the browser gave no new device after a lost one: from then on one try for each request, without waiting

    /// <summary>How long a new device is waited for after a lost one.</summary>
    internal static TimeSpan NewDevicePatience { get; set; } = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan s_answerPatience = TimeSpan.FromSeconds(10);

    // After a loss the browser may need a moment. Another backend in WebGPU's place would be far slower, and WebGL needs a worker, which a shared worker in Safari cannot start.
    // Safari 26 gives no adapter ever again in a scope whose GPU process has ended (https://bugs.webkit.org/show_bug.cgi?id=331190, mended in WebKit on 2026-11-17): only a new worker helps there, and the app is told so.
    private async Task<Accelerator> CreateDeviceAsync()
    {
        if (!_webGpu)
        {
            try { var first = await NewAsync().ConfigureAwait(false); _noDevice = null; return first; }
            catch (Exception ex)
            {
                _noDevice = ex.Message; Console.WriteLine($"[AiWorkerServer] no graphics device: {ex.Message}");
                // the parts of the server are made with a device, and this one computes nothing (NeedDevice)
                return MLContext.CreateCpuAccelerator(MLContext.CreatePlainCpuContext());
            }
        }
        long from = System.Diagnostics.Stopwatch.GetTimestamp();
        for (int wait = 250; ; wait *= 2)
        {
            string why = "it offers none";
            try
            {
                var asked = WebGPUDevice.GetDevicesAsync();
                if (await Task.WhenAny(asked, Task.Delay(s_answerPatience)).ConfigureAwait(false) != asked) why = "it does not answer";
                else if ((await asked.ConfigureAwait(false)).Length > 0)
                {
                    var made = NewAsync();
                    if (await Task.WhenAny(made, Task.Delay(s_answerPatience)).ConfigureAwait(false) != made) why = "it does not answer";
                    else if (await made.ConfigureAwait(false) is { } device)
                    {
                        if (device.AcceleratorType == AcceleratorType.WebGPU) { _none = false; return device; }
                        device.Dispose();
                    }
                }
            }
            catch (Exception ex) { why = ex.Message; }
            if (_none || System.Diagnostics.Stopwatch.GetElapsedTime(from) > NewDevicePatience)
            {
                if (!_none) Console.WriteLine($"[AiWorkerServer] the browser gives no new graphics device ({why}): only a new worker gets one");
                _none = true;
                throw new AiDeviceGoneException($"The browser took the graphics device away from this page and gives no new one ({why}). Reload the page. If that does not help, close it in all tabs and open it again.");
            }
            await Task.Delay(wait).ConfigureAwait(false);
        }

        static async Task<Accelerator> NewAsync()
        {
            var builder = MLContext.Create();
            await builder.AllAcceleratorsAsync().ConfigureAwait(false);
            var context = builder.ToContext();
            try
            {
                // A context that finds no device has the one of ILGPU that is for debugging: a small model has no first word on it after six minutes (Worf, Chromium without a graphics chip, 2027-01-02)
                if (context.Devices.All(d => d.AcceleratorType == AcceleratorType.CPU))
                    throw new NotSupportedException(string.Join(" ", new[] { "The browser gives no WebGPU adapter.", SpawnDev.ILGPU.WebGL.WebGLDevice.UnsupportedReason, SpawnDev.ILGPU.Wasm.WasmILGPUDevice.UnsupportedReason }.Where(why => why != null)));
                return await context.CreatePreferredAcceleratorAsync().ConfigureAwait(false);
            }
            catch { context.Dispose(); throw; }
        }
    }

    // Twice, since the first try also brings to light what failed before it. No answer for a while says nothing: the device may be busy.
    private static async Task<bool> WorksAsync(Accelerator device)
    {
        for (int go = 0; go < 2; go++)
        {
            try
            {
                using var few = device.Allocate1D(new[] { 3, 1, 4, 1 });
                var back = few.CopyToHostAsync();
                if (await Task.WhenAny(back, Task.Delay(10_000)).ConfigureAwait(false) != back) return true;
                if ((await back.ConfigureAwait(false)).AsSpan().SequenceEqual([3, 1, 4, 1])) return true;
            }
            catch (Exception ex) { Console.WriteLine($"[AiWorkerServer] trying the graphics device after a failed request: {ex.Message}"); }
        }
        return false;
    }

    // What is on a lost device cannot be used again. Its engines end behind the new one's back: a request that still waits for the old device may never let go of them.
    private void LeaveDevice()
    {
        var (images, videos, meshes, registry, speech, voice, vad, residency, device) = (_images, _videos, _meshes, _registry, _speech, _voice, _vad, _residency, _accelerator);
        _router = null; _registry = null; _residency = null; _embeddings = null; _accelerator = null; _lostDevice = null; _measured = false;
        _lost = new(TaskCreationOptions.RunContinuationsAsynchronously);
        DevicesReplaced++;
        _ = EndAsync();
        async Task EndAsync()
        {
            foreach (var part in new IDisposable?[] { images, videos, meshes, speech, voice, vad }) try { part?.Dispose(); } catch (Exception) { }
            try { if (registry != null) await registry.DisposeAsync().ConfigureAwait(false); } catch (Exception) { }
            try { if (residency != null) await residency.DisposeAsync().ConfigureAwait(false); } catch (Exception) { }     // (the model for embeddings)
            try { device?.Dispose(); } catch (Exception) { }
        }
    }

    private Task RoomFor(string kind, long more = 0) { NeedDevice(); return _residency!.EnsureRoomForAsync(kind, more); }

    private async Task EnsureInitializedAsync()
    {
        if (_router != null && _lostDevice == null && !_doubtful) return;
        await _initGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_router != null)
            {
                bool doubtful = _doubtful; _doubtful = false;
                if (_lostDevice == null && (!doubtful || _noDevice == null && !await IsLostAsync(_accelerator!).ConfigureAwait(false))) return;
                LeaveDevice();
                if (_noDevice == null) Console.WriteLine("[AiWorkerServer] the graphics device is gone: a new one, and the models are loaded again");
            }
            // DIAGNOSTIC (2026-07-05): attribute the WebGPU model-load time (stream/zero-copy vs .NET-chunked
            // CopyFromCPU) so the ILGPU CopyFromCPU-on-WebGPU cost is MEASURED, not assumed. Emits a
            // per-model [WL SUMMARY] to the browser console. Revert once the ILGPU transport fix lands.
            SpawnDev.ILGPU.ML.InferenceSession.TraceWeightLoad = true;
            _accelerator = await CreateDeviceAsync().ConfigureAwait(false);
            _webGpu |= _accelerator.AcceleratorType == AcceleratorType.WebGPU;
            _ = WatchAsync(_accelerator);
            var device = _accelerator;
            var provider = new HubModelProvider(_source, _http, _options.Models)
            {
                HuggingFace = _options.HuggingFace,
                BringsDraftModels = GgufGenerator.DraftModelServes(device, new GGUFModel()),     // (a model without tensors: the device alone)
                DraftsServe = model => GgufGenerator.DraftModelServes(device, model),
            };
            // 🔴 THE SAME DEFECT THE VOICE ENGINES ALREADY PAID FOR, in the place it hurts most. This hook
            // was declared and handed to CreateFromGGUFStreamAsync, and NOTHING SUBSCRIBED IT - so loading
            // a chat model reported nothing at all. MEASURED: gemma4:12b takes 7.4 minutes to become
            // resident and logged 43 lines total, none of them about the load. From the outside that is
            // indistinguishable from a hung page, and it left no way to see WHERE those minutes go.
            // ⚠️ WITH A CLOCK. The stages alone ("upload 0%" … "upload 100%") say WHAT is happening and
            // not what it COSTS, and a stage that goes quiet for six minutes is still indistinguishable
            // from a hang. Cumulative elapsed makes the expensive stage obvious from one run.
            // ⚠️ AND OUT OF THE CONSOLE. The log above is a developer's tool and it cannot be the user's:
            // a SHARED worker's console does not reach the page at all, so on the default configuration
            // these lines are invisible to everyone. Captain, on the deployed demo: "it takes it roughly 1
            // minute to respond to the first message and the user has no idea what is going on or how long
            // it will take." The tracker is how the same facts reach a UI (GET /ai/progress).
            var loadClock = System.Diagnostics.Stopwatch.StartNew();
            _progress = new AiProgressTracker(_source);
            provider.OnLoadProgress = (stage, pct) =>
            {
                _progress.ReportStage(provider.LoadingModel, stage, pct);
                Console.WriteLine($"[model-load] {loadClock.Elapsed.TotalSeconds,7:F1}s {stage} {pct}%");
            };
            _registry = new ModelRegistry(provider, _accelerator, _options.MaxSeqLen) { SettingsFor = name => _settings[name] ?? _options.SettingsFor?.Invoke(name), BeforeLoad = MeasureRoomAsync, MostBytes = () => _phone ? _options.PhoneBytes : null, AfterLoad = Loaded, GrowsWithTheChat = true, Growing = (_, tokens) => _progress.ReportGrowing(tokens) };
            (provider.CheckRoom, provider.MemoryHasAnEnd) = (_registry.CheckMost, () => _phone);
            var engine = new AiChatEngine(_registry) { MaxOutputTokens = _options.MaxOutputTokens, PopularExpertsFrom = _options.PopularExpertsFrom, PerfLog = line => Console.WriteLine($"[AiWorkerServer] {line}") };     // (counts and times, no text of a chat)
            // Image generation + the agentic tool loop IN THE BROWSER: SD-Turbo streams from the
            // hub onto the same WebGPU device (E2E-gated path); generate_image registers once and
            // serves the internal loop, /v1/images/generations, and /ai/artifacts over the worker
            // frames - the public page's chat can paint.
            _images = new AiImageEngine(_source, _http, _accelerator);
            _videos = new AiVideoEngine(_source, _accelerator, _encoder);
            _meshes = new AiMeshEngine(_source, _accelerator);
            // One large GPU model resident per device: each kind evicts the other before it loads/runs, so
            // the LLM and SD-Turbo never co-reside (co-residence OOM'd the WebGPU device -> page crash).
            _speech = new AiSpeechEngine(_source, _http, _accelerator);
            _voice = new AiVoiceEngine(_source, _http, _accelerator);
            // The endpointer. 643 KB, served from this app's own wwwroot rather than the hub, and the
            // reason a hands-free turn now ends when you stop talking instead of when a 30 s timer expires.
            _vad = new AiVadEngine(_http, _accelerator);

            // ⚠️ Per-kind residency is a hard rule here, so every kind must evict every OTHER kind - with
            // three kinds that is no longer a pair of hooks but a ring, and adding a fourth would be worse
            // again. MEASURED 2026-08-30 on the two-kind version: three interleaved image+chat turns spent
            // ~130s re-uploading an SD-Turbo UNet that had just been evicted (38.4s, 44.4s, 46.6s), on a GPU
            // with 10.6 GB free where nothing needed evicting at all. The right shape is a VRAM budget with
            // LRU eviction, so a model is only evicted when the incoming one genuinely does not fit; this
            // ring is the honest interim, not the destination.
            // Residency is a BUDGET, not a ring. Each kind declares what it costs while resident and
            // only yields when the incoming model genuinely does not fit - least-recently-used first.
            //
            // The ring this replaces evicted every kind before every other kind loaded. Safe, and hugely
            // wasteful: MEASURED, three interleaved image+chat turns spent ~130s re-uploading an SD-Turbo
            // UNet that had just been evicted, on a GPU with 10.6 GB free. A hands-free turn makes it worse
            // still - transcribe, chat, speak is three kinds in a row, so a ring means three reloads PER
            // TURN and no conversation is possible at any inference speed.
            //
            // ⚠️ "Evict nothing" is NOT the fix for "evict everything". Rose froze at 96% VRAM when a
            // recogniser joined an 8B LLM and a voice cloner on one 12 GB card - a starved CUDA op wedged
            // with no cancellation, so the turn never ended. Hence a budget with headroom.
            //
            // ⚠️ In the browser there is no free-VRAM number to read - WebGPU exposes buffer limits,
            // not memory availability - so this budget is deliberately conservative and counts only OUR
            // models. It cannot see the page's other GPU use, let alone another tab's.
            // SpawnDev.ILGPU.ML's ModelResidency (replaced this repo's GpuResidency, 2026-11-25): the budget is now the
            // accelerator's own (ILGPU DeviceMemoryBudgetBytes), so it counts everything ILGPU allocated, KV caches and
            // scratch pools included, and idle pooled scratch is reclaimed before any model is dropped.
            _residency = new SpawnDev.ILGPU.ML.ModelResidency(_accelerator)
            {
                BudgetBytes = await FirstBudgetAsync(_accelerator).ConfigureAwait(false),
                Log = msg => Console.WriteLine(msg),   // its own lines, evictions included ("dropped ...")
            };
            _residency.Register("image", () => _images!.IsLoaded, () => _images!.NeededBytes,
                async () => { await _images!.EvictAsync().ConfigureAwait(false); return true; });
            _residency.Register("video", () => _videos!.IsLoaded, () => _videos!.NeededBytes,
                async () => { await _videos!.EvictAsync().ConfigureAwait(false); return true; });
            _residency.Register("mesh", () => _meshes!.IsLoaded, () => _meshes!.NeededBytes,
                async () => { await _meshes!.EvictAsync().ConfigureAwait(false); return true; });
            _residency.Register("chat", () => _registry!.IsLoaded, () => 1_400L * 1024 * 1024,
                async () => { await _registry!.EvictAsync().ConfigureAwait(false); return true; });
            _residency.Register("speech", () => _speech!.IsLoaded, () => _speech!.NeededBytes,
                async () => { await _speech!.EvictAsync().ConfigureAwait(false); return true; });
            _residency.Register("voice", () => _voice!.IsLoaded, () => 450L * 1024 * 1024,
                async () => { await _voice!.EvictAsync().ConfigureAwait(false); return true; });
            // ⚠️ The endpointer (32 MB) is NOT in the table: it runs ~31 times a second while the microphone is open, so
            // it must never be the model something else evicts (a reload mid-utterance loses the turn being spoken).
            // Its memory is still counted: the budget is the accelerator's, which counts every buffer it allocated.

            _images.EvictOtherKind = () => RoomFor("image", _images.MoreBytes);
            _videos.EvictOtherKind = () => RoomFor("video");
            _meshes.EvictOtherKind = () => RoomFor("mesh");
            _registry.EvictOtherKind = () => RoomFor("chat");
            _speech.EvictOtherKind = () => RoomFor("speech");
            _voice.EvictOtherKind = () => RoomFor("voice");

            // Embeddings are help for another model, often for every question of a chat. So theirs comes only where it has room beside what a conversation uses: loading those again would cost far more than the help is worth.
            _embeddings = new AiEmbeddingEngine(_source, _accelerator, _residency, provider.Models) { MayDrop = key => key is not ("chat" or "speech" or "voice"), BeforeLoad = RoomBeside };

            // ⚠️ These were declared and never subscribed, so a cold model load was SILENT. ZipVoice pulls
            // two int8 graphs, a token table and a 54 MB vocoder out of a remote archive; with nothing
            // reporting stages, the hands-free loop simply stopped talking for minutes and there was no way
            // to tell loading from hung from failed. A progress hook nobody subscribes to is worse than no
            // hook - it reads as instrumentation that already exists.
            // ⚠️ Every kind reports through the SAME tracker, and names itself. The stage ids are shared
            // vocabulary ("upload 40%" could be any of them), so a UI that was told only the stage would
            // caption a 54 MB voice load exactly like a 1.8 GB chat load.
            _speech.OnLoadProgress = (stage, pct) =>
            {
                _progress.ReportStage("speech recognition", stage, pct);
                Console.WriteLine($"[AiSpeechEngine] {stage} {pct}%");
            };
            _voice.OnLoadProgress = (stage, pct) =>
            {
                _progress.ReportStage("the voice", stage, pct);
                Console.WriteLine($"[AiVoiceEngine] {stage} {pct}%");
            };
            _images.OnLoadProgress = (stage, pct) =>
            {
                _progress.ReportStage(_images.LoadingModel, stage, pct);
                Console.WriteLine($"[AiImageEngine] {stage} {pct}%");
            };

            _tools ??= new AiToolRegistry();      // (after a lost device the pictures that were drawn are still there)
            if (_options.ServerTools)
            {
                _tools.Register(new GenerateImageTool(_images, _tools));
                // GitHub lookup: the model can answer questions about the SpawnDev libraries + crew by fetching
                // from GitHub (allowlisted hosts, CORS-friendly, so it works in the worker over the same HttpClient).
                _tools.Register(new GitHubTool(_http));
            }
            engine.Tools = _tools;
            _router = new AiApiRouter(engine)
            {
                Images = _images, Tools = _tools, Speech = _speech, Voice = _voice, Vad = _vad,
                // What the server is busy with - the answer to "is it downloading, loading, or stuck".
                Progress = _progress,
                // Only the hub provider knows a model's download size and whether this device already
                // has it - the desktop Ollama-cache provider has everything locally by definition.
                Embeddings = _embeddings, InstalledEmbeddingsOnly = true,     // (the page asks its user before a download)
                HubModels = provider, Settings = _settings, Budget = () => (VramBudget, _measured),
                // The worker serves the page it belongs to and nobody else: the page may add models, download them ahead of a chat and delete them.
                // Requests of other hive members come through the page, which lets only HivePeerRoutes pass (HiveAiServerHost.Allows).
                AllowAddingModels = true, AllowModelChanges = true, AllowHiveDirectives = true,
            };
        }
        finally { _initGate.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        _ended = true;
        _images?.Dispose();
        _videos?.Dispose();
        _meshes?.Dispose();
        if (_registry != null) await _registry.DisposeAsync().ConfigureAwait(false);
        _speech?.Dispose();
        _voice?.Dispose();
        _vad?.Dispose();
        if (_residency != null) await _residency.DisposeAsync().ConfigureAwait(false);     // (the model for embeddings)
        _accelerator?.Dispose();
    }

    /// <summary>The callback skin of <see cref="IAiServerTransport"/>: every write becomes one
    /// <see cref="AiWireFrame"/> pushed through the marshalled callback (the mapping is <see cref="AiWireFrameTransport"/>'s, shared with the
    /// hive transport). Every response ends with an "end" frame, after a single json/text/error frame too, as it always has.</summary>
    public sealed class FrameTransport : AiWireFrameTransport
    {
        private readonly Action<string> _onFrame;

        /// <summary>
        /// <paramref name="aborted"/> is the caller's token, marshalled across the worker boundary by SpawnJS.WebWorkers.
        /// </summary>
        /// <remarks>
        /// ⚠️ This was hardcoded to <see cref="CancellationToken.None"/>, with a note saying
        /// cancellation would "land later via client-side abort frames". It never did, and no abort
        /// frame was needed: <c>ServiceCallDispatcher</c> already marshals a <see cref="CancellationToken"/>
        /// PARAMETER - the caller side sends a token id and registers a callback that posts a
        /// <c>cancelToken</c> message, and the worker side rebuilds it into a real
        /// <c>CancellationTokenSource</c>. That message is separate from the in-flight call, so it is
        /// delivered while the request is still running.
        /// <para>
        /// While it returned None, all 27 <c>t.Aborted</c> call sites in <c>AiApiRouter</c> were inert on
        /// the browser worker path - which is the path the DEMO uses. The desktop host passes
        /// <c>HttpContext.RequestAborted</c>, so cancellation read as working everywhere and could not
        /// fire in the one place a stalled generation is actually seen.
        /// </para>
        /// </remarks>
        public FrameTransport(Action<string> onFrame, CancellationToken aborted) : this(onFrame, aborted, holds: false) { }

        // holds: a fault that comes before anything of the answer is kept back until Release, so that the request can be done again without the caller seeing it
        internal FrameTransport(Action<string> onFrame, CancellationToken aborted, bool holds) : base(aborted, endAfterTerminal: true)
        {
            _onFrame = onFrame;
            _held = holds ? [] : null;
        }

        private List<AiWireFrame>? _held;

        /// <summary>The request ended with a fault, and nothing was passed on.</summary>
        internal bool HoldsFault => Failed && _held != null;

        /// <summary>Passes on what was kept back.</summary>
        internal void Release()
        {
            var held = _held; _held = null;
            if (held != null) foreach (var frame in held) _onFrame(frame.ToJson());
        }

        // A stream has a fault as an event: {"error":...}, or one named so
        private static bool IsFault(AiWireFrame frame) => frame.T == "error" || frame.Status >= 500 || frame.T == "event" && (frame.Name == "error" || frame.Data?.StartsWith("{\"error\"", StringComparison.Ordinal) == true);

        /// <summary>The request ended with a fault that is not the caller's.</summary>
        internal bool Failed { get; private set; }

        private volatile bool _over;
        /// <summary>Ends the response with an error. What its work still writes goes nowhere.</summary>
        internal async Task GiveUpAsync(string why) { await ErrorAsync(new IOException(why)).ConfigureAwait(false); await EndAsync().ConfigureAwait(false); _over = true; }

        /// <inheritdoc/>
        protected override Task EmitAsync(AiWireFrame frame)
        {
            if (_over) return Task.CompletedTask;
            bool fault = IsFault(frame);
            Failed |= fault;
            if (_held != null)
            {
                if (fault || frame.T is "start" or "end") { _held.Add(frame); return Task.CompletedTask; }
                Release();
            }
            _onFrame(frame.ToJson());
            return Task.CompletedTask;
        }
    }
}

/// <summary>
/// One fixed, allocation-light managed workload, run identically in the window and in the worker.
/// </summary>
/// <remarks>
/// ⚠️ Deliberately shaped like the executor's per-node bookkeeping rather than like a math kernel:
/// dictionary lookups, string hashing, small list churn and branchy integer work. A tight float loop
/// would measure the jiterpreter's best case and tell us nothing about why a graph walk is slow.
/// No GPU, no JS interop, no allocation spikes - just managed execution speed.
/// </remarks>
public static class ManagedBenchmark
{
    /// <summary>Run the workload and return elapsed milliseconds.</summary>
    public static double Run(int iterations)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var map = new Dictionary<string, int>(StringComparer.Ordinal);
        var names = new string[32];
        for (int i = 0; i < names.Length; i++) names[i] = "node_output_" + i;
        long acc = 0;
        var shape = new int[4];
        for (int it = 0; it < iterations; it++)
        {
            var name = names[it & 31];
            map[name] = it;
            if (map.TryGetValue(name, out var v)) acc += v;
            // shape-interpretation-shaped work: small array maths plus a branch per element
            shape[0] = 1; shape[1] = (it & 7) + 1; shape[2] = (it & 3) + 1; shape[3] = 64;
            int count = 1;
            for (int d = 0; d < shape.Length; d++) count *= shape[d] > 0 ? shape[d] : 1;
            acc += count;
            if ((it & 1023) == 0) map.Clear();
        }
        sw.Stop();
        // Consume acc so nothing is optimised away.
        if (acc == long.MinValue) Console.WriteLine("unreachable");
        return sw.Elapsed.TotalMilliseconds;
    }

    /// <summary>N .NET-&gt;JS-&gt;.NET calls through SpawnJS; returns elapsed milliseconds.</summary>
    /// <remarks>
    /// <c>JSEquals</c> on one held reference is chosen because the JS side does almost nothing (<c>a === b</c>)
    /// - anything measured here is the CROSSING, not the work. The reference is resolved once, outside the loop.
    /// </remarks>
    public static double Interop(int iterations)
    {
        var js = SpawnDev.SpawnJS.SpawnJSRuntime.Instance;
        var g = js.GlobalThis!;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        int acc = 0;
        for (int i = 0; i < iterations; i++) if (g.JSEquals(g, true)) acc++;
        sw.Stop();
        if (acc < 0) Console.WriteLine("unreachable");
        return sw.Elapsed.TotalMilliseconds;
    }

    /// <summary>See <see cref="IAiWorkerApi.BenchmarkReadsAsync"/>.</summary>
    public static async Task<double> ReadsAsync(int rounds)
    {
        const int Files = 4, Size = 16 << 20, Range = 471040, Ranges = 40;
        using var root = await SpawnDev.SpawnJS.SpawnJSRuntime.Instance!.CallAsync<FileSystemDirectoryHandle>("navigator.storage.getDirectory");
        string name = $"read-benchmark-{Guid.NewGuid():N}";
        using var folder = await root.GetDirectoryHandle(name, true);
        var files = new List<FileSystemFileHandle>();
        try
        {
            using var bytes = new Uint8Array(Size);
            for (int f = 0; f < Files; f++)
            {
                files.Add(await folder.GetFileHandle($"{f}", true));
                using var to = await files[f].CreateWritable();
                await to.Write(bytes);
                await to.Close();
            }
            var random = new Random(40);
            var took = new List<double>();
            bool workers = true;
            using (var reader = await SpawnDev.SpawnJS.Toolbox.OPFSRangeReader.Open(files))
                for (int r = 0; r <= rounds; r++)
                {
                    long[] at = [.. Enumerable.Range(0, Ranges).Select(_ => random.NextInt64(reader.Length - Range))];
                    var clock = System.Diagnostics.Stopwatch.StartNew();
                    using var read = await reader.ReadRangesAsync(at, Range);
                    if (r > 0) took.Add(clock.Elapsed.TotalMilliseconds);      // the first one opens the files
                    workers &= reader.UsesSyncAccess;
                }
            took.Sort();
            return workers ? took[took.Count / 2] : -took[took.Count / 2];
        }
        finally
        {
            foreach (var file in files) file.Dispose();
            for (int tries = 0; ; tries++)      // the reader's locks go a moment after it
            {
                try { await root.RemoveEntry(name, true); break; }
                catch when (tries < 20) { await Task.Delay(50); }
            }
        }
    }

    /// <summary>N scheduler round-trips; returns elapsed milliseconds. mode 0 = Yield, 1 = Delay(0).</summary>
    public static async Task<double> YieldAsync(int iterations, int mode)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 0; i < iterations; i++)
        {
            if (mode == 0) await Task.Yield();
            else await Task.Delay(0).ConfigureAwait(false);
        }
        sw.Stop();
        return sw.Elapsed.TotalMilliseconds;
    }
}
