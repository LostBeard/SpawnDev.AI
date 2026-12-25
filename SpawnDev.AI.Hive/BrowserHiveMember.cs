using SpawnDev.AI.Server;
using SpawnDev.Hive;
using SpawnDev.Hive.Membership;
using SpawnDev.RTC;
using SpawnDev.SpawnJS;
using SpawnDev.SpawnJS.Cryptography;
using SpawnDev.Swarm.Identity;
using SpawnDev.Swarm.Transport;

namespace SpawnDev.AI.Hive;

/// <summary>Options for <see cref="BrowserHiveMember"/>.</summary>
public sealed class BrowserHiveMemberOptions
{
    /// <summary>The Web Lock / BroadcastChannel name the tabs of this origin elect the leader with (<see cref="HiveTabLeadership"/>). One per app.</summary>
    public string LockName { get; init; } = "spawndev-ai-hive";

    /// <summary>The name the device key is saved under in SpawnDev.SpawnJS.Cryptography's key store (SwarmKey.LoadOrCreateAsync).</summary>
    public string KeyName { get; init; } = "spawndev-ai-hive-device";

    /// <summary>What the host advertises (the device memory the hive may plan with is required).</summary>
    public required SpawnDevAiWorkerHiveHostOptions Host { get; init; }

    /// <summary>The coordinator lease; every member of a hive must use the same. Default Swarm's measured 6 s.</summary>
    public TimeSpan? LeaseDuration { get; init; }

    /// <summary>The Hive node's options, or null for the defaults.</summary>
    public HiveNodeOptions? Node { get; init; }

    /// <summary>The peer connections' configuration, or null for the defaults.</summary>
    public RTCPeerConnectionConfig? RtcConfig { get; init; }

    /// <summary>Use the tracker's TURN credentials (<see cref="HiveMemberOptions.UseTrackerTurn"/>).</summary>
    public bool UseTrackerTurn { get; init; }

    /// <summary>
    /// Called with each new membership of this tab before it starts (<see cref="HiveMemberOptions.OnMember"/>): subscribe to its events here.
    /// <see cref="HiveMember.RegistryForked"/>, <see cref="HiveMember.RotationConflicted"/> and <see cref="HiveMember.RemovedFromHive"/> are raised
    /// once, and a handler added in <see cref="BrowserHiveMember.MemberChanged"/> can be too late for them. In a hive with several owners an app should tell its
    /// user about the first two. Return quickly; when it throws, the membership does not start (<see cref="BrowserHiveMember.StartError"/>).
    /// </summary>
    public Action<HiveMember>? OnMember { get; init; }

    /// <summary>Called for each authenticated session before it starts, after Swarm, Hive and SpawnDev.AI attached (an app attaches its own types here).</summary>
    public Action<SwarmSession>? OnSession { get; init; }
}

/// <summary>
/// Browser only: SpawnDev.AI's hive member for a web app (PLAN hive-m1-managed-residency, "Browser hive member"). A browser worker cannot hold WebRTC, so the
/// member is the LEADING tab of the origin, elected with <see cref="HiveTabLeadership"/> (Web Locks; one leader; "move it here" with <see cref="AskToLead"/>),
/// and the compute stays where it already is: the SharedWorker (<see cref="AiWorkerServer"/>, one model set and one GPU queue for every tab), reached over its
/// MessagePort through <see cref="IAiFrameChannel"/> (<see cref="AiWorkerClient"/>).
/// <list type="bullet">
/// <item>Becoming the leader: the device key (<see cref="SwarmKey.LoadOrCreateAsync"/>, non-extractable, created once under the lock), the membership this
/// origin was enrolled with and the registry and trust state it kept (<see cref="HiveBrowserStore"/>, IndexedDB), a <see cref="SpawnDevAiWorkerHiveHost"/> over
/// the worker, then <see cref="HiveMember.StartAsync"/> (connector, coordinator, node). So the next leader tab is the SAME device to the hive.</item>
/// <item>Each session serves the hive's requests with the worker's handlers (<see cref="HiveSwarmBinding.ServeAndConnect(SwarmSession, IAiFrameChannel)"/>) and
/// is bound to <see cref="Chat"/>, this member's hive-mode router (its own placements served by the worker too).</item>
/// <item>Losing the lead (the tab closes, or another tab asked: <see cref="HiveTabLeadership.Releasing"/>): the membership stops before the lock moves.</item>
/// <item>The OTHER tabs do not reach the hive or the worker through the leader (no relay, agreed with Lore): they keep calling the SharedWorker directly, which
/// already holds what the hive placed. The worker stays in Managed mode across a handover, so a resident model survives it.</item>
/// </list>
/// The registry's owner decides a browser member's coordination rank when enrolling it: give it a LOWER Priority than desktop members, as a PREFERENCE, so a
/// desktop coordinates whenever one is up (steadier: no throttled timers, about 1 ms RTT). Not a correctness requirement: on Swarm 0.2.3+ (renewals ride the
/// peers' heartbeats too) a hidden tab renewed a 6 s lease at most 3.6 s apart over 10 minutes (median 2.0 s), so it survives one lost renewal.
/// </summary>
public sealed class BrowserHiveMember : IAsyncDisposable
{
    /// <summary>Store names (<see cref="HiveBrowserStore"/>).</summary>
    public const string RootName = "root", HiveIdName = "hive-id", RegistryName = "registry", TrackerName = "tracker", TrustName = "trust";

    private readonly IPortableCrypto _crypto;
    private readonly IAiFrameChannel _worker;
    private readonly BrowserHiveMemberOptions _o;
    private readonly HiveTabLeadership _leadership;
    private readonly HiveBrowserStore _store;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _lock = new();
    private readonly List<HiveSwarmBinding> _bindings = new();
    private Task _transition = Task.CompletedTask;
    private HiveMember? _member;
    private SpawnDevAiWorkerHiveHost? _host;
    private HiveChatRouter? _chat;
    private long _served;
    private bool _disposed;

    /// <summary>The member for this tab over <paramref name="worker"/> (the app's <see cref="AiWorkerClient"/>).</summary>
    public BrowserHiveMember(IPortableCrypto crypto, IAiFrameChannel worker, BrowserHiveMemberOptions options, SpawnJSRuntime? js = null)
    {
        _crypto = crypto ?? throw new ArgumentNullException(nameof(crypto));
        _worker = worker ?? throw new ArgumentNullException(nameof(worker));
        _o = options ?? throw new ArgumentNullException(nameof(options));
        _store = new HiveBrowserStore(js);
        _leadership = new HiveTabLeadership(options.LockName, js);
        _leadership.Changed += OnLeadershipChanged;
        _leadership.Releasing += () => Enqueue(StopCoreAsync);
    }

    /// <summary>The kept membership (IndexedDB), shared by every tab of the origin.</summary>
    public HiveBrowserStore Store => _store;

    /// <summary>This tab leads (holds the Web Lock).</summary>
    public bool IsLeader => _leadership.IsLeader;

    /// <summary>The running membership while this tab leads and it started, else null.</summary>
    public HiveMember? Member { get { lock (_lock) return _member; } }

    /// <summary>The host over the worker while this tab is the member, else null.</summary>
    public SpawnDevAiWorkerHiveHost? Host { get { lock (_lock) return _host; } }

    /// <summary>This member's hive-mode chat router while it runs, else null.</summary>
    public HiveChatRouter? Chat { get { lock (_lock) return _chat; } }

    /// <summary>Hive requests this tab served for peers (through the worker) since it was created.</summary>
    public long Served => Interlocked.Read(ref _served);

    /// <summary>The last start failure (not enrolled, the registry refused, the worker unreachable), else null.</summary>
    public Exception? StartError { get; private set; }

    /// <summary>Raised after the membership started in this tab, and after it stopped.</summary>
    public event Action? MemberChanged;

    /// <summary>Raised for each hive request this tab is about to serve for a peer (diagnostics and gates).</summary>
    public event Action<HiveAiRequest>? Serving;

    /// <summary>The device key this origin's member uses (created once, non-extractable, kept in IndexedDB by SpawnDev.SpawnJS.Cryptography).</summary>
    public Task<SwarmKey> DeviceKeyAsync() => SwarmKey.LoadOrCreateAsync(_crypto, _o.KeyName);

    /// <summary>
    /// Keeps what the owner handed this device when it was enrolled (the hive's root key and id, the signed registry, the tracker), for every tab and later
    /// start. A newer registry the member adopts later replaces the kept one (<see cref="HiveMemberOptions.KeepRegistry"/>). For a registry that the hive's root
    /// itself signed: what a co-owner signed can only be verified with the trust state (the other overload). A trust state kept from an earlier enrollment is
    /// removed: it may belong to another hive, and the member would refuse to start with it. Dispose a running member before: it keeps saving what it knows.
    /// </summary>
    public Task SaveEnrollmentAsync(byte[] rootPublicKey, byte[] hiveId, byte[] registry, string trackerUrl)
        => SaveAsync(rootPublicKey, hiveId, registry, trackerUrl, null);

    /// <summary>
    /// Keeps what a device got that was let in with a pairing, also by a co-owner: <paramref name="trustState"/> is <c>ExportTrustState()</c> of the verifier that
    /// Swarm's <c>PairingGuest.JoinAsync</c> returned. Without it the first start would refuse a co-owner's registry, which the root key alone does not verify.
    /// </summary>
    public Task SaveEnrollmentAsync(byte[] rootPublicKey, byte[] hiveId, byte[] registry, string trackerUrl, byte[] trustState)
        => SaveAsync(rootPublicKey, hiveId, registry, trackerUrl, trustState ?? throw new ArgumentNullException(nameof(trustState)));

    private async Task SaveAsync(byte[] rootPublicKey, byte[] hiveId, byte[] registry, string trackerUrl, byte[]? trustState)
    {
        // First, so that an enrollment that ends in the middle never leaves another hive's
        await _store.DeleteAsync(TrustName).ConfigureAwait(false);
        await _store.PutAsync(RootName, rootPublicKey).ConfigureAwait(false);
        await _store.PutAsync(HiveIdName, hiveId).ConfigureAwait(false);
        await _store.PutAsync(RegistryName, registry).ConfigureAwait(false);
        await _store.PutAsync(TrackerName, System.Text.Encoding.UTF8.GetBytes(trackerUrl)).ConfigureAwait(false);
        if (trustState != null) await _store.PutAsync(TrustName, trustState).ConfigureAwait(false);
    }

    /// <summary>Joins the leader election (once). The membership starts in this tab when it gets the lock.</summary>
    public void Start() => _leadership.Start();

    /// <summary>"Move it here": asks the leading tab to hand the membership to this one.</summary>
    public void AskToLead() => _leadership.AskToLead();

    private void OnLeadershipChanged()
    {
        if (_leadership.IsLeader) _ = Enqueue(StartCoreAsync);
        else _ = Enqueue(StopCoreAsync);
    }

    // Starts and stops run one at a time, in the order the leadership asked for them.
    private Task Enqueue(Func<Task> step)
    {
        lock (_lock)
        {
            _transition = _transition.ContinueWith(async _ =>
            {
                await _gate.WaitAsync().ConfigureAwait(false);
                try { await step().ConfigureAwait(false); }
                finally { _gate.Release(); }
            }, TaskScheduler.Default).Unwrap();
            return _transition;
        }
    }

    private async Task StartCoreAsync()
    {
        if (_disposed || !_leadership.IsLeader || _member != null) return;
        SpawnDevAiWorkerHiveHost? host = null;
        try
        {
            var key = await DeviceKeyAsync().ConfigureAwait(false);
            byte[]? root = await _store.GetAsync(RootName).ConfigureAwait(false), hiveId = await _store.GetAsync(HiveIdName).ConfigureAwait(false),
                registry = await _store.GetAsync(RegistryName).ConfigureAwait(false), tracker = await _store.GetAsync(TrackerName).ConfigureAwait(false);
            if (root == null || hiveId == null || registry == null || tracker == null)
                throw new InvalidOperationException("this origin is not enrolled in a hive (SaveEnrollmentAsync was never called)");
            var membership = new HiveMembership(key, root, hiveId, registry, System.Text.Encoding.UTF8.GetString(tracker))
            {
                TrustState = await _store.GetAsync(TrustName).ConfigureAwait(false),
            };
            host = await SpawnDevAiWorkerHiveHost.CreateAsync(_worker, _o.Host).ConfigureAwait(false);
            var memberOptions = new HiveMemberOptions
            {
                LeaseDuration = _o.LeaseDuration ?? Swarm.Coordination.SwarmCoordinator.DefaultLeaseDuration,
                Node = _o.Node,
                RtcConfig = _o.RtcConfig,
                UseTrackerTurn = _o.UseTrackerTurn,
                KeepRegistry = w => _store.PutAsync(RegistryName, w),
                KeepTrustState = s => _store.PutAsync(TrustName, s),
                OnSession = OnSession,
                OnMember = _o.OnMember,
                // The node is observed before it starts (Hive 0.3.5's OnNode): every Load, even one dispatched in the membership's first
                // moments, is announced to the worker before it is acknowledged, so a request routed right after it waits instead of a 409.
                OnNode = host.Observe,
            };
            var member = await HiveMember.StartAsync(_crypto, membership, host, memberOptions).ConfigureAwait(false);
            var chat = new HiveChatRouter(member.Node, (m, a, ct) => SpawnDevAiWorkerHiveHost.SkillAsync(_worker, m, a, ct), _worker);
            List<HiveSwarmBinding> early;
            lock (_lock)
            {
                _member = member;
                _host = host;
                _chat = chat;
                early = _bindings.ToList();
            }
            foreach (var b in early) if (!b.Session.Closed.IsCompleted) chat.Bind(b);
            StartError = null;
            Console.WriteLine($"[hive] this tab is the hive member (device {member.DeviceId[..12]}...)");
        }
        catch (Exception ex)
        {
            StartError = ex;
            Console.WriteLine($"[hive] the hive membership did not start: {ex.GetType().Name}: {ex.Message}");
            if (host != null && _host == null) await host.DisposeAsync().ConfigureAwait(false);
        }
        MemberChanged?.Invoke();
    }

    private void OnSession(SwarmSession s)
    {
        var binding = HiveSwarmBinding.ServeAndConnect(s, _worker);
        binding.Host!.Serving += r => { Interlocked.Increment(ref _served); Serving?.Invoke(r); };
        // A served request moved the worker's queue and telemetry: read its state now rather than at the next poll.
        binding.Host.Served += _ => Host?.Refresh();
        HiveChatRouter? chat;
        lock (_lock)
        {
            _bindings.RemoveAll(b => b.Session.Closed.IsCompleted);
            _bindings.Add(binding);
            chat = _chat;
        }
        chat?.Bind(binding);
        _o.OnSession?.Invoke(s);
    }

    private async Task StopCoreAsync()
    {
        HiveMember? member;
        SpawnDevAiWorkerHiveHost? host;
        lock (_lock)
        {
            member = _member; host = _host;
            _member = null; _host = null; _chat = null;
            _bindings.Clear();
        }
        if (member == null && host == null) return;
        try { if (member != null) await member.DisposeAsync().ConfigureAwait(false); }
        catch (Exception ex) { Console.WriteLine($"[hive] stopping the membership: {ex.Message}"); }
        if (host != null) await host.DisposeAsync().ConfigureAwait(false);
        Console.WriteLine("[hive] this tab is no longer the hive member");
        MemberChanged?.Invoke();
    }

    /// <summary>Stops the membership in this tab and leaves the election (the next waiting tab leads).</summary>
    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await Enqueue(StopCoreAsync).ConfigureAwait(false);
        await _leadership.DisposeAsync().ConfigureAwait(false);
    }
}
