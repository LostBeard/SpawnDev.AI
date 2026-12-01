using System.Diagnostics;
using ILGPU;
using ILGPU.Runtime;
using SpawnDev.AI;
using SpawnDev.AI.Hive;
using SpawnDev.AI.Server;
using SpawnDev.Hive;
using SpawnDev.Hive.Planning;
using SpawnDev.Hive.Wire;
using SpawnDev.ILGPU.ML;
using SpawnDev.SpawnJS.Cryptography;
using SpawnDev.Swarm.Identity;
using SpawnDev.Swarm.Registry;
using SpawnDev.Swarm.Transport;

/// <summary>
/// SpawnDev.Hive M2 with SpawnDev.AI's host (PLAN-Hive, "Then the real-model M2"): the pattern of Seven's in-process M2 gate (SpawnDev.Hive repo,
/// HiveTestBase.GateTests.cs: SwarmLink meshes, real SwarmCoordinators, a HiveNode per member), with SpawnDevAiHiveHost over a real Managed ModelRegistry and
/// real models instead of the timed test host, and HiveChatRouter's hive mode as the client.
/// <para>
/// `hive-m2-test [cuda|opencl|cpu] [--small m] [--large m] [--red failover|budget|setbudget]`: FOUR members in this process over real SpawnDev.RTC: a client C
/// (no host: it only routes, and it ranks first, so it holds the Swarm lease and plans) and three serving peers P1-P3, each its own accelerator with a Managed
/// registry and SpawnDevAiHiveHost. All three hosts share one DeviceId whose hive total is three times (large model + half the small one): each host's even
/// share holds one of the two models, not both, so the planner must spread them (finding F), and the hosts start at the default share (half the device),
/// so the coordinator's SetBudget must bring each to its third. Two skills: the small model (default smollm2:360m-instruct-q8_0) and the large one (default
/// qwen3:1.7b-q8_0). The scenarios are M2Scenarios (HiveM2Shared.cs), shared with the multi-machine gate hive-m2-remote:
/// (0) single-skill demand: only the large skill is asked for, and SetBudget alone separates the hosts on the shared DeviceId (holder: held + an equal part
/// of the free rest; the others: that part);
/// (1) the client's requests for both skills are served by the peers the placement names, after the coordinator's Load directives landed there, with the
/// direct router call's greedy text; the two skills are on different peers; each host applied the SetBudget shares (the first one a third of the device) and
/// holds no more than its budget;
/// (2) a peer that holds a skill routes its own request for it to ITSELF (HiveRoute.Session null, served in process through its own router, not over Swarm),
/// and its request for the other skill to the peer holding it, both with the direct text;
/// (3a) a stale placement: the large skill unloaded SILENTLY (the holder's adverts frozen by GateHost, so the coordinator's view is stale for certain), the
/// next request is refused 409 there, reported stale, and served after a newer placement (red-checked by a mutation build: HiveChatRouter without its
/// ReportStale calls fails it); (3b) a normal unload: the request is served by a peer the newer placement names, in 1 or 2 sends;
/// (4) the peer holding the small skill is killed mid-stream (its node, coordinator and every link closed: the ABORT path): the stream fails over and resumes
/// on the peer the skill is re-placed on, the caller's ONE stream is the direct greedy text (red-check `--red failover`: Failover off, the call fails);
/// the skill is placed on a live peer that got its Load directive; the survivors' budgets follow the new shares;
/// (5) every request issued completed (no request lost), and VRAM returns to the baseline.
/// `--red budget`: the hosts do not share a DeviceId, so the shares of a shared device never apply and (0)/(1)'s share checks fail.
/// `--red setbudget`: the hosts take SetBudget directives and do not apply them (IgnoreSetBudgetHost), so (0)/(1)'s share checks fail.
/// </para>
/// <para>`hive-m2-unit`: SpawnDevAiHiveHost's mapping on a CPU registry (nothing loads): the state, SetBudget, refusals, a failed load, skills; HiveLoopback.</para>
/// Run with -c Release.
/// </summary>
internal static class HiveM2Gate
{
    // ======================================================================================================== hive-m2-test

    public static async Task<int> RunAsync(string[] args)
    {
        string which = "cuda", small = "smollm2:360m-instruct-q8_0", large = "qwen3:1.7b-q8_0";
        string? red = null;
        for (int i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--small": small = args[++i]; break;
                case "--large": large = args[++i]; break;
                case "--red": red = args[++i]; break;
                default: which = args[i]; break;
            }
        }
        int failures = 0;
        void Check(bool ok, string what) { Console.WriteLine($"TEST: {what.Replace('|', '/').ReplaceLineEndings(" ")}|{(ok ? "PASS" : "FAIL")}"); if (!ok) failures++; }
        if (red != null) Console.WriteLine($"RED-CHECK RUN: --red {red} (the checks it targets are expected to FAIL)");
        long vramBefore = M2.NvidiaSmiUsedMb();
        Console.WriteLine($"VRAM before: {vramBefore} MB (nvidia-smi)");
        var clock = Stopwatch.StartNew();
        var crypto = new DotNetCrypto();
        var members = new List<M2Member>();
        M2Member M(string n) => members.Single(m => m.Name == n);
        string NameOf(string id) => members.FirstOrDefault(m => m.Id == id)?.Name ?? id[..8];
        var allLinks = new List<SwarmLink>();
        M2Run? run = null;

        using var context = MLContext.Create().ToContext();
        try
        {
            // ---- setup: keys, a registry with C first (it coordinates), three peers with their own accelerator, registry and host
            var root = await SwarmKey.GenerateAsync(crypto);
            var hiveId = await SwarmKey.HiveIdAsync(crypto, root.PublicKey);
            var names = new[] { "C", "P1", "P2", "P3" };
            var keys = new List<SwarmKey>();
            foreach (var _ in names) keys.Add(await SwarmKey.GenerateAsync(crypto));
            var reg = await SwarmRegistry.CreateSignedAsync(root, hiveId, 1,
                names.Select((n, i) => new SwarmMember(keys[i].PublicKey, SwarmRole.Coordinator, (ushort)(40 - i * 10), n, 1)).ToArray(),
                new[] { new SwarmOwner(root.PublicKey, "root", 1) }, Array.Empty<SwarmRevocation>());

            // Sizes first (one registry's view: the provider's estimates; nothing loads), for the shared device's hive total.
            long sizeSmall, sizeLarge;
            {
                using var probeAcc = MLContext.CreateCpuAccelerator(context);
                await using var probe = new ModelRegistry(new OllamaCacheModelProvider(new OllamaModelStore()), probeAcc, 4096);
                sizeSmall = (await SpawnDevAiHiveHost.SkillAsync(probe, small)).Models[0].Bytes;
                sizeLarge = (await SpawnDevAiHiveHost.SkillAsync(probe, large)).Models[0].Bytes;
            }
            long third = sizeLarge + sizeSmall / 2;   // an even share holds the large model (or the small one) but not both
            long deviceTotal = 3 * third;
            Console.WriteLine($"skills: {small} {sizeSmall >> 20} MB, {large} {sizeLarge >> 20} MB; shared hive device total {deviceTotal >> 20} MB (a third: {third >> 20} MB)");

            for (int i = 0; i < names.Length; i++)
            {
                var v = new RegistryVerifier(crypto, hiveId, root.PublicKey);
                if (await v.AcceptAsync(reg.ToWire()) != RegistryDecision.Accepted) throw new Exception("registry rejected");
                if (names[i] == "C") { members.Add(M2.CreateClient(crypto, "C", keys[i], v)); continue; }
                var m = await M2.CreateHostAsync(crypto, names[i], keys[i], v, context, which,
                    red == "budget" ? "m2-gate-device-" + names[i] : "m2-gate-device", deviceTotal, initialShare: null, red);
                members.Add(m);
                Console.WriteLine($"  {m.Name}: {m.Accelerator!.Name} ({m.Accelerator.AcceleratorType}), initial budget {m.Registry!.GetState().BudgetBytes >> 20} MB (half the hive device)");
            }
            // Each member's hive-mode chat router: skills from a peer's registry view (C has none: it asks P1's provider for the assignment id and size).
            var sizer = M("P1").Registry!;
            foreach (var m in members) M2.InitChat(m, sizer, failover: red != "failover");

            // ---- the mesh: every pair over real RTC; each end: coordinator, Hive node, SpawnDev.AI binding (serve where it hosts), the chat router's client
            for (int a = 0; a < members.Count; a++)
                for (int b = a + 1; b < members.Count; b++)
                {
                    var (x, y) = (members[a], members[b]);
                    var link = await SwarmLink.ConnectAsync(crypto, x.Key, x.Verifier, y.Key, y.Verifier);
                    x.Links.Add((link, true)); y.Links.Add((link, false)); allLinks.Add(link);
                    M2.WireEnd(x, y.Name, link.A);
                    M2.WireEnd(y, x.Name, link.B);
                    link.A.Start(); link.B.Start();
                }
            foreach (var m in members) { m.Coordinator.Start(); m.Node.Start(); }
            var cKey = M("C").Key.PublicKey;
            bool agreed = await M2.WaitUntilAsync(() => M("C").Coordinator.IsCoordinator
                && members.All(m => m.Coordinator.Coordinator is byte[] k && k.AsSpan().SequenceEqual(cKey)), TimeSpan.FromSeconds(20));
            Check(agreed, $"setup: four members meshed over real RTC (6 links), and all agree C (ranked first, no host) holds the Swarm lease ({clock.Elapsed.TotalSeconds:F1} s)");
            if (!agreed) return failures;

            run = new M2Run
            {
                C = M("C"),
                Peers = members.Where(m => m.Host != null).Select(m => (IM2Peer)new LocalM2Peer(m)).ToList(),
                Small = small, Large = large,
                SkillS = await sizer.AssignmentIdAsync(new ModelRef(small)), SkillL = await sizer.AssignmentIdAsync(new ModelRef(large)),
                DeviceTotal = deviceTotal, InitialShare = deviceTotal / 2,
                Check = Check, NameOf = NameOf,
            };
            await M2Scenarios.RunAsync(run);
        }
        catch (Exception ex)
        {
            Check(false, $"the gate ran to the end ({ex.GetType().Name}: {ex.Message})");
            Console.WriteLine(ex);
        }
        finally
        {
            int issued = run?.Issued ?? 0, completed = run?.Completed ?? 0;
            Console.WriteLine($"  requests: {completed} of {issued} completed");
            Check(issued > 0 && completed == issued, $"(5) no request lost: {completed} of {issued} completed");
            foreach (var m in members.Where(m => !m.Killed)) M2.Kill(m);
            foreach (var l in allLinks) l.Dispose();
            foreach (var m in members) await M2.DisposeModelsAsync(m);
        }
        long vramAfter = -1;
        for (int i = 0; i < 20; i++)
        {
            vramAfter = M2.NvidiaSmiUsedMb();
            if (vramAfter <= vramBefore + 300) break;
            await Task.Delay(500);
        }
        Console.WriteLine($"VRAM after: {vramAfter} MB (before {vramBefore} MB)");
        if (which == "cuda") Check(vramBefore >= 0 && vramAfter >= 0 && vramAfter <= vramBefore + 300, $"(5) VRAM back to the baseline after the gate ({vramAfter} MB vs {vramBefore} MB before)");
        Console.WriteLine($"RESULTS: Failed: {failures} ({clock.Elapsed.TotalSeconds:F1} s)");
        return failures;
    }

    // ======================================================================================================== hive-m2-unit

    /// <summary>
    /// `hive-m2-unit [model]`: SpawnDevAiHiveHost on a CPU registry (nothing loads): CreateAsync refuses an OnDemand registry and applies the default share (half
    /// the device total); the state maps the budget, the device id, total and free (-1 on CPU), set-budget support, Cached and an empty queue; SetBudget applies
    /// (Ready, Changed raised, the residency's budget) and a zero budget Fails; a Turns skill Fails; a strict Load that does not fit is Refused with nothing assigned,
    /// also when its mayEvict names an id that is no assignment (filtered, not a 400); a load whose adapter directory does not exist Fails and the skill is in
    /// FailedSkills; Unload of something not held is Ready; SkillAsync's key, model key and bytes; RecommendedDeviceId is stable; HiveLoopback serves a request.
    /// </summary>
    public static async Task<int> RunUnitAsync(string[] args)
    {
        string model = args.Length > 1 ? args[1] : "smollm2:360m-instruct-q8_0";
        int failures = 0;
        void Check(bool ok, string what) { Console.WriteLine($"TEST: {what.Replace('|', '/').ReplaceLineEndings(" ")}|{(ok ? "PASS" : "FAIL")}"); if (!ok) failures++; }
        using var context = MLContext.Create().ToContext();
        using var acc = MLContext.CreateCpuAccelerator(context);
        await using var residency = new ModelResidency(acc);
        await using var registry = new ModelRegistry(new OllamaCacheModelProvider(new OllamaModelStore()), acc, 8192, residency);
        var router = new AiApiRouter(new AiChatEngine(registry));
        string id = await registry.Provider.ResolveAsync(model) ?? throw new FileNotFoundException(model);
        long estimate = await registry.Provider.EstimateDeviceBytesAsync(id, 8192);

        InvalidOperationException? onDemand = null;
        try { await SpawnDevAiHiveHost.CreateAsync(registry, acc); } catch (InvalidOperationException ex) { onDemand = ex; }
        Check(onDemand != null, $"CreateAsync refuses an OnDemand registry ({onDemand?.Message})");

        await registry.SetModeAsync(ResidencyMode.Managed);
        using var host = await SpawnDevAiHiveHost.CreateAsync(registry, acc, new SpawnDevAiHiveHostOptions { DeviceId = "unit-device" });
        int changed = 0;
        host.Changed += () => Interlocked.Increment(ref changed);
        var st = await host.GetStateAsync();
        Console.WriteLine($"  state: backend {st.Backend}, budget {st.BudgetBytes >> 20} MB, device {st.DeviceId} total {st.DeviceTotalBytes >> 20} MB free {st.DeviceFreeBytes}, " +
            $"set-budget {st.SupportsSetBudget}, cached {st.Cached.Count}, queue {st.QueueDepth}");
        Check(st.BudgetBytes == acc.MemorySize / 2 && residency.BudgetBytes == acc.MemorySize / 2 && st.DeviceTotalBytes == acc.MemorySize,
            "until a share arrives the host applies and advertises half the device (never the whole card), and the device total is the accelerator's");
        Check(st.DeviceId == "unit-device" && st.DeviceFreeBytes == -1 && st.SupportsSetBudget && st.Backend == $"{acc.AcceleratorType}/{acc.Name}",
            "the advert carries the app's DeviceId, set-budget support, the backend string, and -1 device-wide free memory on a backend that cannot say (CPU)");
        Check(st.Resident.Count == 0 && st.QueueDepth == 0 && st.FailedSkills.Count == 0 && st.Cached.Contains(id), $"nothing resident or queued, and Cached lists {id}");

        var skill = await host.SkillAsync(model);
        Check(skill.Key == id && skill.Models.Count == 1 && skill.Models[0].Key == id && skill.Models[0].Bytes == estimate && skill.FitMode == HiveFitMode.Sum,
            $"SkillAsync: key and model key are the assignment id {id}, bytes the provider's estimate ({estimate >> 20} MB), fit mode Sum");

        int c0 = changed;
        var set = await host.SetBudgetAsync(3_000_000_000);
        st = await host.GetStateAsync();
        Check(set.Status == HiveAckStatus.Ready && residency.BudgetBytes == 3_000_000_000 && st.BudgetBytes == 3_000_000_000 && changed > c0
            && host.BudgetsApplied.SequenceEqual(new[] { 3_000_000_000L }),
            "SetBudget applies the share to the residency (Ready), the state advertises it, Changed is raised");
        var zero = await host.SetBudgetAsync(0);
        Check(zero.Status == HiveAckStatus.Failed && residency.BudgetBytes == 3_000_000_000, $"a zero budget Fails and changes nothing ({zero.Reason})");

        var turns = await host.LoadAsync(skill with { FitMode = HiveFitMode.Turns }, new[] { id }, null, null, CancellationToken.None);
        Check(turns.Status == HiveAckStatus.Failed && registry.GetState().Assigned.Count == 0, $"a Turns skill Fails: SpawnDev.AI holds a skill's models together ({turns.Reason})");

        long Held() => acc.AllocatedDeviceBytes - acc.ReclaimableDeviceBytes();
        await host.SetBudgetAsync(Held() + estimate / 2);
        c0 = changed;
        var strict = await host.LoadAsync(skill, new[] { id }, Array.Empty<string>(), null, CancellationToken.None);
        var stray = await host.LoadAsync(skill, new[] { id }, new[] { "no-such-model:1b" }, null, CancellationToken.None);
        Check(strict.Status == HiveAckStatus.Refused && strict.Needs is { Count: 0 } && stray.Status == HiveAckStatus.Refused && registry.GetState().Assigned.Count == 0
            && registry.GetState().Resident.Count == 0 && changed > c0,
            $"a strict Load (mayEvict []) that does not fit the budget is Refused with nothing assigned or loaded; a mayEvict id that is no assignment is dropped from the list, not a 400 ({strict.Reason} / {stray.Status}: {stray.Reason})");

        await host.SetBudgetAsync(8_000_000_000);
        var bogusDir = Path.Combine(AppContext.BaseDirectory, "no-such-adapter-dir");
        // SkillAsync sizes a skill and so refuses an adapter it cannot find; a coordinator's skill for it (sized elsewhere) still reaches this host.
        string badId = await registry.AssignmentIdAsync(new ModelRef(model, new[] { new AdapterRef(bogusDir) }));
        var badSkill = new HiveSkill(badId, new[] { new HiveModel(badId, estimate) });
        var bad = await host.LoadAsync(badSkill, new[] { badSkill.Key }, null, null, CancellationToken.None);
        st = await host.GetStateAsync();
        Check(bad.Status == HiveAckStatus.Failed && st.FailedSkills.SequenceEqual(new[] { badSkill.Key }) && st.Resident.Count == 0,
            $"a load that fails (its adapter directory does not exist) Fails, and the skill is in the advert's FailedSkills ({bad.Reason})");
        var notMine = await host.UnloadAsync("no-such-model:1b", new[] { "no-such-model:1b" });
        var unloadBad = await host.UnloadAsync(badSkill.Key, new[] { badSkill.Key });
        Check(notMine.Status == HiveAckStatus.Ready && unloadBad.Status == HiveAckStatus.Ready && registry.GetState().Assigned.Count == 0,
            "Unload of a model this server does not hold is Ready (already gone), and Unload takes the failed assignment off");

        // ExpectLoad: a request for a load the registry was told is about to start (a hive Load directive, before the load registers its assignment) WAITS
        // instead of a 409, and is refused once the announcement ends with nothing assigned. Red-checked: without the wait, the announced request is refused at once.
        {
            static bool NotAssigned(Task t) => t.IsFaulted && t.Exception!.InnerException is ModelNotAssignedException;
            var plain = registry.CheckServableAsync(model);
            bool refusedAtOnce = await Task.WhenAny(plain, Task.Delay(5000)) == plain && NotAssigned(plain);
            registry.ExpectLoad(id);
            var announced = registry.CheckServableAsync(model);
            await Task.WhenAny(announced, Task.Delay(500));
            bool waited = !announced.IsCompleted;
            registry.EndExpectedLoad(id);
            bool refusedAfter = await Task.WhenAny(announced, Task.Delay(5000)) == announced && NotAssigned(announced);
            Check(refusedAtOnce && waited && refusedAfter,
                $"ExpectLoad: with nothing assigned a request is refused at once ({refusedAtOnce}); while a load of {id} is announced it waits (still waiting after 500 ms: {waited}); once the announcement ends with nothing assigned it is refused ({refusedAfter})");
        }

        var did1 = SpawnDevAiHiveHost.RecommendedDeviceId(acc);
        var did2 = SpawnDevAiHiveHost.RecommendedDeviceId(acc);
        Check(did1 == did2 && did1.StartsWith("dev-") && did1.Length == 20, $"RecommendedDeviceId is stable for the accelerator ({did1})");

        var loop = new HiveLoopback(router);
        var version = await loop.Client.SendAsync("GET", "/api/version").WaitAsync(TimeSpan.FromSeconds(10));
        Check(version.Status == 200 && version.Body?.Contains("version") == true, $"HiveLoopback serves a request through the in-process router ({version.Status} {version.Body})");

        await registry.SetModeAsync(ResidencyMode.OnDemand);
        bool nothing = registry.GetState().Resident.Count == 0 && residency.KnownSizes.Count == 0;
        Check(nothing, "unit: nothing was loaded");
        Console.WriteLine($"RESULTS: Failed: {failures}");
        return failures;
    }

}
