using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using SpawnDev.AI.Hive;
using SpawnDev.AI.Server;
using SpawnDev.Hive;
using SpawnDev.SpawnJS;
using SpawnDev.SpawnJS.Cryptography;

namespace SpawnDev.AI.Demo.Tests.Hive;

/// <summary>
/// The browser half of SpawnDev.AI.Hive.Gate `hive-browser-test` (HiveBrowserGate.cs): one per tab, started with <c>?hiveagent=1&amp;tab=A</c>. It runs this
/// tab's <see cref="BrowserHiveMember"/> exactly as an app would (leader election, the member over the SharedWorker), reports the tab's state to the gate,
/// and carries out the gate's commands: a request made DIRECTLY to the SharedWorker through this tab's own <see cref="AiWorkerClient"/>, the path a
/// non-leader tab uses (no relay through the leader). The gate drives the scenario (which tab opens, closes, what is compared) from its own process.
/// Only built with <c>-p:SpawnDevAIHive=true</c>.
/// </summary>
/// <remarks>
/// Control endpoints (the gate serves them on the page's origin under <c>/hive-gate/b/</c>): <c>enroll</c> (the device's public key in; the owner-signed
/// registry, hive id, root and tracker out), <c>status</c> (this tab's state, every 250 ms), <c>command</c> (the next command for this tab, 204 when none),
/// <c>result</c> (a command's answer). Query: <c>tab</c> names the tab; <c>keyname</c> overrides the device key's name (the gate's red-check of the handover:
/// a tab with ANOTHER key is not the same device).
/// </remarks>
public static class HiveTabAgent
{
    private static readonly JsonSerializerOptions J = new(JsonSerializerDefaults.Web);

    /// <summary>True when the page was opened as a hive agent tab (<c>?hiveagent=1</c>).</summary>
    public static bool RequestedFromLocation() => AiTestSuiteRunner.QueryValue("hiveagent") is "1" or "true";

    // BrowserHiveMemberOptions.OnMember was called in time; the membership has started
    private static bool _announced, _started;

    /// <summary>Runs this tab's agent until the page closes.</summary>
    public static async Task RunAsync(IServiceProvider services)
    {
        var js = services.GetRequiredService<SpawnJSRuntime>();
        var http = services.GetRequiredService<HttpClient>();
        var worker = services.GetRequiredService<AiWorkerClient>();
        string tab = AiTestSuiteRunner.QueryValue("tab") ?? "?";
        string keyName = AiTestSuiteRunner.QueryValue("keyname") ?? "spawndev-ai-hive-device";
        void Log(string s) => Console.WriteLine($"[HiveAgent {tab}] {s}");
        var clock = Stopwatch.StartNew();
        var directives = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var phases = new List<string>();
        try
        {
            Log($"worker: {await worker.InitAsync()}");
            var info = await GetJsonAsync(http, "/hive-gate/b/info");
            var crypto = new BrowserWASMCrypto(js);
            await using var member = new BrowserHiveMember(crypto, worker, new BrowserHiveMemberOptions
            {
                LockName = "spawndev-ai-hive-gate",
                KeyName = keyName,
                Host = new SpawnDevAiWorkerHiveHostOptions { DeviceTotalBytes = info["deviceTotalBytes"]!.GetValue<long>() },
                Node = NodeOptions(),
                // Before the member starts: neither a session nor MemberChanged may come first
                OnMember = m => _announced = m.Sessions == 0 && !_started,
            }, js);
            var key = await member.DeviceKeyAsync();
            string keyB64 = Convert.ToBase64String(key.PublicKey);
            Log($"device key {keyB64[..12]}... (key name {keyName})");
            if (await member.Store.GetAsync(BrowserHiveMember.RegistryName) == null)
            {
                // The first tab of this origin enrolls the device: the owner (the gate) signs a registry with it, and every tab after finds it kept.
                var e = await PostJsonAsync(http, "/hive-gate/b/enroll", new { devicePublicKey = keyB64, tab });
                // What a browser has that was in another hive before: enrolling has to remove it, or the member does not start
                await member.Store.PutAsync(BrowserHiveMember.TrustName, new byte[] { 1, 2, 3 });
                await member.SaveEnrollmentAsync(Convert.FromBase64String(e["root"]!.GetValue<string>()), Convert.FromBase64String(e["hiveId"]!.GetValue<string>()),
                    Convert.FromBase64String(e["registry"]!.GetValue<string>()), e["trackerUrl"]!.GetValue<string>());
                Log("enrolled; membership kept in IndexedDB");
            }
            else Log("membership found in IndexedDB (enrolled by an earlier tab)");
            member.MemberChanged += () =>
            {
                _started |= member.Member != null;
                Log(member.Member != null ? $"member started (device {member.Member.DeviceId[..12]}...)" : $"member stopped ({member.StartError?.Message})");
                // When a directive arrived (the worker's own console never reaches the page); its duration is the host's Loads.
                if (member.Member?.Node is { } node) node.DirectiveReceived += d => directives.Enqueue($"{d.Kind} received at {clock.ElapsedMilliseconds} ms");
            };
            member.Start();
            _ = SampleProgressAsync(worker, phases, clock);

            int seq = 0;
            while (true)
            {
                await PostJsonAsync(http, "/hive-gate/b/status", Status(tab, keyB64, member, seq++, directives.Concat(member.Host?.Loads
                    .Select(l => $"Load {l.SkillKey} took {l.Took.TotalMilliseconds:F0} ms {l.Status}") ?? Array.Empty<string>()).ToList(), Locked(phases)), allowEmpty: true);
                using var cmdResp = await http.GetAsync($"/hive-gate/b/command?tab={tab}");
                if (cmdResp.StatusCode == HttpStatusCode.OK)
                {
                    var cmd = JsonNode.Parse(await cmdResp.Content.ReadAsStringAsync())!;
                    _ = RunCommandAsync(http, worker, member, tab, cmd, Log);
                }
                await Task.Delay(250);
            }
        }
        catch (Exception ex)
        {
            Log($"agent failed: {ex.GetType().Name}: {ex.Message}");
            try { await PostJsonAsync(http, "/hive-gate/b/status", new { tab, fatal = $"{ex.GetType().Name}: {ex.Message}" }, allowEmpty: true); } catch { }
        }
    }

    /// <summary>The node options of every member of the gate's hive (the desktop's are the same): seconds, not the defaults' tens.</summary>
    public static HiveNodeOptions NodeOptions() => new()
    {
        AdvertInterval = TimeSpan.FromSeconds(1), DemandInterval = TimeSpan.FromSeconds(1), PlanInterval = TimeSpan.FromSeconds(1),
        AdvertWait = TimeSpan.FromSeconds(1), RetryAfter = TimeSpan.FromSeconds(5), DirectiveResendAfter = TimeSpan.FromSeconds(3),
        DemandWindow = TimeSpan.FromMinutes(10), PickTimeout = TimeSpan.FromSeconds(60),
    };

    // The worker's progress (GET /ai/progress) as phase changes with the time since the agent started: "download 386 MB at 1200 ms", "load at 9000 ms", ...
    private static async Task SampleProgressAsync(AiWorkerClient worker, List<string> phases, Stopwatch clock)
    {
        string last = "idle";
        AiProgress? lastP = null;
        while (true)
        {
            var p = await worker.GetProgressAsync();
            string phase = p?.Phase ?? "idle";
            if (phase != last)
            {
                string tail = lastP is { Phase: "download" } d ? $" (download ended: {d.BytesReceived >> 20} of {d.TotalBytes >> 20} MB, {d.BytesPerSecond / 1e6:F1} MB/s)" : "";
                lock (phases) phases.Add($"{phase} {p?.Model} at {clock.ElapsedMilliseconds} ms{tail}");
                last = phase;
            }
            lastP = p;
            await Task.Delay(250);
        }
    }

    private static List<string> Locked(List<string> l) { lock (l) return l.ToList(); }

    private static object Status(string tab, string keyB64, BrowserHiveMember member, int seq, List<string> directives, List<string> phases)
    {
        var m = member.Member;
        var host = member.Host;
        var st = host?.LastState;
        return new
        {
            tab, seq, keyB64,
            isLeader = member.IsLeader,
            member = m != null,
            announced = _announced,
            deviceId = m?.DeviceId,
            startError = member.StartError?.Message,
            sessions = m?.Sessions ?? 0,
            coordinator = m?.Coordinator.Coordinator is byte[] c ? Convert.ToHexString(c).ToLowerInvariant() : null,
            served = member.Served,
            changedRaised = host?.ChangedRaised ?? 0,
            polls = host?.PollCounts.Polls ?? 0,
            budgetsApplied = host?.BudgetsApplied,
            mode = st?.Mode.ToString(),
            assigned = st?.Assigned.Select(a => new { id = a.Id, state = a.State.ToString() }),
            resident = st?.Resident.Select(r => new { id = r.Id, completed = r.Telemetry.Completed }),
            active = st?.Active,
            directives,
            phases,
        };
    }

    // A command: { id, kind: "direct" | "direct-stream", method, path, body | model, messages, options }. The answer goes to /hive-gate/b/result.
    private static async Task RunCommandAsync(HttpClient http, AiWorkerClient worker, BrowserHiveMember member, string tab, JsonNode cmd, Action<string> log)
    {
        string id = cmd["id"]!.GetValue<string>(), kind = cmd["kind"]!.GetValue<string>();
        var clock = Stopwatch.StartNew();
        object result;
        long servedBefore = member.Served;
        try
        {
            switch (kind)
            {
                case "direct":
                {
                    // Straight to the SharedWorker through this tab's own client: the path a non-leader tab takes.
                    var frames = new List<string>();
                    await worker.SendAsync(cmd["method"]!.GetValue<string>(), cmd["path"]!.GetValue<string>(), cmd["body"]?.GetValue<string>(), f => frames.Add(f.ToJson()));
                    result = new { ok = true, frames, ms = clock.ElapsedMilliseconds, servedBefore, servedAfter = member.Served };
                    break;
                }
                case "direct-stream":
                {
                    var messages = cmd["messages"]!.AsArray().Select(n => new AiChatMessage(n!["role"]!.GetValue<string>(), n["content"]!.GetValue<string>())).ToList();
                    var options = new AiGenerationOptions { Strategy = "greedy", Temperature = 0, MaxOutputTokens = cmd["maxTokens"]!.GetValue<int>() };
                    var sb = new StringBuilder();
                    AiChatUsage? usage = null;
                    string done = await worker.ChatStreamAsync(cmd["model"]!.GetValue<string>(), messages, options, d => sb.Append(d), onUsage: u => usage = u);
                    result = new { ok = true, text = sb.ToString(), done, tokens = usage?.GeneratedTokens, ms = clock.ElapsedMilliseconds, servedBefore, servedAfter = member.Served };
                    break;
                }
                case "ask-to-lead":
                    member.AskToLead();
                    result = new { ok = true };
                    break;
                default: result = new { ok = false, error = $"unknown command {kind}" }; break;
            }
        }
        catch (Exception ex) { result = new { ok = false, error = $"{ex.GetType().Name}: {ex.Message}" }; }
        log($"command {kind} done in {clock.ElapsedMilliseconds} ms");
        await PostJsonAsync(http, "/hive-gate/b/result", new { tab, id, result }, allowEmpty: true);
    }

    private static async Task<JsonNode> GetJsonAsync(HttpClient http, string path)
    {
        using var resp = await http.GetAsync(path);
        string text = await resp.Content.ReadAsStringAsync();
        if (!resp.IsSuccessStatusCode) throw new Exception($"GET {path}: {(int)resp.StatusCode} {text}");
        return JsonNode.Parse(text)!;
    }

    private static async Task<JsonNode> PostJsonAsync(HttpClient http, string path, object body, bool allowEmpty = false)
    {
        using var content = new StringContent(JsonSerializer.Serialize(body, J), Encoding.UTF8, "application/json");
        using var resp = await http.PostAsync(path, content);
        string text = await resp.Content.ReadAsStringAsync();
        if (!resp.IsSuccessStatusCode) throw new Exception($"POST {path}: {(int)resp.StatusCode} {text}");
        return text.Length == 0 && allowEmpty ? new JsonObject() : JsonNode.Parse(text)!;
    }
}
