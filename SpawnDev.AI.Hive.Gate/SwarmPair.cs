using SpawnDev.RTC;
using SpawnDev.SpawnJS.Cryptography;
using SpawnDev.Swarm.Handshake;
using SpawnDev.Swarm.Identity;
using SpawnDev.Swarm.Registry;
using SpawnDev.Swarm.Transport;

/// <summary>
/// Two desktop Swarm peers in one process over REAL SpawnDev.RTC (SIPSorcery data channels on loopback), set up the way SpawnDev.Swarm's own
/// session tests do (SwarmTestBase.SessionTests.cs, ConnectSessionsAsync): a fresh swarm (root key, hive id, a signed registry with both devices
/// as Workers), two peer connections, swarm-ctl and swarm-bulk each wrapped in an RtcSwarmControlChannel the moment it opens, the
/// SwarmHandshake on swarm-ctl on both sides, then a SwarmSession on each side, created but NOT started (register handlers, then
/// <see cref="Start"/>).
/// </summary>
internal sealed class SwarmPair : IDisposable
{
    public required IRTCPeerConnection PcA { get; init; }
    public required IRTCPeerConnection PcB { get; init; }
    /// <summary>Peer A's session (the gates make A the server).</summary>
    public required SwarmSession A { get; init; }
    /// <summary>Peer B's session (the gates make B the client).</summary>
    public required SwarmSession B { get; init; }

    public void Start() { A.Start(); B.Start(); }

    public void Dispose()
    {
        A.Dispose(); B.Dispose();
        try { PcA.Close(); } catch { }
        try { PcB.Close(); } catch { }
        PcA.Dispose(); PcB.Dispose();
    }

    public static async Task<SwarmPair> ConnectAsync(IPortableCrypto crypto)
    {
        var root = await SwarmKey.GenerateAsync(crypto);
        var hiveId = await SwarmKey.HiveIdAsync(crypto, root.PublicKey);
        var a = await SwarmKey.GenerateAsync(crypto);
        var b = await SwarmKey.GenerateAsync(crypto);
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var reg = await SwarmRegistry.CreateSignedAsync(root, hiveId, 1,
            new[] { new SwarmMember(a.PublicKey, SwarmRole.Worker, 10, "server", now), new SwarmMember(b.PublicKey, SwarmRole.Worker, 10, "client", now) },
            new[] { new SwarmOwner(root.PublicKey, "root", now) }, Array.Empty<SwarmRevocation>());
        async Task<RegistryVerifier> Verifier()
        {
            var v = new RegistryVerifier(crypto, hiveId, root.PublicKey);
            var d = await v.AcceptAsync(reg.ToWire());
            if (d != RegistryDecision.Accepted) throw new Exception($"swarm setup: registry rejected ({d})");
            return v;
        }
        var va = await Verifier();
        var vb = await Verifier();

        var pcA = RTCPeerConnectionFactory.Create(new RTCPeerConnectionConfig());
        var pcB = RTCPeerConnectionFactory.Create(new RTCPeerConnectionConfig());
        try
        {
            pcA.OnIceCandidate += c => { if (c != null) _ = pcB.AddIceCandidate(c); };
            pcB.OnIceCandidate += c => { if (c != null) _ = pcA.AddIceCandidate(c); };
            var bChannels = new Dictionary<string, TaskCompletionSource<RtcSwarmControlChannel>>
            {
                [RtcSwarmControlChannel.Label] = new(TaskCreationOptions.RunContinuationsAsynchronously),
                [SwarmSession.BulkLabel] = new(TaskCreationOptions.RunContinuationsAsynchronously),
            };
            pcB.OnDataChannel += ch =>
            {
                // Wrap at once, so messages sent before the session starts are buffered, not lost.
                void Opened() => bChannels[ch.Label].TrySetResult(new RtcSwarmControlChannel(pcB, ch));
                if (ch.ReadyState == "open") Opened(); else ch.OnOpen += Opened;
            };
            async Task<RtcSwarmControlChannel> OpenOnA(string label)
            {
                var dc = pcA.CreateDataChannel(label);
                var open = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                dc.OnOpen += () => open.TrySetResult();
                var wrapper = new RtcSwarmControlChannel(pcA, dc);
                if (dc.ReadyState == "open") open.TrySetResult();
                await open.Task;
                return wrapper;
            }
            var ctlATask = OpenOnA(RtcSwarmControlChannel.Label);
            var bulkATask = OpenOnA(SwarmSession.BulkLabel);
            var offer = await pcA.CreateOffer();
            await pcA.SetLocalDescription(offer);
            await pcB.SetRemoteDescription(offer);
            var answer = await pcB.CreateAnswer();
            await pcB.SetLocalDescription(answer);
            await pcA.SetRemoteDescription(answer);
            var all = Task.WhenAll(ctlATask, bulkATask, bChannels[RtcSwarmControlChannel.Label].Task, bChannels[SwarmSession.BulkLabel].Task);
            if (await Task.WhenAny(all, Task.Delay(20000)) != all) throw new Exception("swarm setup: data channels did not open within 20 s");
            var (ctlA, bulkA) = (await ctlATask, await bulkATask);
            var (ctlB, bulkB) = (await bChannels[RtcSwarmControlChannel.Label].Task, await bChannels[SwarmSession.BulkLabel].Task);

            var ha = new SwarmHandshake(crypto, a, va).RunAsync(ctlA);
            var hb = new SwarmHandshake(crypto, b, vb).RunAsync(ctlB);
            var (ra, rb) = (await ha, await hb);
            if (!ra.Succeeded || !rb.Succeeded) throw new Exception($"swarm setup: handshake failed ({ra.Failure}: {ra.Detail} / {rb.Failure}: {rb.Detail})");
            return new SwarmPair
            {
                PcA = pcA, PcB = pcB,
                A = new SwarmSession(ra.PeerDevicePublicKey!, va, ctlA, bulkA),
                B = new SwarmSession(rb.PeerDevicePublicKey!, vb, ctlB, bulkB),
            };
        }
        catch
        {
            try { pcA.Close(); } catch { }
            try { pcB.Close(); } catch { }
            pcA.Dispose(); pcB.Dispose();
            throw;
        }
    }
}
