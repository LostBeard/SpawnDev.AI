using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using SpawnDev.AI;
using SpawnDev.AI.Hive;
using SpawnDev.AI.Server;
using SpawnDev.Hive.Planning;
using SpawnDev.ILGPU.ML;
using SpawnDev.RTC.Server.Extensions;
using SpawnDev.SpawnJS.Cryptography;
using SpawnDev.Swarm.Identity;
using SpawnDev.Swarm.Registry;
using SpawnDev.Swarm.Transport;

/// <summary>
/// The M2 scenarios across real machines (README-multi-machine.md): serving peers in their own processes (`hive-peer`, one per machine or several on one),
/// a coordinating client (`hive-m2-remote`) and a WebTorrent-protocol tracker (SpawnDev.RTC.ServerApp, or `hive-tracker` here). They meet through the
/// tracker and exchange enrolment bytes through a shared folder:
/// <code>
/// &lt;dir&gt;/root.pub              the run (JSON: run id, the root owner's PUBLIC key, the hive device total, red mode); written by hive-m2-remote
/// &lt;dir&gt;/peers/&lt;name&gt;.pub      a peer's PUBLIC device key for that run (JSON); written by hive-peer
/// &lt;dir&gt;/registry.signed       the registry the root signed (Swarm wire bytes): the client, its local peers and every enrolled peer
/// &lt;dir&gt;/die-&lt;name&gt;           (content: the run id) that peer kills its own process at once, no goodbye: the failover scenario
/// &lt;dir&gt;/stop                  (content: the run id) every peer of the run shuts down cleanly
/// &lt;dir&gt;/peers/&lt;name&gt;.done     a peer's exit report (JSON); &lt;dir&gt;/logs/&lt;name&gt;.log each peer's log, logs/remote.log the client's
/// </code>
/// Every file is written under a temporary name and renamed into place, and every reader polls and tolerates a missing, locked or foreign file, so the folder
/// can be a share on another machine. Private keys never go in the shared folder: a peer's device key is SwarmKey.LoadOrCreateAsync's (SpawnDev.Swarm 0.2.10,
/// SpawnJS.Cryptography 2.2.0's key store: a per-user file under %LOCALAPPDATA%\SpawnDev.SpawnJS.Cryptography\Keys, DPAPI-protected on Windows, or
/// --key-dir), so the same peer keeps one identity across restarts; the root key and the client's own keys live only in the hive-m2-remote process (each run
/// is a new hive). Nothing here depends on the machines' clocks agreeing (run ids are compared by content, never by file times; Swarm's lease runs on each
/// member's own monotonic clock).
/// </summary>
internal static class HiveMultiMachine
{
    private static readonly JsonSerializerOptions J = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    internal sealed record RootInfo(string Run, string Root, long DeviceTotalBytes, string? Red, string Small, string Large, string Machine);
    internal sealed record PeerPub(string Run, string Name, string Key, string Machine, string Backend, int Pid);
    internal sealed record PeerDone(string Run, string Name, string Reason, int ResidentAfter, long VramBeforeMb, long VramAfterMb);

    // ======================================================================================================== hive-tracker

    /// <summary>`hive-tracker [--listen ip] [--port n]`: the WebTorrent-protocol tracker (SpawnDev.RTC.Server's UseRtcSignaling at /announce) until Ctrl+C. Default 127.0.0.1:5590.</summary>
    public static async Task<int> TrackerAsync(string[] args)
    {
        string listen = "127.0.0.1";
        int port = 5590;
        for (int i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--listen": listen = args[++i]; break;
                case "--port": port = int.Parse(args[++i]); break;
                default: Console.WriteLine($"unknown argument {args[i]}"); return 2;
            }
        }
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Parse(listen), port));
        var app = builder.Build();
        app.UseWebSockets();
        app.UseRtcSignaling("/announce");
        await app.StartAsync();
        Console.WriteLine($"tracker: ws://{listen}:{port}/announce (Ctrl+C stops it)");
        var stopped = new TaskCompletionSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; stopped.TrySetResult(); };
        await stopped.Task;
        await app.StopAsync();
        await app.DisposeAsync();
        return 0;
    }

    // ======================================================================================================== hive-peer

    /// <summary>
    /// `hive-peer --tracker ws://host:5590/announce --enroll dir --device-id id [--name n] [--backend cuda|opencl|cpu] [--share-bytes n] [--device-total n]
    /// [--models a,b] [--key-dir d]`: one serving hive peer (SpawnDevAiHiveHost over a Managed registry on the backend), enrolled through the folder, serving until the run's
    /// stop file, Ctrl+C, or a newer run; its die file makes it kill its own process with no goodbye. --models: the models this peer must have in its Ollama
    /// cache (checked at start; default the run's two). --device-total: the hive total it advertises for its DeviceId (default the run's, from root.pub);
    /// --share-bytes: the budget it applies until a share arrives (default half the device total). --key-dir: where its device key is kept (default the
    /// per-user key store; never inside the shared folder).
    /// </summary>
    public static async Task<int> PeerAsync(string[] args)
    {
        string? tracker = null, dir = null, deviceId = null, models = null, keyDir = null;
        string name = Environment.MachineName.ToLowerInvariant(), backend = "cuda";
        long? shareBytes = null, deviceTotalArg = null;
        for (int i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--tracker": tracker = args[++i]; break;
                case "--enroll": dir = args[++i]; break;
                case "--device-id": deviceId = args[++i]; break;
                case "--name": name = args[++i]; break;
                case "--backend": backend = args[++i]; break;
                case "--share-bytes": shareBytes = long.Parse(args[++i]); break;
                case "--device-total": deviceTotalArg = long.Parse(args[++i]); break;
                case "--models": models = args[++i]; break;
                case "--key-dir": keyDir = args[++i]; break;
                default: Console.WriteLine($"unknown argument {args[i]}"); return 2;
            }
        }
        if (tracker == null || dir == null || deviceId == null) { Console.WriteLine("hive-peer needs --tracker, --enroll and --device-id"); return 2; }
        if (!ValidName(name)) { Console.WriteLine($"--name '{name}': letters, digits, '-' and '_' only, not C or self"); return 2; }
        dir = Path.GetFullPath(dir);
        Directory.CreateDirectory(Path.Combine(dir, "peers"));
        Directory.CreateDirectory(Path.Combine(dir, "logs"));
        using var log = Tee(Path.Combine(dir, "logs", name + ".log"));
        Console.WriteLine($"hive-peer {name} (pid {Environment.ProcessId}, {Environment.MachineName}): tracker {tracker}, folder {dir}, device id {deviceId}, backend {backend}");

        var stopping = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; Console.WriteLine("Ctrl+C: stopping"); stopping.Cancel(); };
        var crypto = new DotNetCrypto();
        if (keyDir != null) crypto.KeyStoreDirectory = Path.GetFullPath(keyDir);
        // The device key: kept in the key store (per user, DPAPI on Windows), so this peer is the same device on every start. Never in the shared folder,
        // which every machine of the test can read.
        var store = Path.GetFullPath(crypto.KeyStoreDirectory);
        if ((store + Path.DirectorySeparatorChar).StartsWith(dir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            Console.WriteLine($"--key-dir {store} is inside the shared folder {dir}: the device's private key must stay off the share");
            return 2;
        }
        var key = await SwarmKey.LoadOrCreateAsync(crypto, "spawndev-ai-hive-peer-" + name);
        Console.WriteLine($"device key {Convert.ToHexString(key.PublicKey)[..16].ToLowerInvariant()}... (key store {Path.Combine(store, "ed25519")}, name spawndev-ai-hive-peer-{name})");

        // ---- enrolment: publish the public key for the current run, wait for a registry signed by that run's root that enrols it
        RootInfo? run = null;
        RegistryVerifier? verifier = null;
        string? published = null;
        while (verifier == null)
        {
            if (stopping.IsCancellationRequested) return 0;
            var r = ReadRoot(dir);
            if (r != null && r.Run != published)
            {
                run = r;
                WriteAtomic(Path.Combine(dir, "peers", name + ".pub"), JsonSerializer.SerializeToUtf8Bytes(
                    new PeerPub(r.Run, name, Convert.ToBase64String(key.PublicKey), Environment.MachineName, backend, Environment.ProcessId), J));
                published = r.Run;
                Console.WriteLine($"run {r.Run} (client on {r.Machine}): published peers/{name}.pub; waiting for registry.signed");
            }
            if (run != null && TryRead(Path.Combine(dir, "registry.signed")) is { } wire)
            {
                var rootPub = Convert.FromBase64String(run.Root);
                var v = new RegistryVerifier(crypto, await SwarmKey.HiveIdAsync(crypto, rootPub), rootPub);
                RegistryDecision d;
                try { d = await v.AcceptAsync(wire); } catch (Exception) { d = RegistryDecision.BadSignature; }
                if (d == RegistryDecision.Accepted && v.Current!.Members.Any(m => m.DevicePublicKey.AsSpan().SequenceEqual(key.PublicKey))) verifier = v;
            }
            if (verifier == null) await Task.Delay(250);
        }
        var members = verifier.Current!.Members;
        Console.WriteLine($"enrolled: registry seq {verifier.Current.Seq} verified against root.pub, members {string.Join(", ", members.Select(m => m.Label))}");
        if (run!.Red != null) Console.WriteLine($"RED-CHECK RUN: {run.Red}");

        // ---- the host: models checked in the Ollama cache, the accelerator, the Managed registry, SpawnDevAiHiveHost on the shared DeviceId
        var provider = new OllamaCacheModelProvider(new OllamaModelStore());
        foreach (var model in (models ?? $"{run.Small},{run.Large}").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (await provider.ResolveAsync(model) == null) { Console.WriteLine($"{model} is not in this machine's Ollama cache: `ollama pull {model}` first"); return 3; }
        }
        long vramBefore = M2.NvidiaSmiUsedMb();
        using var context = MLContext.Create().ToContext();
        long deviceTotal = deviceTotalArg ?? run.DeviceTotalBytes;
        var m = await M2.CreateHostAsync(crypto, name, key, verifier, context, backend, deviceId, deviceTotal, shareBytes, run.Red);
        Console.WriteLine($"host: {m.Accelerator!.Name} ({m.Accelerator.AcceleratorType}), device {deviceId} total {deviceTotal >> 20} MB, initial budget {m.Registry!.GetState().BudgetBytes >> 20} MB; VRAM before {vramBefore} MB");
        M2.InitChat(m, m.Registry, failover: true);
        m.Node.DirectiveReceived += d => Console.WriteLine($"directive: {d.Kind} {d.SkillKey}{(d.Kind == HiveDirectiveKind.SetBudget ? $" {d.BudgetBytes >> 20} MB" : "")}");
        string reason = "stop";
        try
        {
            m.Connector = Connector(crypto, m, tracker, s => Console.WriteLine($"session with {s} (authenticated)"));
            m.Coordinator.Start();
            m.Node.Start();
            await m.Connector.StartAsync();
            Console.WriteLine($"joined the tracker room; serving (stop: {Path.Combine(dir, "stop")} with the run id, or Ctrl+C)");

            string diePath = Path.Combine(dir, "die-" + name), stopPath = Path.Combine(dir, "stop");
            bool dieIgnored = false;
            while (true)
            {
                if (stopping.IsCancellationRequested) { reason = "Ctrl+C"; break; }
                if (TryReadText(diePath) == run.Run)
                {
                    if (run.Red == "die")
                    {
                        if (!dieIgnored) Console.WriteLine("die file seen: IGNORED (red-check run: the failover scenario must fail)");
                        dieIgnored = true;
                    }
                    else
                    {
                        // A crash: no Swarm goodbye, no tracker "stopped", no cleanup; the far ends must detect the silence.
                        Console.WriteLine("die file seen: killing this process now (no goodbye)");
                        Console.Out.Flush();
                        Process.GetCurrentProcess().Kill();
                    }
                }
                if (TryReadText(stopPath) == run.Run) { reason = "stop file"; break; }
                if (ReadRoot(dir) is { } now && now.Run != run.Run) { reason = $"a newer run ({now.Run}) began: restart this peer for it"; break; }
                await Task.Delay(100);
            }
        }
        catch (Exception ex) { reason = $"error {ex.GetType().Name}: {ex.Message}"; Console.WriteLine(ex); }
        Console.WriteLine($"stopping ({reason})");
        m.Node.Dispose();
        m.Coordinator.Dispose();
        foreach (var s in m.Sessions.Values) s.Close();
        if (m.Connector != null) await m.Connector.DisposeAsync();
        await M2.DisposeModelsAsync(m);
        int residentAfter;
        try { residentAfter = m.Residency?.Resident.Count ?? 0; } catch (Exception) { residentAfter = -1; }
        long vramAfter = -1;
        for (int i = 0; i < 20; i++)
        {
            vramAfter = M2.NvidiaSmiUsedMb();
            if (vramAfter <= vramBefore + 300) break;
            await Task.Delay(500);
        }
        Console.WriteLine($"stopped: {residentAfter} model(s) resident after dispose; VRAM {vramAfter} MB (before {vramBefore} MB; other processes on the card count too)");
        WriteAtomic(Path.Combine(dir, "peers", name + ".done"), JsonSerializer.SerializeToUtf8Bytes(new PeerDone(run.Run, name, reason, residentAfter, vramBefore, vramAfter), J));
        return reason.StartsWith("error") ? 1 : 0;
    }

    // ======================================================================================================== hive-m2-remote

    /// <summary>
    /// `hive-m2-remote --tracker ws://host:5590/announce --enroll dir --expect N [--local-peers k] [--backend cuda|opencl|cpu] [--device-id id] [--small m]
    /// [--large m] [--red setbudget|die|failover] [--wait-minutes n]`: the coordinating client C of a multi-machine M2 run. Writes the run's root.pub (the
    /// root's private key stays in this process), waits for N peer keys, signs the registry (C first: it holds the lease and plans; then its k in-process
    /// peers L1..Lk and the enrolled peers), joins, checks the mesh, measures the RTT to each peer process over its Swarm session, runs M2Scenarios (the
    /// single-skill shares, placement and greedy text, local route, stale placement, the die-file failover on a peer process, the last round) and stops the
    /// peers. In-process peers advertise SpeedFactor 0.5 so the planner prefers the peer processes (the failover's victim must be one).
    /// Red-checks: `setbudget` (every host ignores SetBudget: (0) and (1)'s share checks fail), `die` (the peers ignore their die file: (4) fails),
    /// `failover` (C's router does not fail over: (4) fails).
    /// </summary>
    public static async Task<int> RemoteAsync(string[] args)
    {
        string? tracker = null, dir = null, red = null;
        string small = "smollm2:360m-instruct-q8_0", large = "qwen3:1.7b-q8_0", backend = "cuda", localDeviceId = "m2-remote-device";
        int expect = -1, localPeers = 0;
        double waitMinutes = 15;
        for (int i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--tracker": tracker = args[++i]; break;
                case "--enroll": dir = args[++i]; break;
                case "--expect": expect = int.Parse(args[++i]); break;
                case "--local-peers": localPeers = int.Parse(args[++i]); break;
                case "--backend": backend = args[++i]; break;
                case "--device-id": localDeviceId = args[++i]; break;
                case "--small": small = args[++i]; break;
                case "--large": large = args[++i]; break;
                case "--red": red = args[++i]; break;
                case "--wait-minutes": waitMinutes = double.Parse(args[++i], System.Globalization.CultureInfo.InvariantCulture); break;
                default: Console.WriteLine($"unknown argument {args[i]}"); return 2;
            }
        }
        if (tracker == null || dir == null || expect < 1) { Console.WriteLine("hive-m2-remote needs --tracker, --enroll and --expect N (N >= 1)"); return 2; }
        if (red is not (null or "setbudget" or "die" or "failover")) { Console.WriteLine("--red: setbudget, die or failover"); return 2; }
        if (expect + localPeers < 2) { Console.WriteLine("the scenarios need at least two serving peers (--expect plus --local-peers)"); return 2; }
        dir = Path.GetFullPath(dir);
        Directory.CreateDirectory(Path.Combine(dir, "peers"));
        Directory.CreateDirectory(Path.Combine(dir, "logs"));
        using var log = Tee(Path.Combine(dir, "logs", "remote.log"));
        int failures = 0;
        void Check(bool ok, string what) { Console.WriteLine($"TEST: {what.Replace('|', '/').ReplaceLineEndings(" ")}|{(ok ? "PASS" : "FAIL")}"); if (!ok) failures++; }
        if (red != null) Console.WriteLine($"RED-CHECK RUN: --red {red} (the checks it targets are expected to FAIL)");
        var clock = Stopwatch.StartNew();
        var crypto = new DotNetCrypto();
        string runId = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + Convert.ToHexString(Guid.NewGuid().ToByteArray())[..6].ToLowerInvariant();
        Console.WriteLine($"hive-m2-remote run {runId} on {Environment.MachineName}: tracker {tracker}, folder {dir}, expecting {expect} peer process(es) + {localPeers} in this process");

        // A previous run's registry, die and stop files must never reach this run's peers (theirs carry the old run id anyway).
        foreach (var f in new[] { "registry.signed", "stop" }) TryDelete(Path.Combine(dir, f));
        foreach (var f in Directory.EnumerateFiles(dir, "die-*")) TryDelete(f);
        Console.CancelKeyPress += (_, e) => { try { WriteAtomic(Path.Combine(dir, "stop"), Encoding.UTF8.GetBytes(runId)); } catch { } };

        var members = new List<M2Member>();
        var remote = new List<(PeerPub Pub, string Id)>();
        M2Run? scen = null;
        using var context = MLContext.Create().ToContext();
        using var probeAcc = MLContext.CreateCpuAccelerator(context);
        // C's sizer: the provider's estimates on this machine's Ollama cache, on the CPU accelerator (nothing ever loads on it).
        await using var sizer = new ModelRegistry(new OllamaCacheModelProvider(new OllamaModelStore()), probeAcc, 4096);
        long vramBefore = M2.NvidiaSmiUsedMb();
        try
        {
            long sizeSmall = (await SpawnDevAiHiveHost.SkillAsync(sizer, small)).Models[0].Bytes;
            long sizeLarge = (await SpawnDevAiHiveHost.SkillAsync(sizer, large)).Models[0].Bytes;
            int hosts = expect + localPeers;
            long evenShare = sizeLarge + sizeSmall / 2;   // an even share holds the large model (or the small one) but not both
            long deviceTotal = hosts * evenShare;
            Console.WriteLine($"skills: {small} {sizeSmall >> 20} MB, {large} {sizeLarge >> 20} MB; {hosts} hosts share one DeviceId whose hive total is {deviceTotal >> 20} MB (even share {evenShare >> 20} MB)");

            // ---- the run: root key in memory, its public half and the run's settings in root.pub
            var root = await SwarmKey.GenerateAsync(crypto);
            var hiveId = await SwarmKey.HiveIdAsync(crypto, root.PublicKey);
            WriteAtomic(Path.Combine(dir, "root.pub"), JsonSerializer.SerializeToUtf8Bytes(
                new RootInfo(runId, Convert.ToBase64String(root.PublicKey), deviceTotal, red, small, large, Environment.MachineName), J));
            Console.WriteLine($"wrote root.pub; waiting up to {waitMinutes:F0} min for {expect} peer key(s) in {Path.Combine(dir, "peers")}");

            // ---- enrolment: N peer keys published for THIS run
            var waitClock = Stopwatch.StartNew();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            while (true)
            {
                var pubs = new Dictionary<string, PeerPub>(StringComparer.Ordinal);
                foreach (var f in Directory.EnumerateFiles(Path.Combine(dir, "peers"), "*.pub"))
                {
                    try
                    {
                        if (TryRead(f) is { } b && JsonSerializer.Deserialize<PeerPub>(b, J) is { } p && p.Run == runId && ValidName(p.Name)
                            && Convert.FromBase64String(p.Key).Length == 32 && Path.GetFileNameWithoutExtension(f) == p.Name)
                            pubs[p.Name] = p;
                    }
                    catch (Exception) { /* partial or foreign file: polled again */ }
                }
                foreach (var p in pubs.Values.Where(p => seen.Add(p.Name))) Console.WriteLine($"  peer key: {p.Name} on {p.Machine} (pid {p.Pid}, {p.Backend}) after {waitClock.Elapsed.TotalSeconds:F1} s");
                if (pubs.Count >= expect)
                {
                    remote = pubs.Values.OrderBy(p => p.Name, StringComparer.Ordinal).Take(expect)
                        .Select(p => (p, Convert.ToHexString(Convert.FromBase64String(p.Key)).ToLowerInvariant())).ToList();
                    if (pubs.Count > expect) Console.WriteLine($"  {pubs.Count} keys for this run, {expect} expected: enrolling {string.Join(", ", remote.Select(x => x.Pub.Name))}");
                    break;
                }
                if (waitClock.Elapsed.TotalMinutes > waitMinutes) throw new TimeoutException($"{pubs.Count} of {expect} peer keys within {waitMinutes:F0} min");
                await Task.Delay(250);
            }
            Check(remote.Select(x => x.Id).Distinct().Count() == expect, $"setup: {expect} peer process(es) published distinct public keys for run {runId} ({waitClock.Elapsed.TotalSeconds:F1} s)");

            // ---- the registry: C first (Coordinator, top rank: it holds the lease and plans), then the in-process peers, then the enrolled ones
            var cKey = await SwarmKey.GenerateAsync(crypto);
            var localKeys = new List<SwarmKey>();
            for (int i = 0; i < localPeers; i++) localKeys.Add(await SwarmKey.GenerateAsync(crypto));
            var entries = new List<SwarmMember> { new(cKey.PublicKey, SwarmRole.Coordinator, 1000, "C", 1) };
            for (int i = 0; i < localPeers; i++) entries.Add(new(localKeys[i].PublicKey, SwarmRole.Coordinator, (ushort)(500 - i), $"L{i + 1}", 1));
            for (int i = 0; i < remote.Count; i++) entries.Add(new(Convert.FromBase64String(remote[i].Pub.Key), SwarmRole.Coordinator, (ushort)(400 - i), remote[i].Pub.Name, 1));
            if (entries.Select(e => e.Label).Distinct(StringComparer.Ordinal).Count() != entries.Count) throw new InvalidOperationException("member names collide (peer names must not be C or L<n>)");
            var reg = await SwarmRegistry.CreateSignedAsync(root, hiveId, 1, entries.ToArray(), new[] { new SwarmOwner(root.PublicKey, "root", 1) }, Array.Empty<SwarmRevocation>());
            async Task<RegistryVerifier> VerifierAsync()
            {
                var v = new RegistryVerifier(crypto, hiveId, root.PublicKey);
                if (await v.AcceptAsync(reg.ToWire()) != RegistryDecision.Accepted) throw new Exception("the registry was rejected");
                return v;
            }
            WriteAtomic(Path.Combine(dir, "registry.signed"), reg.ToWire());
            Console.WriteLine($"signed registry seq 1 ({entries.Count} members: {string.Join(", ", entries.Select(e => e.Label))}) -> registry.signed");

            // ---- members in this process: C, then the local peers (each its own accelerator), each with its own connector
            var C = M2.CreateClient(crypto, "C", cKey, await VerifierAsync());
            members.Add(C);
            for (int i = 0; i < localPeers; i++)
            {
                var lp = await M2.CreateHostAsync(crypto, $"L{i + 1}", localKeys[i], await VerifierAsync(), context, backend, localDeviceId, deviceTotal, null, red, speedFactor: 0.5);
                members.Add(lp);
                Console.WriteLine($"  L{i + 1}: {lp.Accelerator!.Name} ({lp.Accelerator.AcceleratorType}), device {localDeviceId}");
            }
            foreach (var mm in members) M2.InitChat(mm, sizer, failover: !(red == "failover" && mm.Name == "C"));
            foreach (var mm in members)
            {
                string who = mm.Name;
                mm.Connector = Connector(crypto, mm, tracker, s => Console.WriteLine($"  {who}: session with {s}"));
                mm.Coordinator.Start();
                mm.Node.Start();
                await mm.Connector.StartAsync();
            }
            var names = entries.ToDictionary(e => Convert.ToHexString(e.DevicePublicKey).ToLowerInvariant(), e => e.Label, StringComparer.Ordinal);
            string NameOf(string id) => names.TryGetValue(id, out var n) ? n : id[..8];
            var views = new List<IM2Peer>();
            foreach (var lp in members.Where(x => x.Host != null)) views.Add(new LocalM2Peer(lp));
            foreach (var (pub, id) in remote)
            {
                string peerName = pub.Name;
                views.Add(new RemoteM2Peer(C, peerName, id, () => WriteAtomic(Path.Combine(dir, "die-" + peerName), Encoding.UTF8.GetBytes(runId))));
            }

            // ---- the mesh: every member has a session to every other, and all agree C holds the lease
            var all = entries.Select(e => e.Label).ToList();
            List<M2State> meshStates = new();
            var meshClock = Stopwatch.StartNew();
            bool meshed = await M2.WaitUntilAsync(async () =>
            {
                if (!C.Coordinator.IsCoordinator || all.Any(n => n != "C" && !C.Sessions.ContainsKey(n))) return false;
                meshStates = (await Task.WhenAll(views.Select(v => v.StateAsync()))).ToList();
                return meshStates.All(s => s.Coordinator == C.Id && all.Where(n => n != s.Name).All(s.SessionsTo.Contains));
            }, TimeSpan.FromSeconds(120), pollMs: 500);
            foreach (var s in meshStates) Console.WriteLine($"  {s.Name} on {s.Machine}: {s.Backend}, device {s.DeviceId}, sessions to [{string.Join(",", s.SessionsTo)}], lease holder {NameOf(s.Coordinator ?? "?")}");
            Check(meshed, $"setup: {all.Count} members meshed through the tracker ({all.Count * (all.Count - 1) / 2} sessions), and all agree C (ranked first, no host) holds the Swarm lease ({meshClock.Elapsed.TotalSeconds:F1} s)");
            if (!meshed) throw new InvalidOperationException("the mesh did not form");
            Check(meshStates.Select(s => s.DeviceId).Distinct().Count() == 1 && meshStates[0].DeviceId != null,
                $"setup: every host advertises the same DeviceId ({string.Join(", ", meshStates.Select(s => $"{s.Name}={s.DeviceId}"))}), so the device's shares apply");

            // ---- the network: RTT to each peer process over its Swarm session (a gate-control ping: one small message each way)
            foreach (var v in views.OfType<RemoteM2Peer>())
            {
                var rtts = new List<double>();
                for (int i = 0; i < 21; i++) { double ms = await v.PingAsync(); if (i > 0) rtts.Add(ms); }   // the first warms the path
                rtts.Sort();
                Console.WriteLine($"RTT C -> {v.Name} over its Swarm session: min {rtts[0]:F1} ms, median {rtts[rtts.Count / 2]:F1} ms, max {rtts[^1]:F1} ms ({rtts.Count} pings)");
            }

            scen = new M2Run
            {
                C = C, Peers = views, Small = small, Large = large,
                SkillS = await sizer.AssignmentIdAsync(new ModelRef(small)), SkillL = await sizer.AssignmentIdAsync(new ModelRef(large)),
                DeviceTotal = deviceTotal, InitialShare = deviceTotal / 2, Check = Check, NameOf = NameOf,
            };
            await M2Scenarios.RunAsync(scen);
        }
        catch (Exception ex)
        {
            Check(false, $"the gate ran to the end ({ex.GetType().Name}: {ex.Message})");
            Console.WriteLine(ex);
        }
        finally
        {
            int issued = scen?.Issued ?? 0, completed = scen?.Completed ?? 0;
            Console.WriteLine($"  requests: {completed} of {issued} completed");
            Check(issued > 0 && completed == issued, $"(5) no request lost: {completed} of {issued} completed");
            // Stop the run's peers, then wait for each live one's exit report.
            WriteAtomic(Path.Combine(dir, "stop"), Encoding.UTF8.GetBytes(runId));
            var live = remote.Where(x => scen?.Peers.FirstOrDefault(p => p.Name == x.Pub.Name) is not { Killed: true }).Select(x => x.Pub.Name).ToList();
            var dones = new Dictionary<string, PeerDone>(StringComparer.Ordinal);
            await M2.WaitUntilAsync(() =>
            {
                foreach (var n in live)
                    if (!dones.ContainsKey(n) && TryRead(Path.Combine(dir, "peers", n + ".done")) is { } b)
                        try { if (JsonSerializer.Deserialize<PeerDone>(b, J) is { } d && d.Run == runId) dones[n] = d; } catch (Exception) { }
                return dones.Count == live.Count;
            }, TimeSpan.FromSeconds(90));
            foreach (var d in dones.Values) Console.WriteLine($"  {d.Name} stopped: {d.Reason}; {d.ResidentAfter} resident after dispose; VRAM on its machine {d.VramAfterMb} MB (before {d.VramBeforeMb} MB)");
            if (live.Count > 0)
                Check(dones.Count == live.Count && dones.Values.All(d => d.Reason == "stop file" && d.ResidentAfter == 0),
                    $"every surviving peer process ({string.Join(", ", live)}) stopped on the run's stop file and released its models");
            foreach (var mm in members)
            {
                mm.Node.Dispose();
                mm.Coordinator.Dispose();
                foreach (var s in mm.Sessions.Values) s.Close();
                if (mm.Connector != null) await mm.Connector.DisposeAsync();
                await M2.DisposeModelsAsync(mm);
            }
        }
        long vramAfter = M2.NvidiaSmiUsedMb();
        Console.WriteLine($"VRAM on this machine: {vramAfter} MB after (before {vramBefore} MB; peer processes on this card count too)");
        if (scen != null)
        {
            Console.WriteLine($"TIMING: total {clock.Elapsed.TotalSeconds:F1} s; " + string.Join("; ", scen.Timings.Select(t => $"{t.Phase} {t.Seconds:F1} s")));
            if (scen.FailoverDetectMs >= 0) Console.WriteLine($"TIMING: failover detected {scen.FailoverDetectMs:F0} ms after the die file was written (includes the peer's 100 ms poll)");
        }
        Console.WriteLine($"RESULTS: Failed: {failures} ({clock.Elapsed.TotalSeconds:F1} s)");
        return failures;
    }

    // ======================================================================================================== shared

    /// <summary>The member's connector: each authenticated session is wired (lease, Hive, SpawnDev.AI, chat router, gate control) under the peer's registry label, then started.</summary>
    private static SwarmConnector Connector(IPortableCrypto crypto, M2Member m, string tracker, Action<string> onSession)
    {
        var connector = new SwarmConnector(crypto, m.Key, m.Verifier, tracker)
        {
            OnSession = s =>
            {
                var label = m.Verifier.Current?.Members.FirstOrDefault(x => x.DevicePublicKey.AsSpan().SequenceEqual(s.PeerDevicePublicKey))?.Label
                    ?? Convert.ToHexString(s.PeerDevicePublicKey)[..8].ToLowerInvariant();
                M2.WireEnd(m, label, s);
                _ = s.Closed.ContinueWith(t => Console.WriteLine($"  {m.Name}: session with {label} closed: {t.Result} {s.CloseDetail}"), TaskScheduler.Default);
                s.Start();
                onSession(label);
                return Task.CompletedTask;
            },
        };
        connector.OnHandshakeFailed += r => Console.WriteLine($"  {m.Name}: handshake failed: {r.Failure} ({r.Detail})");
        return connector;
    }

    private static bool ValidName(string n) => n.Length is > 0 and <= 40 && n.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') && n is not ("C" or "self")
        && !(n.Length > 1 && n[0] == 'L' && n[1..].All(char.IsAsciiDigit));

    private static RootInfo? ReadRoot(string dir)
    {
        try { return TryRead(Path.Combine(dir, "root.pub")) is { } b ? JsonSerializer.Deserialize<RootInfo>(b, J) : null; }
        catch (Exception) { return null; }   // partial or foreign: polled again
    }

    /// <summary>Write under a temporary name in the same folder, then rename into place (a reader on another machine never sees a partial file).</summary>
    private static void WriteAtomic(string path, byte[] bytes)
    {
        var tmp = path + ".tmp-" + Convert.ToHexString(Guid.NewGuid().ToByteArray())[..8];
        File.WriteAllBytes(tmp, bytes);
        File.Move(tmp, path, overwrite: true);
    }

    private static byte[]? TryRead(string path)
    {
        try { return File.Exists(path) ? File.ReadAllBytes(path) : null; }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    private static string? TryReadText(string path) => TryRead(path) is { } b ? Encoding.UTF8.GetString(b).Trim() : null;

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// <summary>Console output also to <paramref name="path"/> (appended, timestamped lines), so a peer on another machine leaves its log in the shared folder.</summary>
    private static IDisposable Tee(string path)
    {
        var file = new StreamWriter(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite)) { AutoFlush = true };
        var original = Console.Out;
        Console.SetOut(TextWriter.Synchronized(new TeeWriter(original, file)));
        return new Restore(() => { Console.SetOut(original); file.Dispose(); });
    }

    private sealed class TeeWriter(TextWriter console, TextWriter file) : TextWriter
    {
        private bool _lineStart = true;
        public override Encoding Encoding => Encoding.UTF8;
        public override void Write(char value)
        {
            console.Write(value);
            if (_lineStart) { file.Write(DateTime.Now.ToString("HH:mm:ss.fff ")); _lineStart = false; }
            file.Write(value);
            if (value == '\n') _lineStart = true;
        }
        public override void Write(string? value) { if (value != null) foreach (var c in value) Write(c); }
        public override void WriteLine(string? value) { Write(value); Write(Environment.NewLine); }
        public override void Flush() { console.Flush(); file.Flush(); }
    }

    private sealed class Restore(Action a) : IDisposable { public void Dispose() => a(); }
}
