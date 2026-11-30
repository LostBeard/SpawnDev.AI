using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using SpawnDev.AI;
using SpawnDev.AI.Hive;
using SpawnDev.AI.Server;
using SpawnDev.RTC.Server;
using SpawnDev.RTC.Server.Extensions;
using SpawnDev.SpawnJS.Cryptography;
using SpawnDev.Swarm.Identity;
using SpawnDev.Swarm.Registry;
using SpawnDev.Swarm.Transport;

/// <summary>
/// `hive-longstream-test [--events n] [--interval s] [--port n]`: a hive stream that outlives several tracker re-announces (model-free, no GPU).
/// <para>
/// Why: SpawnDev.RTC up to 2.5.1 applied the glare tie-break to an ESTABLISHED connection, so each tracker re-announce's fresh offer from an
/// already-connected peer had about even odds of closing the live link, and SwarmConnector then silently made a NEW session to the same peer.
/// Anything holding the first session (HiveSwarmBinding, an in-flight hive stream) lost it, about once per re-announce interval (30 s by default).
/// Every other hive check is shorter than one interval, so none could see it. Fixed in SpawnDev.RTC 2.5.2 / SpawnDev.Swarm 0.2.1.
/// </para>
/// <para>
/// The path the bug lived in, not a direct pairing: this process hosts a loopback WebTorrent-protocol tracker (SpawnDev.RTC.Server's UseRtcSignaling,
/// announce interval shortened through TrackerServerOptions.AnnounceIntervalSeconds, default 5 s) and two desktop parties join it through SwarmConnector.
/// The serving party answers by hand through a real HiveAiServerTransport (a streamed /api/chat NDJSON response, one small delta per second, default 60);
/// the calling party is a HiveAiClient over HiveSwarmBinding.Connect. The re-announces are COUNTED from the tracker (each periodic announce relays a fresh
/// offer to the other party: SignalingPeer.OffersReceived), not computed. Checks: at least 3 re-announces from each party during the stream; every delta in
/// order and the stream ends normally; the client's SwarmSession is the same object for the whole stream and never closes; neither connector made a second
/// session; a non-streamed request after the stream, on the same binding and the same sessions.
/// </para>
/// Red-checked against SpawnDev.Swarm 0.2.0 + SpawnDev.RTC / RTC.Server 2.5.0 (the bug): the session is replaced at a re-announce and the stream is lost.
/// Run with -c Release (Windows Firewall rules are per exe path).
/// </summary>
internal static class HiveLongStreamChecks
{
    private const string Model = "hand:1b";

    public static async Task<int> RunAsync(string[] args)
    {
        int events = 60, intervalSeconds = 5, port = 5306;
        for (int i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--events": events = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
                case "--interval": intervalSeconds = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
                case "--port": port = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
                default: Console.WriteLine($"unknown argument {args[i]}"); return 1;
            }
        }
        int failures = 0;
        void Check(bool ok, string what) { Console.WriteLine($"TEST: {what.Replace('|', '/')}|{(ok ? "PASS" : "FAIL")}"); if (!ok) failures++; }
        var clock = Stopwatch.StartNew();
        string T() => $"{clock.Elapsed.TotalSeconds,6:F1}s";
        Console.WriteLine($"SpawnDev.Swarm {Ver(typeof(SwarmConnector))}, SpawnDev.RTC {Ver(typeof(SpawnDev.RTC.RTCPeerConnectionFactory))}, SpawnDev.RTC.Server {Ver(typeof(TrackerSignalingServer))}");

        // ---- the loopback tracker, re-announcing every intervalSeconds (production default 30 s)
        string trackerUrl = $"ws://localhost:{port}/announce";
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(o => o.ListenLocalhost(port));   // loopback only
        var app = builder.Build();
        app.UseWebSockets();
        var tracker = app.UseRtcSignaling("/announce", new TrackerServerOptions { AnnounceIntervalSeconds = intervalSeconds });
        await app.StartAsync();
        Console.WriteLine($"tracker {trackerUrl}: announce interval {intervalSeconds} s (TrackerServerOptions.AnnounceIntervalSeconds; production default 30 s)");

        var crypto = new DotNetCrypto();
        var root = await SwarmKey.GenerateAsync(crypto);
        var hiveId = await SwarmKey.HiveIdAsync(crypto, root.PublicKey);
        var serverKey = await SwarmKey.GenerateAsync(crypto);
        var clientKey = await SwarmKey.GenerateAsync(crypto);
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var reg = await SwarmRegistry.CreateSignedAsync(root, hiveId, 1,
            new[] { new SwarmMember(serverKey.PublicKey, SwarmRole.Worker, 10, "server", now), new SwarmMember(clientKey.PublicKey, SwarmRole.Worker, 10, "client", now) },
            new[] { new SwarmOwner(root.PublicKey, "gate owner", now) }, Array.Empty<SwarmRevocation>());
        async Task<RegistryVerifier> Verifier()
        {
            var v = new RegistryVerifier(crypto, hiveId, root.PublicKey);
            if (await v.AcceptAsync(reg.ToWire()) != RegistryDecision.Accepted) throw new Exception("the registry was rejected");
            return v;
        }

        // Every session each connector makes, with its time; the serving side's sessions all answer (a replacement session would too, as a real host's would).
        var serverSessions = new List<(SwarmSession Session, double At)>();
        var clientSessions = new List<(HiveSwarmBinding Binding, double At)>();
        var timeline = new ConcurrentQueue<string>();
        void Log(string e) { timeline.Enqueue($"{T()} {e}"); Console.WriteLine($"  {T()} {e}"); }
        var requests = System.Threading.Channels.Channel.CreateUnbounded<(HiveAiRequest Request, SwarmSession Session)>();
        var serverUp = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var clientUp = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var server = new SwarmConnector(crypto, serverKey, await Verifier(), trackerUrl)
        {
            OnSession = s =>
            {
                HiveSwarmWire.Reserve(s);   // a hand-registered hive peer reserves the range like a binding does
                s.Register(HiveSwarmWire.RequestType, SwarmRole.Worker, m => { requests.Writer.TryWrite((HiveSwarmWire.DecodeRequest(m.Payload), s)); return Task.CompletedTask; });
                s.Register(HiveSwarmWire.CancelType, SwarmRole.Worker, _ => Task.CompletedTask);
                s.Start();
                int n;
                lock (serverSessions) { serverSessions.Add((s, clock.Elapsed.TotalSeconds)); n = serverSessions.Count; }
                Log($"server session #{n} up (peer {Convert.ToHexString(s.PeerDevicePublicKey)[..8]})");
                _ = s.Closed.ContinueWith(t => Log($"server session #{n} closed: {t.Result} {s.CloseDetail}"), TaskScheduler.Default);
                serverUp.TrySetResult();
                return Task.CompletedTask;
            },
        };
        var client = new SwarmConnector(crypto, clientKey, await Verifier(), trackerUrl)
        {
            OnSession = s =>
            {
                var b = HiveSwarmBinding.Connect(s);
                s.Start();
                int n;
                lock (clientSessions) { clientSessions.Add((b, clock.Elapsed.TotalSeconds)); n = clientSessions.Count; }
                Log($"client session #{n} up (peer {Convert.ToHexString(s.PeerDevicePublicKey)[..8]})");
                _ = s.Closed.ContinueWith(t => Log($"client session #{n} closed: {t.Result} {s.CloseDetail}"), TaskScheduler.Default);
                clientUp.TrySetResult();
                return Task.CompletedTask;
            },
        };
        server.OnHandshakeFailed += r => Log($"server: handshake failed: {r.Failure} ({r.Detail})");
        client.OnHandshakeFailed += r => Log($"client: handshake failed: {r.Failure} ({r.Detail})");

        // ---- the tracker's own record of each announce that relayed an offer to the other party (polled; a re-announce is a fresh offer)
        using var stopWatching = new CancellationTokenSource();
        var offersTo = new ConcurrentDictionary<string, int>();   // tracker peer id -> offers relayed to it so far
        int relayedTotal = 0;
        var watcher = Task.Run(async () =>
        {
            while (!stopWatching.IsCancellationRequested)
            {
                foreach (var room in tracker.Rooms.Values)
                    foreach (var p in room.Peers.Values)
                    {
                        int seen = offersTo.GetOrAdd(p.PeerId, 0);
                        if (p.OffersReceived > seen)
                        {
                            offersTo[p.PeerId] = p.OffersReceived;
                            Interlocked.Add(ref relayedTotal, p.OffersReceived - seen);
                            Log($"tracker relayed an announce's offer to {PeerLabel(p.PeerId)} (its #{p.OffersReceived})");
                        }
                    }
                try { await Task.Delay(50, stopWatching.Token); } catch (OperationCanceledException) { }
            }
        });

        try
        {
            await server.StartAsync();
            await client.StartAsync();
            var both = Task.WhenAll(serverUp.Task, clientUp.Task);
            bool up = await Task.WhenAny(both, Task.Delay(TimeSpan.FromSeconds(45))) == both;
            Check(up, "both parties met through the loopback tracker and each got an authenticated session within 45 s");
            if (!up) return Finish();

            HiveSwarmBinding binding;
            SwarmSession serverSession;
            lock (clientSessions) binding = clientSessions[0].Binding;
            lock (serverSessions) serverSession = serverSessions[0].Session;
            var session = binding.Session;
            Dictionary<string, int> offersAtStart = new(offersTo);

            // ---- the long stream: one delta a second, served by hand through a real HiveAiServerTransport on the session the request came in on
            var expected = Enumerable.Range(0, events).Select(i => $"tick {i}. ").ToList();
            var deltas = new List<string>();
            var deltaTimes = new List<double>();
            AiChatUsage? usage = null;
            Log($"stream starts: {events} deltas, one a second");
            var call = binding.Client!.ChatStreamAsync(Model, new[] { new AiChatMessage("user", "Count for a minute.") }, onDelta: d =>
            {
                lock (deltas) { deltas.Add(d); deltaTimes.Add(clock.Elapsed.TotalSeconds); }
            }, onUsage: u => usage = u);
            var serving = Task.Run(async () =>
            {
                var (req, on) = await requests.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
                if (!ReferenceEquals(on, serverSession)) Log("the stream's request arrived on a server session other than the first");
                var t = new HiveAiServerTransport(req.RequestId, (seq, frame, ct) => HiveSwarmWire.SendFrameAsync(on, req.RequestId, seq, frame, ct), CancellationToken.None);
                await t.StartEventStreamAsync(AiEventStreamKind.Ndjson);
                var pace = Stopwatch.StartNew();
                for (int i = 0; i < events; i++)
                {
                    var wait = TimeSpan.FromSeconds(i) - pace.Elapsed;
                    if (wait > TimeSpan.Zero) await Task.Delay(wait);
                    await t.WriteEventAsync(null, new { model = Model, message = new { role = "assistant", content = expected[i] }, done = false });
                }
                await t.WriteEventAsync(null, new { model = Model, message = new { role = "assistant", content = "" }, done = true, done_reason = "stop", eval_count = events });
                await t.EndAsync();
            });

            string? done = null;
            Exception? streamError = null;
            var streamClock = Stopwatch.StartNew();
            try { done = await call.WaitAsync(TimeSpan.FromSeconds(events + 30)); }
            catch (Exception ex) { streamError = ex; }
            double streamSeconds = streamClock.Elapsed.TotalSeconds;
            Exception? serveError = null;
            try { await serving.WaitAsync(TimeSpan.FromSeconds(10)); } catch (Exception ex) { serveError = ex; }
            Log($"stream ended after {streamSeconds:F1} s: {(streamError == null ? $"done \"{done}\"" : $"{streamError.GetType().Name}: {streamError.Message}")}"
                + (serveError == null ? "" : $"; the serving side: {serveError.GetType().Name}: {serveError.Message}"));

            // Re-announces during the stream, per party, from the tracker's counts.
            var during = offersTo.ToDictionary(kv => kv.Key, kv => kv.Value - offersAtStart.GetValueOrDefault(kv.Key));
            int minDuring = during.Count == 2 ? during.Values.Min() : 0;
            Console.WriteLine($"  re-announces during the {streamSeconds:F1} s stream (offers the tracker relayed to each party, i.e. the OTHER party's re-announces): "
                + string.Join(", ", during.Select(kv => $"{PeerLabel(kv.Key)} {kv.Value}")) + $"; {Volatile.Read(ref relayedTotal)} relayed in all since the tracker started");
            Check(during.Count == 2 && minDuring >= 3,
                $"each party re-announced at least 3 times during the stream (counted at the tracker: {string.Join(", ", during.Values)}; interval {intervalSeconds} s)");

            List<string> got;
            lock (deltas) got = deltas.ToList();
            int firstWrong = Enumerable.Range(0, Math.Min(got.Count, expected.Count)).FirstOrDefault(i => got[i] != expected[i], -1);
            Check(streamError == null && serveError == null && done == "stop" && usage?.GeneratedTokens == events,
                $"the {events}-delta stream completes normally (done \"{done}\", {usage?.GeneratedTokens} tokens reported{(streamError == null ? "" : $", {streamError.GetType().Name}: {streamError.Message}")})");
            Check(got.SequenceEqual(expected),
                $"every delta arrived, in order ({got.Count} of {events}{(firstWrong >= 0 ? $", first wrong at {firstWrong}" : "")})");

            int clientCount, serverCount;
            lock (clientSessions) clientCount = clientSessions.Count;
            lock (serverSessions) serverCount = serverSessions.Count;
            bool sameSession;
            lock (clientSessions) sameSession = ReferenceEquals(clientSessions[0].Binding.Session, session) && ReferenceEquals(binding.Session, session);
            Check(sameSession && !session.Closed.IsCompleted && binding.CloseReason == null && binding.ProtocolError == null,
                $"the client's SwarmSession is the same object for the whole stream and never closed ({(session.Closed.IsCompleted ? $"closed: {session.Closed.Result} {session.CloseDetail}" : "open")})");
            Check(clientCount == 1 && serverCount == 1 && !serverSession.Closed.IsCompleted,
                $"neither connector made a second session to the other party (client {clientCount}, server {serverCount} sessions; server's first {(serverSession.Closed.IsCompleted ? "closed" : "open")})");

            // ---- a non-streamed request after the stream, same binding
            {
                Exception? e = null;
                HiveAiResponse? r = null;
                var after = binding.Client!.SendAsync("POST", "/after", "{\"n\":1}");
                var answering = Task.Run(async () =>
                {
                    var (req, on) = await requests.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
                    var t = new HiveAiServerTransport(req.RequestId, (seq, frame, ct) => HiveSwarmWire.SendFrameAsync(on, req.RequestId, seq, frame, ct), CancellationToken.None);
                    await t.WriteJsonAsync(200, new { after = "ok", same = ReferenceEquals(on, serverSession) });
                });
                try { r = await after.WaitAsync(TimeSpan.FromSeconds(15)); await answering.WaitAsync(TimeSpan.FromSeconds(5)); } catch (Exception ex) { e = ex; }
                Check(e == null && r is { Status: 200 } && r.Body == "{\"after\":\"ok\",\"same\":true}" && ReferenceEquals(binding.Session, session) && !session.Closed.IsCompleted,
                    $"a non-streamed request after the stream is served on the same binding and the same sessions ({(e == null ? r?.Body : $"{e.GetType().Name}: {e.Message}")})");
            }
            return Finish();
        }
        catch (Exception ex)
        {
            Check(false, $"the long-stream check ran ({ex.GetType().Name}: {ex.Message})");
            return Finish();
        }
        finally
        {
            stopWatching.Cancel();
            await watcher;
            await client.DisposeAsync();
            await server.DisposeAsync();
            lock (clientSessions) foreach (var c in clientSessions) c.Binding.Session.Dispose();
            lock (serverSessions) foreach (var s in serverSessions) s.Session.Dispose();
            await app.StopAsync();
            await app.DisposeAsync();
        }

        int Finish()
        {
            Console.WriteLine($"RESULTS: Failed: {failures} in {clock.Elapsed.TotalSeconds:F0} s");
            return failures;
        }
    }

    private static string Ver(Type t) => t.Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "?";

    // A tracker peer id is the raw 20-byte string; its first bytes in hex name it in the log.
    private static string PeerLabel(string peerId) => "peer " + Convert.ToHexString(peerId.Take(4).Select(c => (byte)c).ToArray());
}
