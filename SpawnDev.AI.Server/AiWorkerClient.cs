using System.Text.Json;
using SpawnDev.SpawnJS.Toolbox;
using SpawnDev.SpawnJS.WebWorkers;
using ArrayBuffer = SpawnDev.SpawnJS.JSObjects.ArrayBuffer;
using Float32Array = SpawnDev.SpawnJS.JSObjects.Float32Array;
using Uint8Array = SpawnDev.SpawnJS.JSObjects.Uint8Array;

namespace SpawnDev.AI.Server;

/// <summary>
/// The window-side handle to the in-browser AI server: starts (or attaches to) the worker hosting
/// <see cref="AiWorkerServer"/> - SHARED worker when the browser supports it, so every tab talks to
/// the ONE resident model and the decode-capture warmup amortizes across the app - and speaks the
/// same protocol surface as an Ollama HTTP endpoint, over marshalled callback frames.
/// </summary>
public sealed class AiWorkerClient : IAiFrameChannel
{
    private static readonly JsonSerializerOptions J = new(JsonSerializerDefaults.Web);
    private readonly WebWorkerService _workers;
    private ServiceCallDispatcher? _worker; private bool _own;      // the worker belongs to this page alone
    internal ServiceCallDispatcher? Worker => _worker;      // for tests
    private readonly SemaphoreSlim _initGate = new(1, 1);

    /// <summary>Shared-worker name (tabs attaching the same name share the server instance).</summary>
    public string SharedWorkerName { get; set; } = "SpawnDevAI";

    public AiWorkerClient(WebWorkerService workers)
    {
        _workers = workers;
        workers.OnInstanceLost += gone => { if (_worker is { } worker && worker.RemoteInfo?.InstanceId == gone.Info.InstanceId) Ended(worker, "the browser ended it"); };
        if (SpawnDev.SpawnJS.SpawnJSRuntime.Instance.WindowThis is { } window) window.OnPageHide += PageHides;
    }

    // A page that was left by a link can stay in the browser's back/forward cache, its worker with model and heap too, beside the page that came after it. On an iPhone both share one limit: 16 of 19 loads of a model of 1.1 GB froze the new page, and none of 16
    // behind a real reload (Worf, 2027-01-01). Whoever comes back finds the page as it was; the next request starts a worker.
    private void PageHides(SpawnDev.SpawnJS.JSObjects.PageTransitionEvent e)
    {
        if (e.Persisted && _own && _worker is { } worker) Ended(worker, "the page was left, and the browser keeps it");
    }

    /// <summary>
    /// The browser ended the worker, as it does with one that needs too much memory, or took its graphics device and gives no new one, and the worker belonged to this page alone. Or the user left the page, and the browser keeps it for a return: its own worker is ended then, so that the next page has the memory. What was asked of it has failed (<see cref="AiWireFrame.WorkerGone"/>, <see cref="AiWorkerGoneException"/>); the next request starts a new one,
    /// which loads the model again.
    /// </summary>
    public event Action? OnWorkerGone;

    private void Ended(ServiceCallDispatcher worker, string why)
    {
        _worker = null; Ready = false; var readers = _readers; _readers = null;
        Console.WriteLine($"[worker] {why}; the next request starts a new one");
        try { OnWorkerGone?.Invoke(); }     // before the calls that wait for it end
        finally { worker.Dispose(); readers?.Dispose(); }
    }

    // The worker has no graphics device and gets none. One of the page's own is replaced by the next request. A shared one has other pages too: there the app has to act.
    private IOException Without(ServiceCallDispatcher worker, string message)
    {
        if (_own || !ReferenceEquals(worker, _worker))
        {
            if (ReferenceEquals(worker, _worker)) Ended(worker, "it lost the graphics device and gets none");
            return new AiWorkerGoneException();
        }
        if (!DeviceGone) { DeviceGone = true; OnDeviceGone?.Invoke(); }
        return new AiDeviceGoneException(message);
    }

    // Another program's exception arrives under its name, as a plain one.
    private static readonly string s_deviceGone = typeof(AiDeviceGoneException).FullName + ": ";
    private static bool SaysDeviceGone(Exception ex) => ex is AiDeviceGoneException || ex.Message.StartsWith(s_deviceGone, StringComparison.Ordinal);
    private static string Told(Exception ex) => (ex.Message.StartsWith(s_deviceGone, StringComparison.Ordinal) ? ex.Message[s_deviceGone.Length..] : ex.Message).Split('\n')[0].TrimEnd();

    /// <summary>Asks the worker, and starts one if there is none.</summary>
    private async Task<T> AskAsync<T>(Func<ServiceCallDispatcher, Task<T>> ask)
    {
        if (_worker == null) await InitAsync();
        var worker = _worker ?? throw new AiWorkerGoneException();
        try { return await ask(worker); }
        catch (ObjectDisposedException) when (!ReferenceEquals(worker, _worker)) { throw new AiWorkerGoneException(); }
        catch (Exception ex) when (SaysDeviceGone(ex)) { throw Without(worker, Told(ex)); }
    }

    /// <summary>True once the worker is attached and its GPU/registry reported ready.</summary>
    public bool Ready { get; private set; }

    /// <summary>
    /// The browser took the graphics device away from the shared worker and gives it no new one: every request of this worker fails from now on. Safari 26 does that when a page needed too much memory.
    /// A new worker helps. A page with a worker of its own (the rule in Safari: <see cref="SharedWorkerInSafari"/>) gets it by itself, with <see cref="OnWorkerGone"/>, and this stays false. A shared worker outlives the page in Safari
    /// (Worf, iPhone 17, 2026-12-31): there the app loads the page again, sets another <see cref="SharedWorkerName"/> before <see cref="InitAsync"/>, and keeps it for its other tabs.
    /// Set before the failed request's error frame is passed on.
    /// </summary>
    public bool DeviceGone { get; private set; }

    /// <summary>Once, when <see cref="DeviceGone"/> becomes true. An app that keeps its chat can choose the next <see cref="SharedWorkerName"/> and load the page again here.</summary>
    public event Action? OnDeviceGone;

    /// <summary>Worker status line from the last <see cref="InitAsync"/>.</summary>
    public string Status { get; private set; } = "";

    /// <summary>
    /// True prefers a SharedWorker - one AI server shared by every tab, the way ollama serves a desktop.
    /// </summary>
    /// <remarks>
    /// ⭐ BACK TO TRUE 2026-09-14, on Captain's call, once the reason for turning it off stopped existing.
    /// The shared-worker design is the intended one - multiple pages share a single AI server, the way
    /// ollama serves a desktop - so two tabs load a model ONCE and hold ONE copy in VRAM.
    /// <para>
    /// ⚠️ THE HISTORY, because the numbers that forced the mitigation were real. Between 2026-09-10 and
    /// this change the default was FALSE: a 1.8 GB model measured <b>626 s</b> in a shared worker against
    /// <b>92.8 s</b> dedicated, and Captain's verdict was "this load time is bullshit and there is a major
    /// bug somewhere that is being overlooked." He was right, and the bug was not the worker scope.
    /// </para>
    /// <para>
    /// 🔴 THE DIAGNOSIS WAS WRONG, and it is worth naming precisely. The reasoning was: a shared worker has
    /// no <c>createSyncAccessHandle</c> (dedicated-worker only), so storage falls back to
    /// <c>createWritable</c>/Blob, so it is slow. The second step does not follow. Model delivery once ran
    /// through a piece-based chunk store - and it is the READ SIZE that costs, not the absence of sync
    /// handles. MEASURED 2026-09-14 on the Blob path (window scope, where
    /// <c>createSyncAccessHandle</c> is equally unavailable): <b>75-87 MB/s at 64 KiB reads and
    /// 1559-1986 MB/s at 16 MiB</b>. The async path was never the problem.
    /// </para>
    /// <para>
    /// Delivery is now plain HTTP into a single OPFS file (<c>HubModelSource</c>), read in 16 MiB chunks.
    /// A shared worker uses exactly the same code and the same non-sync path the window does, so there is
    /// no mechanism left for it to be slower. A DEDICATED worker should still edge it out, because
    /// <c>OPFSStream</c> takes the sync handle there even for async copies - that is an advantage, not a
    /// requirement.
    /// </para>
    /// <para>Set false (or pass <c>?worker=dedicated</c>) to force one worker per tab - useful when you
    /// want the worker's console in the page, which a shared worker does not give you.</para>
    /// </remarks>
    public bool PreferSharedWorker { get; set; } = true;

    /// <summary>
    /// A page that was reached from another site, as by a link, has its shared worker in a process of its own in Safari, and Safari ends that without a word as soon as it holds about 1.5 GB of graphics memory. That is one model of 1.7B, or a small one
    /// whose chat grows. A worker that belongs to the page alone may hold as much as the page, several times that. MEASURED 2027-01-01 on Macs, Safari 26.4 and 27, with a worker that does nothing but fill buffers: ended at 1,536 to 1,612 MB every time,
    /// and the page's own held 9,000 (tools/browser-probes/worker_memory.js; as the first page of its tab a page shares its process with its shared worker, and nothing happens, which is why tests did not see it).
    /// So in Safari every page gets a worker of its own, whatever <see cref="PreferSharedWorker"/> says, and two tabs load a model twice. True: a shared one all the same, for models that are known to be small.
    /// </summary>
    public bool SharedWorkerInSafari { get; set; }

    /// <summary>
    /// A shared worker that finds no graphics device (no WebGPU adapter, as on some Android phones and on computers without a graphics chip) is left for a worker of the page's own. WebGL and the processor can only be used there: both need workers,
    /// and a shared worker cannot start any. Models run very slowly on them (<see cref="Status"/> names the device), the processor only in a page that is cross-origin isolated. False: the shared worker stays, which then has lists and downloads
    /// for all tabs, and no chat.
    /// </summary>
    public bool OwnWorkerWithoutWebGpu { get; set; } = true;

    /// <summary>For checks: what a browser lacks is taken from a worker of the page's own before it looks for a device.</summary>
    internal Func<AsyncCallDispatcher, Task>? BeforeOwnWorkerStarts { get; set; }

    /// <summary>After <see cref="InitAsync"/>: whether the worker is this page's own. False: all tabs share it, or there is none yet.</summary>
    public bool HasOwnWorker => _worker != null && _own;

    /// <summary>Whether <see cref="InitAsync"/> asks for a worker that all tabs share.</summary>
    public bool UsesSharedWorker => PreferSharedWorker && _workers.SharedWebWorkerSupported && (SharedWorkerInSafari || !InSafari(SpawnDev.SpawnJS.SpawnJSRuntime.Instance.Get<string?>("navigator.userAgent")));

    /// <summary>Safari, and every browser on an iPhone or iPad. Chrome names WebKit too, and itself after it.</summary>
    internal static bool InSafari(string? userAgent) => userAgent != null && userAgent.Contains("AppleWebKit/") && !userAgent.Contains("Chrome/") && !userAgent.Contains("Chromium/");

    /// <summary>
    /// Run the window-vs-worker cost benchmarks during <see cref="InitAsync"/>. Diagnostic; default OFF.
    /// </summary>
    /// <remarks>See <see cref="MeasureManagedGapAsync"/>. Turned on by <c>?bench=1</c> in the demo.</remarks>
    public bool RunStartupBenchmarks { get; set; }

    /// <summary>Attach the worker (<see cref="UsesSharedWorker"/>; one of the page's own where there is no shared one) and warm the server.</summary>
    public async Task<string> InitAsync()
    {
        await _initGate.WaitAsync();
        try
        {
            if (_worker == null)
            {
                if (UsesSharedWorker)
                {
                    // ⚠️ Returns null when a shared worker cannot be made. That used to fall through to an
                    // NRE on the first Run below instead of the dedicated fallback this method promises.
                    _worker = await _workers.GetSharedWebWorker(SharedWorkerName);
                    if (_worker == null) Console.WriteLine("[worker] shared worker unavailable, using a dedicated one");
                    else await LendReadersAsync(_worker);
                    _own = false;
                }
                if (_worker == null)
                {
                    _worker = await _workers.GetWebWorker() ?? throw new NotSupportedException("Web workers are not available in this browser.");
                    _own = true;
                    if (BeforeOwnWorkerStarts != null) await BeforeOwnWorkerStarts(_worker);
                }
            }
            var worker = _worker;
            try
            {
                Status = await worker.Run<IAiWorkerApi, string>(s => s.GetStatusAsync());
                if (!_own && OwnWorkerWithoutWebGpu && Status.Contains("accelerator: " + AiWorkerServer.NoDevice, StringComparison.Ordinal) && await _workers.GetWebWorker() is { } own)
                {
                    Console.WriteLine($"[worker] {Status}: a worker of this page's own instead"); _readers?.Dispose(); _readers = null; worker.Dispose();
                    _worker = worker = own; _own = true; Status = await worker.Run<IAiWorkerApi, string>(s => s.GetStatusAsync());
                }
            }
            catch (ObjectDisposedException) when (!ReferenceEquals(worker, _worker)) { throw new AiWorkerGoneException(); }
            catch (Exception ex) when (SaysDeviceGone(ex)) { throw Without(worker, Told(ex)); }
            // ⚠️ Which ADAPTER the worker actually got. A worker can be handed a different (or software)
            // WebGPU adapter than the page, and that alone would explain a large per-dispatch gap - the
            // same trap as Playwright chromium exposing SwiftShader. MEASURED 2026-09-03: an identical
            // compiled graph (enc 227 / dec 374) ran 357 ms/step in the browser page and 954 ms/step in
            // this worker, so the adapter is the first thing to rule in or out.
            Console.WriteLine($"[worker] {Status}");
            // ⚠️ OFF unless asked for. These are diagnostics that cost a real user ~1.5 s of startup and tell
            // them nothing; `?bench=1` is how tools/drive-worker-bench.cs turns them on.
            if (RunStartupBenchmarks) await MeasureManagedGapAsync();
            Ready = true;
            return Status;
        }
        finally { _initGate.Release(); }
    }

    private OPFSLentWorkers? _readers;     // as long as this tab lives

    // A shared worker can have no workers, and reads model files several times slower without. This is about speed alone, so a tab that cannot lend any is no error.
    private async Task LendReadersAsync(AsyncCallDispatcher worker)
    {
        try
        {
            if (await OPFSRangeReader.LendWorkersAsync() is not { } lent) return;
            await worker.Run<IAiWorkerApi>(s => s.BorrowReadersAsync(lent.Port, lent.Lock));
            _readers = lent;
        }
        catch (Exception ex) { Console.WriteLine($"[worker] this tab does not read for the shared worker: {ex.Message}"); }
    }

    /// <summary>Attached worker: how long it takes to read what one token of a large mixture of experts can need (<see cref="IAiWorkerApi.BenchmarkReadsAsync"/>).</summary>
    public async Task<double> MeasureReadsAsync(int rounds = 10) => await AskAsync(w => w.Run<IAiWorkerApi, double>(s => s.BenchmarkReadsAsync(rounds)));

    /// <summary>
    /// Time the SAME pure-.NET workload in this window and in the worker, and print the ratio.
    /// </summary>
    /// <remarks>
    /// 🔴 The point of the exercise. MEASURED 2026-09-03: an identical compiled graph
    /// (Whisper decode, enc 227 / dec 374 nodes) costs 972 ms/step hosted in the worker and 357 ms/step
    /// hosted in the page. Graph, model and WebGPU adapter flags are all ruled out by measurement, and
    /// per-node cost in this engine is dominated by .NET-side bookkeeping - so either the managed runtime
    /// itself is slower in a worker, or the gap is in interop/contention. This settles which, without a GPU
    /// anywhere in the loop: a ratio near 1 exonerates the runtime, a ratio near the observed 2.7 convicts it.
    /// One warmup pass on each side first, because the jiterpreter's tier-up is exactly the thing under test
    /// and a cold first pass would flatter whichever side ran second.
    /// </remarks>
    private async Task MeasureManagedGapAsync()
    {
        const int iterations = 400_000;
        _ = ManagedBenchmark.Run(iterations / 4);                                     // window warmup
        _ = await _worker!.Run<IAiWorkerApi, double>(s => s.BenchmarkManagedAsync(iterations / 4));  // worker warmup
        var windowMs = ManagedBenchmark.Run(iterations);
        var workerMs = await _worker!.Run<IAiWorkerApi, double>(s => s.BenchmarkManagedAsync(iterations));
        Console.WriteLine($"[managed-bench] window {windowMs:F1} ms | worker {workerMs:F1} ms | "
                        + $"worker/window {(windowMs > 0 ? workerMs / windowMs : 0):F2}x ({iterations} iters)");

        // The interop half - the leg the managed benchmark cannot see.
        const int crossings = 20_000;
        _ = ManagedBenchmark.Interop(crossings / 10);
        _ = await _worker!.Run<IAiWorkerApi, double>(s => s.BenchmarkInteropAsync(crossings / 10));
        var winI = ManagedBenchmark.Interop(crossings);
        var wrkI = await _worker!.Run<IAiWorkerApi, double>(s => s.BenchmarkInteropAsync(crossings));
        Console.WriteLine($"[interop-bench] window {winI / crossings * 1000:F2} us/call | "
                        + $"worker {wrkI / crossings * 1000:F2} us/call | "
                        + $"worker/window {(winI > 0 ? wrkI / winI : 0):F2}x");

        // The scheduler half. 2,000 round-trips is enough to separate a microtask (sub-microsecond) from a
        // clamped timer (~1-4 ms) without making a diagnostic take longer than the thing it diagnoses.
        foreach (var (mode, name) in new[] { (0, "Task.Yield"), (1, "Task.Delay(0)") })
        {
            const int yields = 2_000;
            var winY = await ManagedBenchmark.YieldAsync(yields, mode);
            var wrkY = await _worker!.Run<IAiWorkerApi, double>(s => s.BenchmarkYieldAsync(yields, mode));
            Console.WriteLine($"[yield-bench] {name}: window {winY / yields * 1000:F1} us/yield | "
                            + $"worker {wrkY / yields * 1000:F1} us/yield | "
                            + $"worker/window {(winY > 0 ? wrkY / winY : 0):F2}x");
        }
    }

    /// <summary>
    /// Route one protocol request to the worker server (same method/path/body as the HTTP surface).
    /// <paramref name="onFrame"/> receives every <see cref="AiWireFrame"/>; returns after the
    /// terminal frame. Most callers want <see cref="RequestJsonAsync"/> or <see cref="ChatStreamAsync"/>.
    /// </summary>
    public async Task SendAsync(string method, string path, string? bodyJson, Action<AiWireFrame> onFrame,
        CancellationToken ct = default)
    {
        // ⚠️ Pass `ct` as a real PARAMETER, never close over it. ServiceCallDispatcher marshals a
        // CancellationToken argument by sending a token id and registering a callback that posts a
        // separate `cancelToken` message to the worker; a captured token is invisible to it and cancels
        // nothing on the far side.
        bool ended = false, lost = false; ServiceCallDispatcher? worker = null;
        var pass = new Action<string>(frameJson =>
        {
            var frame = AiWireFrame.FromJson(frameJson);
            if (frame is { T: "error", Name: AiWireFrame.DeviceGone })
            {
                if (_own) lost = true;      // below, when the worker has nothing more to say: its page gets a new one
                else if (worker != null) Without(worker, "");
            }
            if (lost) return;
            ended |= frame.T == "end"; onFrame(frame);
        });
        try
        {
            await AskAsync(async w =>
            {
                worker = w; await w.Run<IAiWorkerApi>(s => s.HandleRequestAsync(method, path, bodyJson, pass, ct));
                return lost ? throw Without(w, "") : true;
            });
        }
        catch (AiWorkerGoneException ex) when (!ct.IsCancellationRequested)
        {
            if (ended) return;
            onFrame(new AiWireFrame { T = "error", Status = 500, Data = ex.Message, Name = AiWireFrame.WorkerGone }); onFrame(new AiWireFrame { T = "end" });
        }
    }

    /// <summary>Buffered JSON request: returns the response body, throws on protocol error status.</summary>
    public async Task<string> RequestJsonAsync(string method, string path, string? bodyJson = null)
    {
        string? result = null; int status = 0;
        await SendAsync(method, path, bodyJson, f =>
        {
            if (f.T is "json" or "text" or "error") { result = f.Data; status = f.Status; }
        });
        if (status is not (>= 200 and < 300))
            throw new HttpRequestException($"{method} {path} -> {status}: {result}");
        return result ?? "";
    }

    /// <summary>Fetch a tool artifact (generated image) by id: (mimeType, bytes, label).</summary>
    public async Task<(string Mime, byte[] Data, string? Label)> GetArtifactAsync(string id)
    {
        var json = await RequestJsonAsync("GET", $"/ai/artifacts/{id}");
        using var doc = JsonDocument.Parse(json);
        return (doc.RootElement.GetProperty("mime").GetString() ?? "application/octet-stream",
                Convert.FromBase64String(doc.RootElement.GetProperty("b64").GetString() ?? ""),
                doc.RootElement.TryGetProperty("label", out var l) ? l.GetString() : null);
    }

    /// <summary>
    /// Draws a picture in the worker. The pixels come as they are, four bytes for each, and never enter .NET on this side; the caller disposes them.
    /// </summary>
    /// <param name="request">What to draw.</param>
    /// <param name="pictures">
    /// The pixels of <see cref="AiImageRequest.References"/>, one after the other, for a page that has them outside .NET: their <see cref="AiImageInput.Rgba"/> is then left empty.
    /// The buffer is handed over: nothing is left in it afterwards.
    /// </param>
    /// <param name="ct">Stops it.</param>
    /// <exception cref="OperationCanceledException">It was stopped with <paramref name="ct"/>.</exception>
    public async Task<(ArrayBuffer Rgba, int Width, int Height, int Seed, string Model, double InferenceMs)> DrawAsync(AiImageRequest request, ArrayBuffer? pictures = null, CancellationToken ct = default)
    {
        using var given = new Uint8Array(pictures is null ? [.. request.References.SelectMany(p => p.Rgba)] : []);
        using var sent = pictures ?? given.Buffer;
        var body = JsonSerializer.Serialize(request with { References = [.. request.References.Select(p => p with { Rgba = [] })] }, AiWorkerServer.Pictures);
        var made = default(JsonElement);
        Action<string> hear = told =>
        {
            var said = JsonDocument.Parse(told).RootElement;
            if (said.TryGetProperty("stage", out _)) request.Progress?.Invoke(said.Deserialize<AiImageProgress>(AiWorkerServer.Pictures));
            else made = said;
        };
        ArrayBuffer pixels;
        try { pixels = await AskAsync(w => w.Run<IAiWorkerApi, ArrayBuffer>(s => s.DrawAsync(sent, body, hear, ct))); }
        catch (Exception) when (ct.IsCancellationRequested) { throw new OperationCanceledException(ct); }
        return (pixels, made.GetProperty("width").GetInt32(), made.GetProperty("height").GetInt32(), made.GetProperty("seed").GetInt32(), made.GetProperty("model").GetString()!, made.GetProperty("inferenceMs").GetDouble());
    }

    /// <summary>Makes a video. Its file stays in JavaScript's memory (<see cref="AiVideoFile.Outside"/>).</summary>
    /// <param name="request">What it should show. Only the sizes of its pictures count here.</param>
    /// <param name="pictures">The pixels of the pictures it begins and ends with, one after the other. They are moved to the worker. Null without any.</param>
    /// <param name="ct">Stops it.</param>
    public async Task<AiGeneratedVideo> MakeVideoAsync(AiVideoRequest request, ArrayBuffer? pictures = null, CancellationToken ct = default)
    {
        using var none = new Uint8Array(0);
        using var sent = pictures ?? none.Buffer;
        var body = JsonSerializer.Serialize(request with { First = request.First is { } first ? first with { Rgba = [] } : null, Last = request.Last is { } last ? last with { Rgba = [] } : null }, AiWorkerServer.Pictures);
        var made = default(JsonElement);
        Action<string> hear = told =>
        {
            var said = JsonDocument.Parse(told).RootElement;
            if (said.TryGetProperty("stage", out _)) request.Progress?.Invoke(said.Deserialize<AiVideoProgress>(AiWorkerServer.Pictures));
            else made = said;
        };
        ArrayBuffer file;
        try { file = await AskAsync(w => w.Run<IAiWorkerApi, ArrayBuffer>(s => s.MakeVideoAsync(sent, body, hear, ct))); }
        catch (Exception) when (ct.IsCancellationRequested) { throw new OperationCanceledException(ct); }
        return new(new(made.GetProperty("mediaType").GetString()!, [], file), made.GetProperty("width").GetInt32(), made.GetProperty("height").GetInt32(), made.GetProperty("frames").GetInt32(), made.GetProperty("frameRate").GetInt32(),
            made.GetProperty("seed").GetInt32(), made.GetProperty("model").GetString()!, made.GetProperty("inferenceMs").GetDouble());
    }

    /// <summary>Makes a 3D object from a picture. Its GLB file stays in JavaScript's memory.</summary>
    /// <param name="request">What to make. Only the size of its picture counts here.</param>
    /// <param name="picture">The pixels of the picture, four bytes for each. They are moved to the worker.</param>
    /// <param name="ct">Stops it, at the latest when the next part of the model would be loaded.</param>
    public async Task<(ArrayBuffer Glb, int Seed, string Model, double InferenceMs)> MakeMeshAsync(AiMeshRequest request, ArrayBuffer picture, CancellationToken ct = default)
    {
        using var sent = picture;
        var body = JsonSerializer.Serialize(request with { Picture = request.Picture with { Rgba = [] } }, AiWorkerServer.Pictures);
        var made = default(JsonElement);
        Action<string> hear = told =>
        {
            var said = JsonDocument.Parse(told).RootElement;
            if (said.TryGetProperty("stage", out var stage)) request.Progress?.Invoke((AiMeshStage)stage.GetInt32());
            else made = said;
        };
        ArrayBuffer file;
        try { file = await AskAsync(w => w.Run<IAiWorkerApi, ArrayBuffer>(s => s.MakeMeshAsync(sent, body, hear, ct))); }
        catch (Exception) when (ct.IsCancellationRequested) { throw new OperationCanceledException(ct); }
        return (file, made.GetProperty("seed").GetInt32(), made.GetProperty("model").GetString()!, made.GetProperty("inferenceMs").GetDouble());
    }

    /// <summary>List the worker's image models: (defaultName, [(name, note)]).</summary>
    public async Task<(string Default, List<(string Name, string Note)> Models)> ListImageModelsAsync()
    {
        var json = await RequestJsonAsync("GET", "/ai/image-models");
        using var doc = JsonDocument.Parse(json);
        var list = doc.RootElement.GetProperty("models").EnumerateArray()
            .Select(m => (m.GetProperty("name").GetString() ?? "", m.TryGetProperty("note", out var nn) ? nn.GetString() ?? "" : ""))
            .ToList();
        return (doc.RootElement.GetProperty("default").GetString() ?? "", list);
    }

    /// <summary>
    /// Transcribe mono PCM through the worker's speech engine.
    /// </summary>
    /// <remarks>
    /// Prefer <see cref="TranscribeAsync(Float32Array, int)"/> / the transferable path when samples are
    /// already JS-side. This overload wraps managed floats into a transferable buffer so the MessagePort
    /// never JSON-encodes hundreds of thousands of numbers.
    /// </remarks>
    /// <param name="samples">Mono PCM in [-1, 1].</param>
    /// <param name="sampleRate">Sample rate of <paramref name="samples"/>.</param>
    /// <param name="language">What is spoken, as a short code ("en"). Null: English.</param>
    /// <returns>The transcript, the model that produced it, and inference milliseconds.</returns>
    public async Task<(string Text, string Model, double InferenceMs)> TranscribeAsync(
        float[] samples, int sampleRate, string? language = null)
    {
        using var typed = new Float32Array(samples);
        return await TranscribeAsync(typed, sampleRate, language).ConfigureAwait(false);
    }

    /// <summary>
    /// Transcribe transferable float32 PCM — samples cross as an <see cref="ArrayBuffer"/>, not JSON.
    /// At 16 kHz the worker uploads JS→GPU with no managed-heap crossing for the waveform.
    /// </summary>
    /// <param name="language">What is spoken, as a short code ("en"). Null: English.</param>
    public async Task<(string Text, string Model, double InferenceMs)> TranscribeAsync(
        Float32Array samples, int sampleRate, string? language = null)
    {
        var heard = await TranscribeAsync(samples, sampleRate, new AiTranscribeOptions { Language = language }).ConfigureAwait(false);
        return (heard.Text, heard.Model, heard.InferenceMs);
    }

    /// <summary>Transcribe mono PCM, with the times of the sentences (for subtitles) or with another model if <paramref name="options"/> ask for it.</summary>
    /// <param name="samples">Mono PCM in [-1, 1].</param>
    /// <param name="sampleRate">Sample rate of <paramref name="samples"/>.</param>
    /// <param name="options">Language, times and model.</param>
    public async Task<AiTranscription> TranscribeAsync(float[] samples, int sampleRate, AiTranscribeOptions options)
    {
        using var typed = new Float32Array(samples);
        return await TranscribeAsync(typed, sampleRate, options).ConfigureAwait(false);
    }

    /// <summary>Transcribe transferable PCM, with the times of the sentences (for subtitles) or with another model if <paramref name="options"/> ask for it.</summary>
    /// <param name="samples">Mono PCM in [-1, 1]. Its buffer moves to the worker and is empty afterwards.</param>
    /// <param name="sampleRate">Sample rate of <paramref name="samples"/>.</param>
    /// <param name="options">Language, times and model.</param>
    public async Task<AiTranscription> TranscribeAsync(Float32Array samples, int sampleRate, AiTranscribeOptions options)
    {
        ArgumentNullException.ThrowIfNull(samples);
        var meta = JsonSerializer.Serialize(new { sample_rate = sampleRate, language = options.Language, times = options.Times, model = options.Model }, J);
        // Transfer neuters the buffer; wrap ownership for the call.
        var buffer = samples.Buffer;
        var json = await AskAsync(w => w.Run<IAiWorkerApi, string>(
            s => s.TranscribePcmAsync(buffer, meta)));
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.TryGetProperty("error", out var err))
            throw new Exception(err.GetString() ?? "transcribe failed");

        // ⚠️ Logged HERE, in the window scope, because this is where the page console is. The engine that
        // produced these numbers lives in a shared worker whose console nothing on the page can see - so
        // the split it prints there is invisible to DevTools and to the UI gate. Re-emitting it on this
        // side is what turns it into a number anyone can actually read.
        if (root.TryGetProperty("timing", out var tm) && tm.ValueKind == JsonValueKind.Object)
        {
            double D(string n) => tm.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : 0;
            Console.WriteLine($"[transcribe] {D("graph_runs"):F0} graph runs, executor {D("executor_ms"):F0}ms | "
                + $"readbacks {D("readback_count"):F0} ({D("readback_ms"):F0}ms) | "
                + $"drains {D("drain_count"):F0} ({D("drain_ms"):F0}ms) | "
                + $"residual {D("residual_ms"):F0}ms (dispatch+CPU+alloc) | "
                + $"outside the executor {D("outside_executor_ms"):F0}ms, of which GPU mel "
                + $"{D("mel_ms"):F0}ms (padded to 30s before the STFT) | encoder capture: "
                + (tm.TryGetProperty("encoder_capture", out var ec) ? ec.GetString() ?? "?" : "?"));
            Console.WriteLine($"[transcribe] encoder {D("encoder_ms"):F0}ms | prefill {D("prefill_ms"):F0}ms "
                + $"| COMPILED nodes enc {D("encoder_nodes"):F0} / dec {D("decoder_nodes"):F0} "
                + $"| {D("decode_steps"):F0} decode steps {D("decode_steps_ms"):F0}ms "
                + $"({(D("decode_steps") > 0 ? D("decode_steps_ms") / D("decode_steps") : 0):F0}ms each)");
            double n = Math.Max(1, D("decode_steps"));
            Console.WriteLine($"[transcribe] per decode step: setup {D("decode_setup_ms") / n:F1}ms + "
                + $"graph {D("decode_graph_ms") / n:F1}ms + argmax {D("decode_argmax_ms") / n:F1}ms");
        }

        return new(
            root.TryGetProperty("text", out var t) ? t.GetString() ?? "" : "",
            root.TryGetProperty("model", out var m) ? m.GetString() ?? "" : "",
            root.TryGetProperty("inference_ms", out var im) ? im.GetDouble() : 0)
        {
            Language = root.TryGetProperty("language", out var l) ? l.GetString() : null,
            Sentences = root.TryGetProperty("segments", out var said) && said.ValueKind == JsonValueKind.Array
                ? [.. said.EnumerateArray().Select(s => new AiSpokenSentence(s.GetProperty("start").GetDouble(), s.GetProperty("end").GetDouble(), s.GetProperty("text").GetString() ?? ""))] : [],
        };
    }

    /// <summary>
    /// Make model kinds resident now, so the first request that needs one does not pay for the load.
    /// </summary>
    /// <remarks>
    /// ⚠️ Never throws on a kind that failed to warm - warming is an optimisation and the lazy path still
    /// works. Returns what warmed and what did not, so a caller can SAY so instead of silently waiting.
    /// </remarks>
    /// <param name="kinds">"vad", "speech", "voice", "chat". Empty warms vad, speech and voice.</param>
    public Task<(string[] Warmed, (string Kind, string Error)[] Failed)> WarmAsync(params string[] kinds)
        => WarmAsync(kinds, null);

    /// <summary>
    /// Make model kinds resident now, naming the model for the kinds that need one.
    /// </summary>
    /// <remarks>
    /// ⚠️ "chat" is the only kind that takes a model: the vad, speech and voice engines each own exactly
    /// one model, while the chat engine serves whichever the user picked. Warming the chat model is what
    /// removes the first-token wait from the turn - MEASURED at 22.9 s before it existed.
    /// </remarks>
    /// <param name="kinds">"vad", "speech", "voice", "chat". Empty warms vad, speech and voice.</param>
    /// <param name="model">The chat model to warm; ignored by every other kind.</param>
    public Task<(string[] Warmed, (string Kind, string Error)[] Failed)> WarmAsync(string[] kinds, string? model) => WarmAsync(kinds, model, null);

    /// <summary>
    /// The same, and the chat model reads what the conversations will begin with, so that the first message does not wait for it (<see cref="AiChatEngine.EnsureReadyAsync(string, string?, IReadOnlyList{string}?, bool?, CancellationToken)"/>).
    /// Call it when a model is chosen and for a new chat. A message that comes meanwhile goes first.
    /// </summary>
    /// <param name="kinds">"vad", "speech", "voice", "chat". Empty warms vad, speech and voice.</param>
    /// <param name="model">The chat model to warm; ignored by every other kind.</param>
    /// <param name="system">The system text, exactly as the requests will have it.</param>
    /// <param name="toolsJson">The tools, exactly as the requests will have them.</param>
    /// <param name="think">As in the requests.</param>
    public async Task<(string[] Warmed, (string Kind, string Error)[] Failed)> WarmAsync(
        string[] kinds, string? model, string? system, IReadOnlyList<string>? toolsJson = null, bool? think = null)
    {
        var body = JsonSerializer.Serialize(new { kinds, model, system, think, tools = toolsJson?.Select(t => JsonDocument.Parse(t).RootElement) }, J);
        var json = await RequestJsonAsync("POST", "/api/warm", body);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var warmed = root.TryGetProperty("warmed", out var w) && w.ValueKind == JsonValueKind.Array
            ? w.EnumerateArray().Select(x => x.GetString() ?? "").ToArray()
            : Array.Empty<string>();
        var failed = root.TryGetProperty("failed", out var f) && f.ValueKind == JsonValueKind.Array
            ? f.EnumerateArray()
               .Select(x => (x.GetProperty("kind").GetString() ?? "",
                             x.GetProperty("error").GetString() ?? ""))
               .ToArray()
            : Array.Empty<(string, string)>();
        return (warmed, failed);
    }

    /// <summary>
    /// Feed the endpointer the next slice of a live microphone stream and learn where utterances end.
    /// </summary>
    /// <remarks>
    /// <para>
    /// ⚠️ Returns SPANS - offsets into the caller's own stream - not audio. The caller holds the samples it
    /// sent; handing a whole utterance back across the worker boundary as a JSON number array would put
    /// six figures of numbers on the WASM heap to say what two integers say. Slice your own buffer.
    /// </para>
    /// <para>
    /// ⚠️ Offsets are counted from the first sample after the last <paramref name="reset"/>. Reopening the
    /// microphone without one yields offsets that point past the end of the new recording.
    /// </para>
    /// <para>
    /// ⚠️ Silero's clock advances in whole 512-sample frames, so a span is frame-aligned and can name up to
    /// 511 samples the caller has not appended yet. CLAMP the slice to your buffer length.
    /// </para>
    /// </remarks>
    /// <param name="samples">Mono PCM at 16 kHz continuing the stream. May be empty when only resetting.</param>
    /// <param name="reset">Start a new stream first (clears recurrent state and the sample clock).</param>
    /// <param name="flush">Close out speech still in progress - the microphone is being stopped.</param>
    public async Task<(bool SpeechActive, float Probability, (long Start, int Length)[] Spans,
        double MeanFrameMs)> VadAsync(float[] samples, bool reset = false, bool flush = false)
    {
        using var typed = new Float32Array(samples ?? Array.Empty<float>());
        return await VadAsync(typed, reset, flush).ConfigureAwait(false);
    }

    /// <summary>
    /// VAD over a transferable float32 batch — no JSON number array on the MessagePort.
    /// </summary>
    public async Task<(bool SpeechActive, float Probability, (long Start, int Length)[] Spans,
        double MeanFrameMs)> VadAsync(Float32Array samples, bool reset = false, bool flush = false)
    {
        ArgumentNullException.ThrowIfNull(samples);
        var meta = JsonSerializer.Serialize(new { reset, flush }, J);
        var buffer = samples.Buffer;
        var json = await AskAsync(w => w.Run<IAiWorkerApi, string>(
            s => s.VadPcmAsync(buffer, meta)));
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.TryGetProperty("error", out var err))
            throw new Exception(err.GetString() ?? "vad failed");

        var spans = Array.Empty<(long, int)>();
        if (root.TryGetProperty("spans", out var spansEl) && spansEl.ValueKind == JsonValueKind.Array)
            spans = spansEl.EnumerateArray()
                .Select(s => (s.GetProperty("start").GetInt64(), s.GetProperty("length").GetInt32()))
                .ToArray();

        return (
            root.TryGetProperty("speech_active", out var a) && a.ValueKind == JsonValueKind.True,
            root.TryGetProperty("probability", out var p) ? p.GetSingle() : 0f,
            spans,
            root.TryGetProperty("mean_frame_ms", out var mf) ? mf.GetDouble() : 0);
    }

    /// <summary>
    /// Speak <paramref name="text"/> in the voice of a reference clip. Returns mono PCM.
    /// </summary>
    /// <remarks>
    /// ⚠️ <paramref name="referenceSamples"/> is required - this voice is CLONED, so in a conversation the
    /// reference is the turn the user just spoke and the assistant answers in their own voice. There is no
    /// stock voice to fall back to.
    /// ⚠️ Same first-cut shape as <see cref="TranscribeAsync(float[], int)"/>: PCM crosses as a JSON number array, which
    /// is what works over both transports today and is the wrong shape for audio. A transferred
    /// Float32Array is the follow-up; this signature does not change when it lands.
    /// </remarks>
    /// <summary>
    /// Synthesise speech, with the PCM crossing as a TRANSFERRED buffer instead of a JSON number array.
    /// </summary>
    /// <remarks>
    /// 🔴 THE SHAPE THE OTHER OVERLOAD'S OWN NOTE ASKED FOR. Sending PCM as JSON renders every float as a
    /// decimal string: a five-second reply at 24 kHz is 120,000 floats, about 1.4 MB of text serialised,
    /// posted and parsed - per chunk, on the path whose entire job is to start talking quickly. And the
    /// samples went straight back into a <c>Float32Array</c> to be played, so the audio began in JS and
    /// ended in JS having taken a full lap through the managed heap for nothing.
    /// <para>
    /// <see cref="SpawnDev.SpawnJS.JSObjects.ArrayBuffer"/> is <c>[Transferable]</c>, so the worker hands the buffer over rather
    /// than copying it, and there is no serialisation on either side.
    /// </para>
    /// <para>
    /// Prefer <see cref="SpeakInVoicePcmJsAsync"/> for prepared-voice replies — that path returns a
    /// <see cref="Float32Array"/> straight into <c>AudioPlayback.PlayAsync</c> with no managed lap.
    /// </para>
    /// </remarks>
    public async Task<(float[] Samples, int SampleRate, string Model, double InferenceMs, string SpokenText)>
        SpeakPcmAsync(
        string text, string referenceText, float[] referenceSamples, int referenceSampleRate,
        int? maxSpokenCharacters = null, int? noiseSeed = null, CancellationToken ct = default)
    {
        var body = JsonSerializer.Serialize(new
        {
            text,
            reference_text = referenceText,
            reference_samples = referenceSamples,
            sample_rate = referenceSampleRate,
            max_spoken_characters = maxSpokenCharacters,
            noise_seed = noiseSeed,
        }, J);

        // ⚠️ A List.Add, not `metaJson = m`. Run takes an EXPRESSION TREE, and an expression tree may not
        // contain an assignment - a method call is the way to get a value out of the callback.
        var meta = new List<string>(1);
        var buffer = await AskAsync(w => w.Run<IAiWorkerApi, ArrayBuffer>(
            s => s.SpeakPcmAsync(body, new Action<string>(meta.Add), ct)));
        var metaJson = meta.Count > 0 ? meta[0] : null;

        using var view = new Float32Array(buffer);
        var samples = view.ToArray();
        if (metaJson == null) return (samples, 0, "", 0, "");
        using var doc = JsonDocument.Parse(metaJson);
        var r = doc.RootElement;
        return (samples,
            r.TryGetProperty("sample_rate", out var sr) ? sr.GetInt32() : 0,
            r.TryGetProperty("model", out var md) ? md.GetString() ?? "" : "",
            r.TryGetProperty("inference_ms", out var im) ? im.GetDouble() : 0,
            r.TryGetProperty("spoken_text", out var st) ? st.GetString() ?? "" : "");
    }

    public async Task<(float[] Samples, int SampleRate, string Model, double InferenceMs, string SpokenText)>
        SpeakAsync(
        string text, string referenceText, float[] referenceSamples, int referenceSampleRate,
        int? maxSpokenCharacters = null, int? noiseSeed = null)
    {
        var body = JsonSerializer.Serialize(new
        {
            text,
            reference_text = referenceText,
            reference_samples = referenceSamples,
            sample_rate = referenceSampleRate,
            max_spoken_characters = maxSpokenCharacters,
            noise_seed = noiseSeed,
        }, J);
        var json = await RequestJsonAsync("POST", "/api/speak", body);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.TryGetProperty("error", out var err))
            throw new Exception(err.GetString() ?? "speak failed");
        var arr = root.GetProperty("samples");
        var samples = new float[arr.GetArrayLength()];
        var i = 0;
        foreach (var v in arr.EnumerateArray()) samples[i++] = (float)v.GetDouble();

        // Same reasoning as the transcribe split above: the voice engine runs in a shared worker whose
        // console the page cannot see, so its numbers only become readable by being re-emitted here.
        // The decoder split matters most - a large FIRST step is per-shape setup, a large remainder is the
        // decoder itself, and capture status says whether a recorded plan was replaying at all.
        {
            double DS(string n) => root.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number
                ? v.GetDouble() : 0;
            var cap = root.TryGetProperty("capture_status", out var cs) ? cs.GetString() ?? "" : "";
            if (DS("decoder_ms") > 0)
                Console.WriteLine($"[speak] decoder {DS("decoder_ms"):F0}ms of {DS("inference_ms"):F0}ms "
                    + $"(first Euler step {DS("decoder_first_step_ms"):F0}ms, rest "
                    + $"{DS("decoder_ms") - DS("decoder_first_step_ms"):F0}ms) | capture: {cap}");
        }

        return (
            samples,
            root.TryGetProperty("sample_rate", out var sr) ? sr.GetInt32() : 24000,
            root.TryGetProperty("model", out var m) ? m.GetString() ?? "" : "",
            root.TryGetProperty("inference_ms", out var ms) ? ms.GetDouble() : 0,
            // ⚠️ Falls back to the REQUEST, not to "", so an older worker that does not send this field
            // leaves a caller scoring exactly what it scored before rather than against an empty string.
            root.TryGetProperty("spoken_text", out var st) ? st.GetString() ?? text : text);
    }

    /// <summary>
    /// Streams a chat completion from the worker. Returns the DONE REASON, not the reply - the text
    /// arrives through <paramref name="onDelta"/>.
    /// </summary>
    /// <param name="ct">Cancels the generation IN THE WORKER, not just the local await: the token is
    /// marshalled across the boundary and becomes the request's <c>IAiServerTransport.Aborted</c>.
    /// <para>
    /// Cancelling does NOT throw. The generator stops and returns what it produced, so every delta
    /// already delivered stays valid and this call completes normally.
    /// </para>
    /// <para>
    /// ⚠️ The returned done reason will be <c>"stop"</c>, NOT a distinct cancelled value:
    /// <c>AiStopKind.Cancelled</c> exists and is set, but <c>AiApiRouter.OllamaDone</c> maps everything
    /// except <c>Length</c> to <c>"stop"</c>, because this is the Ollama-compatible surface and inventing
    /// a done reason real Ollama never sends would break drop-in clients. A caller that cancelled already
    /// knows it did - treat your OWN token as the signal, do not try to read cancellation off the wire.
    /// </para></param>
    /// <param name="toolsJson">
    /// Tool definitions the model may call, each a JSON object (as from <see cref="ListToolsAsync"/>).
    /// Null leaves tools off entirely.
    /// </param>
    /// <param name="onUsage">Receives the turn's token counts and the server's timing split (<see cref="AiChatUsage"/>) from the final
    /// frame. Null when the caller does not need them.</param>
    /// <remarks>
    /// Tools passed here are the CALLER's: the model's calls arrive at <paramref name="onToolCall"/> when the message is complete, after its text, and nothing is
    /// executed. The caller runs them and asks again with the results, as an assistant message with the call's &lt;tool_call&gt; markup and a user message with
    /// &lt;tool_response&gt;. The text streams as without tools; the markup is not in it. (Until 1.5.6 a turn with tools came in one piece, and its calls were lost.)
    /// </remarks>
    /// <param name="onToolCall">Receives each tool call the model made.</param>
    /// <param name="longPrompt">What to do with a conversation that is longer than the model can get. Refuse: an <see cref="AiRequestException"/> with <see cref="AiRequestException.TooLong"/>.</param>
    /// <exception cref="AiRequestException">The server refused the chat or failed at it.</exception>
    public async Task<string> ChatStreamAsync(string model, IReadOnlyList<AiChatMessage> messages,
        AiGenerationOptions? options = null, Action<string>? onDelta = null,
        IReadOnlyList<string>? toolsJson = null, CancellationToken ct = default, Action<AiChatUsage>? onUsage = null, bool? think = null, Action<string>? onThinking = null, Action<AiToolCall>? onToolCall = null,
        AiLongPrompt longPrompt = AiLongPrompt.DropOldest)
    {
        options ??= new AiGenerationOptions();
        // The body and the frame reading are AiChatWire's, shared with HiveAiClient.
        var body = JsonSerializer.Serialize(AiChatWire.ChatRequest(model, messages, options, toolsJson, think: think, longPrompt: longPrompt), J);
        var reader = new AiChatStreamReader(onDelta, onUsage, onThinking, onToolCall);
        await SendAsync("POST", "/api/chat", body, ct: ct, onFrame: reader.OnFrame);
        if (reader.Error != null) throw new AiRequestException("/api/chat", reader.ErrorBody, reader.ErrorStatus);
        return reader.DoneReason;
    }

    /// <summary>
    /// While the user still types: reads the chat, so that its question waits for its own words only. Call it when the user goes on with an old chat, and when a picture is attached (again with all of them when another one is): it is looked
    /// at, too. A model that has too little room for the chat gets more now, not with the question. The question itself can be sent at any time: it goes on behind what is being read. Another message goes first and stops this.
    /// </summary>
    /// <param name="model">The model.</param>
    /// <param name="messages">The chat as the question will send it. A picture is in the last message, whose text can be empty. A chat that is opened again: its messages.</param>
    /// <param name="options">As the question will have them.</param>
    /// <param name="toolsJson">As the question will have them: they stand in front of the chat.</param>
    /// <param name="think">As the question will have it.</param>
    /// <param name="ct">Stops it, for example when the picture is taken away again. It does not throw then.</param>
    /// <exception cref="AiRequestException">The model cannot see, or a picture cannot be read.</exception>
    public async Task<AiReadAhead> ReadAheadAsync(string model, IReadOnlyList<AiChatMessage> messages, AiGenerationOptions? options = null, IReadOnlyList<string>? toolsJson = null, bool? think = null, AiLongPrompt longPrompt = AiLongPrompt.DropOldest, CancellationToken ct = default)
    {
        var body = JsonSerializer.Serialize(AiChatWire.ChatRequest(model, messages, options ?? new(), toolsJson, think: think, longPrompt: longPrompt, ahead: true), J);
        string? result = null; int status = 0;
        await SendAsync("POST", "/api/chat", body, ct: ct, onFrame: f => { if (f.T is "json" or "text" or "error") (result, status) = (f.Data, f.Status); });
        if (status is not (>= 200 and < 300)) throw new AiRequestException("/api/chat", result, status);
        return AiChatWire.ReadAhead(result);
    }

    /// <summary>
    /// What the server is busy with right now - downloading weights, loading them, or nothing.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Poll this while a request is outstanding. It is answered by the SAME worker that is doing the work,
    /// which is the point: the download and the GPU upload both <c>await</c>, so the worker's message loop
    /// runs between chunks and a progress call is served while the load is in flight.
    /// </para>
    /// <para>
    /// ⚠️ Returns null rather than throwing when the server cannot answer (older worker, no tracker
    /// configured, a call that raced a teardown). A progress indicator must never be the thing that
    /// breaks a turn, so every caller treats null as "no information" and keeps its existing caption.
    /// </para>
    /// </remarks>
    public async Task<AiProgress?> GetProgressAsync(CancellationToken ct = default)
    {
        try
        {
            AiProgress? result = null;
            await SendAsync("GET", "/ai/progress", null, ct: ct, onFrame: f =>
            {
                if (f.T != "json" || f.Data == null) return;
                try { result = JsonSerializer.Deserialize<AiProgress>(f.Data, J); }
                catch (JsonException) { /* an unreadable snapshot is no information, not a failure */ }
            });
            return result;
        }
        catch (OperationCanceledException) { return null; }
        catch (Exception ex)
        {
            Console.WriteLine($"[progress] unavailable: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Every model the server can serve: what it is for, how big the download is, and whether this
    /// device already has it.
    /// </summary>
    /// <remarks>
    /// 🔴 THIS IS WHAT MAKES A BIG DOWNLOAD OPT-IN. Without it a UI can only offer names, and the first
    /// message on a fresh pick silently pulls gigabytes - the user finds out from their connection, not
    /// from the app. It reports size and purpose only; whether the user has AGREED to a given download is
    /// the host's to remember.
    /// </remarks>
    public async Task<List<AiModelChoice>> GetModelCatalogueAsync(CancellationToken ct = default)
    {
        var found = new List<AiModelChoice>();
        await SendAsync("GET", "/ai/models", null, ct: ct, onFrame: f =>
        {
            if (f.T is not ("json" or "event") || f.Data == null) return;
            try
            {
                using var doc = JsonDocument.Parse(f.Data);
                if (!doc.RootElement.TryGetProperty("models", out var models)
                    || models.ValueKind != JsonValueKind.Array) return;
                foreach (var m in models.EnumerateArray())
                {
                    var name = m.TryGetProperty("name", out var n) ? n.GetString() : null;
                    if (string.IsNullOrEmpty(name)) continue;
                    found.Add(new AiModelChoice(
                        name,
                        m.TryGetProperty("sizeBytes", out var sz) && sz.TryGetInt64(out var bytes) ? bytes : 0,
                        m.TryGetProperty("description", out var d) ? d.GetString() ?? "" : "",
                        m.TryGetProperty("cachedFraction", out var cf) && cf.ValueKind == JsonValueKind.Number
                            ? cf.GetDouble() : null) { CanChat = !m.TryGetProperty("canChat", out var chats) || chats.ValueKind != JsonValueKind.False });
                }
            }
            catch (JsonException)
            {
                // A malformed catalogue means an empty picker, not a broken app - the caller falls back
                // to whatever it already knows.
            }
        });
        return found;
    }

    /// <summary>
    /// Whether models on this device have a newer version where they came from: <paramref name="name"/>, or all of them. A model that nobody can tell anything about is left out. Asks those places, so call it when the user wants to know.
    /// The worker has to allow changes of its models (<see cref="AiApiRouter.AllowModelChanges"/>).
    /// </summary>
    /// <exception cref="AiRequestException">There is no such model here, or the server doesn't let clients change models.</exception>
    public async Task<List<AiModelUpdate>> GetModelUpdatesAsync(string? name = null, CancellationToken ct = default)
    {
        const string path = "/ai/models/updates";
        string? result = null; int status = 0;
        await SendAsync("GET", string.IsNullOrEmpty(name) ? path : $"{path}?name={Uri.EscapeDataString(name)}", null, ct: ct, onFrame: f => { if (f.T is "json" or "text" or "error") (result, status) = (f.Data, f.Status); });
        if (status is not (>= 200 and < 300)) throw new AiRequestException(path, result, status);
        using var doc = JsonDocument.Parse(result!);
        return doc.RootElement.GetProperty("models").Deserialize<List<AiModelUpdate>>(AiModelUpdate.Json)!;
    }

    /// <summary>
    /// For a model with <see cref="AiModelUpdate.CanBeChecked"/>: reads its files once to find out which version is here, and answers as <see cref="GetModelUpdatesAsync"/> does. Several gigabytes take a while; nothing is downloaded.
    /// </summary>
    /// <param name="name">The model.</param>
    /// <param name="progress">How far it is, about four times a second. The model's files come one after another.</param>
    /// <param name="ct">Stops it. The files that were read by then need no second time.</param>
    /// <exception cref="AiRequestException">There is no such model here, the server doesn't let clients change models, or a file could not be read.</exception>
    public async Task<AiModelUpdate?> CheckStoredModelAsync(string name, Action<AiPullProgress>? progress = null, CancellationToken ct = default)
    {
        const string path = "/ai/models/check";
        string? refused = null; int status = 0; AiModelUpdate? update = null; bool done = false;
        await SendAsync("POST", path, JsonSerializer.Serialize(new { name }, J), ct: ct, onFrame: f =>
        {
            if (f.T is "json" or "text" or "error") { (refused, status) = (f.Data, f.Status); return; }
            if (f.T != "event" || f.Data == null) return;
            using var doc = JsonDocument.Parse(f.Data);
            var frame = doc.RootElement;
            if (frame.TryGetProperty("error", out _)) (refused, status) = (f.Data, 500);
            else if (frame.TryGetProperty("completed", out var bytes)) progress?.Invoke(new(frame.GetProperty("digest").GetString() ?? "", bytes.GetInt64(), frame.GetProperty("total").GetInt64()));
            else if (frame.TryGetProperty("model", out var model)) (update, done) = (model.Deserialize<AiModelUpdate>(AiModelUpdate.Json), true);
        });
        ct.ThrowIfCancellationRequested();
        return done ? update : throw new AiRequestException(path, refused, status);
    }

    /// <summary>
    /// Texts as numbers of length 1 that are close together when the texts mean something similar: multiply two of them number by number and add that up. For a model with <see cref="HubModelOption.Embedding"/> in
    /// <see cref="AiWorkerServerOptions.Models"/>, such as <see cref="AiEmbeddingEngine.AllMiniLm"/>. It stays beside the chat model, and never takes the place of that one.
    /// </summary>
    /// <param name="model">Its name. It has to be on this device: nothing is downloaded here.</param>
    /// <param name="texts">Each is read on its own. Of one that is too long, the beginning counts.</param>
    /// <param name="ct">Stops it.</param>
    /// <returns>One for each text, in their order.</returns>
    /// <exception cref="AiRequestException">404: the model is not on this device. <see cref="AiRequestException.NoRoom"/>: there is no room for it beside the chat model. 400: it makes no embeddings.</exception>
    public async Task<IReadOnlyList<float[]>> EmbedAsync(string model, IReadOnlyList<string> texts, CancellationToken ct = default)
    {
        const string path = "/api/embed";
        string? said = null; int status = 0;
        await SendAsync("POST", path, JsonSerializer.Serialize(new { model, input = texts }, J), ct: ct, onFrame: f => { if (f.T is "json" or "text" or "error") (said, status) = (f.Data, f.Status); });
        ct.ThrowIfCancellationRequested();
        if (status is < 200 or >= 300 || said == null) throw new AiRequestException(path, said, status);
        using var doc = JsonDocument.Parse(said);
        return doc.RootElement.GetProperty("embeddings").Deserialize<float[][]>() ?? [];
    }

    /// <summary>
    /// The tools the server offers, each as a JSON definition ready to hand back to
    /// <see cref="ChatStreamAsync"/>.
    /// </summary>
    /// <remarks>
    /// Read over the MCP surface (<c>POST /mcp</c>, <c>tools/list</c>) because that is the enumeration the
    /// server already exposes - there is no separate REST listing, and adding one would be a second thing
    /// to keep in step with the registry.
    /// </remarks>
    public async Task<List<string>> ListToolsAsync(CancellationToken ct = default)
    {
        var body = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 1,
            method = "tools/list",
        }, J);

        var found = new List<string>();
        await SendAsync("POST", "/mcp", body, ct: ct, onFrame: f =>
        {
            if (f.T is not ("json" or "event") || f.Data == null) return;
            try
            {
                using var doc = JsonDocument.Parse(f.Data);
                if (!doc.RootElement.TryGetProperty("result", out var result)
                    || !result.TryGetProperty("tools", out var tools)
                    || tools.ValueKind != JsonValueKind.Array) return;

                foreach (var tool in tools.EnumerateArray())
                {
                    // MCP describes a tool as {name, description, inputSchema}; the chat surface wants the
                    // OpenAI shape {type:"function", function:{name, description, parameters}}. Translated
                    // here so callers never have to know both.
                    var name = tool.TryGetProperty("name", out var n) ? n.GetString() : null;
                    if (string.IsNullOrEmpty(name)) continue;
                    var description = tool.TryGetProperty("description", out var d) ? d.GetString() ?? "" : "";
                    var schema = tool.TryGetProperty("inputSchema", out var sch)
                        ? sch.GetRawText() : "{\"type\":\"object\"}";
                    found.Add($"{{\"type\":\"function\",\"function\":{{\"name\":{JsonSerializer.Serialize(name)},"
                            + $"\"description\":{JsonSerializer.Serialize(description)},\"parameters\":{schema}}}}}");
                }
            }
            catch (JsonException)
            {
                // A malformed frame means no tools this time, not a broken chat - the caller simply runs
                // without them rather than failing a turn the user asked for.
            }
        });
        return found;
    }

    /// <summary>
    /// Prepare ("train") a voice ONCE, so later replies carry only text and a voice id.
    /// </summary>
    /// <remarks>
    /// 🔴 This is what makes cloning affordable. <see cref="SpeakAsync"/> ships the reference PCM as a JSON
    /// number array on EVERY call - a six-figure array for a few seconds at 24 kHz - and the engine then
    /// re-trims it and re-runs the mel to rebuild prompt features that never change for a voice. Preparing
    /// pays that once; <see cref="SpeakInVoiceAsync"/> pays none of it.
    /// ⚠️ <paramref name="referenceText"/> must be the clip's EXACT transcript. Anything in the audio and
    /// missing here bleeds into the start of every line the voice speaks.
    /// </remarks>
    public async Task<(string VoiceId, string DisplayName, int PromptFrames, double ReferenceSeconds)>
        PrepareVoiceAsync(string voiceId, string displayName, string referenceText,
        float[] referenceSamples, int referenceSampleRate)
    {
        var body = JsonSerializer.Serialize(new
        {
            voice_id = voiceId,
            display_name = displayName,
            reference_text = referenceText,
            reference_samples = referenceSamples,
            sample_rate = referenceSampleRate,
        }, J);
        var json = await RequestJsonAsync("POST", "/api/voices", body);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.TryGetProperty("error", out var err))
            throw new InvalidOperationException(err.GetString() ?? "preparing the voice failed");
        return (
            root.TryGetProperty("voice_id", out var idEl) ? idEl.GetString() ?? voiceId : voiceId,
            root.TryGetProperty("display_name", out var dnEl) ? dnEl.GetString() ?? "" : "",
            root.TryGetProperty("prompt_frames", out var pfEl) ? pfEl.GetInt32() : 0,
            root.TryGetProperty("reference_seconds", out var rsEl) ? rsEl.GetDouble() : 0);
    }

    /// <summary>
    /// Prepare a recorded voice from samples that are already in JavaScript: they are moved to the worker, and <paramref name="samples"/> is empty afterwards.
    /// </summary>
    /// <param name="referenceText">What is said in the recording, word for word.</param>
    /// <returns>How many seconds were recorded, and how many of them are speech.</returns>
    public async Task<(double Seconds, double SpeechSeconds)> PrepareVoiceAsync(string voiceId, string displayName, string referenceText, Float32Array samples, int sampleRate, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(samples);
        var meta = JsonSerializer.Serialize(new AiWorkerServer.VoiceToPrepare(voiceId, displayName, referenceText, sampleRate), AiWorkerServer.Voices);
        var buffer = samples.Buffer;
        var json = await AskAsync(w => w.Run<IAiWorkerApi, string>(s => s.PrepareVoicePcmAsync(buffer, meta, ct)));
        var about = JsonSerializer.Deserialize<AiWorkerServer.PreparedAbout>(json, AiWorkerServer.Voices)!;
        return (about.ReferenceSeconds, about.ReferenceSpeechSeconds);
    }

    /// <summary>Forget a recorded voice. False: there was none of that id.</summary>
    public async Task<bool> ForgetVoiceAsync(string voiceId)
    {
        return await AskAsync(w => w.Run<IAiWorkerApi, bool>(s => s.ForgetVoiceAsync(voiceId)));
    }

    /// <summary>The voices already prepared in the worker.</summary>
    public async Task<string[]> GetVoicesAsync()
    {
        var json = await RequestJsonAsync("GET", "/api/voices");
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.TryGetProperty("voices", out var v) && v.ValueKind == JsonValueKind.Array
            ? v.EnumerateArray().Select(e => e.GetString() ?? "").Where(s => s.Length > 0).ToArray()
            : Array.Empty<string>();
    }

    /// <summary>
    /// Speak in a prepared voice, with the PCM crossing as a TRANSFERRED buffer rather than JSON.
    /// Returns a JS <see cref="Float32Array"/> the caller owns and must dispose — no managed
    /// <c>float[]</c> lap before playback.
    /// </summary>
    /// <param name="listenBack">For a recorded voice: the recogniser hears what was said, and a part with the wrong words is said again.</param>
    public async Task<(Float32Array Samples, int SampleRate, string Model, double InferenceMs, string SpokenText)>
        SpeakInVoicePcmJsAsync(string text, string voiceId, int? maxSpokenCharacters = null,
        int? noiseSeed = null, bool listenBack = false, CancellationToken ct = default)
    {
        var body = JsonSerializer.Serialize(new
        {
            text,
            voice_id = voiceId,
            max_spoken_characters = maxSpokenCharacters,
            noise_seed = noiseSeed,
            listen_back = listenBack,
        }, J);

        var meta = new List<string>(1);
        var buffer = await AskAsync(w => w.Run<IAiWorkerApi, ArrayBuffer>(
            s => s.SpeakPcmAsync(body, new Action<string>(meta.Add), ct)));

        var view = new Float32Array(buffer);
        if (meta.Count == 0) return (view, 24000, "", 0, text);
        using var doc = JsonDocument.Parse(meta[0]);
        var r = doc.RootElement;
        return (view,
            r.TryGetProperty("sample_rate", out var sr) ? sr.GetInt32() : 24000,
            r.TryGetProperty("model", out var md) ? md.GetString() ?? "" : "",
            r.TryGetProperty("inference_ms", out var im) ? im.GetDouble() : 0,
            r.TryGetProperty("spoken_text", out var st) ? st.GetString() ?? text : text);
    }

    /// <summary>
    /// Speak in a prepared voice, with the PCM crossing as a TRANSFERRED buffer rather than JSON.
    /// </summary>
    /// <remarks>
    /// This is the one the app speaks through, so it is the one that matters: see
    /// <see cref="SpeakPcmAsync"/> for why the JSON shape was costing a serialise-and-parse of roughly
    /// 1.4 MB of text per five-second chunk.
    /// Prefer <see cref="SpeakInVoicePcmJsAsync"/> in the browser demo — this overload still
    /// <c>ToArray</c>s for callers that need managed PCM (tests, robot speaker without a JS path).
    /// </remarks>
    public async Task<(float[] Samples, int SampleRate, string Model, double InferenceMs, string SpokenText)>
        SpeakInVoicePcmAsync(string text, string voiceId, int? maxSpokenCharacters = null,
        int? noiseSeed = null, CancellationToken ct = default)
    {
        var (js, rate, model, ms, spoken) = await SpeakInVoicePcmJsAsync(
            text, voiceId, maxSpokenCharacters, noiseSeed, ct: ct).ConfigureAwait(false);
        using (js)
        {
            return (js.ToArray(), rate, model, ms, spoken);
        }
    }

    /// <summary>Speak in a voice prepared by <see cref="PrepareVoiceAsync"/>. No reference on the wire.</summary>
    public async Task<(float[] Samples, int SampleRate, string Model, double InferenceMs, string SpokenText)>
        SpeakInVoiceAsync(string text, string voiceId, int? maxSpokenCharacters = null, int? noiseSeed = null)
    {
        var body = JsonSerializer.Serialize(new
        {
            text,
            voice_id = voiceId,
            max_spoken_characters = maxSpokenCharacters,
            noise_seed = noiseSeed,
        }, J);
        var json = await RequestJsonAsync("POST", "/api/speak", body);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.TryGetProperty("error", out var err))
            throw new InvalidOperationException(err.GetString() ?? "speaking failed");
        var samples = root.TryGetProperty("samples", out var sEl) && sEl.ValueKind == JsonValueKind.Array
            ? sEl.EnumerateArray().Select(e => (float)e.GetDouble()).ToArray()
            : Array.Empty<float>();
        return (
            samples,
            root.TryGetProperty("sample_rate", out var srEl) ? srEl.GetInt32() : 24000,
            root.TryGetProperty("model", out var mEl) ? mEl.GetString() ?? "" : "",
            root.TryGetProperty("inference_ms", out var imEl) ? imEl.GetDouble() : 0,
            root.TryGetProperty("spoken_text", out var stEl) ? stEl.GetString() ?? text : text);
    }

}
