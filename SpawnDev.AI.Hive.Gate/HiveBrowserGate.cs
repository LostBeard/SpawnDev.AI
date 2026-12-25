using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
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
using SpawnDev.Hive;
using SpawnDev.Hive.Membership;
using SpawnDev.ILGPU.ML;
using SpawnDev.RTC.Server.Extensions;
using SpawnDev.SpawnJS.Cryptography;
using SpawnDev.Swarm.Identity;
using SpawnDev.Swarm.Registry;
using SpawnDev.Swarm.Transport;

/// <summary>
/// `hive-browser-test [model] [--port n] [--headed] [--red priority|newkey|relay] [--keep-profile]`: the BROWSER hive member (BrowserHiveMember,
/// SpawnDevAiWorkerHiveHost over the SharedWorker), two processes.
/// <list type="bullet">
/// <item>THIS process: one loopback Kestrel with the WebTorrent-protocol tracker, the published demo (-p:SpawnDevAIHive=true) and the control endpoints under
/// <c>/hive-gate/b/</c>; the hive owner; and a DESKTOP member (HiveMember, DotNetCrypto) that hosts nothing and coordinates (registry Priority 20, the browser
/// 10), with a hive-mode HiveChatRouter: its requests can only be placed on the browser.</item>
/// <item>The browser: installed Chrome (Playwright, a fresh profile on this drive), tabs of the demo with <c>?hiveagent=1</c> (Tests/Hive/HiveTabAgent.cs), each
/// running BrowserHiveMember; the leader is the hive member, the compute is the SharedWorker every tab shares.</item>
/// </list>
/// The scenario: tab A enrolls and leads; the desktop coordinates; a request routed by the desktop is placed on the browser (a Load directive, the worker loads
/// the model) and served through tab A's relay with the same greedy text as the same request made directly to the worker; tab B opens (not the leader) and its
/// own request goes to the worker directly (tab A serves nothing for it, the desktop sees nothing); tab A closes, B leads as the SAME device (same key) with the
/// model still resident, and serves the desktop's next request. Red modes: <c>priority</c> (the browser outranks the desktop: the coordinator check fails),
/// <c>newkey</c> (tab B uses another key: the handover check fails), <c>relay</c> (B's request goes through the hive instead: the direct-path check fails).
/// Loads a model in the browser: GPU. Run with -c Release.
/// </summary>
internal static class HiveBrowserGate
{
    private static readonly JsonSerializerOptions J = new(JsonSerializerDefaults.Web);
    private const ushort DesktopPriority = 20, BrowserPriority = 10;
    private const long BrowserDeviceTotal = 4L << 30;

    public static async Task<int> RunAsync(string[] args)
    {
        string model = "smollm2:360m-instruct-q8_0";
        int port = 5302;
        bool headed = false, keepProfile = false;
        string? red = null;
        for (int i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--port": port = int.Parse(args[++i]); break;
                case "--headed": headed = true; break;
                case "--keep-profile": keepProfile = true; break;
                case "--red": red = args[++i]; break;
                default: model = args[i]; break;
            }
        }
        int failures = 0;
        void Check(bool ok, string what) { Console.WriteLine($"TEST: {what.Replace('|', '/').ReplaceLineEndings(" ")}|{(ok ? "PASS" : "FAIL")}"); if (!ok) failures++; }
        var clock = Stopwatch.StartNew();
        if (red != null) Console.WriteLine($"RED MODE: {red}");

        string? wwwroot = await HiveM1Gate.PublishDemoAsync("browser-member-publish");
        if (wwwroot == null) { Console.WriteLine("RESULTS: Failed: 1 (the demo did not publish)"); return 1; }
        Console.WriteLine($"  published in {clock.Elapsed.TotalSeconds:F0} s");

        // The desktop side's skill sizing: the same canonical id and estimate the browser's provider gives (a CPU registry, nothing loads).
        using var context = MLContext.Create().ToContext();
        using var cpu = MLContext.CreateCpuAccelerator(context);
        await using var sizerResidency = new ModelResidency(cpu);
        await using var sizer = new ModelRegistry(new OllamaCacheModelProvider(new OllamaModelStore()), cpu, 4096, sizerResidency);
        var skill = await SpawnDevAiHiveHost.SkillAsync(sizer, model);
        Console.WriteLine($"  skill {skill.Key}: {skill.Models[0].Bytes >> 20} MB");

        var crypto = new DotNetCrypto();
        var desktop = await Desktop.CreateAsync(crypto, $"ws://localhost:{port}/announce", red == "priority", sizer);
        var app = BuildServer(wwwroot, port, desktop);
        await app.StartAsync();
        string url = $"http://localhost:{port}/";
        Console.WriteLine($"serving {url}");

        // wwwroot = <repo>/bin-hive/browser-member-publish/wwwroot: the profile goes next to the publish, in the gitignored bin-hive/ on the source drive.
        string binHive = Path.GetDirectoryName(Path.GetDirectoryName(wwwroot)!)!;
        string profile = Path.Combine(binHive, $"browser-member-profile-{DateTime.Now:yyyyMMdd-HHmmss}");
        IPlaywright? playwright = null;
        IBrowserContext? browser = null;
        try
        {
            playwright = await Playwright.CreateAsync();
            // Installed Chrome (a real WebGPU adapter), a fresh profile on THIS drive (the model's OPFS cache lands in it; never C:), no timer throttling.
            browser = await playwright.Chromium.LaunchPersistentContextAsync(profile, new()
            {
                Headless = !headed, Channel = "chrome",
                Args = new[] { "--disable-background-timer-throttling", "--disable-renderer-backgrounding", "--disable-backgrounding-occluded-windows" },
            });
            Console.WriteLine($"  chrome profile {profile}");
            await ScenarioAsync(browser, url, desktop, skill, model, red, Check);
        }
        catch (Exception ex)
        {
            Check(false, $"the scenario aborted: {ex.GetType().Name}: {ex.Message}");
            Console.WriteLine(ex);
        }
        finally
        {
            Console.WriteLine($"  desktop node: {desktop.DebugState()}");
            if (browser != null) { try { await browser.CloseAsync(); } catch (Exception ex) { Console.WriteLine($"  closing chrome: {ex.Message}"); } }
            playwright?.Dispose();
            KillLeftoverChrome(profile);
            await desktop.DisposeAsync();
            await app.StopAsync();
            await app.DisposeAsync();
            if (!keepProfile) DeleteProfile(profile);
        }
        Console.WriteLine($"RESULTS: Failed: {failures} in {clock.Elapsed.TotalSeconds:F0} s{(red != null ? $" (red mode {red})" : "")}");
        return failures;
    }

    private static async Task ScenarioAsync(IBrowserContext browser, string url, Desktop desktop, SpawnDev.Hive.Planning.HiveSkill skill, string model, string? red, Action<bool, string> Check)
    {
        // ---- tab A: enrolls the device, leads, joins the desktop's hive
        var tabA = await OpenTabAsync(browser, url, "A", null);
        var a = await desktop.WaitStatusAsync("A", s => s["member"]?.GetValue<bool>() == true && s["sessions"]?.GetValue<int>() >= 1 && s["coordinator"] != null, TimeSpan.FromSeconds(120));
        Check(a != null, $"tab A leads and its BrowserHiveMember joined the hive (a session with the desktop) ({Brief(desktop.Status("A"))})");
        if (a == null) return;
        Check(a["announced"]?.GetValue<bool>() == true, "OnMember handed the app its membership before a session and before MemberChanged");
        string deviceA = a["deviceId"]!.GetValue<string>();
        string desktopId = desktop.DeviceId;
        // The lease settles on the highest rank once both are online (6 s lease, renewed every 2 s): give it two renewals.
        await Task.Delay(TimeSpan.FromSeconds(5));
        a = desktop.Status("A")!;
        Check(desktop.CoordinatorId == desktopId && a["coordinator"]?.GetValue<string>() == desktopId,
            $"the desktop (registry Priority {DesktopPriority}) coordinates, not the browser (Priority {(red == "priority" ? 30 : BrowserPriority)}): desktop sees {Short(desktop.CoordinatorId)}, the tab sees {Short(a["coordinator"]?.GetValue<string>())}, desktop is {Short(desktopId)}");
        Check(a["mode"]?.GetValue<string>() == "Managed" && a["isLeader"]?.GetValue<bool>() == true,
            $"the leader's host put the SharedWorker in Managed mode ({a["mode"]})");

        // ---- a request routed by the desktop: placed on the browser (Load directive), served through tab A, the same greedy text as a direct worker call
        string body = JsonSerializer.Serialize(new
        {
            model, stream = false,
            messages = new object[] { new { role = "system", content = "Answer in one short sentence." }, new { role = "user", content = "Name three colors of the rainbow." } },
            options = new { temperature = 0, num_predict = 32 },
        }, J);
        long servedA0 = a["served"]!.GetValue<long>();
        var sw = Stopwatch.StartNew();
        var hive = await desktop.Chat.SendAsync("POST", "/api/chat", body).WaitAsync(TimeSpan.FromMinutes(6));
        sw.Stop();
        var (hiveText, hiveEval) = ChatText(hive.Body);
        var sends = desktop.Sends.ToList();
        Console.WriteLine($"  desktop -> hive: {hive.Status} in {sw.Elapsed.TotalSeconds:F1} s via {string.Join(",", sends)}: \"{hiveText}\" ({hiveEval} tokens)");
        a = (await desktop.WaitStatusAsync("A", s => s["served"]!.GetValue<long>() > servedA0, TimeSpan.FromSeconds(10)))!;
        // Where that first request's time went (it carries the cold download into the fresh profile and the GPU load): the tab's directive timings and the
        // worker's progress phases, both on the tab's clock.
        Console.WriteLine($"  tab A directives: {string.Join("; ", a["directives"]?.AsArray().Select(n => n!.GetValue<string>()) ?? Array.Empty<string>())}");
        Console.WriteLine($"  worker phases: {string.Join("; ", a["phases"]?.AsArray().Select(n => n!.GetValue<string>()) ?? Array.Empty<string>())}");
        Check(hive.Status == 200 && hiveText.Length > 0 && sends.Count > 0 && sends.All(p => deviceA.StartsWith(p)) && a["served"]!.GetValue<long>() > servedA0,
            $"the desktop's request was placed on the browser member and served by tab A ({hive.Status}, sent to {string.Join(",", sends)}, A served {servedA0} -> {a["served"]})");
        var placed = desktop.PlacedOn(skill.Key);
        var assigned = a["assigned"]?.AsArray().Select(n => $"{n!["id"]}={n["state"]}").ToList() ?? new();
        Check(placed.Contains(deviceA) && assigned.Contains($"{skill.Key}=Resident") && desktop.LoadDirectivesTo(deviceA) > 0,
            $"the coordinator placed {skill.Key} on the browser with a Load directive and the SharedWorker holds it resident (placement [{string.Join(",", placed.Select(Short))}], worker [{string.Join(", ", assigned)}])");
        var direct = await desktop.CommandAsync("A", new { kind = "direct", method = "POST", path = "/api/chat", body }, TimeSpan.FromMinutes(2));
        var directFrames = direct["frames"]!.AsArray().Select(n => AiWireFrame.FromJson(n!.GetValue<string>())).ToList();
        var (directText, directEval) = ChatText(directFrames.FirstOrDefault(f => f.T == "json")?.Data);
        Check(directText.Length > 0 && directText == hiveText && directEval == hiveEval,
            $"the greedy text over the hive equals the same request made directly to the SharedWorker (\"{directText}\", {directEval} tokens)");

        // Streamed: the desktop router's stream (the relay carries every NDJSON frame) against the worker client's own stream.
        var messages = new[] { new AiChatMessage("user", "Count from 1 to 12, separated by commas.") };
        var greedy = new AiGenerationOptions { Strategy = "greedy", Temperature = 0, MaxOutputTokens = 40 };
        var streamed = new StringBuilder();
        string done = await desktop.Chat.ChatStreamAsync(model, messages, greedy, d => streamed.Append(d)).WaitAsync(TimeSpan.FromMinutes(2));
        var ds = await desktop.CommandAsync("A", new { kind = "direct-stream", model, messages = messages.Select(m => new { role = m.Role, content = m.Content }), maxTokens = 40 }, TimeSpan.FromMinutes(2));
        Console.WriteLine($"  streamed over the hive: \"{streamed}\" ({done}); direct: \"{ds["text"]}\" ({ds["done"]})");
        Check(streamed.Length > 0 && streamed.ToString() == ds["text"]?.GetValue<string>() && done == ds["done"]?.GetValue<string>(),
            "a streamed chat over the hive (relayed frame by frame) equals the worker client's own stream, text and done reason");

        // ---- tab B: not the leader; its own request goes straight to the SharedWorker
        var tabB = await OpenTabAsync(browser, url, "B", red == "newkey" ? "spawndev-ai-hive-device-other" : null);
        var b = await desktop.WaitStatusAsync("B", s => s["seq"]!.GetValue<int>() >= 4, TimeSpan.FromSeconds(60));
        Check(b != null && b["isLeader"]?.GetValue<bool>() == false && b["member"]?.GetValue<bool>() == false,
            $"tab B is not the leader and runs no membership while A leads ({Brief(b)})");
        a = desktop.Status("A")!;
        long servedA1 = a["served"]!.GetValue<long>();
        int completed1 = Completed(a, skill.Key);
        int sendsBefore = desktop.Sends.Count;
        long desktopFrames1 = desktop.FramesReceived;
        string bBody = JsonSerializer.Serialize(new
        {
            model, stream = false,
            messages = new object[] { new { role = "user", content = "What is two plus two? Answer with a number." } },
            options = new { temperature = 0, num_predict = 12 },
        }, J);
        string bText;
        if (red == "relay")
        {
            // Red: B's request made THROUGH the hive (as a relay via the leader would), not to the worker.
            var viaHive = await desktop.Chat.SendAsync("POST", "/api/chat", bBody).WaitAsync(TimeSpan.FromMinutes(2));
            bText = ChatText(viaHive.Body).Text;
        }
        else
        {
            var bDirect = await desktop.CommandAsync("B", new { kind = "direct", method = "POST", path = "/api/chat", body = bBody }, TimeSpan.FromMinutes(2));
            bText = ChatText(bDirect["frames"]!.AsArray().Select(n => AiWireFrame.FromJson(n!.GetValue<string>())).FirstOrDefault(f => f.T == "json")?.Data).Text;
        }
        await Task.Delay(1500);   // let a relayed request (red mode) show up in A's count, and A's poll see the worker's telemetry
        a = desktop.Status("A")!;
        Console.WriteLine($"  tab B's own request: \"{bText}\"; A served {servedA1} -> {a["served"]}, desktop sends {sendsBefore} -> {desktop.Sends.Count}, worker completed {completed1} -> {Completed(a, skill.Key)}");
        Check(bText.Length > 0 && a["served"]!.GetValue<long>() == servedA1 && desktop.Sends.Count == sendsBefore && desktop.FramesReceived == desktopFrames1
            && Completed(a, skill.Key) > completed1,
            "a non-leader tab's request goes to the SharedWorker directly: answered, the worker served it (its telemetry moved), and neither the leader tab nor the hive carried it");

        // ---- handover: the leader tab closes; B leads as the SAME device, the model still resident, and serves the desktop
        int loadsBefore = desktop.LoadDirectivesTo(deviceA);
        await tabA.CloseAsync(new() { RunBeforeUnload = false });
        Console.WriteLine("  tab A closed");
        var hb = await desktop.WaitStatusAsync("B", s => s["member"]?.GetValue<bool>() == true && s["sessions"]?.GetValue<int>() >= 1, TimeSpan.FromSeconds(90));
        Check(hb != null && hb["deviceId"]?.GetValue<string>() == deviceA && hb["isLeader"]?.GetValue<bool>() == true,
            $"after the leader tab closed, tab B leads and is the SAME hive device (device key {Short(hb?["deviceId"]?.GetValue<string>())} vs A's {Short(deviceA)}; {Brief(hb ?? desktop.Status("B"))})");
        if (hb == null || hb["deviceId"]?.GetValue<string>() != deviceA) return;
        var first = desktop.FirstMemberStatus("B");
        var firstAssigned = first?["assigned"]?.AsArray().Select(n => $"{n!["id"]}={n["state"]}").ToList() ?? new();
        Check(firstAssigned.Contains($"{skill.Key}=Resident"),
            $"the new leader found the model still resident in the SharedWorker (no reload across the handover): [{string.Join(", ", firstAssigned)}]");
        long servedB0 = hb["served"]!.GetValue<long>();
        sends = desktop.Sends.ToList();
        var again = await desktop.Chat.SendAsync("POST", "/api/chat", body).WaitAsync(TimeSpan.FromMinutes(3));
        var (againText, againEval) = ChatText(again.Body);
        var hb2 = await desktop.WaitStatusAsync("B", s => s["served"]!.GetValue<long>() > servedB0, TimeSpan.FromSeconds(15));
        Console.WriteLine($"  after the handover: {again.Status} \"{againText}\" via {string.Join(",", desktop.Sends.Skip(sends.Count))}; Load directives to the device {loadsBefore} -> {desktop.LoadDirectivesTo(deviceA)}");
        Check(again.Status == 200 && againText == directText && againEval == directEval && hb2 != null,
            $"the desktop's next request is served by the new leader tab B with the same greedy text (\"{againText}\")");
        Check(desktop.ProtocolErrors.Count == 0, $"no protocol error on the desktop's hive sessions ({string.Join("; ", desktop.ProtocolErrors)})");
        _ = tabB;
    }

    /// <summary>The node options of every member of this gate's hive: the same as the tabs' (Tests/Hive/HiveTabAgent.NodeOptions). Seconds, not the defaults' tens.</summary>
    internal static HiveNodeOptions NodeOptions() => new()
    {
        AdvertInterval = TimeSpan.FromSeconds(1), DemandInterval = TimeSpan.FromSeconds(1), PlanInterval = TimeSpan.FromSeconds(1),
        AdvertWait = TimeSpan.FromSeconds(1), RetryAfter = TimeSpan.FromSeconds(5), DirectiveResendAfter = TimeSpan.FromSeconds(3),
        DemandWindow = TimeSpan.FromMinutes(10), PickTimeout = TimeSpan.FromSeconds(60),
    };

    // ---------------------------------------------------------------------------------------------------- the desktop member

    /// <summary>The hive owner and the desktop member (hosts nothing, coordinates), with what the control endpoints and checks read.</summary>
    internal sealed class Desktop : IAsyncDisposable
    {
        private readonly IPortableCrypto _crypto;
        private readonly SwarmKey _root, _key;
        private readonly byte[] _hiveId;
        private readonly string _tracker;
        private readonly bool _browserOutranks;
        private readonly ModelRegistry _sizer;
        private readonly SemaphoreSlim _enrollGate = new(1, 1);
        private readonly object _lock = new();
        private readonly List<HiveSwarmBinding> _bindings = new();
        private readonly ConcurrentDictionary<string, JsonNode> _status = new();
        private readonly ConcurrentDictionary<string, JsonNode> _firstMember = new();
        private readonly ConcurrentDictionary<string, ConcurrentQueue<JsonNode>> _commands = new();
        private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonNode>> _results = new();
        private readonly ConcurrentQueue<(string To, string Skill)> _loads = new();
        private object? _enrollment;
        private HiveMember? _member;
        private HiveChatRouter? _chat;

        private Desktop(IPortableCrypto crypto, SwarmKey root, byte[] hiveId, SwarmKey key, string tracker, bool browserOutranks, ModelRegistry sizer)
        {
            _crypto = crypto; _root = root; _hiveId = hiveId; _key = key; _tracker = tracker; _browserOutranks = browserOutranks; _sizer = sizer;
        }

        public static async Task<Desktop> CreateAsync(IPortableCrypto crypto, string tracker, bool browserOutranks, ModelRegistry sizer)
        {
            var root = await SwarmKey.GenerateAsync(crypto);
            return new Desktop(crypto, root, await SwarmKey.HiveIdAsync(crypto, root.PublicKey), await SwarmKey.GenerateAsync(crypto), tracker, browserOutranks, sizer);
        }

        public string DeviceId => Convert.ToHexString(_key.PublicKey).ToLowerInvariant();
        public HiveChatRouter Chat => _chat ?? throw new InvalidOperationException("the desktop member has not started (no tab enrolled)");
        public string? CoordinatorId => _member?.Coordinator.Coordinator is byte[] c ? Convert.ToHexString(c).ToLowerInvariant() : null;
        public ConcurrentQueue<string> Sends { get; } = new();
        public List<string> ProtocolErrors { get { lock (_lock) return _bindings.Select(b => b.ProtocolError).Where(e => e != null).Select(e => e!).ToList(); } }
        public long FramesReceived { get { lock (_lock) return _bindings.Sum(b => b.FramesReceived); } }
        public int LoadDirectivesTo(string peer) => _loads.Count(l => l.To == peer);
        public string DebugState() => _member == null ? "(not started)" : $"coordinator {Short(CoordinatorId)}; placement {(_member.Node.Placement is { } p ? string.Join(";", p.Placement.Select(e => $"{e.Key}={string.Join(",", e.Value.Select(Short))}")) : "none")}";

        public List<string> PlacedOn(string skill) => _member?.Node.Placement is { } p && p.Placement.TryGetValue(skill, out var peers) ? peers.ToList() : new();

        /// <summary>The first tab to enroll gets the registry: the desktop and the tab's device key, both Coordinator, the desktop at the higher Priority. The desktop member starts then.</summary>
        public async Task<object> EnrollAsync(byte[] devicePublicKey)
        {
            await _enrollGate.WaitAsync();
            try
            {
                if (_enrollment != null) return _enrollment;
                long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                ushort browserPriority = _browserOutranks ? (ushort)30 : BrowserPriority;
                var reg = await SwarmRegistry.CreateSignedAsync(_root, _hiveId, 1,
                    new[] { new SwarmMember(_key.PublicKey, SwarmRole.Coordinator, DesktopPriority, "desktop", now), new SwarmMember(devicePublicKey, SwarmRole.Coordinator, browserPriority, "browser", now) },
                    new[] { new SwarmOwner(_root.PublicKey, "gate owner", now) }, Array.Empty<SwarmRevocation>());
                var wire = reg.ToWire();
                var member = await HiveMember.StartAsync(_crypto, new HiveMembership(_key, _root.PublicKey, _hiveId, wire, _tracker), host: null, new HiveMemberOptions
                {
                    Node = NodeOptions(),
                    OnSession = OnSession,
                });
                member.HandshakeFailed += r => Console.WriteLine($"  desktop: handshake failed: {r.Failure} ({r.Detail})");
                member.Coordinator.OnChanged += _ => Console.WriteLine($"  desktop: coordinator now {Short(CoordinatorId)}");
                member.Node.Planned += plan =>
                {
                    foreach (var d in plan.Directives.Where(d => d.Kind == SpawnDev.Hive.Planning.HiveDirectiveKind.Load)) _loads.Enqueue((d.PeerId, d.SkillKey));
                };
                var chat = new HiveChatRouter(member.Node, (m, a, ct) => SpawnDevAiHiveHost.SkillAsync(_sizer, m, a, ct)) { ExpectedSecondsPerRequest = 2.0 };
                chat.Sending += (peer, m, resumed) => Sends.Enqueue(peer.Name);
                List<HiveSwarmBinding> early;
                lock (_lock) { _member = member; _chat = chat; early = _bindings.ToList(); }
                foreach (var b in early) chat.Bind(b);
                _enrollment = new
                {
                    root = Convert.ToBase64String(_root.PublicKey), hiveId = Convert.ToBase64String(_hiveId), registry = Convert.ToBase64String(wire), trackerUrl = _tracker,
                };
                Console.WriteLine($"  desktop: enrolled browser device {Convert.ToBase64String(devicePublicKey)[..12]}... (Priority {browserPriority}); desktop member {Short(DeviceId)} (Priority {DesktopPriority}) started");
                return _enrollment;
            }
            finally { _enrollGate.Release(); }
        }

        private void OnSession(SwarmSession s)
        {
            var binding = HiveSwarmBinding.Connect(s);
            HiveChatRouter? chat;
            lock (_lock) { _bindings.Add(binding); chat = _chat; }
            chat?.Bind(binding);
            string peer = Convert.ToHexString(s.PeerDevicePublicKey).ToLowerInvariant();
            Console.WriteLine($"  desktop: session with {Short(peer)}");
            _ = s.Closed.ContinueWith(t => Console.WriteLine($"  desktop: session with {Short(peer)} closed: {t.Result}"), TaskScheduler.Default);
        }

        // ---- the tabs' control channel
        public void PutStatus(string tab, JsonNode s)
        {
            _status[tab] = s;
            if (s["member"]?.GetValue<bool>() == true) _firstMember.TryAdd(tab, s);
            if (s["fatal"] != null) Console.WriteLine($"  tab {tab}: FATAL {s["fatal"]}");
        }
        public JsonNode? Status(string tab) => _status.TryGetValue(tab, out var s) ? s : null;
        public JsonNode? FirstMemberStatus(string tab) => _firstMember.TryGetValue(tab, out var s) ? s : null;

        public async Task<JsonNode?> WaitStatusAsync(string tab, Func<JsonNode, bool> condition, TimeSpan timeout)
        {
            var sw = Stopwatch.StartNew();
            while (sw.Elapsed < timeout)
            {
                if (Status(tab) is { } s && s["fatal"] == null)
                {
                    try { if (condition(s)) return s; } catch (Exception) { }
                }
                await Task.Delay(100);
            }
            return null;
        }

        public JsonNode? NextCommand(string tab) => _commands.TryGetValue(tab, out var q) && q.TryDequeue(out var c) ? c : null;

        public async Task<JsonNode> CommandAsync(string tab, object command, TimeSpan timeout)
        {
            var node = JsonSerializer.SerializeToNode(command, J)!.AsObject();
            string id = Guid.NewGuid().ToString("N");
            node["id"] = id;
            var tcs = new TaskCompletionSource<JsonNode>(TaskCreationOptions.RunContinuationsAsynchronously);
            _results[id] = tcs;
            _commands.GetOrAdd(tab, _ => new()).Enqueue(node);
            var r = await tcs.Task.WaitAsync(timeout);
            if (r["ok"]?.GetValue<bool>() != true) throw new Exception($"tab {tab}'s {node["kind"]} failed: {r["error"]}");
            return r;
        }

        public void PutResult(string id, JsonNode result) { if (_results.TryRemove(id, out var t)) t.TrySetResult(result); }

        public async ValueTask DisposeAsync()
        {
            if (_member != null) await _member.DisposeAsync();
        }
    }

    // ---------------------------------------------------------------------------------------------------- the server

    private static WebApplication BuildServer(string wwwroot, int port, Desktop desktop)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { WebRootPath = wwwroot });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(o => o.ListenLocalhost(port));
        var app = builder.Build();
        app.UseWebSockets();
        app.UseRtcSignaling("/announce");
        app.Use(async (ctx, next) =>
        {
            ctx.Response.Headers["Cross-Origin-Opener-Policy"] = "same-origin";
            ctx.Response.Headers["Cross-Origin-Embedder-Policy"] = "require-corp";
            ctx.Response.Headers["Cross-Origin-Resource-Policy"] = "cross-origin";
            ctx.Response.Headers["Cache-Control"] = "no-store";
            await next();
        });
        app.MapGet("/hive-gate/b/info", () => Results.Json(new { deviceTotalBytes = BrowserDeviceTotal }, J));
        app.MapPost("/hive-gate/b/enroll", async (HttpRequest req) =>
        {
            var body = await JsonNode.ParseAsync(req.Body);
            return Results.Json(await desktop.EnrollAsync(Convert.FromBase64String(body!["devicePublicKey"]!.GetValue<string>())), J);
        });
        app.MapPost("/hive-gate/b/status", async (HttpRequest req) =>
        {
            var body = (await JsonNode.ParseAsync(req.Body))!;
            desktop.PutStatus(body["tab"]?.GetValue<string>() ?? "?", body);
            return Results.Ok();
        });
        app.MapGet("/hive-gate/b/command", (string tab) => desktop.NextCommand(tab) is { } c ? Results.Json(c, J) : Results.NoContent());
        app.MapPost("/hive-gate/b/result", async (HttpRequest req) =>
        {
            var body = (await JsonNode.ParseAsync(req.Body))!;
            desktop.PutResult(body["id"]!.GetValue<string>(), body["result"]!);
            return Results.Ok();
        });
        var files = new PhysicalFileProvider(wwwroot);
        app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = files });
        app.UseStaticFiles(new StaticFileOptions
        {
            FileProvider = files, ServeUnknownFileTypes = true, DefaultContentType = "application/octet-stream", ContentTypeProvider = new FileExtensionContentTypeProvider(),
        });
        app.MapFallbackToFile("index.html", new StaticFileOptions { FileProvider = files });
        return app;
    }

    // ---------------------------------------------------------------------------------------------------- browser plumbing

    private static async Task<IPage> OpenTabAsync(IBrowserContext browser, string url, string tab, string? keyName)
    {
        var page = await browser.NewPageAsync();
        page.Console += (_, msg) =>
        {
            var t = msg.Text;
            if (t.StartsWith("[HiveAgent") || t.StartsWith("[hive]") || msg.Type == "error") Console.WriteLine($"  [{tab}] {t}");
        };
        page.PageError += (_, err) => Console.WriteLine($"  [{tab} pageerror] {err}");
        string u = $"{url}?hiveagent=1&tab={tab}{(keyName != null ? $"&keyname={keyName}" : "")}";
        await page.GotoAsync(u, new() { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 60_000 });
        Console.WriteLine($"  opened tab {tab}: {u}");
        return page;
    }

    // Chrome processes on Yoda can outlive their browser (ghosts that keep the profile locked): kill the ones whose command line names THIS run's profile
    // (they are this gate's by construction), by PID.
    private static void KillLeftoverChrome(string profile)
    {
        try
        {
            var psi = new ProcessStartInfo("powershell", "-NoProfile -Command \"Get-CimInstance Win32_Process -Filter \\\"Name='chrome.exe'\\\" | Where-Object { $_.CommandLine -like '*" + profile.Replace("'", "''") + "*' } | ForEach-Object { $_.ProcessId }\"")
            { RedirectStandardOutput = true, UseShellExecute = false };
            using var p = Process.Start(psi)!;
            var pids = p.StandardOutput.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(int.Parse).ToList();
            p.WaitForExit();
            foreach (var pid in pids) { try { Process.GetProcessById(pid).Kill(); } catch (Exception) { } }
            if (pids.Count > 0) Console.WriteLine($"  killed {pids.Count} leftover chrome process(es) of this run's profile: {string.Join(",", pids)}");
        }
        catch (Exception ex) { Console.WriteLine($"  (could not look for leftover chrome processes: {ex.Message})"); }
    }

    private static void DeleteProfile(string profile)
    {
        for (int i = 0; i < 5; i++)
        {
            try { if (Directory.Exists(profile)) Directory.Delete(profile, recursive: true); return; }
            catch (Exception) { Thread.Sleep(1000); }
        }
        Console.WriteLine($"  (could not delete {profile}: delete it by hand)");
    }

    // ---------------------------------------------------------------------------------------------------- helpers

    private static (string Text, int Eval) ChatText(string? body)
    {
        if (string.IsNullOrEmpty(body)) return ("", -1);
        try
        {
            var root = JsonNode.Parse(body)!;
            return (root["message"]?["content"]?.GetValue<string>() ?? "", root["eval_count"]?.GetValue<int>() ?? -1);
        }
        catch (JsonException) { return ("", -1); }
    }

    private static int Completed(JsonNode? status, string id)
        => status?["resident"]?.AsArray().FirstOrDefault(n => n!["id"]?.GetValue<string>() == id)?["completed"]?.GetValue<int>() ?? -1;

    private static string Short(string? id) => id == null ? "none" : id.Length > 8 ? id[..8] : id;

    private static string Brief(JsonNode? s) => s == null ? "(no status)"
        : $"leader {s["isLeader"]}, member {s["member"]}, device {Short(s["deviceId"]?.GetValue<string>())}, sessions {s["sessions"]}, coordinator {Short(s["coordinator"]?.GetValue<string>())}, error {s["startError"]}{(s["fatal"] != null ? $", FATAL {s["fatal"]}" : "")}";
}
