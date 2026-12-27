using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using SpawnDev.AI;
using SpawnDev.AI.Hive;
using SpawnDev.AI.Server;
using SpawnDev.Hive;
using SpawnDev.Hive.Planning;
using SpawnDev.Hive.Wire;
using ILGPU.Runtime;
using SpawnDev.ILGPU.ML;

/// <summary>
/// `hive-browser-unit`: the browser hive member's adapter (SpawnDevAiWorkerHiveHost) and the frame relay, model-free (no GPU, nothing loads).
/// <list type="bullet">
/// <item>Part A, against a FAKE worker (a recording IAiFrameChannel that answers the /ai/hive routes with real AiHiveState JSON): each directive maps to its route
/// and body (Load: { id, mayEvict } with the planner's victims filtered to current assignments; Unload { id }; SetBudget { bytes }; the Load announcement POST
/// /ai/hive/expect made before Announce returns), each answer maps to its ack (409 model_room = Refused with needs; a 400 not_an_assignment_id Unload = Ready),
/// Changed is raised on every change the poll sees (a load, an eviction, a budget, telemetry) and NOT when nothing changed, and CanServeLocally answers from the
/// last state with the worker's port blocked (no call, no wait).</item>
/// <item>Part B, against the REAL router over a CPU Managed registry through the worker's own frame transport (AiWorkerServer.FrameTransport): the server half
/// the adapter relies on (Managed mode and the initial share applied, { id } bodies, POST /ai/hive/expect holding a request until the announcement ends,
/// state?cached=0, a strict Load refused with nothing assigned), and the relay: a request served through HiveLoopback over the channel gives the frames the
/// in-process router gives.</item>
/// </list>
/// </summary>
internal static class HiveBrowserUnit
{
    private static readonly JsonSerializerOptions J = new(JsonSerializerDefaults.Web);

    public static async Task<int> RunAsync(string[] args)
    {
        string model = args.Length > 1 ? args[1] : "smollm2:360m-instruct-q8_0";
        int failures = 0;
        void Check(bool ok, string what) { Console.WriteLine($"TEST: {what.Replace('|', '/').ReplaceLineEndings(" ")}|{(ok ? "PASS" : "FAIL")}"); if (!ok) failures++; }
        var clock = Stopwatch.StartNew();
        await PartAAsync(Check);
        await PartBAsync(Check, model);
        Console.WriteLine($"RESULTS: Failed: {failures} in {clock.Elapsed.TotalSeconds:F1} s");
        return failures;
    }

    // ------------------------------------------------------------------------------------------------ part A: the fake worker

    private static async Task PartAAsync(Action<bool, string> Check)
    {
        const long total = 8_000_000_000;
        var fake = new FakeWorker();
        ArgumentOutOfRangeException? noTotal = null;
        try { await SpawnDevAiWorkerHiveHost.CreateAsync(fake, new SpawnDevAiWorkerHiveHostOptions()); } catch (ArgumentOutOfRangeException ex) { noTotal = ex; }
        Check(noTotal != null && fake.Calls.Count == 0, "CreateAsync refuses a browser host without DeviceTotalBytes, before any worker call");

        await using var host = await SpawnDevAiWorkerHiveHost.CreateAsync(fake, new SpawnDevAiWorkerHiveHostOptions
        {
            DeviceTotalBytes = total, DeviceId = "browser-unit", PollInterval = TimeSpan.FromMilliseconds(100),
        });
        var first = fake.Calls.Take(3).ToList();
        Check(first.Count == 3 && first[0].Is("POST", "/ai/hive/mode") && Json(first[0].Body)?["mode"]?.GetValue<string>() == "managed"
            && first[1].Is("POST", "/ai/hive/budget") && Json(first[1].Body)?["bytes"]?.GetValue<long>() == total / 2
            && first[2].Is("GET", "/ai/hive/state?cached=0") && fake.State.Mode == ResidencyMode.Managed && fake.State.BudgetBytes == total / 2,
            $"CreateAsync: POST /ai/hive/mode {{managed}}, POST /ai/hive/budget {{half the device}}, then the cheap state read ({string.Join(", ", first)})");

        int changed = 0;
        host.Changed += () => Interlocked.Increment(ref changed);
        var st = await host.GetStateAsync();
        Check(st.BudgetBytes == total / 2 && st.DeviceTotalBytes == total && st.DeviceId == "browser-unit" && st.DeviceFreeBytes == -1 && st.SupportsSetBudget
            && st.Backend == "WebGPU/browser" && st.Resident.Count == 0 && fake.Calls.Last().Is("GET", "/ai/hive/state"),
            "GetStateAsync reads GET /ai/hive/state (with the cached list) and maps it as the desktop host does: budget, device total and id, -1 free, set-budget support");

        // No change, no Changed (the poll reads every 100 ms).
        await Task.Delay(500);
        Check(changed == 0 && host.PollCounts.Polls >= 3, $"the poll raises no Changed while the worker's state stays the same ({changed} raised over {host.PollCounts.Polls} polls)");

        // ---- Load: the route and its body
        string id = "smollm2:360m-instruct-q8_0";
        var skill = new HiveSkill(id, new[] { new HiveModel(id, 500_000_000) }, HiveFitMode.Sum);
        fake.SeedAssignment("old:1b", resident: true);
        int callsBefore = fake.Calls.Count, c0 = changed;
        var progress = new List<double>();
        var load = await host.LoadAsync(skill, new[] { id }, new[] { "old:1b", "gone:1b" }, new SyncProgress(progress.Add), CancellationToken.None);
        var loadCalls = fake.Calls.Skip(callsBefore).Where(c => !c.Path.StartsWith("/ai/hive/state")).ToList();
        var loadBody = loadCalls.FirstOrDefault(c => c.Is("POST", "/ai/hive/load")) is { } lc ? Json(lc.Body) : null;
        Check(load.Status == HiveAckStatus.Ready && loadBody?["id"]?.GetValue<string>() == id
            && loadBody?["mayEvict"]?.AsArray().Select(n => n!.GetValue<string>()).SequenceEqual(new[] { "old:1b" }) == true
            && loadCalls.Last().Is("POST", "/ai/hive/expect") && Json(loadCalls.Last().Body)?["end"]?.GetValue<bool>() == true && changed > c0,
            $"Load = POST /ai/hive/load {{ id, mayEvict }} with the planner's victims that are still assignments (gone:1b dropped), then the announcement ended, Changed raised ({string.Join(", ", loadCalls)}: {loadBody?.ToJsonString()})");
        Check(progress.Count > 0 && progress.Last() == 1, $"the load reports progress, ending at 1 ({string.Join(", ", progress)})");

        callsBefore = fake.Calls.Count;
        await host.LoadAsync(skill, new[] { id }, null, null, CancellationToken.None);
        var plain = fake.Calls.Skip(callsBefore).FirstOrDefault(c => c.Is("POST", "/ai/hive/load"));
        Check(plain != null && Json(plain.Body) is { } pb && pb["id"]?.GetValue<string>() == id && !pb.AsObject().ContainsKey("mayEvict"),
            $"a Load without mayEvict sends no mayEvict field (the residency's own choice) ({plain?.Body})");

        var room = await host.LoadAsync(new HiveSkill("room:1b", new[] { new HiveModel("room:1b", 1) }), new[] { "room:1b" }, Array.Empty<string>(), null, CancellationToken.None);
        Check(room.Status == HiveAckStatus.Refused && room.Needs?.SequenceEqual(new[] { "old:1b" }) == true,
            $"409 model_room maps to Refused with what the load would also need ({room.Status}, needs {string.Join(",", room.Needs ?? Array.Empty<string>())}: {room.Reason})");

        callsBefore = fake.Calls.Count;
        var turns = await host.LoadAsync(skill with { FitMode = HiveFitMode.Turns }, new[] { id }, null, null, CancellationToken.None);
        Check(turns.Status == HiveAckStatus.Failed && fake.Calls.Skip(callsBefore).All(c => !c.Is("POST", "/ai/hive/load")),
            $"a Turns skill Fails without a load call ({turns.Reason})");

        // ---- the Load announcement: posted on the caller's thread, before Announce returns (the node acknowledges after DirectiveReceived returns)
        callsBefore = fake.Calls.Count;
        host.Announce(new HiveDirectiveMessage(1, 1, new byte[16], HiveDirectiveKind.Load, id, new[] { id }, skill, null, 0));
        var announced = fake.Calls.Skip(callsBefore).ToList();
        Check(announced.Count == 1 && announced[0].Is("POST", "/ai/hive/expect") && Json(announced[0].Body) is { } ab
            && ab["ids"]!.AsArray().Select(n => n!.GetValue<string>()).SequenceEqual(new[] { id }) && ab["end"]?.GetValue<bool>() == false,
            $"Announce(Load) posts POST /ai/hive/expect {{ ids, end: false }} before it returns ({string.Join(", ", announced)})");
        callsBefore = fake.Calls.Count;
        host.Announce(new HiveDirectiveMessage(1, 2, new byte[16], HiveDirectiveKind.Unload, id, new[] { id }, null, null, 0));
        Check(fake.Calls.Count == callsBefore, "Announce ignores a directive that is not a Load");

        // ---- Unload and SetBudget
        callsBefore = fake.Calls.Count; c0 = changed;
        var unload = await host.UnloadAsync(id, new[] { id, "bogus" });
        var unloads = fake.Calls.Skip(callsBefore).Where(c => c.Is("POST", "/ai/hive/unload")).Select(c => Json(c.Body)?["id"]?.GetValue<string>()).ToList();
        Check(unload.Status == HiveAckStatus.Ready && unloads.SequenceEqual(new[] { id, "bogus" }) && changed > c0,
            $"Unload = POST /ai/hive/unload {{ id }} per model; an id the worker could not have (400 not_an_assignment_id) is already gone: Ready ({unload.Reason})");
        c0 = changed;
        var budget = await host.SetBudgetAsync(3_000_000_000);
        var zero = await host.SetBudgetAsync(0);
        Check(budget.Status == HiveAckStatus.Ready && fake.State.BudgetBytes == 3_000_000_000 && host.BudgetsApplied.SequenceEqual(new[] { 3_000_000_000L })
            && zero.Status == HiveAckStatus.Failed && changed > c0,
            $"SetBudget = POST /ai/hive/budget {{ bytes }}: Ready and applied, Changed raised; the worker's 400 for 0 is Failed ({zero.Reason})");

        // ---- Changed for every change the worker makes on its own (another tab's request, another kind's eviction, a budget, a load)
        async Task<bool> ChangedOn(string what, Action mutate)
        {
            int before = Volatile.Read(ref changed);
            mutate();
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 2000 && Volatile.Read(ref changed) == before) await Task.Delay(20);
            bool ok = Volatile.Read(ref changed) > before;
            Console.WriteLine($"  {what}: Changed {(ok ? $"after {sw.ElapsedMilliseconds} ms" : "NOT raised within 2 s")}");
            return ok;
        }
        bool telemetry = await ChangedOn("telemetry (a request completed in another tab)", () => fake.Telemetry("old:1b", completed: 3, totalMs: 812.5));
        bool queue = await ChangedOn("queue (a request started)", () => fake.Mutate(s => s with { Active = 1 }));
        bool evicted = await ChangedOn("eviction (another kind's load dropped a model)", () => fake.Evict("old:1b"));
        bool loaded = await ChangedOn("a load seen in the worker", () => fake.SeedAssignment("other:1b", resident: true));
        bool budgeted = await ChangedOn("a budget set behind the host's back", () => fake.Mutate(s => s with { BudgetBytes = 1_000_000_000 }));
        Check(telemetry && queue && evicted && loaded && budgeted,
            $"Changed is raised for every change in the worker the host did not make: telemetry {telemetry}, queue {queue}, eviction {evicted}, load {loaded}, budget {budgeted}");
        int settled = changed;
        await Task.Delay(400);
        Check(changed == settled, $"and only once per change (no Changed while it stays: {changed - settled} extra)");

        // ---- CanServeLocally: synchronous, from the last state, with the worker's port blocked
        var otherSkill = new HiveSkill("other:1b", new[] { new HiveModel("other:1b", 1) });
        var missing = new HiveSkill("missing:1b", new[] { new HiveModel("missing:1b", 1) });
        fake.Block = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await Task.Delay(300);   // the poll is now stuck on the blocked port
        int callsBlocked = fake.Calls.Count;
        var sync = Stopwatch.StartNew();
        var answer = Task.Run(() => (host.CanServeLocally(otherSkill), host.CanServeLocally(missing)));
        bool returned = answer.Wait(TimeSpan.FromSeconds(1));
        sync.Stop();
        Check(returned && answer.Result == (true, false) && fake.Calls.Count == callsBlocked,
            $"CanServeLocally answers from the last state read while the worker's port is blocked: no call, no wait ({(returned ? $"{answer.Result}, {sync.Elapsed.TotalMilliseconds:F1} ms" : "did not return within 1 s")}, calls {fake.Calls.Count - callsBlocked})");
        fake.Block.SetResult();
        fake.Block = null;
        fake.Mutate(s => s with { Draining = true });
        var sw2 = Stopwatch.StartNew();
        while (sw2.ElapsedMilliseconds < 2000 && host.CanServeLocally(otherSkill)) await Task.Delay(20);
        Check(!host.CanServeLocally(otherSkill), "CanServeLocally is false once the worker drains (from the next state read)");
    }

    /// <summary>A worker that answers the /ai/hive routes from an AiHiveState it holds, and records every call (method, path, body).</summary>
    private sealed class FakeWorker : IAiFrameChannel
    {
        private readonly object _lock = new();
        private readonly List<Call> _calls = new();
        public AiHiveState State = new(ResidencyMode.OnDemand, Array.Empty<AiHiveAssignment>(), Array.Empty<AiHiveResidentModel>(), 0, 0, 0, false, false, null, 0, null, 0, 0,
            Array.Empty<AiHiveEviction>(), new[] { "smollm2:360m-instruct-q8_0" }, DateTime.UtcNow);
        public volatile TaskCompletionSource? Block;

        public List<Call> Calls { get { lock (_lock) return _calls.ToList(); } }

        public void Mutate(Func<AiHiveState, AiHiveState> f) { lock (_lock) State = f(State) with { AtUtc = DateTime.UtcNow }; }

        public void SeedAssignment(string id, bool resident) => Mutate(s => s with
        {
            Assigned = s.Assigned.Where(a => a.Id != id).Append(new AiHiveAssignment(id, id, Array.Empty<AdapterRef>(), false, resident, resident ? 100 : 0, 0,
                resident ? AiHiveAssignmentState.Resident : AiHiveAssignmentState.Loading, null, null)).ToList(),
            Resident = resident ? s.Resident.Where(r => r.Id != id).Append(new AiHiveResidentModel(id, 100, 0, 0, new AiModelTelemetry(0, null, null, null, null, null), DateTime.UtcNow)).ToList() : s.Resident,
        });

        public void Evict(string id) => Mutate(s => s with
        {
            Resident = s.Resident.Where(r => r.Id != id).ToList(),
            Assigned = s.Assigned.Select(a => a.Id == id ? a with { Resident = false, Bytes = 0, State = AiHiveAssignmentState.Evicted } : a).ToList(),
        });

        public void Telemetry(string id, int completed, double totalMs) => Mutate(s => s with
        {
            Resident = s.Resident.Select(r => r.Id == id ? r with { Telemetry = new AiModelTelemetry(completed, null, null, null, null, totalMs) } : r).ToList(),
        });

        public async Task SendAsync(string method, string path, string? bodyJson, Action<AiWireFrame> onFrame, CancellationToken ct = default)
        {
            lock (_lock) _calls.Add(new Call(method, path, bodyJson));
            if (Block is { } block) await block.Task.WaitAsync(ct);
            await Task.Yield();
            var (status, data) = Answer(method, path, Json(bodyJson));
            onFrame(new AiWireFrame { T = "json", Status = status, Data = data });
            onFrame(new AiWireFrame { T = "end" });
        }

        private (int, string) Answer(string method, string path, JsonNode? body)
        {
            string Ok(string? loaded = null) => JsonSerializer.Serialize(new { loaded, state = State }, J);
            switch (method, path.Split('?')[0])
            {
                case ("GET", "/ai/hive/state"):
                    AiHiveState st;
                    lock (_lock) st = path.EndsWith("cached=0") ? State with { Cached = null } : State;
                    return (200, JsonSerializer.Serialize(st, J));
                case ("POST", "/ai/hive/mode"): Mutate(s => s with { Mode = ResidencyMode.Managed }); return (200, Ok());
                case ("POST", "/ai/hive/budget"):
                    long bytes = body?["bytes"]?.GetValue<long>() ?? 0;
                    if (bytes <= 0) return (400, JsonSerializer.Serialize(new { error = "'bytes' must be a positive integer" }, J));
                    Mutate(s => s with { BudgetBytes = bytes });
                    return (200, Ok());
                case ("POST", "/ai/hive/expect"): return (200, JsonSerializer.Serialize(new { expected = body?["ids"], end = body?["end"]?.GetValue<bool>() ?? false }, J));
                case ("POST", "/ai/hive/load"):
                    string id = body?["id"]?.GetValue<string>() ?? "";
                    if (id == "room:1b")
                        return (409, JsonSerializer.Serialize(new { error = "model_room", model = id, id, shortBytes = 5, needs = new[] { new { id = "old:1b", bytes = 100 } }, dropped = Array.Empty<object>(), message = "no room" }, J));
                    // Loading first (a poll in between sees it), then resident.
                    SeedAssignment(id, resident: false);
                    Mutate(s => s with { Assigned = s.Assigned.Select(a => a.Id == id ? a with { Progress = new AiLoadProgress(id, "loading", 0.5) } : a).ToList() });
                    SeedAssignment(id, resident: true);
                    return (200, Ok(id));
                case ("POST", "/ai/hive/unload"):
                    string uid = body?["id"]?.GetValue<string>() ?? "";
                    if (uid == "bogus") return (400, JsonSerializer.Serialize(new { error = "'bogus' is not an assignment id of this server", code = "not_an_assignment_id" }, J));
                    Mutate(s => s with { Assigned = s.Assigned.Where(a => a.Id != uid).ToList(), Resident = s.Resident.Where(r => r.Id != uid).ToList() });
                    return (200, Ok());
                case ("GET", "/ai/hive/canfit"):
                    return (200, JsonSerializer.Serialize(new AiHiveFit("smollm2:360m-instruct-q8_0", 500_000_000, AiHiveFitBytesSource.Estimate, false, true, true, -1, 0, 0), J));
                default: return (404, JsonSerializer.Serialize(new { error = $"unknown route {method} {path}" }, J));
            }
        }
    }

    internal sealed record Call(string Method, string Path, string? Body)
    {
        public bool Is(string method, string path) => Method == method && Path == path;
        public override string ToString() => $"{Method} {Path}";
    }

    // ------------------------------------------------------------------------------------------------ part B: the real router through the worker's transport

    private static async Task PartBAsync(Action<bool, string> Check, string model)
    {
        using var context = MLContext.Create().ToContext();
        using var acc = MLContext.CreateCpuAccelerator(context);
        await using var residency = new ModelResidency(acc);
        await using var registry = new ModelRegistry(new OllamaCacheModelProvider(new OllamaModelStore()), acc, 8192, residency);
        var router = new AiApiRouter(new AiChatEngine(registry)) { AllowHiveDirectives = true }; // as the worker's
        var worker = new DirectWorker(router);
        string id = await registry.Provider.ResolveAsync(model) ?? throw new FileNotFoundException(model);
        long estimate = await registry.Provider.EstimateDeviceBytesAsync(id, 8192);

        await using var host = await SpawnDevAiWorkerHiveHost.CreateAsync(worker, new SpawnDevAiWorkerHiveHostOptions { DeviceTotalBytes = 6_000_000_000 });
        Check(registry.Mode == ResidencyMode.Managed && residency.BudgetBytes == 3_000_000_000,
            $"real router: CreateAsync put the worker's registry in Managed mode with half the device as its budget ({registry.Mode}, {residency.BudgetBytes})");

        var skill = await host.SkillAsync(model);
        Check(skill.Key == id && skill.Models.Count == 1 && skill.Models[0].Key == id && skill.Models[0].Bytes == estimate && skill.FitMode == HiveFitMode.Sum,
            $"real router: SkillAsync over GET /ai/hive/canfit: key and model key the assignment id {id}, bytes the provider's estimate ({estimate >> 20} MB)");

        var cheap = await RouteAsync(worker, "GET", "/ai/hive/state?cached=0");
        var full = await RouteAsync(worker, "GET", "/ai/hive/state");
        Check(cheap.Status == 200 && JsonNode.Parse(cheap.Data!)!["cached"] == null && full.Status == 200
            && JsonNode.Parse(full.Data!)!["cached"]!.AsArray().Any(n => n!.GetValue<string>() == id),
            "real router: GET /ai/hive/state?cached=0 leaves out the cache walk (cached null); the plain route lists it");

        var bad = await RouteAsync(worker, "POST", "/ai/hive/unload", "{\"id\":\"no-such-model:1b\"}");
        var unload = await host.UnloadAsync("no-such-model:1b", new[] { "no-such-model:1b" });
        Check(bad.Status == 400 && JsonNode.Parse(bad.Data!)!["code"]?.GetValue<string>() == "not_an_assignment_id" && unload.Status == HiveAckStatus.Ready,
            $"real router: an id body the server could not have is 400 not_an_assignment_id, which the host's Unload treats as already gone ({bad.Data})");

        // A strict Load that does not fit the budget: Refused through the adapter, nothing assigned or loaded.
        long held = acc.AllocatedDeviceBytes - acc.ReclaimableDeviceBytes();
        await host.SetBudgetAsync(held + estimate / 2);
        var strict = await host.LoadAsync(skill, new[] { id }, Array.Empty<string>(), null, CancellationToken.None);
        Check(strict.Status == HiveAckStatus.Refused && registry.GetState().Assigned.Count == 0 && registry.GetState().Resident.Count == 0,
            $"real router: a strict Load ({{ id, mayEvict: [] }}) that does not fit the budget is Refused through the adapter, nothing assigned or loaded ({strict.Reason})");
        var budget = await host.SetBudgetAsync(8_000_000_000);
        Check(budget.Status == HiveAckStatus.Ready && residency.BudgetBytes == 8_000_000_000, "real router: SetBudget reaches the worker's residency");

        // POST /ai/hive/expect: a request for an announced load waits; it is refused once the announcement ends with nothing assigned.
        {
            var plainReq = registry.CheckServableAsync(model);
            bool refusedAtOnce = await Task.WhenAny(plainReq, Task.Delay(5000)) == plainReq && plainReq.IsFaulted;
            host.Announce(new HiveDirectiveMessage(1, 1, new byte[16], HiveDirectiveKind.Load, id, new[] { id }, skill, null, 0));
            // The announcement is in the registry before Announce returned: the route handles it synchronously up to ExpectLoad (the router never awaits before it).
            var announced = registry.CheckServableAsync(model);
            await Task.WhenAny(announced, Task.Delay(500));
            bool waited = !announced.IsCompleted;
            var end = await RouteAsync(worker, "POST", "/ai/hive/expect", JsonSerializer.Serialize(new { ids = new[] { id }, end = true }));
            bool refusedAfter = await Task.WhenAny(announced, Task.Delay(5000)) == announced && announced.IsFaulted && announced.Exception!.InnerException is ModelNotAssignedException;
            Check(refusedAtOnce && waited && refusedAfter && end.Status == 200,
                $"real router: POST /ai/hive/expect: with nothing assigned a request is refused at once ({refusedAtOnce}); after Announce it waits ({waited}); once the announcement ends it is refused ({refusedAfter})");
        }

        // The relay: HiveLoopback over the channel gives the frames the in-process router gives.
        var viaRelay = new HiveLoopback(worker);
        var inProcess = new HiveLoopback(router);
        string chat = JsonSerializer.Serialize(new { model, messages = new[] { new { role = "user", content = "Hi" } }, stream = true });
        bool same = true;
        var seen = new List<string>();
        var relayServed = new System.Collections.Concurrent.ConcurrentQueue<HiveAiServed>();
        var directServed = new System.Collections.Concurrent.ConcurrentQueue<HiveAiServed>();
        viaRelay.Host.Served += relayServed.Enqueue;
        inProcess.Host.Served += directServed.Enqueue;
        foreach (var (method, path, body) in new (string, string, string?)[] { ("GET", "/api/version", null), ("GET", "/v1/models", null), ("POST", "/api/chat", chat), ("GET", "/no/such/route", null) })
        {
            var a = await viaRelay.Client.SendAsync(method, path, body).WaitAsync(TimeSpan.FromSeconds(30));
            var b = await inProcess.Client.SendAsync(method, path, body).WaitAsync(TimeSpan.FromSeconds(30));
            // What each HOST sent, not only what the client kept: the client completes on the terminal frame, so a frame sent after it (the worker's
            // "end" passed through) would be invisible in a.Frames.
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 2000 && (relayServed.Count < seen.Count + 1 || directServed.Count < seen.Count + 1)) await Task.Delay(10);
            uint sentA = relayServed.ElementAtOrDefault(seen.Count)?.FramesSent ?? 0, sentB = directServed.ElementAtOrDefault(seen.Count)?.FramesSent ?? 0;
            bool eq = a.Status == b.Status && a.Frames.Count == b.Frames.Count && a.Frames.Zip(b.Frames).All(p => p.First.ToJson() == p.Second.ToJson())
                && sentA == sentB && sentA == a.Frames.Count;
            seen.Add($"{method} {path}: {a.Status}/{a.Frames.Count} sent {sentA} vs {b.Status}/{b.Frames.Count} sent {sentB}");
            same &= eq;
        }
        Check(same, $"relay: requests served through the frame relay (the browser member's path) send the in-process router's frames exactly, no more ({string.Join("; ", seen)})");

        // A channel that fails before answering: an error frame, never a hang.
        var broken = new HiveLoopback(new BrokenWorker());
        var r = await broken.Client.SendAsync("GET", "/api/version").WaitAsync(TimeSpan.FromSeconds(10));
        Check(r.Status == 500 && r.Terminal.T == "error" && r.Terminal.Data?.Contains("the worker went away") == true,
            $"relay: a worker call that fails becomes the error frame (500, its message) ({r.Status} {r.Terminal.T} {r.Terminal.Data})");

        await registry.SetModeAsync(ResidencyMode.OnDemand);
        Check(registry.GetState().Resident.Count == 0 && residency.KnownSizes.Count == 0, "unit: nothing was loaded");
    }

    /// <summary>The worker's exact serving (AiWorkerServer.FrameTransport over the router), without the MessagePort: each frame crosses as its JSON, as it does there.</summary>
    private sealed class DirectWorker(AiApiRouter router) : IAiFrameChannel
    {
        public Task SendAsync(string method, string path, string? bodyJson, Action<AiWireFrame> onFrame, CancellationToken ct = default)
            => AiWireFrameTransport.ServeAsync(new AiWorkerServer.FrameTransport(json => onFrame(AiWireFrame.FromJson(json)), ct), () => Task.FromResult(router),
                method, path, () => AiWireFrameTransport.ParseBody(bodyJson));
    }

    private sealed class BrokenWorker : IAiFrameChannel
    {
        public async Task SendAsync(string method, string path, string? bodyJson, Action<AiWireFrame> onFrame, CancellationToken ct = default)
        {
            await Task.Yield();
            throw new InvalidOperationException("the worker went away");
        }
    }

    private static async Task<(int Status, string? Data)> RouteAsync(IAiFrameChannel w, string method, string path, string? body = null)
    {
        int status = 0; string? data = null;
        await w.SendAsync(method, path, body, f => { if (f.T is "json" or "text" or "error") { status = f.Status; data = f.Data; } });
        return (status, data);
    }

    private static JsonNode? Json(string? s) => string.IsNullOrEmpty(s) ? null : JsonNode.Parse(s);

    private sealed class SyncProgress(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }
}
