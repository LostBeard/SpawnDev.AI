using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using ILGPU;
using ILGPU.Runtime;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using SpawnDev.AI;
using SpawnDev.AI.Hive;
using SpawnDev.AI.Server;
using SpawnDev.ILGPU.ML;
using SpawnDev.RTC.Server.Extensions;
using SpawnDev.SpawnJS.Cryptography;
using SpawnDev.Swarm.Identity;
using SpawnDev.Swarm.Registry;
using SpawnDev.Swarm.Transport;

/// <summary>
/// HiveChatRouter's failover (SpawnDev.Hive PLAN-Hive.md, Router: "If a peer drops mid-stream, the router fails the request over to another peer, resending
/// the prompt and any partial output the skill can resume from").
/// <para>
/// `hive-failover-test [model] [cuda|opencl|cpu] [--unassigned m] [--port n] [--no-process]`: THREE parties over real SpawnDev.RTC: two serving desktop peers
/// (each a Managed ModelRegistry on its own accelerator with the model, default smollm2:360m-instruct-q8_0, loaded by the LoadAsync directive, served by
/// HiveSwarmBinding.Serve) and one client whose HiveChatRouter holds a HiveAiClient per peer. In this process:
/// (a) a non-streamed chat is served by A; with A crashed before the next request it is served by B, with the direct router call's greedy text;
/// (b) a streamed /api/chat with A crashed mid-stream fails over to B, which resumes the delivered text: the caller's assembled text is the direct greedy
/// output (red-check: Failover off, the call fails with HiveChannelClosedException);
/// (c) A closing its session cleanly (Swarm's goodbye, RemoteClosed) mid-stream also fails over;
/// (d) no peer left: HiveNoPeerException, not a hang (both sessions closed; both peers 409 for a model neither holds);
/// (e) cancel during failover: OperationCanceledException, nothing resent, both decode gates free, B serves the next request.
/// 🔴 In ONE process a "crash" is A's RTCPeerConnection closing, and since RTC 2.5.0 Close sends an SCTP ABORT first: the client sees ConnectionLost in about
/// 1.3 s. That is the ABORT PATH (a peer that shuts down), not a crash, and its timings are labelled so. The TRUE crash is (f), unless --no-process:
/// (f) peer A runs in its OWN process (this exe, `hive-failover-peer`, enrolled through a loopback tracker this process hosts), serves a streamed chat, and is
/// KILLED by PID mid-stream (no goodbye, no ABORT: the OS just closes its sockets). The client must see PeerUnresponsive (Swarm's heartbeat) or ConnectionLost,
/// fail over to B in this process, and assemble the direct greedy text; the detection and failover times are printed.
/// </para>
/// <para>
/// `hive-failover-unit`: the router's logic with no model (CPU, nothing loads): real Swarm sessions over real RTC, the peers answered by hand through a real
/// HiveAiServerTransport (the router, the client and Swarm are the system under test, not a model): the 409 pick, the non-streamed resend (same body bytes),
/// the streamed splice (the resume body B receives, the caller's ONE stream), a refusal error event mid-stream, Failover off (red-check), a clean close, no peer
/// left, cancel during failover.
/// </para>
/// Run with -c Release (Windows Firewall rules are per exe path; the (f) peer process is this same exe).
/// </summary>
internal static class HiveFailoverChecks
{
    private static readonly JsonSerializerOptions J = new(JsonSerializerDefaults.Web);

    // ======================================================================================================== model-backed gate

    public static async Task<int> RunAsync(string[] args)
    {
        var positional = new List<string>();
        string unassigned = "qwen3:1.7b-q8_0";
        int port = 5302;
        bool process = true;
        for (int i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--unassigned": unassigned = args[++i]; break;
                case "--port": port = int.Parse(args[++i]); break;
                case "--no-process": process = false; break;
                default: positional.Add(args[i]); break;
            }
        }
        string model = positional.Count > 0 ? positional[0] : "smollm2:360m-instruct-q8_0";
        string which = positional.Count > 1 ? positional[1] : "cuda";
        int failures = 0;
        void Check(bool ok, string what) { Console.WriteLine($"TEST: {what.Replace('|', '/')}|{(ok ? "PASS" : "FAIL")}"); if (!ok) failures++; }
        var clock = Stopwatch.StartNew();

        using var context = MLContext.Create().ToContext();
        // Each peer on its OWN accelerator, as separate machines would be: nothing shared but the device.
        await using var peerA = await ServingPeer.CreateAsync("A", context, which, model);
        await using var peerB = await ServingPeer.CreateAsync("B", context, which, model);
        Check(peerA.Loaded && peerB.Loaded, $"both serving peers are Managed and hold {model}, loaded by the LoadAsync directive (A {peerA.LoadSeconds:F1} s, B {peerB.LoadSeconds:F1} s)");
        Check(await peerB.Registry.Provider.ResolveAsync(unassigned) != null, $"the unassigned model {unassigned} is in the local Ollama cache (so each peer's refusal is the residency's 409)");
        var crypto = new DotNetCrypto();

        var rainbow = new[] { new AiChatMessage("system", "Answer in one short sentence."), new AiChatMessage("user", "Name three colors of the rainbow.") };
        var count = new[] { new AiChatMessage("user", "Count from 1 to 300, separated by commas.") };
        var countOptions = new AiGenerationOptions { Strategy = "greedy", Temperature = 0, MaxOutputTokens = 96 };
        const int crashAfter = 12;

        // ---- (a) non-streamed: A serves it; A crashed before the next request, B serves it with the same greedy text
        {
            using var la = await Link.ConnectAsync(crypto, peerA.Router);
            using var lb = await Link.ConnectAsync(crypto, peerB.Router);
            var router = new HiveChatRouter();
            router.Add("A", la.Client); router.Add("B", lb.Client);
            var failovers = new ConcurrentQueue<HiveFailover>();
            router.FailingOver += failovers.Enqueue;
            string body = Json(new { model, messages = rainbow.Select(m => new { role = m.Role, content = m.Content }), stream = false, options = new { temperature = 0, num_predict = 48 } });
            string direct = ApiChatContent((await HiveSwarmChecks.DirectAsync(peerB.Router, "POST", "/api/chat", body))[0].Data);
            var r1 = await router.SendAsync("POST", "/api/chat", body).WaitAsync(TimeSpan.FromMinutes(3));
            Console.WriteLine($"  (a) direct: \"{direct}\"; via the router: \"{ApiChatContent(r1.Body)}\"");
            Check(r1.Status == 200 && direct.Length > 0 && ApiChatContent(r1.Body) == direct && la.Requests.Count == 1 && lb.Requests.IsEmpty && failovers.IsEmpty,
                "(a) a non-streamed /api/chat through the router is served by A (the first peer) with the direct router call's greedy text");

            var crashed = Stopwatch.StartNew();
            la.CrashServer();
            var r2 = await router.SendAsync("POST", "/api/chat", body).WaitAsync(TimeSpan.FromMinutes(3));
            crashed.Stop();
            var fo = failovers.FirstOrDefault();
            Console.WriteLine($"  (a) A crashed (ABORT path) before the request: failover after {fo?.Reason}; B answered {crashed.Elapsed.TotalMilliseconds:F0} ms after the crash");
            // A either got the request and its session then closed under it (the failover), or its close was already detected and it was skipped.
            // When the router sent to A, whether A's server recorded the request before the crash is a race (seen 2026-11-29: sent, failed over,
            // A's count still 1): what matters is that B received it exactly once, byte for byte, and answered with the same text.
            bool viaA = la.Requests.Count is 1 or 2 && fo is { From.Name: "A" };
            bool skippedA = la.Requests.Count == 1 && fo == null && la.Client.IsClosed;
            Console.WriteLine($"  (a) {(viaA ? (la.Requests.Count == 2 ? "A got the request, then its session closed: failed over" : "sent to A, which closed before recording it: failed over") : skippedA ? "A's close was detected first: skipped" : "neither")}");
            Check(r2.Status == 200 && ApiChatContent(r2.Body) == direct && (viaA || skippedA) && lb.Requests.Count == 1
                && lb.Requests.Single().Body.Span.SequenceEqual(Encoding.UTF8.GetBytes(body)),
                "(a) with A crashed before the request, the router resends the same body to B, and B gives the same greedy text");
        }

        // ---- (b) streamed, A crashed mid-stream (ABORT path): B resumes; the assembled text is the direct greedy output
        string? refBody = null;
        (string Text, string Done, int Eval) reference = default;
        {
            using var la = await Link.ConnectAsync(crypto, peerA.Router);
            using var lb = await Link.ConnectAsync(crypto, peerB.Router);
            var run = await StreamWithCrashAsync(new[] { ("A", la.Client), ("B", lb.Client) }, model, count, countOptions, crashAfter, () => la.CrashServer(), failover: true);
            refBody = Encoding.UTF8.GetString(la.Requests.First().Body.Span);
            reference = NdjsonText(await HiveSwarmChecks.DirectAsync(peerB.Router, "POST", "/api/chat", refBody));
            var resumeReq = lb.Requests.FirstOrDefault();
            var (resumeFlag, lastRole, lastContent) = resumeReq != null ? ReadResume(resumeReq.Body) : (false, "", "");
            Console.WriteLine($"  (b) direct: \"{Short(reference.Text)}\" ({reference.Done}, {reference.Eval} tokens)");
            Console.WriteLine($"  (b) router: \"{Short(run.Text)}\" ({run.Done}, {run.Usage?.GeneratedTokens} tokens); {run.Timing("ABORT path")}");
            Check(run.Error == null && run.Text == reference.Text && run.Done == reference.Done && reference.Text.Length > 0,
                "(b) a streamed /api/chat with A crashed mid-stream fails over to B, and the caller's ONE stream is the direct router call's greedy text (no restart, no repeat)");
            Check(run.Failover is { From.Name: "A" } fo && (fo.Reason.Contains("ConnectionLost") || fo.Reason.Contains("PeerUnresponsive") || fo.Reason.Contains("ChannelClosed")),
                $"(b) the router saw A's session close ({run.Failover?.Reason})");
            Check(run.Failover is { } bf && resumeFlag && lastRole == "assistant" && lastContent.Length > 0 && bf.DeliveredChars == lastContent.Length
                && run.Text.StartsWith(lastContent, StringComparison.Ordinal) && run.ResumedChars == lastContent.Length,
                $"(b) B got the prompt plus the {lastContent.Length} delivered chars as a trailing assistant message with resume_final_message");
            Check(run.Usage?.GeneratedTokens == reference.Eval, $"(b) the final usage counts the whole message across the splice ({run.Usage?.GeneratedTokens} vs {reference.Eval} tokens)");
            Check(await WaitUntilAsync(() => peerA.Registry.GetState().Active == 0 && peerB.Registry.GetState().Active == 0, TimeSpan.FromSeconds(15)),
                "(b) after the crash A's request stopped (its session closed) and both decode gates are free");
        }
        {
            // Red-check: failover off, the same crash fails the call with the session's close.
            using var la = await Link.ConnectAsync(crypto, peerA.Router);
            using var lb = await Link.ConnectAsync(crypto, peerB.Router);
            var run = await StreamWithCrashAsync(new[] { ("A", la.Client), ("B", lb.Client) }, model, count, countOptions, crashAfter, () => la.CrashServer(), failover: false);
            Console.WriteLine($"  (b) red-check: {run.Error?.GetType().Name}: {run.Error?.Message}");
            Check(run.Error is HiveChannelClosedException && lb.Requests.IsEmpty,
                "(b) red-check: with Failover off the same mid-stream crash fails the call with HiveChannelClosedException and nothing goes to B");
            await WaitUntilAsync(() => peerA.Registry.GetState().Active == 0, TimeSpan.FromSeconds(15));
        }

        // ---- (c) A closes its session cleanly (goodbye, RemoteClosed) mid-stream
        {
            using var la = await Link.ConnectAsync(crypto, peerA.Router);
            using var lb = await Link.ConnectAsync(crypto, peerB.Router);
            var run = await StreamWithCrashAsync(new[] { ("A", la.Client), ("B", lb.Client) }, model, count, countOptions, crashAfter, () => la.Pair.A.Close(), failover: true);
            Console.WriteLine($"  (c) router: \"{Short(run.Text)}\"; {run.Timing("clean close")}");
            Check(run.Error == null && run.Text == reference.Text && run.Failover?.Reason.Contains("RemoteClosed") == true,
                $"(c) A closing its session cleanly mid-stream (RemoteClosed: {run.Failover?.Reason}) also fails over, with the direct greedy text");
            await WaitUntilAsync(() => peerA.Registry.GetState().Active == 0, TimeSpan.FromSeconds(15));
        }

        // ---- (d) no peer left: a clear exception, not a hang
        {
            using var la = await Link.ConnectAsync(crypto, peerA.Router);
            using var lb = await Link.ConnectAsync(crypto, peerB.Router);
            var router = new HiveChatRouter();
            router.Add("A", la.Client); router.Add("B", lb.Client);
            Exception? e1 = null;
            var c1 = Stopwatch.StartNew();
            try { await router.ChatStreamAsync(unassigned, rainbow, new AiGenerationOptions { Temperature = 0, MaxOutputTokens = 8 }).WaitAsync(TimeSpan.FromSeconds(60)); }
            catch (Exception ex) { e1 = ex; }
            Console.WriteLine($"  (d) {unassigned}: {e1?.GetType().Name}: {e1?.Message} ({c1.ElapsedMilliseconds} ms)");
            Check(e1 is HiveNoPeerException { Attempts.Count: 2 } n1 && n1.Attempts.All(a => a.Outcome.StartsWith("409")) && la.Requests.Count == 1 && lb.Requests.Count == 1
                && peerA.Registry.GetState().Resident.Count == 1,
                "(d) a model no peer holds: each peer's 409 is tried once, then HiveNoPeerException naming both (nothing loaded)");

            la.Pair.B.Close(); lb.Pair.B.Close();
            Exception? e2 = null;
            var c2 = Stopwatch.StartNew();
            try { await router.ChatStreamAsync(model, rainbow).WaitAsync(TimeSpan.FromSeconds(30)); }
            catch (Exception ex) { e2 = ex; }
            Console.WriteLine($"  (d) both sessions closed: {e2?.GetType().Name}: {e2?.Message} ({c2.ElapsedMilliseconds} ms)");
            Check(e2 is HiveNoPeerException && c2.Elapsed < TimeSpan.FromSeconds(2) && la.Requests.Count == 1 && lb.Requests.Count == 1,
                $"(d) every peer's session closed: HiveNoPeerException at once ({c2.ElapsedMilliseconds} ms), nothing sent");
        }

        // ---- (e) cancel during failover: the router stops, nothing is resent, both decode gates free, B serves the next request
        {
            using var la = await Link.ConnectAsync(crypto, peerA.Router);
            using var lb = await Link.ConnectAsync(crypto, peerB.Router);
            using var cts = new CancellationTokenSource();
            var run = await StreamWithCrashAsync(new[] { ("A", la.Client), ("B", lb.Client) }, model, count, countOptions, crashAfter, () => la.CrashServer(), failover: true,
                ct: cts.Token, onFailover: _ => cts.Cancel());
            Console.WriteLine($"  (e) {run.Error?.GetType().Name}: {run.Error?.Message}; {run.Timing("ABORT path")}");
            Check(run.Error is OperationCanceledException && lb.Requests.IsEmpty && run.Failover != null && run.SinceCrash.Elapsed < TimeSpan.FromSeconds(15),
                "(e) cancelling during the failover ends the call with OperationCanceledException and nothing is resent to B");
            bool idle = await WaitUntilAsync(() => peerA.Registry.GetState().Active == 0 && peerB.Registry.GetState().Active == 0, TimeSpan.FromSeconds(15));
            var router = new HiveChatRouter();
            router.Add("B", lb.Client);
            var nextClock = Stopwatch.StartNew();
            var next = await router.SendAsync("POST", "/api/chat", Json(new { model, messages = rainbow.Select(m => new { role = m.Role, content = m.Content }), stream = false, options = new { temperature = 0, num_predict = 8 } }))
                .WaitAsync(TimeSpan.FromMinutes(2));
            Check(idle && next.Status == 200 && nextClock.Elapsed < TimeSpan.FromSeconds(30),
                $"(e) after the cancel both decode gates are free and B serves the next request ({next.Status}, {nextClock.ElapsedMilliseconds} ms)");
        }

        // ---- (f) the TRUE crash: peer A in its own process, killed by PID mid-stream
        if (process)
            failures += await ProcessCrashAsync(crypto, peerB, model, which, port, count, countOptions, crashAfter, refBody, reference, Check);
        else Console.WriteLine("  (f) skipped (--no-process): the true-crash check did not run");

        Console.WriteLine($"RESULTS: Failed: {failures} in {clock.Elapsed.TotalSeconds:F0} s");
        return failures;
    }

    /// <summary>(f): A in its own process over a loopback tracker, killed by PID mid-stream; B in this process. Returns 0 (failures go through Check).</summary>
    private static async Task<int> ProcessCrashAsync(IPortableCrypto crypto, ServingPeer peerB, string model, string which, int port,
        AiChatMessage[] messages, AiGenerationOptions options, int crashAfter, string? refBody, (string Text, string Done, int Eval) reference, Action<bool, string> Check)
    {
        string trackerUrl = $"ws://localhost:{port}/announce";
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(o => o.ListenLocalhost(port));   // loopback only
        var app = builder.Build();
        app.UseWebSockets();
        app.UseRtcSignaling("/announce");
        await app.StartAsync();

        var root = await SwarmKey.GenerateAsync(crypto);
        var hiveId = await SwarmKey.HiveIdAsync(crypto, root.PublicKey);
        var clientKey = await SwarmKey.GenerateAsync(crypto);
        // The exchange folder: inside the repo's gitignored bin-hive/ (the source drive), never %TEMP% (C: on Yoda).
        var repo = AppContext.BaseDirectory;
        while (!string.IsNullOrEmpty(repo) && Directory.GetFiles(repo, "*.slnx").Length == 0) repo = Path.GetDirectoryName(repo) ?? "";
        var dir = Path.Combine(string.IsNullOrEmpty(repo) ? AppContext.BaseDirectory : repo, "bin-hive", "failover", Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        Process? child = null;
        SwarmConnector? connector = null;
        try
        {
            var psi = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var a in new[] { "hive-failover-peer", trackerUrl, dir, Convert.ToHexString(hiveId), Convert.ToHexString(root.PublicKey), model, which,
                Environment.ProcessId.ToString() })
                psi.ArgumentList.Add(a);
            child = Process.Start(psi)!;
            int childPid = child.Id;
            child.OutputDataReceived += (_, e) => { if (e.Data != null) Console.WriteLine($"  [peer A process {childPid}] {e.Data}"); };
            child.ErrorDataReceived += (_, e) => { if (e.Data != null) Console.WriteLine($"  [peer A process {childPid} stderr] {e.Data}"); };
            child.BeginOutputReadLine(); child.BeginErrorReadLine();
            Console.WriteLine($"  (f) started peer A as process {childPid}");

            // The peer generated its own key; the owner enrolls it and this client in registry seq 1, which both sides hold.
            var peerPub = await File.ReadAllBytesAsync(await WaitForPathAsync(Path.Combine(dir, "peer.pub"), TimeSpan.FromSeconds(60), child));
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var reg = await SwarmRegistry.CreateSignedAsync(root, hiveId, 1,
                new[] { new SwarmMember(clientKey.PublicKey, SwarmRole.Worker, 10, "client", now), new SwarmMember(peerPub, SwarmRole.Worker, 10, "peer A (process)", now) },
                new[] { new SwarmOwner(root.PublicKey, "gate owner", now) }, Array.Empty<SwarmRevocation>());
            var verifier = new RegistryVerifier(crypto, hiveId, root.PublicKey);
            if (await verifier.AcceptAsync(reg.ToWire()) != RegistryDecision.Accepted) throw new Exception("the client rejected the registry");
            await File.WriteAllBytesAsync(Path.Combine(dir, "peer.reg.tmp"), reg.ToWire());
            File.Move(Path.Combine(dir, "peer.reg.tmp"), Path.Combine(dir, "peer.reg"));

            var sessionUp = new TaskCompletionSource<HiveSwarmBinding>(TaskCreationOptions.RunContinuationsAsynchronously);
            connector = new SwarmConnector(crypto, clientKey, verifier, trackerUrl)
            {
                OnSession = s =>
                {
                    var b = HiveSwarmBinding.Connect(s);
                    s.Start();
                    sessionUp.TrySetResult(b);
                    return Task.CompletedTask;
                },
            };
            connector.OnHandshakeFailed += r => Console.WriteLine($"  (f) client: handshake failed: {r.Failure} ({r.Detail})");
            await connector.StartAsync();
            // The peer loads the model (the GPU) before it joins the room.
            await WaitForPathAsync(Path.Combine(dir, "peer.ready"), TimeSpan.FromMinutes(5), child);
            var binding = await sessionUp.Task.WaitAsync(TimeSpan.FromSeconds(60));
            Check(binding.Session.HeartbeatInterval == TimeSpan.FromSeconds(1) && binding.Session.MissedBeatsBeforeClose == 6,
                "(f) the client's session to the peer process is authenticated, with Swarm's default heartbeat (1 s, 6 missed beats since Swarm 0.2.0-local.2: a background browser tab's 1 s timers gap up to 3.4 s)");

            using var lb = await Link.ConnectAsync(crypto, peerB.Router);
            // Sanity: the process peer serves the same request with the same greedy text before it is killed.
            {
                var router = new HiveChatRouter();
                router.Add("A (process)", binding.Client!);
                var sb = new StringBuilder();
                await router.ChatStreamAsync(model, messages, options, d => sb.Append(d)).WaitAsync(TimeSpan.FromMinutes(3));
                Check(sb.ToString() == reference.Text, $"(f) the process peer serves the streamed request with the direct greedy text (\"{Short(sb.ToString())}\")");
            }

            var run = await StreamWithCrashAsync(new[] { ("A (process)", binding.Client!), ("B", lb.Client) }, model, messages, options, crashAfter,
                () => child.Kill(entireProcessTree: true), failover: true);
            child.WaitForExit(10_000);
            Console.WriteLine($"  (f) TRUE CRASH: process {childPid} killed after {crashAfter}+ deltas; {run.Timing("process killed")}; client session: {binding.CloseReason}");
            Check(child.HasExited, $"(f) the peer process {childPid} is dead");
            Check(run.Failover?.Reason is { } why && (why.Contains("PeerUnresponsive") || why.Contains("ConnectionLost")),
                $"(f) the client detected the killed peer through PeerUnresponsive or ConnectionLost ({run.Failover?.Reason})");
            Check(run.Error == null && run.Text == reference.Text && run.Done == reference.Done,
                $"(f) the stream failed over to B and the caller's assembled text is the direct greedy output ({run.Error?.Message})");
            Console.WriteLine($"BENCH failover-true-crash: kill to detected {run.DetectMs:F0} ms, kill to B's first delta {run.FirstResumedDeltaMs:F0} ms, kill to done {run.DoneMs:F0} ms");
            if (refBody == null) Console.WriteLine("  (f) note: (b) did not record its request body");
        }
        catch (Exception ex)
        {
            Check(false, $"(f) the true-crash check ran ({ex.GetType().Name}: {ex.Message})");
        }
        finally
        {
            // Only the process this gate started, by its handle.
            if (child != null)
            {
                try { if (!child.HasExited) { child.Kill(entireProcessTree: true); child.WaitForExit(10_000); } } catch { }
                child.Dispose();
            }
            if (connector != null) await connector.DisposeAsync();
            await app.StopAsync();
            await app.DisposeAsync();
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
        return 0;
    }

    /// <summary>`hive-failover-peer tracker dir hiveHex rootHex model which parentPid`: the serving peer of (f), in its own process, waiting to be killed.</summary>
    public static async Task<int> PeerAsync(string[] args)
    {
        string trackerUrl = args[1], dir = args[2], model = args[5], which = args[6];
        byte[] hiveId = Convert.FromHexString(args[3]), rootPub = Convert.FromHexString(args[4]);
        int parent = int.Parse(args[7]);
        // Never outlive the gate: a parent that died (killed, crashed) takes this peer with it.
        _ = Task.Run(async () =>
        {
            while (true)
            {
                try { using var p = Process.GetProcessById(parent); if (p.HasExited) Environment.Exit(3); }
                catch (ArgumentException) { Environment.Exit(3); }
                await Task.Delay(1000);
            }
        });
        var crypto = new DotNetCrypto();
        var key = await SwarmKey.GenerateAsync(crypto);
        await File.WriteAllBytesAsync(Path.Combine(dir, "peer.pub.tmp"), key.PublicKey);
        File.Move(Path.Combine(dir, "peer.pub.tmp"), Path.Combine(dir, "peer.pub"));
        var verifier = new RegistryVerifier(crypto, hiveId, rootPub);
        var reg = await File.ReadAllBytesAsync(await WaitForPathAsync(Path.Combine(dir, "peer.reg"), TimeSpan.FromSeconds(60), null));
        if (await verifier.AcceptAsync(reg) != RegistryDecision.Accepted) { Console.WriteLine("the registry was rejected"); return 1; }

        using var context = MLContext.Create().ToContext();
        await using var peer = await ServingPeer.CreateAsync("A (process)", context, which, model);
        if (!peer.Loaded) { Console.WriteLine($"{model} did not load"); return 1; }
        await using var connector = new SwarmConnector(crypto, key, verifier, trackerUrl)
        {
            OnSession = s =>
            {
                var b = HiveSwarmBinding.Serve(s, peer.Router);
                _ = s.Closed.ContinueWith(t => Console.WriteLine($"session closed: {t.Result} {s.CloseDetail}"), TaskScheduler.Default);
                s.Start();
                Console.WriteLine("serving a hive session");
                return Task.CompletedTask;
            },
        };
        await connector.StartAsync();
        await File.WriteAllTextAsync(Path.Combine(dir, "peer.ready.tmp"), "ready");
        File.Move(Path.Combine(dir, "peer.ready.tmp"), Path.Combine(dir, "peer.ready"));
        Console.WriteLine($"{model} loaded in {peer.LoadSeconds:F1} s; joined the tracker room; waiting to be killed");
        await Task.Delay(Timeout.Infinite);
        return 0;
    }

    // ======================================================================================================== model-free unit

    public static async Task<int> RunUnitAsync(string[] args)
    {
        int failures = 0;
        void Check(bool ok, string what) { Console.WriteLine($"TEST: {what.Replace('|', '/')}|{(ok ? "PASS" : "FAIL")}"); if (!ok) failures++; }
        var crypto = new DotNetCrypto();
        var messages = new[] { new AiChatMessage("user", "Why is the sky blue?") };
        const string model = "hand:1b";

        // ---- the pick: A refuses (409), B serves; A is not tried again
        {
            using var a = await HandPeer.ConnectAsync(crypto);
            using var b = await HandPeer.ConnectAsync(crypto);
            var router = new HiveChatRouter();
            router.Add("A", a.Client); router.Add("B", b.Client);
            var sb = new StringBuilder();
            var call = router.ChatStreamAsync(model, messages, onDelta: d => sb.Append(d));
            var ra = await a.NextAsync();
            await a.Answer(ra!).WriteJsonAsync(409, new { error = "model_not_assigned", model, assigned = new[] { "other:1b" } });
            var rb = await b.NextAsync();
            await StreamAsync(b.Answer(rb!), new[] { "Ray", "leigh." }, end: true);
            string done = await call.WaitAsync(TimeSpan.FromSeconds(10));
            Check(sb.ToString() == "Rayleigh." && done == "stop" && a.Count == 1 && b.Count == 1 && !ReadResume(rb!.Body).Resume,
                $"unit: A's 409 moves the request to B, A is not tried again, B serves it fresh (\"{sb}\")");
        }

        // ---- non-streamed: A crashes (ABORT path) before answering; B gets the same body bytes
        {
            using var a = await HandPeer.ConnectAsync(crypto);
            using var b = await HandPeer.ConnectAsync(crypto);
            var router = new HiveChatRouter();
            router.Add("A", a.Client); router.Add("B", b.Client);
            string body = Json(new { model, messages = new[] { new { role = "user", content = "hi" } }, stream = false });
            var call = router.SendAsync("POST", "/api/chat", body);
            var ra = await a.NextAsync();
            var clock = Stopwatch.StartNew();
            a.Crash();
            var rb = await b.NextAsync(TimeSpan.FromSeconds(30));
            long detectMs = clock.ElapsedMilliseconds;
            if (rb != null) await b.Answer(rb).WriteJsonAsync(200, new { message = new { role = "assistant", content = "hello" }, done = true });
            HiveAiResponse? r = null;
            try { r = await call.WaitAsync(TimeSpan.FromSeconds(10)); } catch (Exception ex) { Console.WriteLine($"  {ex.GetType().Name}: {ex.Message}"); }
            Check(r is { Status: 200 } && ApiChatContent(r.Body) == "hello" && rb != null && rb.Body.Span.SequenceEqual(ra!.Body.Span) && rb.Path == "/api/chat",
                $"unit: a non-streamed request whose peer crashed (ABORT path, detected in {detectMs} ms) is resent to B with the same body bytes");
        }

        // ---- streamed: A crashes mid-stream (ABORT path); B resumes; the caller sees ONE stream
        {
            using var a = await HandPeer.ConnectAsync(crypto);
            using var b = await HandPeer.ConnectAsync(crypto);
            var router = new HiveChatRouter();
            router.Add("A", a.Client); router.Add("B", b.Client);
            var deltas = new ConcurrentQueue<string>();
            HiveFailover? fo = null;
            router.FailingOver += f => fo = f;
            AiChatUsage? usage = null;
            var call = router.ChatStreamAsync(model, messages, onDelta: deltas.Enqueue, onUsage: u => usage = u);
            var ra = await a.NextAsync();
            var ta = a.Answer(ra!);
            await StreamAsync(ta, new[] { "The sky ", "is ", "bl" }, end: false);
            await WaitUntilAsync(() => deltas.Count == 3, TimeSpan.FromSeconds(10));
            var clock = Stopwatch.StartNew();
            a.Crash();
            var rb = await b.NextAsync(TimeSpan.FromSeconds(30));
            long detectMs = clock.ElapsedMilliseconds;
            var (resume, role, last) = rb != null ? ReadResume(rb.Body) : (false, "", "");
            if (rb != null) await StreamAsync(b.Answer(rb), new[] { "ue ", "because of Rayleigh scattering." }, end: true, eval: 9);
            string? done = null;
            try { done = await call.WaitAsync(TimeSpan.FromSeconds(10)); } catch (Exception ex) { Console.WriteLine($"  {ex.GetType().Name}: {ex.Message}"); }
            Console.WriteLine($"  streamed failover (ABORT path): detected and resent {detectMs} ms after the crash ({fo?.Reason})");
            Check(resume && role == "assistant" && last == "The sky is bl" && fo is { From.Name: "A", DeliveredChars: 13 },
                "unit: B receives the prompt plus the delivered text (\"The sky is bl\") as a trailing assistant message with resume_final_message");
            Check(done == "stop" && string.Concat(deltas) == "The sky is blue because of Rayleigh scattering." && deltas.Count == 5 && usage?.GeneratedTokens == 9,
                $"unit: the caller's ONE stream: A's deltas then B's continuation, no restart, no repeat (\"{string.Concat(deltas)}\", {deltas.Count} deltas)");
        }

        // ---- a refusal error event mid-stream (an Unload between the check and the acquire) moves on, resuming what was delivered
        {
            using var a = await HandPeer.ConnectAsync(crypto);
            using var b = await HandPeer.ConnectAsync(crypto);
            var router = new HiveChatRouter();
            router.Add("A", a.Client); router.Add("B", b.Client);
            var sb = new StringBuilder();
            var call = router.ChatStreamAsync(model, messages, onDelta: d => sb.Append(d));
            var ra = await a.NextAsync();
            var ta = a.Answer(ra!);
            await StreamAsync(ta, new[] { "Hel" }, end: false);
            await ta.WriteEventAsync(null, new { error = "model unloaded", code = "model_not_assigned" });
            await ta.EndAsync();
            var rb = await b.NextAsync(TimeSpan.FromSeconds(10));
            var (resume, _, last) = rb != null ? ReadResume(rb.Body) : (false, "", "");
            if (rb != null) await StreamAsync(b.Answer(rb), new[] { "lo." }, end: true);
            string? done = null;
            try { done = await call.WaitAsync(TimeSpan.FromSeconds(10)); } catch (Exception ex) { Console.WriteLine($"  {ex.GetType().Name}: {ex.Message}"); }
            Check(done == "stop" && sb.ToString() == "Hello." && resume && last == "Hel",
                $"unit: a model_not_assigned error event mid-stream is a refusal: B resumes after the delivered \"Hel\" (\"{sb}\")");
        }

        // ---- red-check: Failover off, the same crash fails the call
        {
            using var a = await HandPeer.ConnectAsync(crypto);
            using var b = await HandPeer.ConnectAsync(crypto);
            var router = new HiveChatRouter { Failover = false };
            router.Add("A", a.Client); router.Add("B", b.Client);
            int n = 0;
            var call = router.ChatStreamAsync(model, messages, onDelta: _ => n++);
            var ra = await a.NextAsync();
            await StreamAsync(a.Answer(ra!), new[] { "The sky ", "is " }, end: false);
            await WaitUntilAsync(() => n == 2, TimeSpan.FromSeconds(10));
            a.Crash();
            Exception? e = null;
            try { await call.WaitAsync(TimeSpan.FromSeconds(30)); } catch (Exception ex) { e = ex; }
            var rb = await b.NextAsync(TimeSpan.FromSeconds(1));
            Check(e is HiveChannelClosedException && rb == null, $"unit: red-check: with Failover off the crash fails the call with HiveChannelClosedException, nothing goes to B ({e?.GetType().Name})");
        }

        // ---- A closes its session cleanly mid-stream (goodbye): RemoteClosed, and the request fails over
        {
            using var a = await HandPeer.ConnectAsync(crypto);
            using var b = await HandPeer.ConnectAsync(crypto);
            var router = new HiveChatRouter();
            router.Add("A", a.Client); router.Add("B", b.Client);
            HiveFailover? fo = null;
            router.FailingOver += f => fo = f;
            var sb = new StringBuilder();
            var call = router.ChatStreamAsync(model, messages, onDelta: d => sb.Append(d));
            var ra = await a.NextAsync();
            await StreamAsync(a.Answer(ra!), new[] { "Light ", "scat" }, end: false);
            await WaitUntilAsync(() => sb.Length == 10, TimeSpan.FromSeconds(10));
            a.Pair.A.Close();
            var rb = await b.NextAsync(TimeSpan.FromSeconds(30));
            if (rb != null) await StreamAsync(b.Answer(rb), new[] { "ters." }, end: true);
            string? done = null;
            try { done = await call.WaitAsync(TimeSpan.FromSeconds(10)); } catch (Exception ex) { Console.WriteLine($"  {ex.GetType().Name}: {ex.Message}"); }
            Check(done == "stop" && sb.ToString() == "Light scatters." && fo?.Reason.Contains("RemoteClosed") == true,
                $"unit: A closing cleanly mid-stream (RemoteClosed) fails over and B resumes (\"{sb}\", {fo?.Reason})");
        }

        // ---- no peer left
        {
            Exception? e0 = null;
            try { await new HiveChatRouter().ChatStreamAsync(model, messages).WaitAsync(TimeSpan.FromSeconds(5)); } catch (Exception ex) { e0 = ex; }
            Check(e0 is HiveNoPeerException { Attempts.Count: 0 }, $"unit: a router with no peers throws HiveNoPeerException at once ({e0?.Message})");

            using var a = await HandPeer.ConnectAsync(crypto);
            using var b = await HandPeer.ConnectAsync(crypto);
            var router = new HiveChatRouter();
            router.Add("A", a.Client); router.Add("B", b.Client);
            var call = router.ChatStreamAsync(model, messages);
            await a.Answer((await a.NextAsync())!).WriteJsonAsync(409, new { error = "model_not_assigned", model, assigned = Array.Empty<string>() });
            await b.Answer((await b.NextAsync())!).WriteJsonAsync(503, new { error = "draining", retry_after = 5 }, new Dictionary<string, string> { ["Retry-After"] = "5" });
            Exception? e1 = null;
            try { await call.WaitAsync(TimeSpan.FromSeconds(10)); } catch (Exception ex) { e1 = ex; }
            Check(e1 is HiveNoPeerException n1 && n1.Attempts.Count == 2 && n1.Message.Contains("409") && n1.Message.Contains("503") && a.Count == 1 && b.Count == 1,
                $"unit: A 409 and B 503: HiveNoPeerException naming both, each tried once ({e1?.Message})");

            // Mid-stream with nobody left: B's session is already closed when A crashes.
            using var c = await HandPeer.ConnectAsync(crypto);
            using var d = await HandPeer.ConnectAsync(crypto);
            var r2 = new HiveChatRouter();
            r2.Add("C", c.Client); r2.Add("D", d.Client);
            d.Pair.B.Close();
            int n = 0;
            var call2 = r2.ChatStreamAsync(model, messages, onDelta: _ => n++);
            await StreamAsync(c.Answer((await c.NextAsync())!), new[] { "a", "b" }, end: false);
            await WaitUntilAsync(() => n == 2, TimeSpan.FromSeconds(10));
            var clock = Stopwatch.StartNew();
            c.Crash();
            Exception? e2 = null;
            try { await call2.WaitAsync(TimeSpan.FromSeconds(30)); } catch (Exception ex) { e2 = ex; }
            Check(e2 is HiveNoPeerException && e2.Message.Contains("2 chars") && d.Count == 0,
                $"unit: a mid-stream crash with no peer left is HiveNoPeerException after detection ({clock.ElapsedMilliseconds} ms), not a hang ({e2?.Message})");
        }

        // ---- cancel during failover: OperationCanceledException, nothing resent
        {
            using var a = await HandPeer.ConnectAsync(crypto);
            using var b = await HandPeer.ConnectAsync(crypto);
            var router = new HiveChatRouter();
            router.Add("A", a.Client); router.Add("B", b.Client);
            using var cts = new CancellationTokenSource();
            router.FailingOver += _ => cts.Cancel();
            int n = 0;
            var call = router.ChatStreamAsync(model, messages, onDelta: _ => n++, ct: cts.Token);
            await StreamAsync(a.Answer((await a.NextAsync())!), new[] { "x", "y" }, end: false);
            await WaitUntilAsync(() => n == 2, TimeSpan.FromSeconds(10));
            a.Crash();
            Exception? e = null;
            try { await call.WaitAsync(TimeSpan.FromSeconds(30)); } catch (Exception ex) { e = ex; }
            var rb = await b.NextAsync(TimeSpan.FromSeconds(1));
            Check(e is OperationCanceledException && rb == null, $"unit: cancelling during the failover ends the call with OperationCanceledException and nothing goes to B ({e?.GetType().Name})");

            // Cancel while the dead peer is not yet detected: the call ends when the session closes, still nothing resent.
            using var c = await HandPeer.ConnectAsync(crypto);
            using var d = await HandPeer.ConnectAsync(crypto);
            var r2 = new HiveChatRouter();
            r2.Add("C", c.Client); r2.Add("D", d.Client);
            using var cts2 = new CancellationTokenSource();
            var call2 = r2.ChatStreamAsync(model, messages, ct: cts2.Token);
            await StreamAsync(c.Answer((await c.NextAsync())!), new[] { "x" }, end: false);
            c.Crash();
            cts2.Cancel();
            var clock = Stopwatch.StartNew();
            Exception? e2 = null;
            try { await call2.WaitAsync(TimeSpan.FromSeconds(30)); } catch (Exception ex) { e2 = ex; }
            var rd = await d.NextAsync(TimeSpan.FromSeconds(1));
            // Diagnostics for the intermittent 30 s hang (2026-12-02, 3 of 7 runs on Swarm 0.3.9, 1 of 6 on 0.3.8): did C's sessions close at all?
            Console.WriteLine($"  [diag] after {clock.ElapsedMilliseconds} ms: client-side session closed {c.Pair.B.Closed.IsCompleted} " +
                $"({(c.Pair.B.Closed.IsCompleted ? c.Pair.B.Closed.Result.ToString() : "-")} {c.Pair.B.CloseDetail}), server-side session closed " +
                $"{c.Pair.A.Closed.IsCompleted} ({(c.Pair.A.Closed.IsCompleted ? c.Pair.A.Closed.Result.ToString() : "-")}), client IsClosed {c.Client.IsClosed}, " +
                $"pcB state {c.Pair.PcB.ConnectionState}");
            Check(e2 is OperationCanceledException && rd == null,
                $"unit: cancelled right after the crash, before detection: OperationCanceledException once the session closes ({clock.ElapsedMilliseconds} ms), nothing goes to D ({e2?.GetType().Name})");
        }

        Console.WriteLine($"RESULTS: Failed: {failures}");
        return failures;
    }

    // ======================================================================================================== helpers

    /// <summary>One streamed run through a fresh HiveChatRouter, with <paramref name="crash"/> run (off the receive path) after <paramref name="crashAfter"/> deltas.</summary>
    private static async Task<StreamRun> StreamWithCrashAsync((string Name, HiveAiClient Client)[] peers, string model, AiChatMessage[] messages, AiGenerationOptions options,
        int crashAfter, Action crash, bool failover, CancellationToken ct = default, Action<HiveFailover>? onFailover = null)
    {
        var router = new HiveChatRouter { Failover = failover };
        foreach (var (n, c) in peers) router.Add(n, c);
        var run = new StreamRun();
        router.FailingOver += f =>
        {
            run.Failover = f;
            run.DetectMs = run.SinceCrash.Elapsed.TotalMilliseconds;
            onFailover?.Invoke(f);
        };
        router.Sending += (_, _, resumed) => { if (run.Failover != null) run.ResumedChars = resumed; };
        var sb = new StringBuilder();
        int deltas = 0;
        try
        {
            run.Done = await router.ChatStreamAsync(model, messages, options, d =>
            {
                sb.Append(d);
                if (run.Failover != null && run.FirstResumedDeltaMs < 0) run.FirstResumedDeltaMs = run.SinceCrash.Elapsed.TotalMilliseconds;
                if (++deltas == crashAfter)
                {
                    run.SinceCrash.Start();
                    _ = Task.Run(crash);
                }
            }, ct: ct, onUsage: u => run.Usage = u).WaitAsync(TimeSpan.FromMinutes(3));
            run.DoneMs = run.SinceCrash.Elapsed.TotalMilliseconds;
        }
        catch (Exception ex) { run.Error = ex; }
        run.Text = sb.ToString();
        return run;
    }

    private sealed class StreamRun
    {
        public string Text = "";
        public string Done = "";
        public Exception? Error;
        public AiChatUsage? Usage;
        public HiveFailover? Failover;
        public int ResumedChars;
        public readonly Stopwatch SinceCrash = new();
        public double DetectMs = -1, FirstResumedDeltaMs = -1, DoneMs = -1;
        public string Timing(string label) => $"[{label}] crash to detected {DetectMs:F0} ms, to B's first delta {FirstResumedDeltaMs:F0} ms, to done {DoneMs:F0} ms";
    }

    /// <summary>A serving peer: its own accelerator, a Managed ModelRegistry with the model loaded by the LoadAsync directive, the real router.</summary>
    private sealed class ServingPeer : IAsyncDisposable
    {
        public required Accelerator Accelerator { get; init; }
        public required ModelResidency Residency { get; init; }
        public required ModelRegistry Registry { get; init; }
        public required AiApiRouter Router { get; init; }
        public bool Loaded { get; init; }
        public double LoadSeconds { get; init; }

        public static async Task<ServingPeer> CreateAsync(string name, Context context, string which, string model)
        {
            var acc = which switch
            {
                "opencl" => context.Devices.First(d => d.AcceleratorType == AcceleratorType.OpenCL).CreateAccelerator(context),
                "cpu" => MLContext.CreateCpuAccelerator(context),
                _ => context.Devices.First(d => d.AcceleratorType == AcceleratorType.Cuda).CreateAccelerator(context),
            };
            var residency = new ModelResidency(acc);
            var registry = new ModelRegistry(new OllamaCacheModelProvider(new OllamaModelStore()), acc, 4096, residency);
            await registry.SetModeAsync(ResidencyMode.Managed);
            _ = await registry.Provider.ResolveAsync(model) ?? throw new FileNotFoundException($"{model} is not in the Ollama cache");
            var clock = Stopwatch.StartNew();
            string id = await registry.LoadAsync(new ModelRef(model));
            var st = registry.GetState();
            Console.WriteLine($"  peer {name}: {acc.Name} ({acc.AcceleratorType}), LoadAsync({model}) -> {id} in {clock.Elapsed.TotalSeconds:F1} s");
            return new ServingPeer
            {
                Accelerator = acc, Residency = residency, Registry = registry, Router = new AiApiRouter(new AiChatEngine(registry)),
                Loaded = st.Mode == ResidencyMode.Managed && st.Assigned.Count == 1 && st.Resident.Any(r => r.Id == id),
                LoadSeconds = clock.Elapsed.TotalSeconds,
            };
        }

        public async ValueTask DisposeAsync()
        {
            await Registry.DisposeAsync();
            await Residency.DisposeAsync();
            Accelerator.Dispose();
        }
    }

    /// <summary>A Swarm pair with A serving a router (HiveSwarmBinding.Serve) and B calling it (HiveSwarmBinding.Connect); records the requests A received.</summary>
    private sealed class Link : IDisposable
    {
        public required SwarmPair Pair { get; init; }
        public required HiveSwarmBinding Server { get; init; }
        public required HiveSwarmBinding ClientSide { get; init; }
        public HiveAiClient Client => ClientSide.Client!;
        public ConcurrentQueue<HiveAiRequest> Requests { get; } = new();

        public static async Task<Link> ConnectAsync(IPortableCrypto crypto, AiApiRouter router)
        {
            var pair = await SwarmPair.ConnectAsync(crypto);
            var l = new Link { Pair = pair, Server = HiveSwarmBinding.Serve(pair.A, router), ClientSide = HiveSwarmBinding.Connect(pair.B) };
            // The body is a slice of Swarm's received payload, which is not reused: keeping it is safe.
            l.Server.RequestReceived += l.Requests.Enqueue;
            pair.Start();
            return l;
        }

        /// <summary>
        /// The serving side's peer connection closes with no Swarm goodbye. ⚠️ Not a crash: since SpawnDev.RTC 2.5.0 Close sends an SCTP ABORT first, so
        /// the client sees ConnectionLost in about 1.3 s (the ABORT path). The true crash is (f), a killed process.
        /// </summary>
        public void CrashServer() { try { Pair.PcA.Close(); } catch { } }

        public void Dispose() => Pair.Dispose();
    }

    /// <summary>A Swarm pair with B calling (HiveSwarmBinding.Connect) and A answered by hand through a real HiveAiServerTransport (no router, no model).</summary>
    private sealed class HandPeer : IDisposable
    {
        private readonly System.Threading.Channels.Channel<HiveAiRequest> _requests = System.Threading.Channels.Channel.CreateUnbounded<HiveAiRequest>();
        private int _count;
        public required SwarmPair Pair { get; init; }
        public required HiveSwarmBinding ClientSide { get; init; }
        public HiveAiClient Client => ClientSide.Client!;
        public int Count => Volatile.Read(ref _count);

        public static async Task<HandPeer> ConnectAsync(IPortableCrypto crypto)
        {
            var pair = await SwarmPair.ConnectAsync(crypto);
            var h = new HandPeer { Pair = pair, ClientSide = HiveSwarmBinding.Connect(pair.B) };
            HiveSwarmWire.Reserve(pair.A);   // a hand-registered hive peer reserves the range like a binding does
            pair.A.Register(HiveSwarmWire.RequestType, SwarmRole.Worker, m =>
            {
                Interlocked.Increment(ref h._count);
                h._requests.Writer.TryWrite(HiveSwarmWire.DecodeRequest(m.Payload));
                return Task.CompletedTask;
            });
            pair.A.Register(HiveSwarmWire.CancelType, SwarmRole.Worker, _ => Task.CompletedTask);
            pair.Start();
            return h;
        }

        /// <summary>The next request A received, or null after <paramref name="timeout"/> (default 10 s).</summary>
        public async Task<HiveAiRequest?> NextAsync(TimeSpan? timeout = null)
        {
            using var cts = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(10));
            try { return await _requests.Reader.ReadAsync(cts.Token); }
            catch (OperationCanceledException) { return null; }
        }

        public HiveAiServerTransport Answer(HiveAiRequest req)
            => new(req.RequestId, (seq, frame, ct) => HiveSwarmWire.SendFrameAsync(Pair.A, req.RequestId, seq, frame, ct), CancellationToken.None);

        /// <summary>A's peer connection closes, no goodbye (the ABORT path, see <see cref="Link.CrashServer"/>).</summary>
        public void Crash() { try { Pair.PcA.Close(); } catch { } }

        public void Dispose() => Pair.Dispose();
    }

    // Ollama /api/chat NDJSON, as the router writes it.
    private static async Task StreamAsync(HiveAiServerTransport t, IEnumerable<string> deltas, bool end, int eval = 0)
    {
        if (t.FramesSent == 0) await t.StartEventStreamAsync(AiEventStreamKind.Ndjson);
        foreach (var d in deltas)
            await t.WriteEventAsync(null, new { model = "hand:1b", message = new { role = "assistant", content = d }, done = false });
        if (!end) return;
        await t.WriteEventAsync(null, new { model = "hand:1b", message = new { role = "assistant", content = "" }, done = true, done_reason = "stop", eval_count = eval });
        await t.EndAsync();
    }

    // The request body's resume_final_message and its last message.
    private static (bool Resume, string Role, string Content) ReadResume(ReadOnlyMemory<byte> body)
    {
        var root = JsonDocument.Parse(body).RootElement;
        bool resume = root.TryGetProperty("resume_final_message", out var r) && r.ValueKind == JsonValueKind.True;
        if (!root.TryGetProperty("messages", out var msgs) || msgs.GetArrayLength() == 0) return (resume, "", "");
        var last = msgs[msgs.GetArrayLength() - 1];
        return (resume, last.GetProperty("role").GetString() ?? "", last.GetProperty("content").GetString() ?? "");
    }

    private static (string Text, string Done, int Eval) NdjsonText(IEnumerable<AiWireFrame> frames)
    {
        var sb = new StringBuilder();
        string done = "";
        int eval = -1;
        foreach (var f in frames)
        {
            if (f.T != "event" || f.Data == null) continue;
            var root = JsonDocument.Parse(f.Data).RootElement;
            if (root.TryGetProperty("message", out var m) && m.TryGetProperty("content", out var c)) sb.Append(c.GetString());
            if (root.TryGetProperty("done", out var d) && d.ValueKind == JsonValueKind.True)
            {
                done = root.TryGetProperty("done_reason", out var dr) ? dr.GetString() ?? "" : "";
                eval = root.TryGetProperty("eval_count", out var ec) ? ec.GetInt32() : -1;
            }
        }
        return (sb.ToString(), done, eval);
    }

    private static string ApiChatContent(string? json)
        => json != null && JsonDocument.Parse(json).RootElement is var root && root.TryGetProperty("message", out var m) && m.TryGetProperty("content", out var c) ? c.GetString() ?? "" : "";

    private static string Short(string s) => (s.Length > 100 ? s[..100] + "..." : s).Replace("\n", "\\n");

    private static string Json(object o) => JsonSerializer.Serialize(o, J);

    private static async Task<bool> WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            if (clock.Elapsed > timeout) return false;
            await Task.Delay(10);
        }
        return true;
    }

    private static async Task<string> WaitForPathAsync(string path, TimeSpan timeout, Process? peer)
    {
        var clock = Stopwatch.StartNew();
        while (!File.Exists(path))
        {
            if (peer is { HasExited: true }) throw new Exception($"the peer process exited ({peer.ExitCode}) before {Path.GetFileName(path)}");
            if (clock.Elapsed > timeout) throw new TimeoutException($"{Path.GetFileName(path)} did not appear within {timeout.TotalSeconds:F0} s");
            await Task.Delay(20);
        }
        return path;
    }
}
