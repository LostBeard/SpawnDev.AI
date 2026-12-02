using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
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

// The M2 scenarios shared by hive-m2-test (HiveM2Gate.cs: every member in this process, meshed with SwarmLink) and the multi-machine gates
// (HiveMultiMachine.cs: hive-m2-remote and hive-peer, meshed through a tracker with SwarmConnector). The scenario code sees each serving peer through
// IM2Peer: an in-process member is read directly, a peer in another process (on this machine or another) through the gate's control messages on the
// coordinating client's Swarm session to it (GateControl, types 0x7E00/0x7E01, gate-only; every gate member registers them on every session).

/// <summary>One hive member of a gate: lease, Hive node, SpawnDev.AI host (when it serves) and its hive-mode chat router, plus what the gate records.</summary>
internal sealed class M2Member
{
    public required string Name { get; init; }
    public required SwarmKey Key { get; init; }
    public required RegistryVerifier Verifier { get; init; }
    public required SwarmCoordinator Coordinator { get; init; }
    public required HiveNode Node { get; init; }
    public HiveChatRouter Chat { get; set; } = null!;
    public SpawnDevAiHiveHost? Host { get; init; }
    /// <summary>What the node sees of <see cref="Host"/> (advert freeze, the setbudget red mode).</summary>
    public GateHost? GateHost { get; init; }
    public Accelerator? Accelerator { get; init; }
    public ModelResidency? Residency { get; init; }
    public ModelRegistry? Registry { get; init; }
    public AiApiRouter? Router { get; init; }
    /// <summary>hive-m2-test: this member's ends of the in-process SwarmLinks (Kill closes its peer connections).</summary>
    public List<(SwarmLink Link, bool IsA)> Links { get; } = new();
    /// <summary>The multi-machine gates: the member's tracker connector.</summary>
    public SwarmConnector? Connector { get; set; }
    /// <summary>Plans this member's node made as the coordinator (HiveNode.Planned). In M2 only C holds the lease, so a peer's count must stay 0.</summary>
    public int PlansMade;
    /// <summary>The SetBudget directives of each plan this node made, in order (the shares the coordinator SENT).</summary>
    public List<List<HiveDirective>> BudgetPlans { get; } = new();

    /// <summary>Starts recording <see cref="PlansMade"/> and <see cref="BudgetPlans"/>; call before the node can plan.</summary>
    public M2Member RecordPlans()
    {
        Node.Planned += plan =>
        {
            Interlocked.Increment(ref PlansMade);
            var budgets = plan.Directives.Where(d => d.Kind == HiveDirectiveKind.SetBudget).ToList();
            if (budgets.Count > 0) lock (BudgetPlans) BudgetPlans.Add(budgets);
        };
        return this;
    }
    public ConcurrentQueue<HiveDirectiveMessage> Directives { get; } = new();
    public ConcurrentQueue<HiveAiRequest> Received { get; } = new();
    public ConcurrentQueue<(string Peer, string Model, int Resumed)> Sends { get; } = new();
    public ConcurrentQueue<HiveFailover> Failovers { get; } = new();
    /// <summary>The open session to each member, by its registry label (the latest one when a member reconnected).</summary>
    public ConcurrentDictionary<string, SwarmSession> Sessions { get; } = new(StringComparer.Ordinal);
    public ConcurrentDictionary<Guid, TaskCompletionSource<JsonNode?>> Pending { get; } = new();
    public volatile bool Killed;
    public string Id => Node.SelfId;
}

/// <summary>A serving peer as the scenarios see it.</summary>
internal interface IM2Peer
{
    string Name { get; }
    /// <summary>Its Hive peer id (lower-case hex of its device public key, HiveNode.SelfId).</summary>
    string Id { get; }
    bool Killed { get; }
    /// <summary>True when the peer lives in the gate's own process (killed by closing its links), false for a peer process (killed through its die file).</summary>
    bool InProcess { get; }
    Task<M2State> StateAsync();
    /// <summary>One non-streamed /api/chat request issued by THIS peer through its own hive-mode router.</summary>
    Task<M2Ask> AskAsync(string body);
    /// <summary>
    /// Unloads a model (the stale-placement scenarios). <paramref name="silent"/>: behind the coordinator's back, the host's advert frozen (GateHost) until a
    /// request for the model reaches it, so the coordinator's view is stale; else a normal unload, advertised at once.
    /// </summary>
    Task UnloadAsync(string model, bool silent);
    /// <summary>The same /api/chat request made directly against the peer's router (no hive): the greedy reference.</summary>
    Task<string> DirectAsync(string body, bool stream);
    /// <summary>The body of the last hive request this peer received.</summary>
    Task<string?> LastBodyAsync();
    /// <summary>Kills the peer the way a crash would (no goodbye); returns at once, the far ends must detect it.</summary>
    void Kill();
}

internal sealed record M2Resident(string Id, long Bytes);
internal sealed record M2Assigned(string Id, string State);
internal sealed record M2State(string Name, string Id, string? Coordinator, List<string> SessionsTo, List<M2Resident> Resident, List<M2Assigned> Assigned,
    long Budget, long ResidencyBudget, long ResidentBytes, List<long> BudgetsApplied, List<string> LoadDirectives, int Received, string? DeviceId, string Machine, string Backend,
    bool AdvertFrozen, int PlansMade);
/// <summary>One request's outcome: the peer that served it (the last send), the text, how many sends, the status, and every peer it was sent to, in order.</summary>
internal sealed record M2Ask(string Peer, string Text, int Sends, int Status, List<string> Via);

internal sealed class LocalM2Peer(M2Member m) : IM2Peer
{
    public M2Member Member => m;
    public string Name => m.Name;
    public string Id => m.Id;
    public bool Killed => m.Killed;
    public bool InProcess => true;
    public Task<M2State> StateAsync() => Task.FromResult(M2.State(m));
    public Task<M2Ask> AskAsync(string body) => M2.AskCoreAsync(m, body);
    public Task UnloadAsync(string model, bool silent) => M2.UnloadAsync(m, model, silent);
    public Task<string> DirectAsync(string body, bool stream) => M2.DirectTextAsync(m, body, stream);
    public Task<string?> LastBodyAsync() => Task.FromResult(M2.LastBody(m));
    public void Kill() => M2.Kill(m);
}

/// <summary>A peer in another process, reached through <paramref name="via"/>'s session to it; <paramref name="die"/> makes it exit with no goodbye (its die file).</summary>
internal sealed class RemoteM2Peer(M2Member via, string name, string id, Action die) : IM2Peer
{
    private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan AskTimeout = TimeSpan.FromMinutes(4);
    private volatile bool _killed;
    public string Name => name;
    public string Id => id;
    public bool Killed => _killed;
    public bool InProcess => false;

    public async Task<M2State> StateAsync() => (await GateControl.CallAsync(via, name, "state", new JsonObject(), CallTimeout))!.Deserialize<M2State>(M2.J)!;
    public async Task<M2Ask> AskAsync(string body) => (await GateControl.CallAsync(via, name, "ask", new JsonObject { ["body"] = body }, AskTimeout))!.Deserialize<M2Ask>(M2.J)!;
    public Task UnloadAsync(string model, bool silent) => GateControl.CallAsync(via, name, "unload", new JsonObject { ["model"] = model, ["silent"] = silent }, AskTimeout);
    public async Task<string> DirectAsync(string body, bool stream)
        => (string?)(await GateControl.CallAsync(via, name, "direct", new JsonObject { ["body"] = body, ["stream"] = stream }, AskTimeout))?["text"] ?? "";
    public async Task<string?> LastBodyAsync() => (string?)(await GateControl.CallAsync(via, name, "lastBody", new JsonObject(), CallTimeout))?["body"];
    public void Kill() { _killed = true; die(); }

    /// <summary>One gate-control round trip on the session (ms): the network RTT plus a JSON encode either way, nothing else.</summary>
    public async Task<double> PingAsync()
    {
        var sw = Stopwatch.StartNew();
        await GateControl.CallAsync(via, name, "ping", new JsonObject(), CallTimeout);
        return sw.Elapsed.TotalMilliseconds;
    }
}

/// <summary>
/// The gate's view of a serving member's host, between SpawnDevAiHiveHost and its HiveNode (gate-only; the product host is unchanged):
/// <list type="bullet">
/// <item>Advert freeze, for the SILENT unload of scenario (3a): <see cref="FreezeAsync"/> takes the host's state as it is and answers every advert with that
/// snapshot, swallowing the host's Changed, until a request for the frozen model reaches this member (<see cref="OnRequest"/>): then the real state is
/// advertised at once. Swallowing Changed alone would not do: the node also re-advertises every AdvertInterval, so the coordinator would learn of the unload
/// within a second, and whether the next request still met the stale placement would be a race (it was on GATEGAMER, 2026-11-30: the coordinator re-placed
/// first, no 409). Frozen, the coordinator's placement is stale for certain, and the request meets it.</item>
/// <item>`--red setbudget`: SetBudget directives are taken and NOT applied (answered Ready, the residency keeps its budget), for the red-check of the share
/// checks.</item>
/// </list>
/// </summary>
internal sealed class GateHost : IHiveSkillHost
{
    private readonly SpawnDevAiHiveHost _inner;
    private readonly bool _ignoreSetBudget;
    private readonly object _lock = new();
    private HiveHostState? _frozen;
    private string? _frozenModel;

    public GateHost(SpawnDevAiHiveHost inner, bool ignoreSetBudget)
    {
        _inner = inner;
        _ignoreSetBudget = ignoreSetBudget;
        _inner.Changed += () => { if (!Frozen) Changed?.Invoke(); };
    }

    public bool Frozen { get { lock (_lock) return _frozen != null; } }

    /// <summary>From now on the adverts carry the host's CURRENT state (taken here), until a request for <paramref name="model"/> arrives.</summary>
    public async Task FreezeAsync(string model)
    {
        var st = await _inner.GetStateAsync();
        lock (_lock) { _frozen = st; _frozenModel = model; }
    }

    /// <summary>A hive request reached this member: one for the frozen model ends the freeze, and the real state goes out at once.</summary>
    public void OnRequest(HiveAiRequest r)
    {
        string? model;
        lock (_lock) model = _frozenModel;
        if (model == null) return;
        try
        {
            using var doc = JsonDocument.Parse(r.Body);
            if (!doc.RootElement.TryGetProperty("model", out var m) || m.GetString() != model) return;
        }
        catch (JsonException) { return; }
        lock (_lock) { _frozen = null; _frozenModel = null; }
        Changed?.Invoke();
    }

    public Task<HiveHostState> GetStateAsync()
    {
        lock (_lock) if (_frozen != null) return Task.FromResult(_frozen);
        return _inner.GetStateAsync();
    }

    public Task<HiveHostResult> LoadAsync(HiveSkill skill, IReadOnlyList<string> models, IReadOnlyList<string>? mayEvict, IProgress<double>? progress, CancellationToken ct)
        => _inner.LoadAsync(skill, models, mayEvict, progress, ct);
    public Task<HiveHostResult> UnloadAsync(string skillKey, IReadOnlyList<string> models) => _inner.UnloadAsync(skillKey, models);
    public Task<HiveHostResult> SetBudgetAsync(long budgetBytes) => _ignoreSetBudget ? Task.FromResult(new HiveHostResult(HiveAckStatus.Ready)) : _inner.SetBudgetAsync(budgetBytes);
    public event Action? Changed;
}

/// <summary>
/// The gate's control messages on a Swarm session (gate-only, never product wire): 0x7E00 a request {id, op, args}, 0x7E01 the answer {id, ok, result|error},
/// UTF-8 JSON. Ops: ping, state, ask, unload, direct, lastBody. Registered on every session of every gate member (both ends must know a type, or Swarm closes
/// the session on it), outside SpawnDev.AI's 0x100-0x1FF, SpawnGen's 0x200-0x2FF and SpawnDev.Hive's 0x400-0x4FF.
/// </summary>
internal static class GateControl
{
    public const ushort RequestType = 0x7E00;
    public const ushort ResponseType = 0x7E01;

    public static void Attach(M2Member m, string peerName, SwarmSession s)
    {
        s.Register(RequestType, SwarmRole.Worker, msg =>
        {
            JsonNode? req = null;
            try { req = JsonNode.Parse(msg.Payload); } catch (JsonException) { }
            if (req != null) _ = Task.Run(() => ServeAsync(m, s, req));
            return Task.CompletedTask;
        });
        s.Register(ResponseType, SwarmRole.Worker, msg =>
        {
            try
            {
                var r = JsonNode.Parse(msg.Payload);
                if (r != null && Guid.TryParse((string?)r["id"], out var id) && m.Pending.TryRemove(id, out var tcs))
                {
                    if ((bool?)r["ok"] == true) tcs.TrySetResult(r["result"]?.DeepClone());
                    else tcs.TrySetException(new InvalidOperationException($"{peerName}: {(string?)r["error"]}"));
                }
            }
            catch (JsonException) { }
            return Task.CompletedTask;
        });
        m.Sessions[peerName] = s;
        _ = s.Closed.ContinueWith(_ => m.Sessions.TryRemove(new KeyValuePair<string, SwarmSession>(peerName, s)), TaskScheduler.Default);
    }

    public static async Task<JsonNode?> CallAsync(M2Member m, string peerName, string op, JsonObject args, TimeSpan timeout)
    {
        if (!m.Sessions.TryGetValue(peerName, out var s) || s.Closed.IsCompleted) throw new InvalidOperationException($"no open session to {peerName}");
        var id = Guid.NewGuid();
        args["id"] = id.ToString();
        args["op"] = op;
        var tcs = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        m.Pending[id] = tcs;
        try
        {
            await SendAsync(s, RequestType, args);
            return await tcs.Task.WaitAsync(timeout);
        }
        finally { m.Pending.TryRemove(id, out _); }
    }

    private static Task SendAsync(SwarmSession s, ushort type, JsonNode node)
    {
        var bytes = Encoding.UTF8.GetBytes(node.ToJsonString());
        return s.SendAsync(type, bytes, bytes.Length > HiveSwarmWire.BulkThresholdBytes ? SwarmChannelKind.Bulk : SwarmChannelKind.Control);
    }

    private static async Task ServeAsync(M2Member m, SwarmSession s, JsonNode req)
    {
        var resp = new JsonObject { ["id"] = (string?)req["id"] };
        try
        {
            string op = (string?)req["op"] ?? "";
            JsonNode? result;
            if (op == "ping") result = new JsonObject();
            else if (op == "state") result = JsonSerializer.SerializeToNode(M2.State(m), M2.J);
            else if (op == "ask") result = JsonSerializer.SerializeToNode(await M2.AskCoreAsync(m, (string)req["body"]!), M2.J);
            else if (op == "unload") { await M2.UnloadAsync(m, (string)req["model"]!, (bool?)req["silent"] == true); result = new JsonObject(); }
            else if (op == "direct") result = new JsonObject { ["text"] = await M2.DirectTextAsync(m, (string)req["body"]!, (bool?)req["stream"] == true) };
            else if (op == "lastBody") result = new JsonObject { ["body"] = M2.LastBody(m) };
            else throw new InvalidOperationException($"unknown gate op '{op}'");
            resp["ok"] = true;
            resp["result"] = result;
        }
        catch (Exception ex)
        {
            resp["ok"] = false;
            resp["error"] = $"{ex.GetType().Name}: {ex.Message}";
        }
        try { await SendAsync(s, ResponseType, resp); } catch (Exception) { /* the session closed: the caller times out */ }
    }
}

/// <summary>The shared setup pieces and helpers.</summary>
internal static class M2
{
    public static readonly JsonSerializerOptions J = new(JsonSerializerDefaults.Web);
    public static readonly TimeSpan Lease = TimeSpan.FromSeconds(2);

    public static HiveNodeOptions NodeOptions() => new()
    {
        AdvertInterval = TimeSpan.FromSeconds(1), DemandInterval = TimeSpan.FromSeconds(1), PlanInterval = TimeSpan.FromSeconds(1),
        AdvertWait = TimeSpan.FromSeconds(1), RetryAfter = TimeSpan.FromSeconds(5), DirectiveResendAfter = TimeSpan.FromSeconds(3),
        // A skill with no request in this window is retired and unloaded: the phases below are minutes apart at most, and each keeps both skills busy.
        DemandWindow = TimeSpan.FromSeconds(120),
    };

    public static Accelerator CreateAccelerator(Context context, string which) => which switch
    {
        "opencl" => context.Devices.First(d => d.AcceleratorType == AcceleratorType.OpenCL).CreateAccelerator(context),
        "cpu" => MLContext.CreateCpuAccelerator(context),
        _ => context.Devices.First(d => d.AcceleratorType == AcceleratorType.Cuda).CreateAccelerator(context),
    };

    /// <summary>A member that only routes (the coordinating client C): no host, no models.</summary>
    public static M2Member CreateClient(IPortableCrypto crypto, string name, SwarmKey key, RegistryVerifier verifier)
    {
        var coordinator = new SwarmCoordinator(crypto, key, verifier, Lease);
        return new M2Member { Name = name, Key = key, Verifier = verifier, Coordinator = coordinator, Node = new HiveNode(coordinator, key.PublicKey, host: null, NodeOptions()) }.RecordPlans();
    }

    /// <summary>
    /// A serving member: its own accelerator, a Managed registry, SpawnDevAiHiveHost advertising <paramref name="deviceId"/> with <paramref name="deviceTotal"/> bytes
    /// (and <paramref name="initialShare"/>, null = half of it, until a share arrives), the router. The node sees it through a GateHost (`red` "setbudget": SetBudget not applied).
    /// </summary>
    public static async Task<M2Member> CreateHostAsync(IPortableCrypto crypto, string name, SwarmKey key, RegistryVerifier verifier, Context context, string which,
        string? deviceId, long deviceTotal, long? initialShare, string? red, double speedFactor = 1.0)
    {
        var coordinator = new SwarmCoordinator(crypto, key, verifier, Lease);
        var acc = CreateAccelerator(context, which);
        var residency = new ModelResidency(acc);
        var registry = new ModelRegistry(new OllamaCacheModelProvider(new OllamaModelStore()), acc, 4096, residency);
        await registry.SetModeAsync(ResidencyMode.Managed);
        var host = await SpawnDevAiHiveHost.CreateAsync(registry, acc, new SpawnDevAiHiveHostOptions
        {
            DeviceId = deviceId, DeviceTotalBytes = deviceTotal, InitialShareBytes = initialShare, SpeedFactor = speedFactor,
        });
        var gateHost = new GateHost(host, ignoreSetBudget: red == "setbudget");
        var node = new HiveNode(coordinator, key.PublicKey, gateHost, NodeOptions());
        // A request routed here after the node acknowledged a Load waits for the load instead of a 409 (SpawnDevAiHiveHost.Observe).
        host.Observe(node);
        return new M2Member
        {
            Name = name, Key = key, Verifier = verifier, Coordinator = coordinator, Node = node, Host = host, GateHost = gateHost,
            Accelerator = acc, Residency = residency, Registry = registry, Router = new AiApiRouter(new AiChatEngine(registry)),
        }.RecordPlans();
    }

    /// <summary>The member's hive-mode chat router (skills sized on its own registry, or on <paramref name="sizer"/> when it hosts nothing) and the gate's recorders.</summary>
    public static void InitChat(M2Member m, ModelRegistry sizer, bool failover)
    {
        var chat = new HiveChatRouter(m.Node, (model, adapter, ct) => SpawnDevAiHiveHost.SkillAsync(m.Registry ?? sizer, model, adapter, ct), m.Router)
        {
            ExpectedSecondsPerRequest = 1.0,
            Failover = failover,
        };
        chat.Sending += (peer, model, resumed) => m.Sends.Enqueue((peer.Name, model, resumed));
        chat.FailingOver += f => m.Failovers.Enqueue(f);
        m.Chat = chat;
        m.Node.DirectiveReceived += d => m.Directives.Enqueue(d);
    }

    /// <summary>Registers one end of a session: lease, Hive, SpawnDev.AI (serve where the member hosts, connect always), the chat router's client, the gate's control types. Then the session can start.</summary>
    public static void WireEnd(M2Member m, string peerName, SwarmSession s)
    {
        m.Coordinator.Attach(s);
        m.Node.Attach(s);
        var binding = m.Router != null ? HiveSwarmBinding.ServeAndConnect(s, m.Router) : HiveSwarmBinding.Connect(s);
        if (m.Router != null) binding.RequestReceived += r => { m.Received.Enqueue(r); m.GateHost?.OnRequest(r); };
        m.Chat.Bind(binding, peerName);
        GateControl.Attach(m, peerName, s);
    }

    // As a process death, in one process: its node and coordinator stop, and ITS end of every link closes its peer connection with no Swarm goodbye (the
    // ABORT path, as hive-failover-test's CrashServer: SpawnDev.RTC sends an SCTP ABORT, so the far side sees ConnectionLost). The far ends are left to
    // detect it; disposing the whole SwarmLink would close them locally instead ("Local"), which is not a detection. Its models go in DisposeModelsAsync.
    // (A peer PROCESS is killed through its die file instead: hive-peer kills itself, and the far ends see its silence.)
    public static void Kill(M2Member m)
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

    public static async Task DisposeModelsAsync(M2Member m)
    {
        m.Host?.Dispose();
        if (m.Registry != null) await m.Registry.DisposeAsync();
        if (m.Residency != null) await m.Residency.DisposeAsync();
        m.Accelerator?.Dispose();
    }

    public static M2State State(M2Member m)
    {
        var st = m.Registry?.GetState();
        string? coord = m.Coordinator.Coordinator is byte[] c ? Convert.ToHexString(c).ToLowerInvariant() : null;
        return new M2State(m.Name, m.Id, coord,
            m.Sessions.Where(p => !p.Value.Closed.IsCompleted).Select(p => p.Key).OrderBy(n => n, StringComparer.Ordinal).ToList(),
            st?.Resident.Select(r => new M2Resident(r.Id, r.Bytes)).ToList() ?? new(),
            st?.Assigned.Select(a => new M2Assigned(a.Id, a.State.ToString())).ToList() ?? new(),
            st?.BudgetBytes ?? -1,
            m.Residency == null ? -1 : Convert.ToInt64((object?)m.Residency.BudgetBytes ?? -1L),
            st?.ResidentBytes ?? 0,
            m.Host?.BudgetsApplied.ToList() ?? new(),
            m.Directives.Where(d => d.Kind == HiveDirectiveKind.Load).Select(d => d.SkillKey).ToList(),
            m.Received.Count,
            m.Host?.DeviceId,
            Environment.MachineName,
            m.Host?.Backend ?? "",
            m.GateHost?.Frozen == true,
            Volatile.Read(ref m.PlansMade));
    }

    /// <summary>Unloads <paramref name="model"/> on the member; <paramref name="silent"/>: its advert frozen first (GateHost), so the coordinator does not learn of it.</summary>
    public static async Task UnloadAsync(M2Member m, string model, bool silent)
    {
        var registry = m.Registry ?? throw new InvalidOperationException("this member hosts nothing");
        if (silent) await m.GateHost!.FreezeAsync(model);
        await registry.UnloadAsync(new ModelRef(model));
    }

    public static async Task<M2Ask> AskCoreAsync(M2Member from, string body)
    {
        int before = from.Sends.Count;
        string text;
        int status = 0;
        try
        {
            var r = await from.Chat.SendAsync("POST", "/api/chat", body).WaitAsync(TimeSpan.FromMinutes(3));
            status = r.Status;
            text = r.Status == 200 ? ApiChatContent(r.Body) : $"status {r.Status}: {r.Body}";
        }
        catch (Exception ex) { text = $"error {ex.GetType().Name}: {ex.Message}"; }
        var mine = from.Sends.Skip(before).ToList();
        return new M2Ask(mine.Count > 0 ? mine[^1].Peer : "?", text, mine.Count, status, mine.Select(x => x.Peer).ToList());
    }

    public static async Task<string> DirectTextAsync(M2Member m, string body, bool stream)
    {
        var frames = await HiveSwarmChecks.DirectAsync(m.Router ?? throw new InvalidOperationException("this member hosts nothing"), "POST", "/api/chat", body);
        return stream ? NdjsonText(frames) : ApiChatContent(frames[0].Data);
    }

    public static string? LastBody(M2Member m) => m.Received.LastOrDefault() is { } r ? Encoding.UTF8.GetString(r.Body.Span) : null;

    public static long NvidiaSmiUsedMb()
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

    public static string ApiChatContent(string? json)
        => json != null && JsonDocument.Parse(json).RootElement is var root && root.TryGetProperty("message", out var m) && m.TryGetProperty("content", out var c) ? c.GetString() ?? "" : "";

    public static string NdjsonText(IEnumerable<AiWireFrame> frames)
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

    public static string Short(string s) => s.Length <= 120 ? s : s[..60] + " ... " + s[^50..];

    public static async Task<bool> WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            if (clock.Elapsed > timeout) return false;
            await Task.Delay(50);
        }
        return true;
    }

    public static async Task<bool> WaitUntilAsync(Func<Task<bool>> condition, TimeSpan timeout, int pollMs = 250)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            bool ok;
            try { ok = await condition(); } catch (Exception) { ok = false; }
            if (ok) return true;
            if (clock.Elapsed > timeout) return false;
            await Task.Delay(pollMs);
        }
    }
}

/// <summary>What the scenarios run against: the coordinating client C (in this process), the serving peers, the two skills and the shared device.</summary>
internal sealed class M2Run
{
    public required M2Member C { get; init; }
    public required List<IM2Peer> Peers { get; init; }
    public required string Small { get; init; }
    public required string Large { get; init; }
    public required string SkillS { get; init; }
    public required string SkillL { get; init; }
    /// <summary>The hive total of the one DeviceId every host shares.</summary>
    public required long DeviceTotal { get; init; }
    /// <summary>What each host applies before its first share (SpawnDevAiHiveHost's default: half the device total).</summary>
    public required long InitialShare { get; init; }
    public required Action<bool, string> Check { get; init; }
    public required Func<string, string> NameOf { get; init; }
    /// <summary>Run the single-skill-demand phase (0) first.</summary>
    public bool SingleSkill { get; init; } = true;
    public int Issued;
    public int Completed;
    public double FailoverDetectMs = -1;
    public List<(string Phase, double Seconds)> Timings { get; } = new();
}

/// <summary>
/// The M2 scenarios (PLAN-Hive, "Then the real-model M2"), against any mix of in-process and remote peers:
/// (0) single-skill demand (Seven's case): only the large skill is asked for, so load spreading has nothing to separate; the hosts sharing the DeviceId must
/// still be separated by SetBudget alone: the holder's budget is its held bytes plus an equal part of the device's free rest, the others' only that part, each
/// applied by a SetBudget directive and enforced by the residency (red-check `--red setbudget`: the hosts ignore SetBudget, the phase fails);
/// (1) the client's requests for both skills are served by the peers the placement names, after the coordinator's Load directives landed there, with the
/// direct router call's greedy text; the two skills are on different peers; each host applied the SetBudget share and holds no more than its budget;
/// (2) a peer that holds a skill routes its own request for it to ITSELF (served in process), and its request for the other skill to the peer holding it;
/// (3) a stale placement: the large skill unloaded behind the coordinator's back, the next request is refused 409 there, reported stale, and served after a
/// newer placement;
/// (4) a peer holding a skill is killed mid-stream (in another process when one holds a skill: its die file, no goodbye): the stream fails over and resumes on
/// the peer the skill is re-placed on, the caller's ONE stream is the direct greedy text; the skill is re-placed on a live peer that got its Load directive;
/// the survivors' budgets follow the new shares;
/// (5) a last round on the survivors; every request issued completed (no request lost; the caller checks this after the run).
/// </summary>
internal static class M2Scenarios
{
    private static readonly AiChatMessage[] Rainbow = { new("system", "Answer in one short sentence."), new("user", "Name three colors of the rainbow.") };

    public static string Body(string model) => JsonSerializer.Serialize(new { model, messages = Rainbow.Select(x => new { role = x.Role, content = x.Content }), stream = false,
        options = new { temperature = 0, num_predict = 32 } }, M2.J);

    /// <summary>
    /// The planner's shares of one shared device for hosts holding <paramref name="held"/> (ordered by peer id) once the placement settled (every holding
    /// resident): HivePlanner.AssignDeviceShares, each host keeps what it holds and the free rest is split equally. SpawnDev.Hive 0.2.5's GrowDeviceShares only
    /// moves a share when a PLANNED load outgrows it; with the holdings resident, held + free / n is never below held, so it leaves these shares as they are.
    /// </summary>
    public static List<long> PlannerShares(List<long> held, long total)
    {
        int n = held.Count;
        long free = Math.Max(0, total - held.Sum());
        return held.Select((h, i) => h + free / n + (i < free % n ? 1 : 0)).ToList();
    }

    public static async Task RunAsync(M2Run r)
    {
        var C = r.C;
        var Check = r.Check;
        string small = r.Small, large = r.Large, skillS = r.SkillS, skillL = r.SkillL;
        var reference = new Dictionary<string, string>(StringComparer.Ordinal);
        double threshold = new HivePlannerOptions().BudgetChangeThreshold * r.DeviceTotal;
        IReadOnlyList<string> PlacedOn(string skillKey) => C.Node.Placement?.Placement.TryGetValue(skillKey, out var p) == true ? p : Array.Empty<string>();
        string ShowPlacement() => C.Node.Placement is { } pl ? $"t{pl.Term}/{pl.PlanSeq} " + string.Join("; ", pl.Placement.OrderBy(e => e.Key).Select(e => $"{e.Key}={string.Join(",", e.Value.Select(r.NameOf))}")) : "none";
        IM2Peer? PeerNamed(string n) => r.Peers.FirstOrDefault(p => p.Name == n);
        async Task<List<(IM2Peer P, M2State S)>> StatesAsync()
        {
            var live = r.Peers.Where(p => !p.Killed).ToList();
            var states = await Task.WhenAll(live.Select(p => p.StateAsync()));
            return live.Select((p, i) => (p, states[i])).ToList();
        }
        async Task<IM2Peer?> HolderAsync(string skillKey)
        {
            foreach (var (p, s) in await StatesAsync()) if (s.Resident.Any(x => x.Id == skillKey)) return p;
            return null;
        }
        async Task<M2Ask> AskAsync(Func<string, Task<M2Ask>> ask, string model)
        {
            Interlocked.Increment(ref r.Issued);
            M2Ask a;
            try { a = await ask(Body(model)); }
            catch (Exception ex) { a = new M2Ask("?", $"error {ex.GetType().Name}: {ex.Message}", 0, 0, new()); }
            if (a.Status == 200) Interlocked.Increment(ref r.Completed);
            return a;
        }
        Task<M2Ask> AskC(string model) => AskAsync(b => M2.AskCoreAsync(C, b), model);
        async Task<string> ReferenceAsync(string model, IM2Peer holder)
        {
            if (reference.TryGetValue(model, out var t)) return t;
            return reference[model] = await holder.DirectAsync(Body(model), stream: false);
        }
        var phase = Stopwatch.StartNew();
        void EndPhase(string name)
        {
            r.Timings.Add((name, phase.Elapsed.TotalSeconds));
            Console.WriteLine($"TIMING: {name} {phase.Elapsed.TotalSeconds:F1} s");
            phase.Restart();
        }
        int hostCount = r.Peers.Count;
        long evenShare = r.DeviceTotal / hostCount;

        // ---- (0) single-skill demand: only the large skill is asked for; SetBudget alone separates the hosts on the shared DeviceId
        if (r.SingleSkill)
        {
            var p0 = new List<M2Ask>();
            for (int i = 0; i < 3; i++) p0.Add(await AskC(large));
            var holder = await HolderAsync(skillL);
            string direct = holder == null ? "(no holder)" : await ReferenceAsync(large, holder);
            Console.WriteLine($"  (0) placement {ShowPlacement()}; served: {string.Join(", ", p0.Select(x => x.Peer))}; direct on {holder?.Name}: \"{M2.Short(direct)}\"");
            Check(holder != null && p0.All(a => a.Status == 200 && a.Peer == holder.Name && a.Text == direct) && PlacedOn(skillL).Select(r.NameOf).SequenceEqual(new[] { holder.Name }),
                $"(0) single-skill demand: only {large} is asked for; it is placed on ONE peer ({holder?.Name}), which serves every request with the direct greedy text");
            // The shares the planner computes (HivePlanner.AssignDeviceShares): hosts by peer id; each keeps what it holds, the device's free rest split equally.
            List<(IM2Peer P, M2State S, long Share)> last = new();
            bool Separated(List<(IM2Peer P, M2State S, long Share)> v)
            {
                if (holder == null || v.Count < 2) return false;
                var h = v.FirstOrDefault(x => x.P.Name == holder.Name);
                if (h.P == null) return false;
                long heldL = h.S.Resident.Where(x => x.Id == skillL).Sum(x => x.Bytes);
                long maxOther = v.Where(x => x.P.Name != holder.Name).Max(x => x.S.Budget);
                return v.All(x => Math.Abs(x.S.Budget - x.Share) <= threshold && x.S.BudgetsApplied.Count > 0 && x.S.Budget == x.S.BudgetsApplied[^1]
                        && x.S.ResidencyBudget == x.S.Budget && x.S.ResidentBytes <= x.S.Budget)
                    && heldL > 0 && h.S.Budget - maxOther >= heldL / 2;
            }
            bool sep = await M2.WaitUntilAsync(async () =>
            {
                var states = (await StatesAsync()).OrderBy(x => x.P.Id, StringComparer.Ordinal).ToList();
                var shares = PlannerShares(states.Select(x => x.S.Resident.Sum(m => m.Bytes)).ToList(), r.DeviceTotal);
                last = states.Select((x, i) => (x.P, x.S, shares[i])).ToList();
                return Separated(last);
            }, TimeSpan.FromSeconds(30));
            foreach (var (p, s, share) in last)
                Console.WriteLine($"  (0) {p.Name}: resident [{string.Join(",", s.Resident.Select(x => $"{x.Id} {x.Bytes >> 20} MB"))}], share {share >> 20} MB, budget {s.Budget >> 20} MB " +
                    $"(residency {s.ResidencyBudget >> 20} MB), SetBudget applied [{string.Join(", ", s.BudgetsApplied.Select(b => (b >> 20) + " MB"))}]");
            var hb = last.FirstOrDefault(x => x.P?.Name == holder?.Name);
            Check(sep, $"(0) SetBudget alone separates the hosts on the shared DeviceId: {holder?.Name} (holding {large}) has {hb.S?.Budget >> 20} MB, the others " +
                $"{string.Join("/", last.Where(x => x.P.Name != holder?.Name).Select(x => x.S.Budget >> 20))} MB: each the planner's share of the {r.DeviceTotal >> 20} MB device " +
                "(held bytes + an equal part of the free rest, within the 5% resend threshold), applied by a SetBudget directive and enforced by the residency");
            EndPhase("(0) single-skill demand + shares");
        }

        // ---- (1) the client's requests for both skills: placed, loaded by the coordinator's directives, served with the direct text
        var p1 = new List<(string Skill, string Model, M2Ask A)>();
        for (int i = 0; i < 6; i++)
        {
            string model = i % 2 == 0 ? small : large, skill = i % 2 == 0 ? skillS : skillL;
            p1.Add((skill, model, await AskC(model)));
        }
        Console.WriteLine($"  (1) placement {ShowPlacement()}; served: {string.Join(", ", p1.Select(x => $"{x.Model}@{x.A.Peer}"))}");
        var st1 = await StatesAsync();
        foreach (var skill in new[] { skillS, skillL })
        {
            var model = skill == skillS ? small : large;
            var servedBy = p1.Where(x => x.Skill == skill).Select(x => x.A.Peer).Distinct().ToList();
            var placed = PlacedOn(skill).Select(r.NameOf).ToList();
            var holder = await HolderAsync(skill);
            bool loadLanded = servedBy.All(n => st1.Any(x => x.P.Name == n && x.S.LoadDirectives.Contains(skill)
                && x.S.Assigned.Any(a => a.Id == skill && a.State == nameof(AiHiveAssignmentState.Resident))));
            Check(servedBy.Count > 0 && servedBy.All(placed.Contains) && loadLanded,
                $"(1) {model}: served by {string.Join(",", servedBy)}, which the placement names ({string.Join(",", placed)}), after the coordinator's Load directive made it Resident there");
            string direct = holder == null ? "(no holder)" : await ReferenceAsync(model, holder);
            var texts = p1.Where(x => x.Skill == skill).Select(x => x.A.Text).ToList();
            Console.WriteLine($"  (1) {model} direct: \"{direct}\"");
            Check(direct.Length > 0 && texts.All(t => t == direct), $"(1) every {model} response is the direct router call's greedy text ({texts.Count} responses)");
        }
        st1 = await StatesAsync();
        var hostsWith = st1.Select(x => (x.P.Name, Ids: x.S.Resident.Select(m => m.Id).ToList())).ToList();
        Console.WriteLine($"  (1) resident: {string.Join("; ", hostsWith.Select(h => $"{h.Name}=[{string.Join(",", h.Ids)}]"))}");
        Check(hostsWith.All(h => !(h.Ids.Contains(skillS) && h.Ids.Contains(skillL))) && hostsWith.Count(h => h.Ids.Count > 0) == 2,
            $"(1) the squeeze: the two skills are on two different peers (an even share holds one of them, not both){(hostCount > 2 ? ", the other peers are empty" : "")}");
        // The first share is the even split (nothing held yet) when it moves the budget past the resend threshold from the initial share; with two hosts it is the initial share itself.
        bool firstMoves = Math.Abs(evenShare - r.InitialShare) > threshold;
        foreach (var (p, s) in st1)
        {
            var applied = s.BudgetsApplied;
            Console.WriteLine($"  (1) {p.Name}: SetBudget applied [{string.Join(", ", applied.Select(b => (b >> 20) + " MB"))}], budget {s.Budget >> 20} MB, resident {s.ResidentBytes >> 20} MB");
            // Hosts on separate machines advertise one by one, so a host's FIRST share can be that of fewer hosts (the whole device while it is the
            // only one known; 3-machine run 2026-12-01). Once all are known it gets the even split; the over-commit question is the check below.
            Check(applied.Count > 0 && (!firstMoves || applied.Any(a => Math.Abs(a - evenShare) <= 1)) && s.Budget == applied[^1] && s.ResidencyBudget == applied[^1] && s.ResidentBytes <= s.Budget,
                $"(1) {p.Name}: the coordinator's SetBudget shares were applied ({(firstMoves ? $"the even {evenShare >> 20} MB of the device once every host was known" : "the first share is the initial half, so the shares it got follow the holdings")}) and its residency holds no more than the last");
        }
        // No over-commit: after every plan the coordinator made, the shares it had last SENT the hosts of the shared device sum to no more than the device
        // (allowing the planner's resend threshold per host: a change smaller than it is not sent). Joins happen one at a time, so this is what matters.
        {
            List<List<HiveDirective>> plans;
            lock (C.BudgetPlans) plans = C.BudgetPlans.Select(x => x.ToList()).ToList();
            var lastSent = new Dictionary<string, long>(StringComparer.Ordinal);
            long maxSum = 0; int worstPlan = -1; string worst = "";
            for (int i = 0; i < plans.Count; i++)
            {
                foreach (var d in plans[i]) lastSent[d.PeerId] = d.BudgetBytes;
                long sum = lastSent.Values.Sum();
                if (sum > maxSum) { maxSum = sum; worstPlan = i; worst = string.Join(", ", lastSent.OrderBy(e => e.Key).Select(e => $"{r.NameOf(e.Key)}={e.Value >> 20}")); }
            }
            long slack = (long)threshold * hostCount;
            Console.WriteLine($"  (1) coordinator SetBudget plans: {plans.Count}; largest sum of the shares in force {maxSum >> 20} MB after plan {worstPlan + 1} [{worst}] (device {r.DeviceTotal >> 20} MB)");
            Check(plans.Count > 0 && maxSum <= r.DeviceTotal + slack,
                $"(1) no over-commit: after every plan, the SetBudget shares the coordinator had sent the hosts of the shared device summed to at most its {r.DeviceTotal >> 20} MB (largest {maxSum >> 20} MB, {plans.Count} plans)");
            Check(st1.All(x => x.S.PlansMade == 0),
                $"(1) only C coordinates: no peer's node made a plan ({string.Join(", ", st1.Select(x => $"{x.P.Name}={x.S.PlansMade}"))})");
        }
        EndPhase("(1) placement + greedy text + shares");

        // ---- (2) a peer that holds a skill: its own request for it is served in process (route Session null), the other skill's by its holder
        {
            var holderS = await HolderAsync(skillS);
            var holderL = await HolderAsync(skillL);
            if (holderS == null || holderL == null) Check(false, "(2) both skills are held (setup for the local-route check)");
            else
            {
                int receivedBefore = (await holderS.StateAsync()).Received;
                var local = await AskAsync(holderS.AskAsync, small);
                var remote = await AskAsync(holderS.AskAsync, large);
                int receivedAfter = (await holderS.StateAsync()).Received;
                Console.WriteLine($"  (2) {holderS.Name} asks {small}: via {local.Peer}; {large}: via {remote.Peer}");
                Check(local.Peer == "self" && local.Text == reference[small] && receivedAfter == receivedBefore,
                    $"(2) {holderS.Name} holds {small}: its own request is routed to itself (HiveRoute.Session null) and served in process with the direct text, nothing over Swarm");
                Check(remote.Peer == holderL.Name && remote.Text == reference[large],
                    $"(2) {holderS.Name}'s request for {large} goes to {holderL.Name}, which holds it, with the direct text");
            }
        }
        EndPhase("(2) local route");

        (ulong Term, ulong Seq) PlacementVersion() => C.Node.Placement is { } pl ? (pl.Term, pl.PlanSeq) : (0, 0);
        static bool Newer((ulong Term, ulong Seq) a, (ulong Term, ulong Seq) b) => a.Term > b.Term || (a.Term == b.Term && a.Seq > b.Seq);

        // ---- (3a) a STALE placement: the large skill unloaded SILENTLY (the holder's advert frozen, so the coordinator's view is stale for certain); the
        // request meets the stale placement, is refused (409) there, reported (ReportStale), and served after a newer placement. Red-check: a HiveChatRouter
        // built without its ReportStale calls fails it.
        {
            var holderL = await HolderAsync(skillL);
            if (holderL == null) Check(false, "(3a) the large skill is held (setup)");
            else
            {
                var before = PlacementVersion();
                await holderL.UnloadAsync(large, silent: true);
                // Longer than two advert intervals: the periodic adverts went out frozen, and the coordinator still places the skill on the holder.
                await Task.Delay(2500);
                var st = await holderL.StateAsync();
                bool stale = st.AdvertFrozen && !st.Resident.Any(x => x.Id == skillL) && PlacedOn(skillL).Contains(holderL.Id);
                Console.WriteLine($"  (3a) {large} unloaded silently on {holderL.Name} (advert frozen {st.AdvertFrozen}, resident [{string.Join(",", st.Resident.Select(x => x.Id))}]); 2.5 s later the placement still says {ShowPlacement()}");
                Check(stale, $"(3a) setup: {large} is gone from {holderL.Name}, its adverts are frozen, and 2.5 s later the coordinator still places it there (a genuinely stale view)");
                var a = await AskC(large);
                var after = PlacementVersion();
                Console.WriteLine($"  (3a) the request: sent to [{string.Join(", ", a.Via)}], served via {a.Peer}: \"{M2.Short(a.Text)}\" (placement {ShowPlacement()})");
                Check(stale && a.Sends >= 2 && a.Via.FirstOrDefault() == holderL.Name && a.Text == reference[large] && Newer(after, before),
                    $"(3a) the request for {large} met the stale placement: refused (409) by {holderL.Name}, reported, and served by {a.Peer} after a newer placement (t{before.Term}/{before.Seq} -> t{after.Term}/{after.Seq}) with the direct text ({a.Sends} sends)");
            }
        }
        EndPhase("(3a) silent unload: stale placement");

        // ---- (3b) a normal unload (advertised at once): the next request is served by a placed peer, after a NEWER placement, with the direct text. Whether the
        // request still met the old placement (2 sends: 409, report, resend) or the coordinator re-placed first (1 send) is timing; both are correct. More sends
        // mean a peer refused under a placement that already accounted for the unload: measured on Yoda 2026-11-30 (hive-m2-test, SpawnDev.Hive 0.2.5), the
        // coordinating client sent the request to P2 under the new placement t1/42 at +136 ms, and P2 received t1/42's Load directive at +137 ms, on the same
        // ordered session: the coordinator's own router used the placement before the coordinator had sent its Load directive, so P2 held no assignment and
        // answered 409 (then ReportStale, another plan, a resend, served once P2 was Loading). That is a separate check, so the scenario's own behaviour and
        // the placement-before-directive race each report for themselves.
        {
            var holderL = await HolderAsync(skillL);
            if (holderL == null) Check(false, "(3b) the large skill is held (setup)");
            else
            {
                var before = PlacementVersion();
                await holderL.UnloadAsync(large, silent: false);
                var a = await AskC(large);
                var after = PlacementVersion();
                var placedNow = PlacedOn(skillL).Select(r.NameOf).ToList();
                Console.WriteLine($"  (3b) after a normal unload of {large} on {holderL.Name}: sent to [{string.Join(", ", a.Via)}], served via {a.Peer} (placement {ShowPlacement()})");
                Check(a.Text == reference[large] && placedNow.Contains(a.Peer) && Newer(after, before),
                    $"(3b) after a normal unload of {large} on {holderL.Name}, the request is served by {a.Peer}, which the newer placement (t{before.Term}/{before.Seq} -> t{after.Term}/{after.Seq}) names, with the direct text");
                Check(a.Sends is 1 or 2,
                    $"(3b) only the pre-unload placement refused it: 1 or 2 sends ({a.Sends}: [{string.Join(", ", a.Via)}]; more means a peer refused under a placement made after the unload, before it had that placement's Load directive)");
            }
        }
        EndPhase("(3b) normal unload: re-placed");

        // ---- (4) a peer holding a skill is killed mid-stream: failover, resume, re-placement
        {
            // The victim: a peer in another process when one holds a skill (its death is a real process death), the small skill's holder first.
            var hs = await HolderAsync(skillS);
            var hl = await HolderAsync(skillL);
            IM2Peer? victim = hs is { InProcess: false } ? hs : hl is { InProcess: false } ? hl : hs;
            string vSkill = victim == hs ? skillS : skillL, vModel = victim == hs ? small : large;
            bool needProcess = r.Peers.Any(p => !p.InProcess);
            if (victim == null) Check(false, "(4) a skill is held (setup)");
            else if (needProcess && victim.InProcess) Check(false, "(4) a peer in another process holds a skill, so its death can be a process death (setup)");
            else
            {
                var count = new[] { new AiChatMessage("user", "Count from 1 to 300, separated by commas.") };
                var options = new AiGenerationOptions { Strategy = "greedy", Temperature = 0, MaxOutputTokens = 96 };
                var sb = new StringBuilder();
                int deltas = 0;
                var killClock = new Stopwatch();
                var before = await StatesAsync();
                int directivesBefore = before.Where(x => x.P != victim).Sum(x => x.S.LoadDirectives.Count(k => k == vSkill));
                int sendsBefore = C.Sends.Count, failoversBefore = C.Failovers.Count;
                Task<string?>? bodyTask = null;
                string? done = null; Exception? error = null;
                double detectMs = -1;
                void OnFailover(HiveFailover f) { if (detectMs < 0) detectMs = killClock.Elapsed.TotalMilliseconds; }
                C.Chat.FailingOver += OnFailover;
                Interlocked.Increment(ref r.Issued);
                try
                {
                    done = await C.Chat.ChatStreamAsync(vModel, count, options, d =>
                    {
                        sb.Append(d);
                        ++deltas;
                        // The exact request the victim received, for the direct reference (asked while it is alive).
                        if (deltas == 1) bodyTask = Task.Run(victim.LastBodyAsync);   // off the receive path this callback runs on
                        if (deltas == 12) _ = Task.Run(async () =>
                        {
                            try { if (bodyTask != null) await bodyTask; } catch (Exception) { }
                            killClock.Start();
                            victim.Kill();
                        });
                    }).WaitAsync(TimeSpan.FromMinutes(3));
                    Interlocked.Increment(ref r.Completed);
                }
                catch (Exception ex) { error = ex; }
                C.Chat.FailingOver -= OnFailover;
                double doneMs = killClock.Elapsed.TotalMilliseconds;
                r.FailoverDetectMs = detectMs;
                var streamSends = C.Sends.Skip(sendsBefore).ToList();
                var fo = C.Failovers.Skip(failoversBefore).FirstOrDefault(f => f.From.Name == victim.Name);
                var resumedOn = streamSends.LastOrDefault();
                string? refBody = null;
                try { refBody = bodyTask == null ? null : await bodyTask; } catch (Exception) { }
                var newHolder = await HolderAsync(vSkill);
                string directText = refBody != null && newHolder != null ? await newHolder.DirectAsync(refBody, stream: true) : "";
                Console.WriteLine($"  (4) killed {victim.Name} ({(victim.InProcess ? "in process: its links closed" : "its process, through its die file")}) after 12 deltas; " +
                    $"failover {detectMs:F0} ms after the kill: {fo?.Reason}; resumed on {resumedOn.Peer} after {resumedOn.Resumed} chars; done ({done}) {doneMs:F0} ms after the kill; error {error?.GetType().Name}: {error?.Message}");
                Console.WriteLine($"  (4) router: \"{M2.Short(sb.ToString())}\"");
                Console.WriteLine($"  (4) direct: \"{M2.Short(directText)}\" (on {newHolder?.Name})");
                Console.WriteLine($"BENCH failover: kill to detected {detectMs:F0} ms, kill to done {doneMs:F0} ms ({fo?.Reason})");
                Check(error == null && fo != null && (fo.Reason.Contains("ConnectionLost") || fo.Reason.Contains("PeerUnresponsive") || fo.Reason.Contains("ChannelClosed"))
                    && resumedOn.Peer != victim.Name && resumedOn.Resumed > 0,
                    $"(4) the client detected {victim.Name}'s death ({fo?.Reason}), the {vModel} stream failed over and resumed on {resumedOn.Peer} after {resumedOn.Resumed} delivered chars");
                Check(error == null && directText.Length > 0 && sb.ToString() == directText,
                    "(4) the caller's ONE stream is the direct router call's greedy text (no restart, no repeat)");
                // The coordinator's re-placement is judged on its own, not through the router's failover: wait for the new placement's Load to land and
                // the model to be resident there, then ask who holds it. (It read the holder right after the stream ended, which only the failover path
                // had waited for, so under --red failover it failed although the coordinator had re-placed the skill; Seven, 2026-12-01.)
                bool replaced = await M2.WaitUntilAsync(() => PlacedOn(vSkill).Count > 0 && PlacedOn(vSkill).All(id => id != victim.Id), TimeSpan.FromSeconds(20));
                List<(IM2Peer P, M2State S)> after = new();
                bool loaded = await M2.WaitUntilAsync(async () =>
                {
                    after = await StatesAsync();
                    var placedSoFar = PlacedOn(vSkill).Select(r.NameOf).ToList();
                    return placedSoFar.Count > 0 && placedSoFar.All(n => after.Any(x => x.P.Name == n && x.S.LoadDirectives.Contains(vSkill) && x.S.Resident.Any(m => m.Id == vSkill)));
                }, TimeSpan.FromSeconds(30));
                var placedNow = PlacedOn(vSkill).Select(r.NameOf).ToList();
                var holderNow = await HolderAsync(vSkill);
                int directivesAfter = after.Where(x => x.P != victim).Sum(x => x.S.LoadDirectives.Count(k => k == vSkill));
                Check(replaced && loaded && directivesAfter > directivesBefore && holderNow != null && placedNow.Contains(holderNow.Name),
                    $"(4) {vModel} is re-placed on a live peer ({string.Join(",", placedNow)}) that got its Load directive after the kill and holds it");
                List<(IM2Peer P, M2State S)> surv = new();
                await M2.WaitUntilAsync(async () => (surv = await StatesAsync()).All(x => x.S.BudgetsApplied.Count > 0 && x.S.Budget == x.S.BudgetsApplied[^1]), TimeSpan.FromSeconds(10));
                foreach (var (p, s) in surv)
                    Console.WriteLine($"  (4) {p.Name}: budgets [{string.Join(", ", s.BudgetsApplied.Select(b => (b >> 20) + " MB"))}], resident {s.ResidentBytes >> 20} MB");
                Check(surv.Count > 0 && surv.All(x => x.S.BudgetsApplied.Count > 0 && x.S.Budget == x.S.BudgetsApplied[^1] && x.S.ResidentBytes <= x.S.Budget),
                    "(4) each survivor's budget is the last share it was sent, and it holds no more than that");
            }
        }
        EndPhase("(4) failover");

        // ---- (5) a last round on the survivors: nothing lost, every text the direct one
        {
            var lastRound = new List<(string Model, M2Ask A)>();
            foreach (var model in new[] { small, large, small, large }) lastRound.Add((model, await AskC(model)));
            Console.WriteLine($"  (5) served: {string.Join(", ", lastRound.Select(x => $"{x.Model}@{x.A.Peer}"))}");
            Check(lastRound.All(x => reference.TryGetValue(x.Model, out var t) && x.A.Text == t && PeerNamed(x.A.Peer) is { Killed: false }),
                "(5) after the kill both skills are served by live peers with the direct text");
        }
        EndPhase("(5) last round");
    }
}
