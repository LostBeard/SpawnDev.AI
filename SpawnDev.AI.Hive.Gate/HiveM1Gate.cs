using System.Diagnostics;
using System.Text;
using System.Text.Json;
using ILGPU.Runtime;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging;
using Microsoft.Playwright;
using SpawnDev.AI;
using SpawnDev.AI.Hive;
using SpawnDev.AI.Server;
using SpawnDev.ILGPU.ML;
using SpawnDev.RTC.Server.Extensions;
using SpawnDev.SpawnJS.Cryptography;
using SpawnDev.Swarm.Handshake;
using SpawnDev.Swarm.Identity;
using SpawnDev.Swarm.Registry;
using SpawnDev.Swarm.Transport;

/// <summary>
/// `hive-m1-test [model] [cuda|opencl|cpu] [--no-model] [--unassigned model] [--headed] [--port n]`: the SpawnDev.Hive M1 gate, two processes.
/// <list type="bullet">
/// <item>THIS process is the DESKTOP hive host: a ModelRegistry in Managed mode behind the real AiApiRouter, the model (default
/// smollm2:360m-instruct-q8_0, from the local Ollama cache) assigned and loaded by the LoadAsync directive, served to every hive session through
/// HiveSwarmBinding.Serve over SwarmConnector.</item>
/// <item>The BROWSER is the SpawnDev.AI demo, PUBLISHED with -p:SpawnDevAIHive=true (the hive client tests, Tests/Hive/HiveM1Tests.cs), in INSTALLED
/// Chrome driven by Playwright: a hive client over real SpawnDev.RTC (Chrome's WebRTC to the desktop's SIPSorcery fork).</item>
/// <item>One loopback Kestrel serves the published demo, the WebTorrent-protocol tracker (SpawnDev.RTC.Server, <c>UseRtcSignaling("/announce")</c>,
/// as SpawnDev.Swarm's PlaywrightMultiTest mounts it) and the gate's control endpoints under <c>/hive-gate/</c>.</item>
/// <item>The hive: a software Ed25519 owner key generated here; the tab generates its own device key and POSTs only the public half to
/// <c>/hive-gate/enroll</c>; the owner signs registry seq 1 with the host's and the tab's keys as Workers, both sides verify it against the pinned
/// root, and the host's SwarmConnector joins the room derived from the hive id.</item>
/// </list>
/// `--no-model` loads nothing and runs on the CPU accelerator (no GPU): the handshake, the not-enrolled red-check, /v1/models and /api/version
/// against the direct router, the 409 for an unassigned model, and the host closing an idle session. The model tests are the page's Heavy ones.
/// </summary>
/// <remarks>
/// 🔴 Run it as `dotnet run -c Release`: Windows Firewall keys its inbound rules by program PATH, and SIPSorcery binds UDP on all interfaces. The Release
/// exe already has rules (Query User, BLOCK on Private and Public, from an earlier first-run prompt), so it raises no prompt; a Debug build is a new
/// path and would. Whether to allow it is TJ's decision, not this gate's.
/// </remarks>
internal static class HiveM1Gate
{
    private static readonly JsonSerializerOptions J = new(JsonSerializerDefaults.Web);

    public static async Task<int> RunAsync(string[] args)
    {
        var positional = new List<string>();
        bool noModel = false, headed = false;
        string unassigned = "qwen3:1.7b-q8_0";
        int port = 5301;
        for (int i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--no-model": noModel = true; break;
                case "--headed": headed = true; break;
                case "--unassigned": unassigned = args[++i]; break;
                case "--port": port = int.Parse(args[++i]); break;
                default: positional.Add(args[i]); break;
            }
        }
        string? model = noModel ? null : positional.Count > 0 ? positional[0] : "smollm2:360m-instruct-q8_0";
        string which = noModel ? "cpu" : positional.Count > 1 ? positional[1] : "cuda";
        int failures = 0;
        void Check(bool ok, string what) { Console.WriteLine($"TEST: gate: {what.Replace('|', '/')}|{(ok ? "PASS" : "FAIL")}"); if (!ok) failures++; }
        var clock = Stopwatch.StartNew();

        // ---- the browser half: the demo, published with the hive tests
        string? wwwroot = await PublishDemoAsync();
        if (wwwroot == null) { Console.WriteLine("RESULTS: Failed: 1 (the demo did not publish)"); return 1; }

        // ---- the desktop host
        using var context = MLContext.Create().ToContext();
        using var acc = which switch
        {
            "opencl" => context.Devices.First(d => d.AcceleratorType == AcceleratorType.OpenCL).CreateAccelerator(context),
            "cpu" => MLContext.CreateCpuAccelerator(context),
            _ => context.Devices.First(d => d.AcceleratorType == AcceleratorType.Cuda).CreateAccelerator(context),
        };
        Console.WriteLine($"desktop host: {acc.Name} ({acc.AcceleratorType}), model {model ?? "(none: --no-model)"}");
        await using var residency = new ModelResidency(acc) { Log = Console.WriteLine };
        await using var registry = new ModelRegistry(new OllamaCacheModelProvider(new OllamaModelStore()), acc, 8192, residency);
        await registry.SetModeAsync(ResidencyMode.Managed);
        var router = new AiApiRouter(new AiChatEngine(registry));
        // The 409 test needs a model the provider KNOWS (an unknown name passes the residency check and is the route's 404).
        Check(await registry.Provider.ResolveAsync(unassigned) != null, $"the unassigned model {unassigned} is in the local Ollama cache (so its refusal is the residency's 409)");
        string? assignedId = null;
        if (model != null)
        {
            _ = await registry.Provider.ResolveAsync(model) ?? throw new FileNotFoundException($"{model} is not in the Ollama cache");
            var stages = new List<string>();
            var loadClock = Stopwatch.StartNew();
            assignedId = await registry.LoadAsync(new ModelRef(model), new SyncProgress(p => stages.Add(p.Stage)));
            var st = registry.GetState();
            Console.WriteLine($"  LoadAsync({model}) -> {assignedId} in {loadClock.Elapsed.TotalSeconds:F1} s (stages {string.Join(" > ", stages.Distinct())})");
            Check(st.Mode == ResidencyMode.Managed && st.Assigned.Count == 1 && st.Assigned[0].Id == assignedId && st.Resident.Any(r => r.Id == assignedId)
                && stages.LastOrDefault() == "ready", $"the LoadAsync directive assigned and loaded {model} on the Managed host");
        }
        else Check(registry.GetState() is { Mode: ResidencyMode.Managed, Assigned.Count: 0, Resident.Count: 0 }, "--no-model: the host is Managed with nothing assigned or resident");

        var crypto = new DotNetCrypto();
        string trackerUrl = $"ws://localhost:{port}/announce";
        var host = await M1Host.CreateAsync(crypto, registry, router, trackerUrl);

        // ---- one loopback Kestrel: tracker, control endpoints, the published demo
        var app = BuildServer(wwwroot, port, host, router, model, unassigned);
        await app.StartAsync();
        string url = $"http://localhost:{port}/";
        Console.WriteLine($"serving {url} (tracker {trackerUrl})");

        int browserFailed;
        try
        {
            browserFailed = await RunBrowserAsync($"{url}?tests=1&filter=HiveM1Tests{(model != null ? "&heavy=1" : "")}", headed,
                model != null ? TimeSpan.FromMinutes(20) : TimeSpan.FromMinutes(6));

            // ---- the host's side after the page
            bool allClosed = await WaitUntilAsync(() => host.Sessions().All(s => s.Session.Closed.IsCompleted), TimeSpan.FromSeconds(10));
            var sessions = host.Sessions();
            Console.WriteLine($"  host sessions: {sessions.Count} ({string.Join(", ", sessions.Select(s => s.Session.Closed.IsCompleted ? s.Session.Closed.Result.ToString() : "open"))}); "
                + $"handshake failures: {string.Join(", ", host.Failures().Select(f => f.Failure))}");
            Check(sessions.Count > 0 && host.Enrolled, "the tab enrolled and the host served it hive sessions");
            Check(sessions.All(s => s.Binding.ProtocolError == null), $"no hive session on the host reported a protocol error ({string.Join("; ", sessions.Select(s => s.Binding.ProtocolError).Where(e => e != null))})");
            Check(allClosed, "every hive session on the host is closed when the page is done");
            Check(registry.GetState().Active == 0, "the host's decode gate is free at the end");
            if (assignedId != null)
                Check(registry.GetState().Assigned.Select(a => a.Id).SequenceEqual(new[] { assignedId }) && registry.GetState().Resident.Any(r => r.Id == assignedId),
                    $"the host still holds exactly its assignment ({assignedId}) after the page's requests");
        }
        finally
        {
            await host.DisposeAsync();
            await app.StopAsync();
            await app.DisposeAsync();
        }

        int total = failures + browserFailed;
        Console.WriteLine($"RESULTS: Failed: {total} (gate {failures}, browser {browserFailed}) in {clock.Elapsed.TotalSeconds:F0} s");
        return total;
    }

    // ---------------------------------------------------------------------------------------------------- the server

    private static WebApplication BuildServer(string wwwroot, int port, M1Host host, AiApiRouter router, string? model, string unassigned)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { WebRootPath = wwwroot });
        builder.Logging.ClearProviders();
        // Loopback only (IPv4 and IPv6): nothing outside this machine reaches the tracker or the control endpoints.
        builder.WebHost.ConfigureKestrel(o => o.ListenLocalhost(port));
        var app = builder.Build();

        // The WebTorrent-protocol tracker both peers signal through (SpawnDev.RTC.Server), exactly as Swarm's PlaywrightMultiTest mounts it.
        app.UseWebSockets();
        app.UseRtcSignaling("/announce");

        // The TestRunner's headers: COOP/COEP for SharedArrayBuffer (the demo's worker transport), and no-store so a cached boot from an earlier
        // publish can never run the old assemblies.
        app.Use(async (ctx, next) =>
        {
            ctx.Response.Headers["Cross-Origin-Opener-Policy"] = "same-origin";
            ctx.Response.Headers["Cross-Origin-Embedder-Policy"] = "require-corp";
            ctx.Response.Headers["Cross-Origin-Resource-Policy"] = "cross-origin";
            ctx.Response.Headers["Cache-Control"] = "no-store";
            await next();
        });

        app.MapGet("/hive-gate/info", () => Results.Json(new
        {
            trackerUrl = host.TrackerUrl,
            hostDevicePublicKey = Convert.ToBase64String(host.HostPublicKey),
            model,
            unassignedModel = unassigned,
        }, J));
        app.MapPost("/hive-gate/enroll", async (HttpRequest req) =>
        {
            var body = await JsonDocument.ParseAsync(req.Body);
            var pub = Convert.FromBase64String(body.RootElement.GetProperty("devicePublicKey").GetString() ?? "");
            var (ok, error, e) = await host.EnrollAsync(pub);
            return ok ? Results.Json(e, J) : Results.Json(new { error }, J, statusCode: 409);
        });
        app.MapGet("/hive-gate/state", () => Results.Json(host.State(), J));
        app.MapPost("/hive-gate/close-sessions", () => Results.Json(new { closed = host.CloseSessions() }, J));
        // The same request made directly against the desktop router (the worker path: AiWorkerServer.FrameTransport), or the last request of a path
        // replayed with the exact body the host received over the hive.
        app.MapPost("/hive-gate/direct", async (HttpRequest req) =>
        {
            var root = (await JsonDocument.ParseAsync(req.Body)).RootElement;
            string method, path;
            string? body;
            if (root.TryGetProperty("replayLast", out var rp))
            {
                path = rp.GetString() ?? "";
                if (host.LastRequest(path) is not { } last) return Results.Json(new { error = $"the host received no {path} request" }, J, statusCode: 404);
                method = last.Method;
                body = last.Body.IsEmpty ? null : Encoding.UTF8.GetString(last.Body.Span);
            }
            else
            {
                method = root.GetProperty("method").GetString() ?? "GET";
                path = root.GetProperty("path").GetString() ?? "/";
                body = root.TryGetProperty("body", out var b) && b.ValueKind == JsonValueKind.String ? b.GetString() : null;
            }
            var frames = await HiveSwarmChecks.DirectAsync(router, method, path, body);
            return Results.Json(new { frames = frames.Select(f => f.ToJson()) }, J);
        });

        // The published demo; a SPA route falls back to the document.
        var files = new PhysicalFileProvider(wwwroot);
        app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = files });
        app.UseStaticFiles(new StaticFileOptions
        {
            FileProvider = files,
            ServeUnknownFileTypes = true,
            DefaultContentType = "application/octet-stream",
            ContentTypeProvider = new FileExtensionContentTypeProvider(),
        });
        app.MapFallbackToFile("index.html", new StaticFileOptions { FileProvider = files });
        return app;
    }

    // ---------------------------------------------------------------------------------------------------- publish + browser

    /// <summary>Publish SpawnDev.AI.Demo with the hive tests, into its own obj-hive/ and bin-hive/ so the normal build's restore never sees Swarm or RTC.</summary>
    internal static async Task<string?> PublishDemoAsync(string folder = "m1-publish")
    {
        var root = AppContext.BaseDirectory;
        while (!string.IsNullOrEmpty(root) && Directory.GetFiles(root, "*.slnx").Length == 0) root = Path.GetDirectoryName(root) ?? "";
        var demo = Path.Combine(root, "SpawnDev.AI.Demo", "SpawnDev.AI.Demo.csproj");
        if (!File.Exists(demo)) { Console.WriteLine($"SpawnDev.AI.Demo.csproj not found (looked in {demo})"); return null; }
        // Inside the repo's gitignored bin-hive/ (next to the source, so on the source drive), not %TEMP%: on Yoda %TEMP% is C:,
        // which is nearly full, and this publish is rewritten on every run (TJ: no caching on C:).
        var outDir = Path.Combine(root, "bin-hive", folder);
        // Clean first (the TestRunner's reason): a republish into the same folder keeps every earlier fingerprinted assembly.
        try { if (Directory.Exists(outDir)) Directory.Delete(outDir, recursive: true); }
        catch (Exception ex) { Console.WriteLine($"  (could not clean {outDir}: {ex.Message})"); }
        Console.WriteLine($"publishing SpawnDev.AI.Demo -p:SpawnDevAIHive=true -> {outDir} ...");
        var psi = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in new[] { "publish", demo, "-c", "Release", "-o", outDir, "--nologo",
            // Directory.Build.props gives this build its own obj-hive/ and bin-hive/ roots.
            "-p:SpawnDevAIHive=true",
            "-p:PublishTrimmed=false", "-p:RunAOTCompilation=false" })
            psi.ArgumentList.Add(a);
        using var pub = Process.Start(psi)!;
        var so = pub.StandardOutput.ReadToEndAsync();
        var se = pub.StandardError.ReadToEndAsync();
        await pub.WaitForExitAsync();
        if (pub.ExitCode != 0)
        {
            string o = await so;
            Console.WriteLine($"publish FAILED ({pub.ExitCode}):\n{(o.Length > 6000 ? o[^6000..] : o)}\n{await se}");
            return null;
        }
        var wwwroot = Path.Combine(outDir, "wwwroot");
        if (!File.Exists(Path.Combine(wwwroot, "index.html"))) { Console.WriteLine($"publish produced no wwwroot/index.html under {outDir}"); return null; }
        if (!Directory.EnumerateFiles(Path.Combine(wwwroot, "_framework"), "SpawnDev.AI.Hive*").Any())
        {
            Console.WriteLine("publish has no SpawnDev.AI.Hive assembly: the hive property did not reach the build");
            return null;
        }
        return wwwroot;
    }

    /// <summary>Drives the page in installed Chrome; streams its START/TEST/RESULTS lines; returns the page's failed count (1+ when it never finished).</summary>
    private static async Task<int> RunBrowserAsync(string url, bool headed, TimeSpan budget)
    {
        using var playwright = await Playwright.CreateAsync();
        // Installed Chrome (the TestRunner's rule), a throwaway profile (nothing here needs OPFS), and the three no-throttle switches: a covered or
        // headless page is otherwise paced by Chrome's timer throttling, which reads as a slow hive.
        await using var browser = await playwright.Chromium.LaunchAsync(new()
        {
            Headless = !headed,
            Channel = "chrome",
            Args = new[] { "--disable-background-timer-throttling", "--disable-renderer-backgrounding", "--disable-backgrounding-occluded-windows" },
        });
        await using var ctx = await browser.NewContextAsync();
        var page = await ctx.NewPageAsync();
        var finished = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        int failed = 0, reported = 0;
        var clock = Stopwatch.StartNew();
        string Stamp() => $"{(int)clock.Elapsed.TotalMinutes:D2}:{clock.Elapsed.Seconds:D2}";
        page.Console += (_, msg) =>
        {
            var text = msg.Text;
            if (text.StartsWith("TEST: "))
            {
                var parts = text[6..].Split('|', 4);
                reported++;
                if (parts.Length > 1 && parts[1] == "FAIL") failed++;
                Console.WriteLine($"TEST: browser: {text[6..]}");
            }
            else if (text.StartsWith("START: ")) Console.WriteLine($"  [{Stamp()}] ---> {text[7..]}");
            else if (text.StartsWith("RESULTS: ")) finished.TrySetResult(text[9..]);
            else if (text.StartsWith("READY: ") || text.StartsWith("[HiveM1]") || msg.Type == "error") Console.WriteLine($"  [{Stamp()}] {text}");
        };
        page.PageError += (_, err) => Console.WriteLine($"  [pageerror] {err}");
        Console.WriteLine($"running {url}");
        await page.GotoAsync(url, new() { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 60_000 });
        var done = await Task.WhenAny(finished.Task, Task.Delay(budget));
        if (done != finished.Task)
        {
            Console.WriteLine($"TIMED OUT after {budget.TotalMinutes:F0} min: the page never reported RESULTS ({reported} test(s) reported)");
            return Math.Max(1, failed);
        }
        Console.WriteLine($"  page: {finished.Task.Result}");
        // A page that ran nothing passed nothing.
        return reported == 0 ? 1 : failed;
    }

    private static async Task<bool> WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var c = Stopwatch.StartNew();
        while (!condition())
        {
            if (c.Elapsed > timeout) return false;
            await Task.Delay(50);
        }
        return true;
    }

    private sealed class SyncProgress(Action<AiLoadProgress> report) : IProgress<AiLoadProgress>
    {
        public void Report(AiLoadProgress value) => report(value);
    }
}

/// <summary>
/// The desktop host's hive side: the owner key, the hive id, the host's device key, the enrollment of the one tab, the host's SwarmConnector, and a record
/// of every session, handshake failure, request and served request for the control endpoints.
/// </summary>
internal sealed class M1Host : IAsyncDisposable
{
    internal sealed record SessionRec(string Peer, SwarmSession Session, HiveSwarmBinding Binding);
    internal sealed record FailureRec(string Failure, string Detail, long AtMs);

    private readonly IPortableCrypto _crypto;
    private readonly ModelRegistry _registry;
    private readonly AiApiRouter _router;
    private readonly SwarmKey _root, _hostKey;
    private readonly byte[] _hiveId;
    private readonly SemaphoreSlim _enrollGate = new(1, 1);
    private readonly object _lock = new();
    private readonly List<SessionRec> _sessions = new();
    private readonly List<FailureRec> _failures = new();
    private readonly List<HiveAiServed> _served = new();
    private readonly Dictionary<string, HiveAiRequest> _lastByPath = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private SwarmConnector? _connector;
    private byte[]? _enrolled;
    private object? _enrollment;

    private M1Host(IPortableCrypto crypto, ModelRegistry registry, AiApiRouter router, SwarmKey root, byte[] hiveId, SwarmKey hostKey, string trackerUrl)
    {
        _crypto = crypto; _registry = registry; _router = router; _root = root; _hiveId = hiveId; _hostKey = hostKey; TrackerUrl = trackerUrl;
    }

    public static async Task<M1Host> CreateAsync(IPortableCrypto crypto, ModelRegistry registry, AiApiRouter router, string trackerUrl)
    {
        // The test hive's owner: a software Ed25519 key that exists only in this process.
        var root = await SwarmKey.GenerateAsync(crypto);
        var hiveId = await SwarmKey.HiveIdAsync(crypto, root.PublicKey);
        var hostKey = await SwarmKey.GenerateAsync(crypto);
        return new M1Host(crypto, registry, router, root, hiveId, hostKey, trackerUrl);
    }

    public string TrackerUrl { get; }
    public byte[] HostPublicKey => _hostKey.PublicKey;
    public bool Enrolled => _enrolled != null;

    /// <summary>
    /// Enroll the tab's device key: the owner signs registry seq 1 with the host's and the tab's keys as Workers; the host verifies it against the pinned
    /// root and joins the hive's tracker room. One tab per run: a second, different key is refused (the not-enrolled red-check relies on it).
    /// </summary>
    public async Task<(bool Ok, string? Error, object? Enrollment)> EnrollAsync(byte[] devicePublicKey)
    {
        await _enrollGate.WaitAsync();
        try
        {
            if (devicePublicKey is not { Length: 32 }) return (false, "a device public key is 32 bytes", null);
            if (_enrolled != null)
                return _enrolled.AsSpan().SequenceEqual(devicePublicKey) ? (true, null, _enrollment) : (false, "this gate enrolls one browser device per run", null);
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var reg = await SwarmRegistry.CreateSignedAsync(_root, _hiveId, 1,
                new[] { new SwarmMember(_hostKey.PublicKey, SwarmRole.Worker, 10, "desktop host", now), new SwarmMember(devicePublicKey, SwarmRole.Worker, 10, "browser tab", now) },
                new[] { new SwarmOwner(_root.PublicKey, "gate owner", now) }, Array.Empty<SwarmRevocation>());
            var verifier = new RegistryVerifier(_crypto, _hiveId, _root.PublicKey);
            var d = await verifier.AcceptAsync(reg.ToWire());
            if (d != RegistryDecision.Accepted) return (false, $"the host rejected its own registry: {d}", null);
            var connector = new SwarmConnector(_crypto, _hostKey, verifier, TrackerUrl) { OnSession = OnSession };
            connector.OnHandshakeFailed += r =>
            {
                Console.WriteLine($"  host: handshake failed: {r.Failure} ({r.Detail})");
                lock (_lock) _failures.Add(new FailureRec(r.Failure.ToString(), r.Detail, _clock.ElapsedMilliseconds));
            };
            await connector.StartAsync();
            _connector = connector;
            _enrolled = devicePublicKey;
            _enrollment = new
            {
                hiveId = Convert.ToBase64String(_hiveId),
                root = Convert.ToBase64String(_root.PublicKey),
                registry = Convert.ToBase64String(reg.ToWire()),
            };
            Console.WriteLine($"  host: enrolled the tab's device {Convert.ToBase64String(devicePublicKey)[..12]}...; joined the hive's tracker room");
            return (true, null, _enrollment);
        }
        finally { _enrollGate.Release(); }
    }

    private Task OnSession(SwarmSession s)
    {
        var binding = HiveSwarmBinding.Serve(s, _router);
        binding.Host!.Served += r => { lock (_lock) _served.Add(r); };
        binding.RequestReceived += r => { lock (_lock) _lastByPath[r.Path] = r; };
        string peer = Convert.ToBase64String(s.PeerDevicePublicKey);
        lock (_lock) _sessions.Add(new SessionRec(peer, s, binding));
        _ = s.Closed.ContinueWith(t => Console.WriteLine($"  host: session with {peer[..12]}... closed: {t.Result} {s.CloseDetail}"), TaskScheduler.Default);
        s.Start();
        Console.WriteLine($"  host: session with {peer[..12]}... (authenticated)");
        return Task.CompletedTask;
    }

    public List<SessionRec> Sessions() { lock (_lock) return _sessions.ToList(); }
    public List<FailureRec> Failures() { lock (_lock) return _failures.ToList(); }
    public HiveAiRequest? LastRequest(string path) { lock (_lock) return _lastByPath.TryGetValue(path, out var r) ? r : null; }

    /// <summary>The host closes every open hive session (each sends Swarm's goodbye; the binding closes its server host, which aborts what it serves).</summary>
    public int CloseSessions()
    {
        int n = 0;
        foreach (var s in Sessions())
            if (!s.Session.Closed.IsCompleted) { s.Session.Close(); n++; }
        Console.WriteLine($"  host: closed {n} hive session(s)");
        return n;
    }

    public object State()
    {
        var st = _registry.GetState();
        List<SessionRec> sessions; List<FailureRec> failures; List<HiveAiServed> served;
        lock (_lock) { sessions = _sessions.ToList(); failures = _failures.ToList(); served = _served.ToList(); }
        return new
        {
            sessions = sessions.Select(s => new
            {
                peer = s.Peer,
                open = !s.Session.Closed.IsCompleted,
                closeReason = s.Session.Closed.IsCompleted ? s.Session.Closed.Result.ToString() : null,
                closeDetail = s.Session.CloseDetail,
                protocolError = s.Binding.ProtocolError,
            }),
            handshakeFailures = failures.Select(f => new { failure = f.Failure, detail = f.Detail, atMs = f.AtMs }),
            mode = st.Mode.ToString(),
            assigned = st.Assigned.Select(a => a.Id),
            resident = st.Resident.Select(r => r.Id),
            active = st.Active,
            loadGeneration = _registry.LoadGeneration,
            served = served.Select(r => new
            {
                requestId = r.RequestId,
                method = r.Method,
                path = r.Path,
                framesSent = r.FramesSent,
                cancelled = r.Cancelled,
                channelClosed = r.ChannelClosed,
                sendFailure = r.SendFailure?.Message,
            }),
        };
    }

    public async ValueTask DisposeAsync()
    {
        CloseSessions();
        if (_connector != null) await _connector.DisposeAsync();
    }
}
