using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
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
using SpawnDev.Swarm.Coordination;
using SpawnDev.Swarm.Identity;
using SpawnDev.Swarm.Registry;
using SpawnDev.Swarm.Transport;

/// <summary>
/// SpawnDev.Hive M2 with SpawnDev.AI's host (PLAN-Hive, "Then the real-model M2"): the pattern of Seven's in-process M2 gate (SpawnDev.Hive repo,
/// HiveTestBase.GateTests.cs: SwarmLink meshes, real SwarmCoordinators, a HiveNode per member), with SpawnDevAiHiveHost over a real Managed ModelRegistry and
/// real models instead of the timed test host, and HiveChatRouter's hive mode as the client.
/// <para>
/// `hive-m2-test [cuda|opencl|cpu] [--small m] [--large m] [--red failover|budget]`: FOUR members in this process over real SpawnDev.RTC: a client C (no
/// host: it only routes, and it ranks first, so it holds the Swarm lease and plans) and three serving peers P1-P3, each its own accelerator with a Managed
/// registry and SpawnDevAiHiveHost. All three hosts share one DeviceId whose hive total is three times (large model + half the small one): each host's even
/// share holds one of the two models, not both, so the planner must spread them (finding F), and the hosts start at the default share (half the device),
/// so the coordinator's SetBudget must bring each to its third. Two skills: the small model (default smollm2:360m-instruct-q8_0) and the large one (default
/// qwen3:1.7b-q8_0). Checks:
/// (1) the client's requests for both skills are served by the peers the placement names, after the coordinator's Load directives landed there, with the
/// direct router call's greedy text; the two skills are on different peers; each host applied the SetBudget share (the first one a third of the device) and
/// holds no more than its budget;
/// (2) a peer that holds a skill routes its own request for it to ITSELF (HiveRoute.Session null, served in process through its own router, not over Swarm),
/// and its request for the other skill to the peer holding it, both with the direct text;
/// (3) a stale placement: the large skill unloaded behind the coordinator's back, the next request is refused 409 there, reported stale, and served after a
/// newer placement (red-checked by a mutation build: HiveChatRouter without its ReportStale calls fails it);
/// (4) the peer holding the small skill is killed mid-stream (its node, coordinator and every link closed: the ABORT path): the stream fails over and resumes
/// on the peer the skill is re-placed on, the caller's ONE stream is the direct greedy text (red-check `--red failover`: Failover off, the call fails);
/// the skill is placed on a live peer that got its Load directive; the survivors' budgets follow the new shares;
/// (5) every request issued completed (no request lost), and VRAM returns to the baseline.
/// `--red budget`: the hosts do not share a DeviceId, so no SetBudget arrives and (1)'s budget check fails.
/// </para>
/// <para>`hive-m2-unit`: SpawnDevAiHiveHost's mapping on a CPU registry (nothing loads): the state, SetBudget, refusals, a failed load, skills; HiveLoopback.</para>
/// Run with -c Release.
/// </summary>
internal static class HiveM2Gate
{
    private static readonly JsonSerializerOptions J = new(JsonSerializerDefaults.Web);
    private static readonly TimeSpan Lease = TimeSpan.FromSeconds(2);

    private static HiveNodeOptions NodeOptions() => new()
    {
        AdvertInterval = TimeSpan.FromSeconds(1), DemandInterval = TimeSpan.FromSeconds(1), PlanInterval = TimeSpan.FromSeconds(1),
        AdvertWait = TimeSpan.FromSeconds(1), RetryAfter = TimeSpan.FromSeconds(5), DirectiveResendAfter = TimeSpan.FromSeconds(3),
        // A skill with no request in this window is retired and unloaded: the phases below are minutes apart at most, and each keeps both skills busy.
        DemandWindow = TimeSpan.FromSeconds(120),
    };

    private sealed class Member
    {
        public required string Name { get; init; }
        public required SwarmKey Key { get; init; }
        public required RegistryVerifier Verifier { get; init; }
        public required SwarmCoordinator Coordinator { get; init; }
        public required HiveNode Node { get; init; }
        public HiveChatRouter Chat { get; set; } = null!;
        public SpawnDevAiHiveHost? Host { get; init; }
        public Accelerator? Accelerator { get; init; }
        public ModelResidency? Residency { get; init; }
        public ModelRegistry? Registry { get; init; }
        public AiApiRouter? Router { get; init; }
        public List<(SwarmLink Link, bool IsA)> Links { get; } = new();
        public ConcurrentQueue<HiveDirectiveMessage> Directives { get; } = new();
        public ConcurrentQueue<HiveAiRequest> Received { get; } = new();
        public bool Killed;
        public string Id => Node.SelfId;
    }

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
        long vramBefore = NvidiaSmiUsedMb();
        Console.WriteLine($"VRAM before: {vramBefore} MB (nvidia-smi)");
        var clock = Stopwatch.StartNew();
        var crypto = new DotNetCrypto();
        var members = new List<Member>();
        Member M(string n) => members.Single(m => m.Name == n);
        string NameOf(string id) => members.FirstOrDefault(m => m.Id == id)?.Name ?? id[..8];
        int issued = 0, completed = 0;
        var sends = new ConcurrentQueue<(string From, string Peer, string Model, int Resumed)>();
        var failovers = new ConcurrentQueue<(string From, HiveFailover F)>();
        var allLinks = new List<SwarmLink>();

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
                var coordinator = new SwarmCoordinator(crypto, keys[i], v, Lease);
                if (names[i] == "C")
                {
                    var node = new HiveNode(coordinator, keys[i].PublicKey, host: null, NodeOptions());
                    members.Add(new Member { Name = "C", Key = keys[i], Verifier = v, Coordinator = coordinator, Node = node });
                    continue;
                }
                var acc = which switch
                {
                    "opencl" => context.Devices.First(d => d.AcceleratorType == AcceleratorType.OpenCL).CreateAccelerator(context),
                    "cpu" => MLContext.CreateCpuAccelerator(context),
                    _ => context.Devices.First(d => d.AcceleratorType == AcceleratorType.Cuda).CreateAccelerator(context),
                };
                var residency = new ModelResidency(acc);
                var registry = new ModelRegistry(new OllamaCacheModelProvider(new OllamaModelStore()), acc, 4096, residency);
                await registry.SetModeAsync(ResidencyMode.Managed);
                var host = await SpawnDevAiHiveHost.CreateAsync(registry, acc, new SpawnDevAiHiveHostOptions
                {
                    DeviceId = red == "budget" ? "m2-gate-device-" + names[i] : "m2-gate-device",
                    DeviceTotalBytes = deviceTotal,
                });
                var hnode = new HiveNode(coordinator, keys[i].PublicKey, host, NodeOptions());
                var m = new Member
                {
                    Name = names[i], Key = keys[i], Verifier = v, Coordinator = coordinator, Node = hnode, Host = host,
                    Accelerator = acc, Residency = residency, Registry = registry, Router = new AiApiRouter(new AiChatEngine(registry)),
                };
                members.Add(m);
                Console.WriteLine($"  {m.Name}: {acc.Name} ({acc.AcceleratorType}), initial budget {registry.GetState().BudgetBytes >> 20} MB (half the hive device)");
            }
            // Each member's hive-mode chat router: skills from a peer's registry view (C has none: it asks P1's provider for the assignment id and size).
            var sizer = M("P1").Registry!;
            foreach (var m in members)
            {
                var chat = new HiveChatRouter(m.Node, (model, adapter, ct) => SpawnDevAiHiveHost.SkillAsync(m.Registry ?? sizer, model, adapter, ct), m.Router)
                {
                    ExpectedSecondsPerRequest = 1.0,
                    Failover = red != "failover",
                };
                string from = m.Name;
                chat.Sending += (peer, model, resumed) => sends.Enqueue((from, peer.Name, model, resumed));
                chat.FailingOver += f => failovers.Enqueue((from, f));
                m.Chat = chat;
                m.Node.DirectiveReceived += d => m.Directives.Enqueue(d);
            }

            // ---- the mesh: every pair over real RTC; each end: coordinator, Hive node, SpawnDev.AI binding (serve where it hosts), the chat router's client
            for (int a = 0; a < members.Count; a++)
                for (int b = a + 1; b < members.Count; b++)
                {
                    var (x, y) = (members[a], members[b]);
                    var link = await SwarmLink.ConnectAsync(crypto, x.Key, x.Verifier, y.Key, y.Verifier);
                    x.Links.Add((link, true)); y.Links.Add((link, false)); allLinks.Add(link);
                    WireEnd(x, y.Name, link.A);
                    WireEnd(y, x.Name, link.B);
                    link.A.Start(); link.B.Start();
                }
            foreach (var m in members) { m.Coordinator.Start(); m.Node.Start(); }
            var cKey = M("C").Key.PublicKey;
            bool agreed = await WaitUntilAsync(() => M("C").Coordinator.IsCoordinator
                && members.All(m => m.Coordinator.Coordinator is byte[] k && k.AsSpan().SequenceEqual(cKey)), TimeSpan.FromSeconds(20));
            Check(agreed, $"setup: four members meshed over real RTC (6 links), and all agree C (ranked first, no host) holds the Swarm lease ({clock.Elapsed.TotalSeconds:F1} s)");
            if (!agreed) return failures;

            var C = M("C");
            var rainbow = new[] { new AiChatMessage("system", "Answer in one short sentence."), new AiChatMessage("user", "Name three colors of the rainbow.") };
            string Body(string model) => JsonSerializer.Serialize(new { model, messages = rainbow.Select(x => new { role = x.Role, content = x.Content }), stream = false,
                options = new { temperature = 0, num_predict = 32 } }, J);
            var reference = new Dictionary<string, string>(StringComparer.Ordinal);
            IReadOnlyList<string> PlacedOn(string skillKey) => C.Node.Placement?.Placement.TryGetValue(skillKey, out var p) == true ? p : Array.Empty<string>();
            string ShowPlacement() => C.Node.Placement is { } pl ? $"t{pl.Term}/{pl.PlanSeq} " + string.Join("; ", pl.Placement.OrderBy(e => e.Key).Select(e => $"{e.Key}={string.Join(",", e.Value.Select(NameOf))}")) : "none";
            string skillS = await sizer.AssignmentIdAsync(new ModelRef(small)), skillL = await sizer.AssignmentIdAsync(new ModelRef(large));

            // One non-streamed request from `from`: the serving peer's name and the text (a failure counts as a lost request).
            async Task<(string Peer, string Text, int Sends)> AskAsync(Member from, string model)
            {
                Interlocked.Increment(ref issued);
                int before = sends.Count;
                string text;
                try
                {
                    var r = await from.Chat.SendAsync("POST", "/api/chat", Body(model)).WaitAsync(TimeSpan.FromMinutes(3));
                    if (r.Status == 200) Interlocked.Increment(ref completed);
                    text = r.Status == 200 ? ApiChatContent(r.Body) : $"status {r.Status}: {r.Body}";
                }
                catch (Exception ex) { text = $"error {ex.GetType().Name}: {ex.Message}"; }
                var mine = sends.Skip(before).Where(s => s.From == from.Name).ToList();
                return (mine.LastOrDefault().Peer ?? "?", text, mine.Count);
            }
            async Task<string> ReferenceAsync(string model, Member holder)
            {
                if (reference.TryGetValue(model, out var t)) return t;
                var frames = await HiveSwarmChecks.DirectAsync(holder.Router!, "POST", "/api/chat", Body(model));
                return reference[model] = ApiChatContent(frames[0].Data);
            }
            Member? Holder(string skillKey) => members.FirstOrDefault(m => !m.Killed && m.Registry != null && m.Registry.GetState().Resident.Any(r => r.Id == skillKey));

            // ---- (1) the client's requests for both skills: placed, loaded by the coordinator's directives, served with the direct text
            var p1 = new List<(string Skill, string Model, string Peer, string Text)>();
            for (int i = 0; i < 6; i++)
            {
                string model = i % 2 == 0 ? small : large, skill = i % 2 == 0 ? skillS : skillL;
                var (peer, text, _) = await AskAsync(C, model);
                p1.Add((skill, model, peer, text));
            }
            Console.WriteLine($"  (1) placement {ShowPlacement()}; served: {string.Join(", ", p1.Select(x => $"{x.Model}@{x.Peer}"))} ({clock.Elapsed.TotalSeconds:F1} s)");
            foreach (var skill in new[] { skillS, skillL })
            {
                var model = skill == skillS ? small : large;
                var servedBy = p1.Where(x => x.Skill == skill).Select(x => x.Peer).Distinct().ToList();
                var placed = PlacedOn(skill).Select(NameOf).ToList();
                var holder = Holder(skill);
                bool loadLanded = servedBy.All(n => members.Any(m => m.Name == n && m.Directives.Any(d => d.Kind == HiveDirectiveKind.Load && d.SkillKey == skill)
                    && m.Registry!.GetState().Assigned.Any(a => a.Id == skill && a.State == AiHiveAssignmentState.Resident)));
                Check(servedBy.Count > 0 && servedBy.All(placed.Contains) && loadLanded,
                    $"(1) {model}: served by {string.Join(",", servedBy)}, which the placement names ({string.Join(",", placed)}), after the coordinator's Load directive made it Resident there");
                string direct = holder == null ? "(no holder)" : await ReferenceAsync(model, holder);
                var texts = p1.Where(x => x.Skill == skill).Select(x => x.Text).ToList();
                Console.WriteLine($"  (1) {model} direct: \"{direct}\"");
                Check(direct.Length > 0 && texts.All(t => t == direct), $"(1) every {model} response is the direct router call's greedy text ({texts.Count} responses)");
            }
            var hostsWith = members.Where(m => m.Registry != null).Select(m => (m.Name, Ids: m.Registry!.GetState().Resident.Select(r => r.Id).ToList())).ToList();
            Console.WriteLine($"  (1) resident: {string.Join("; ", hostsWith.Select(h => $"{h.Name}=[{string.Join(",", h.Ids)}]"))}");
            Check(hostsWith.All(h => !(h.Ids.Contains(skillS) && h.Ids.Contains(skillL))) && hostsWith.Count(h => h.Ids.Count > 0) == 2,
                "(1) the squeeze: the two skills are on two different peers (an even share holds one of them, not both), the third peer is empty");
            foreach (var m in members.Where(m => m.Host != null))
            {
                var applied = m.Host!.BudgetsApplied;
                var st = m.Registry!.GetState();
                Console.WriteLine($"  (1) {m.Name}: SetBudget applied [{string.Join(", ", applied.Select(b => (b >> 20) + " MB"))}], budget {st.BudgetBytes >> 20} MB, resident {st.ResidentBytes >> 20} MB");
                Check(applied.Count > 0 && Math.Abs(applied[0] - third) <= 1 && st.BudgetBytes == applied[^1] && m.Residency!.BudgetBytes == applied[^1] && st.ResidentBytes <= st.BudgetBytes,
                    $"(1) {m.Name}: the coordinator's SetBudget share was applied (the first a third of the device, {third >> 20} MB, from the default half) and its residency holds no more than it");
            }

            // ---- (2) a peer that holds a skill: its own request for it is served in process (route Session null), the other skill's by its holder
            {
                var holderS = Holder(skillS);
                var holderL = Holder(skillL);
                if (holderS == null || holderL == null) Check(false, "(2) both skills are held (setup for the local-route check)");
                else
                {
                    int receivedBefore = holderS.Received.Count;
                    var local = await AskAsync(holderS, small);
                    var remote = await AskAsync(holderS, large);
                    Console.WriteLine($"  (2) {holderS.Name} asks {small}: via {local.Peer}; {large}: via {remote.Peer}");
                    Check(local.Peer == "self" && local.Text == reference[small] && holderS.Received.Count == receivedBefore,
                        $"(2) {holderS.Name} holds {small}: its own request is routed to itself (HiveRoute.Session null) and served in process with the direct text, nothing over Swarm");
                    Check(remote.Peer == holderL.Name && remote.Text == reference[large],
                        $"(2) {holderS.Name}'s request for {large} goes to {holderL.Name}, which holds it, with the direct text");
                }
            }

            // ---- (3) a stale placement: the large skill unloaded behind the coordinator's back; the request is refused there, reported stale, and served after a newer placement
            {
                var holderL = Holder(skillL);
                if (holderL == null) Check(false, "(3) the large skill is held (setup)");
                else
                {
                    await holderL.Registry!.UnloadAsync(new ModelRef(large));
                    var (peer, text, n) = await AskAsync(C, large);
                    Console.WriteLine($"  (3) after unloading {large} on {holderL.Name}: {n} sends, served via {peer}: \"{Short(text)}\" (placement {ShowPlacement()})");
                    Check(n >= 2 && text == reference[large],
                        $"(3) the request for {large} after it was unloaded behind the coordinator's back: refused (409) by the stale peer, reported, and served after a newer placement with the direct text ({n} sends, via {peer})");
                }
            }

            // ---- (4) the small skill's peer is killed mid-stream: failover, resume, re-placement
            {
                var victim = Holder(skillS);
                if (victim == null) Check(false, "(4) the small skill is held (setup)");
                else
                {
                    var count = new[] { new AiChatMessage("user", "Count from 1 to 300, separated by commas.") };
                    var options = new AiGenerationOptions { Strategy = "greedy", Temperature = 0, MaxOutputTokens = 96 };
                    var sb = new StringBuilder();
                    int deltas = 0;
                    var killClock = new Stopwatch();
                    int directivesBefore = members.Where(m => m != victim).Sum(m => m.Directives.Count(d => d.Kind == HiveDirectiveKind.Load && d.SkillKey == skillS));
                    int victimReceivedBefore = victim.Received.Count;
                    int sendsBefore = sends.Count;
                    string? done = null; Exception? error = null;
                    double detectMs = -1;
                    void OnFailover(HiveFailover f) { if (detectMs < 0) detectMs = killClock.Elapsed.TotalMilliseconds; }
                    C.Chat.FailingOver += OnFailover;
                    Interlocked.Increment(ref issued);
                    try
                    {
                        done = await C.Chat.ChatStreamAsync(small, count, options, d =>
                        {
                            sb.Append(d);
                            if (++deltas == 12) { killClock.Start(); _ = Task.Run(() => Kill(victim)); }
                        }).WaitAsync(TimeSpan.FromMinutes(3));
                        Interlocked.Increment(ref completed);
                    }
                    catch (Exception ex) { error = ex; }
                    C.Chat.FailingOver -= OnFailover;
                    double doneMs = killClock.Elapsed.TotalMilliseconds;
                    var streamSends = sends.Skip(sendsBefore).Where(s => s.From == "C").ToList();
                    var fo = failovers.FirstOrDefault(f => f.F.From.Name == victim.Name);
                    var resumedOn = streamSends.LastOrDefault();
                    var refBody = victim.Received.Skip(victimReceivedBefore).FirstOrDefault();
                    var newHolder = Holder(skillS);
                    string directText = "";
                    if (refBody != null && newHolder != null)
                        directText = NdjsonText(await HiveSwarmChecks.DirectAsync(newHolder.Router!, "POST", "/api/chat", Encoding.UTF8.GetString(refBody.Body.Span)));
                    Console.WriteLine($"  (4) killed {victim.Name} after 12 deltas; failover {detectMs:F0} ms after the kill: {fo.F?.Reason}; resumed on {resumedOn.Peer} after {resumedOn.Resumed} chars; done ({done}) {doneMs:F0} ms after the kill; error {error?.GetType().Name}: {error?.Message}");
                    Console.WriteLine($"  (4) router: \"{Short(sb.ToString())}\"");
                    Console.WriteLine($"  (4) direct: \"{Short(directText)}\" (on {newHolder?.Name})");
                    Check(error == null && fo.F != null && (fo.F.Reason.Contains("ConnectionLost") || fo.F.Reason.Contains("PeerUnresponsive") || fo.F.Reason.Contains("ChannelClosed"))
                        && resumedOn.Peer != victim.Name && resumedOn.Resumed > 0,
                        $"(4) the client detected {victim.Name}'s death ({fo.F?.Reason}), the stream failed over and resumed on {resumedOn.Peer} after {resumedOn.Resumed} delivered chars");
                    Check(error == null && directText.Length > 0 && sb.ToString() == directText,
                        "(4) the caller's ONE stream is the direct router call's greedy text (no restart, no repeat)");
                    bool replaced = await WaitUntilAsync(() => PlacedOn(skillS).Count > 0 && PlacedOn(skillS).All(id => id != victim.Id), TimeSpan.FromSeconds(20));
                    var placedNow = PlacedOn(skillS).Select(NameOf).ToList();
                    bool loaded = placedNow.All(n => members.Any(m => m.Name == n && !m.Killed && m.Directives.Any(d => d.Kind == HiveDirectiveKind.Load && d.SkillKey == skillS)
                        && m.Registry!.GetState().Resident.Any(r => r.Id == skillS)));
                    int directivesAfter = members.Where(m => m != victim).Sum(m => m.Directives.Count(d => d.Kind == HiveDirectiveKind.Load && d.SkillKey == skillS));
                    Check(replaced && loaded && directivesAfter > directivesBefore && newHolder != null && placedNow.Contains(newHolder.Name),
                        $"(4) {small} is re-placed on a live peer ({string.Join(",", placedNow)}) that got its Load directive after the kill and holds it");
                    await WaitUntilAsync(() => members.Where(m => !m.Killed && m.Host != null).All(m => m.Registry!.GetState().BudgetBytes == m.Host!.BudgetsApplied.LastOrDefault()), TimeSpan.FromSeconds(10));
                    foreach (var m in members.Where(m => !m.Killed && m.Host != null))
                    {
                        var st = m.Registry!.GetState();
                        Console.WriteLine($"  (4) {m.Name}: budgets [{string.Join(", ", m.Host!.BudgetsApplied.Select(b => (b >> 20) + " MB"))}], resident {st.ResidentBytes >> 20} MB");
                    }
                    Check(members.Where(m => !m.Killed && m.Host != null).All(m => m.Registry!.GetState() is var st && st.BudgetBytes == m.Host!.BudgetsApplied.LastOrDefault() && st.ResidentBytes <= st.BudgetBytes),
                        "(4) each survivor's budget is the last share it was sent, and it holds no more than that");
                }
            }

            // ---- (5) a last round on the survivors: nothing lost, every text the direct one
            {
                var last = new List<(string Model, string Text, string Peer)>();
                foreach (var model in new[] { small, large, small, large })
                {
                    var (peer, text, _) = await AskAsync(C, model);
                    last.Add((model, text, peer));
                }
                Console.WriteLine($"  (5) served: {string.Join(", ", last.Select(x => $"{x.Model}@{x.Peer}"))}");
                Check(last.All(x => x.Text == reference[x.Model] && members.Any(m => m.Name == x.Peer && !m.Killed)),
                    "(5) after the kill both skills are served by live peers with the direct text");
            }
        }
        catch (Exception ex)
        {
            Check(false, $"the gate ran to the end ({ex.GetType().Name}: {ex.Message})");
            Console.WriteLine(ex);
        }
        finally
        {
            Console.WriteLine($"  requests: {completed} of {issued} completed");
            Check(issued > 0 && completed == issued, $"(5) no request lost: {completed} of {issued} completed");
            foreach (var m in members.Where(m => !m.Killed)) Kill(m);
            foreach (var l in allLinks) l.Dispose();
            foreach (var m in members) await DisposeModelsAsync(m);
        }
        long vramAfter = -1;
        for (int i = 0; i < 20; i++)
        {
            vramAfter = NvidiaSmiUsedMb();
            if (vramAfter <= vramBefore + 300) break;
            await Task.Delay(500);
        }
        Console.WriteLine($"VRAM after: {vramAfter} MB (before {vramBefore} MB)");
        if (which == "cuda") Check(vramBefore >= 0 && vramAfter >= 0 && vramAfter <= vramBefore + 300, $"(5) VRAM back to the baseline after the gate ({vramAfter} MB vs {vramBefore} MB before)");
        Console.WriteLine($"RESULTS: Failed: {failures} ({clock.Elapsed.TotalSeconds:F1} s)");
        return failures;
    }

    // Registers one end of a link: lease, Hive, SpawnDev.AI (serve where the member hosts, connect always), the chat router's client; then the session can start.
    private static void WireEnd(Member m, string peerName, SwarmSession s)
    {
        m.Coordinator.Attach(s);
        m.Node.Attach(s);
        var binding = m.Router != null ? HiveSwarmBinding.ServeAndConnect(s, m.Router) : HiveSwarmBinding.Connect(s);
        if (m.Router != null) binding.RequestReceived += m.Received.Enqueue;
        m.Chat.Bind(binding, peerName);
    }

    // As a process death, in one process: its node and coordinator stop, and ITS end of every link closes its peer connection with no Swarm goodbye (the
    // ABORT path, as hive-failover-test's CrashServer: SpawnDev.RTC sends an SCTP ABORT, so the far side sees ConnectionLost). The far ends are left to
    // detect it; disposing the whole SwarmLink would close them locally instead ("Local"), which is not a detection. Its models go in DisposeModelsAsync.
    private static void Kill(Member m)
    {
        if (m.Killed) return;
        m.Killed = true;
        m.Node.Dispose();
        m.Coordinator.Dispose();
        foreach (var (link, isA) in m.Links)
        {
            try { (isA ? link.PcA : link.PcB).Close(); } catch { }
        }
    }

    private static async Task DisposeModelsAsync(Member m)
    {
        m.Host?.Dispose();
        if (m.Registry != null) await m.Registry.DisposeAsync();
        if (m.Residency != null) await m.Residency.DisposeAsync();
        m.Accelerator?.Dispose();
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

    // ======================================================================================================== helpers

    private static long NvidiaSmiUsedMb()
    {
        try
        {
            var psi = new ProcessStartInfo("nvidia-smi", "--query-gpu=memory.used --format=csv,noheader,nounits") { RedirectStandardOutput = true, UseShellExecute = false };
            using var p = Process.Start(psi)!;
            string s = p.StandardOutput.ReadToEnd();
            p.WaitForExit(10_000);
            return long.TryParse(s.Split('\n')[0].Trim(), out var mb) ? mb : -1;
        }
        catch (Exception) { return -1; }
    }

    private static string ApiChatContent(string? json)
        => json != null && JsonDocument.Parse(json).RootElement is var root && root.TryGetProperty("message", out var m) && m.TryGetProperty("content", out var c) ? c.GetString() ?? "" : "";

    private static string NdjsonText(IEnumerable<AiWireFrame> frames)
    {
        var sb = new StringBuilder();
        foreach (var f in frames)
        {
            if (f.T != "event" || f.Data == null) continue;
            var root = JsonDocument.Parse(f.Data).RootElement;
            if (root.TryGetProperty("message", out var m) && m.TryGetProperty("content", out var c)) sb.Append(c.GetString());
        }
        return sb.ToString();
    }

    private static string Short(string s) => s.Length <= 120 ? s : s[..60] + " ... " + s[^50..];

    private static async Task<bool> WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            if (clock.Elapsed > timeout) return false;
            await Task.Delay(50);
        }
        return true;
    }
}
