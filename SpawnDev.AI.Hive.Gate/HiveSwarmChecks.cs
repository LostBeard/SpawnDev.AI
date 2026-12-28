using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ILGPU.Runtime;
using SpawnDev.AI;
using SpawnDev.AI.Hive;
using SpawnDev.AI.Server;
using SpawnDev.ILGPU.ML;
using SpawnDev.SpawnJS.Cryptography;
using SpawnDev.Swarm.Canonical;
using SpawnDev.Swarm.Registry;
using SpawnDev.Swarm.Transport;

/// <summary>
/// `hive-swarm-test [model] [cuda|opencl|cpu]`: SpawnDev.AI's hive transport bound to SpawnDev.Swarm (HiveSwarmBinding) between two desktop peers in
/// ONE process over real SpawnDev.RTC data channels, with the real router and a real model (default smollm2:360m-instruct-q8_0 from the local Ollama
/// cache). The Swarm counterpart of ServerHost's in-memory `hive-transport-test`. After the model-free checks of `hive-swarm-unit`:
/// (a) a greedy non-streamed /v1/chat/completions is the direct router call's frame byte for byte (its random id and created time masked), and a
/// non-streamed /api/chat gives the direct call's text; the frames the client reassembled are the bytes the server sent, and the body the server
/// got is the body the client sent;
/// (b) a streamed /api/chat (HiveAiClient.ChatStreamAsync) gives the direct call's text, done reason and token count;
/// (c) Cancel mid-stream trips the server's Aborted: the stream ends early with done_reason "stop" (red-check: the same request without Cancel runs
/// to num_predict, "length"), and the next request is served promptly (the decode gate was freed);
/// (d) the client closing its own session mid-stream fails the call at once with HiveChannelClosedException carrying Swarm's close reason (Local),
/// and a later call sends nothing (red-check: (c)'s uninterrupted run completes);
/// (e) the server closing its session mid-stream: the server's request sees the close and stops, the decode gate is freed, and the client's call
/// fails with HiveChannelClosedException carrying the client session's close reason. The client half FAILS on desktop SpawnDev.RTC 2.5.0-local.1:
/// a close never reaches the far SwarmSession there (see the comment at the check).
/// The large-frame check (a JSON response over 64 KiB: Bulk, fragmented by Swarm, arrives intact) is in the model-free half.
/// </summary>
/// <remarks>
/// `hive-swarm-unit` runs only the model-free checks (CPU accelerator, nothing loads, no GPU): the payload layouts against Swarm's CanonicalWriter /
/// CanonicalReader, the channel rule, /v1/models and /api/version over Swarm, a 300 KB artifact (a ~400 KB JSON frame) over Bulk and a 200 KB request
/// body over Control (both fragmented by Swarm), frames split across Control and Bulk reassembled in FrameSeq order (red-check: reordering off),
/// Cancel reaching the peer, and a session closing under an in-flight call (the client's own close; the server's close, which FAILS on desktop
/// SpawnDev.RTC 2.5.0-local.1, and so does the server host's check of the client's close). Forward compatibility (Swarm 0.2.5): every payload's
/// extension list (unknown tags skipped, malformed lists refused, both against CanonicalWriter / CanonicalReader), and over a real session pair an
/// unknown type inside the reserved 0x100-0x1FF ignored and counted while one outside it still closes the session.
/// </remarks>
internal static class HiveSwarmChecks
{
    private static readonly JsonSerializerOptions J = new(JsonSerializerDefaults.Web);
    private const string BigArtifactId = "hive-swarm-big";
    private const string SmallArtifactId = "hive-swarm-small";

    public static async Task<int> RunAsync(string[] args)
    {
        var model = args.Length > 1 ? args[1] : "smollm2:360m-instruct-q8_0";
        var which = args.Length > 2 ? args[2] : "cuda";
        int failures = 0;
        void Check(bool ok, string what) { Console.WriteLine($"TEST: {what.Replace('|', '/')}|{(ok ? "PASS" : "FAIL")}"); if (!ok) failures++; }

        using var context = MLContext.Create().ToContext();
        using var acc = which switch
        {
            "opencl" => context.Devices.First(d => d.AcceleratorType == AcceleratorType.OpenCL).CreateAccelerator(context),
            "cpu" => MLContext.CreateCpuAccelerator(context),
            _ => context.Devices.First(d => d.AcceleratorType == AcceleratorType.Cuda).CreateAccelerator(context),
        };
        Console.WriteLine($"accelerator: {acc.Name} ({acc.AcceleratorType}), model {model}");
        await using var residency = new ModelResidency(acc) { Log = Console.WriteLine };
        await using var registry = new ModelRegistry(new OllamaCacheModelProvider(new OllamaModelStore()), acc, 8192, residency);
        var router = NewRouter(registry);
        _ = await registry.Provider.ResolveAsync(model) ?? throw new FileNotFoundException($"{model} is not in the Ollama cache");
        var crypto = new DotNetCrypto();

        await UnitChecksAsync(crypto, router, Check);

        var messages = new object[] { new { role = "system", content = "Answer in one short sentence." }, new { role = "user", content = "Name three colors of the rainbow." } };
        var aiMessages = new[] { new AiChatMessage("system", "Answer in one short sentence."), new AiChatMessage("user", "Name three colors of the rainbow.") };
        var greedy = new AiGenerationOptions { Strategy = "greedy", Temperature = 0, MaxOutputTokens = 48 };

        // ---- (a) non-streamed: the direct router call's frame / text over Swarm
        using (var b = await BoundPair.ConnectAsync(crypto, router))
        {
            string body = Json(new { model, messages, temperature = 0, max_tokens = 32 });
            var d1 = await DirectAsync(router, "POST", "/v1/chat/completions", body);
            var h1 = await b.Client.SendAsync("POST", "/v1/chat/completions", body).WaitAsync(TimeSpan.FromMinutes(5));
            string md = (d1[0] with { Data = MaskCompletion(d1[0].Data) }).ToJson(), mh = (h1.Terminal with { Data = MaskCompletion(h1.Terminal.Data) }).ToJson();
            string content = h1.Body is { } hb ? JsonDocument.Parse(hb).RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString() ?? "" : "";
            Console.WriteLine($"  greedy completion over Swarm: \"{content}\"");
            Check(h1.Status == 200 && content.Length > 0 && md == mh,
                "(a) a greedy non-streamed /v1/chat/completions over Swarm is the direct router call's frame byte for byte (random id and created time masked)");
            Check(b.SentMatchesDelivered(h1) && b.BodyArrived(h1.RequestId, body),
                "(a) /v1/chat/completions: the frame the client reassembled is the bytes the server sent, and the server got the body the client sent");

            string apiBody = Json(new { model, messages, stream = false, options = new { temperature = 0, num_predict = 48 } });
            var d2 = await DirectAsync(router, "POST", "/api/chat", apiBody);
            var h2 = await b.Client.SendAsync("POST", "/api/chat", apiBody).WaitAsync(TimeSpan.FromMinutes(5));
            string dc = ApiChatContent(d2[0].Data), hc = ApiChatContent(h2.Body);
            Console.WriteLine($"  non-streamed /api/chat over Swarm: \"{hc}\"");
            Check(h2.Status == 200 && hc.Length > 0 && hc == dc && b.SentMatchesDelivered(h2),
                "(a) a greedy non-streamed /api/chat over Swarm gives the direct router call's text");
            Check(b.Server.ProtocolError == null && b.ClientSide.ProtocolError == null && !b.Pair.A.Closed.IsCompleted && !b.Pair.B.Closed.IsCompleted,
                "(a) no protocol error, both sessions still open");
        }

        // ---- (b) a streamed /api/chat over Swarm gives the direct call's text
        using (var b = await BoundPair.ConnectAsync(crypto, router))
        {
            var sb = new StringBuilder();
            AiChatUsage? usage = null;
            string done = await b.Client.ChatStreamAsync(model, aiMessages, greedy, d => sb.Append(d), onUsage: u => usage = u).WaitAsync(TimeSpan.FromMinutes(5));
            var sent = b.Requests.Last();
            string chatBody = Encoding.UTF8.GetString(sent.Body.Span);
            var direct = await DirectAsync(router, "POST", "/api/chat", chatBody);
            var (dText, dDone, dEval) = NdjsonText(direct);
            Console.WriteLine($"  streamed /api/chat over Swarm: \"{sb}\" ({usage?.GeneratedTokens} tokens, {done}; {b.Sent.Count(f => f.RequestId == sent.RequestId)} frames, "
                + $"control {b.Server.FramesSentControl}, bulk {b.Server.FramesSentBulk})");
            Check(dText.Length > 0 && sb.ToString() == dText && done == dDone && usage?.GeneratedTokens == dEval,
                "(b) a streamed /api/chat (NDJSON) through HiveAiClient.ChatStreamAsync over Swarm gives the direct call's text, done reason and token count");
            Check(b.SentEqualsReceived(sent.RequestId), "(b) every frame of the stream arrived as the bytes the server sent, each FrameSeq once");
        }

        // ---- (c) Cancel mid-stream trips Aborted; the stream ends early; the next request is served promptly
        var countMessages = new[] { new AiChatMessage("user", "Count from 1 to 300, separated by commas.") };
        var longOptions = new AiGenerationOptions { Strategy = "greedy", Temperature = 0, MaxOutputTokens = 160 };
        using (var b = await BoundPair.ConnectAsync(crypto, router))
        {
            AiChatUsage? full = null;
            string fullDone = await b.Client.ChatStreamAsync(model, countMessages, longOptions, _ => { }, onUsage: u => full = u).WaitAsync(TimeSpan.FromMinutes(5));
            Check(fullDone == "length" && full?.GeneratedTokens == 160, $"(c) red-check: without Cancel the request runs to num_predict ({fullDone}, {full?.GeneratedTokens} tokens)");

            using var cts = new CancellationTokenSource();
            int deltas = 0;
            var sinceCancel = new Stopwatch();
            AiChatUsage? cut = null;
            string cutDone = await b.Client.ChatStreamAsync(model, countMessages, longOptions,
                _ => { if (++deltas == 8) { sinceCancel.Start(); cts.Cancel(); } }, ct: cts.Token, onUsage: u => cut = u).WaitAsync(TimeSpan.FromMinutes(5));
            sinceCancel.Stop();
            bool sawServed = await WaitUntilAsync(() => b.Served.Count == 2, TimeSpan.FromSeconds(30));
            var rec = b.Served.LastOrDefault();
            Console.WriteLine($"  cancelled after 8 deltas: {cut?.GeneratedTokens} tokens, {cutDone}, ended {sinceCancel.Elapsed.TotalMilliseconds:F0} ms after Cancel, server: {rec}");
            Check(cutDone == "stop" && cut is { GeneratedTokens: >= 8 and < 160 } && sawServed && rec is { Cancelled: true, SendFailure: null } && sinceCancel.Elapsed < TimeSpan.FromSeconds(10),
                $"(c) Cancel over Swarm mid-stream trips the server's Aborted and the stream ends early with done_reason stop ({cut?.GeneratedTokens} of 160 tokens, {sinceCancel.Elapsed.TotalMilliseconds:F0} ms)");
            bool idle = await WaitUntilAsync(() => registry.GetState().Active == 0, TimeSpan.FromSeconds(10));
            var nextClock = Stopwatch.StartNew();
            var next = await b.Client.SendAsync("POST", "/api/chat", Json(new { model, messages, stream = false, options = new { temperature = 0, num_predict = 8 } })).WaitAsync(TimeSpan.FromMinutes(2));
            nextClock.Stop();
            Check(idle && next.Status == 200 && nextClock.Elapsed < TimeSpan.FromSeconds(30),
                $"(c) after the Cancel the decode gate is free and the next request is served promptly (status {next.Status}, {nextClock.Elapsed.TotalMilliseconds:F0} ms)");
        }

        // ---- (d) the client closes its own session mid-stream: the call fails at once with Swarm's close reason (Local)
        using (var b = await BoundPair.ConnectAsync(crypto, router))
        {
            Exception? closed = null;
            int deltas = 0;
            try
            {
                await b.Client.ChatStreamAsync(model, countMessages, longOptions,
                    delta => { if (++deltas == 8) _ = Task.Run(() => b.Pair.B.Close()); }).WaitAsync(TimeSpan.FromSeconds(30));
            }
            catch (Exception ex) { closed = ex; }
            Console.WriteLine($"  client closed mid-stream: {closed?.GetType().Name}: {closed?.Message}");
            Check(closed is HiveChannelClosedException && closed.Message.Contains("Swarm session closed: Local") && closed.Message.Contains("/api/chat"),
                "(d) the client closing its session mid-stream fails the call with HiveChannelClosedException carrying Swarm's close reason (Local)");
            Exception? after = null;
            int requestsBefore = b.Requests.Count;
            try { await b.Client.SendAsync("GET", "/v1/models").WaitAsync(TimeSpan.FromSeconds(10)); } catch (Exception ex) { after = ex; }
            Check(after is HiveChannelClosedException && b.Requests.Count == requestsBefore,
                $"(d) a call on the closed session fails with HiveChannelClosedException and sends nothing ({after?.GetType().Name})");
            // The server's session does not see this close on desktop RTC (see (e)), so its request runs out; let it before the next check.
            await WaitUntilAsync(() => registry.GetState().Active == 0 && !b.Served.IsEmpty, TimeSpan.FromSeconds(60));
        }

        // ---- (e) the server closes its session mid-stream: its request stops, and the client's call fails with the client session's close reason
        // 🔴 The client half FAILS on desktop SpawnDev.RTC 2.5.0-local.1: a close never reaches the far SwarmSession (SIPSorcery's
        // RTCDataChannel.close() sends no SCTP stream reset, and a failed / closed peer connection never closes its data channels; measured
        // 2026-11-29, see hive-swarm-unit's server-host check). The fix belongs in SpawnDev.RTC / SpawnDev.Swarm.
        using (var b = await BoundPair.ConnectAsync(crypto, router))
        {
            Exception? closed = null;
            int deltas = 0;
            try
            {
                await b.Client.ChatStreamAsync(model, countMessages, longOptions,
                    delta => { if (++deltas == 8) _ = Task.Run(() => b.Pair.A.Close()); }).WaitAsync(TimeSpan.FromSeconds(30));
            }
            catch (Exception ex) { closed = ex; }
            bool sawServed = await WaitUntilAsync(() => !b.Served.IsEmpty, TimeSpan.FromSeconds(30));
            var rec = b.Served.FirstOrDefault();
            Console.WriteLine($"  server closed mid-stream: server {rec}; client {closed?.GetType().Name}: {closed?.Message}");
            Check(sawServed && rec is { ChannelClosed: true } && rec.FramesSent < 160, $"(e) the server's request saw its session close (Aborted) and stopped ({rec?.FramesSent} frames sent)");
            Check(await WaitUntilAsync(() => registry.GetState().Active == 0, TimeSpan.FromSeconds(10)), "(e) after the close the decode gate is free");
            bool clientClosed = await WaitUntilAsync(() => b.Pair.B.Closed.IsCompleted, TimeSpan.FromSeconds(10));
            string reason = clientClosed ? $"Swarm session closed: {b.Pair.B.Closed.Result}" : "(client session still open)";
            Check(clientClosed && closed is HiveChannelClosedException && closed.Message.Contains(reason) && closed.Message.Contains("/api/chat"),
                $"(e) the server closing its session mid-stream fails the client's call with HiveChannelClosedException carrying the client session's close reason ({reason})");
        }

        Console.WriteLine($"RESULTS: Failed: {failures}");
        return failures;
    }

    /// <summary>`hive-swarm-unit`: the model-free checks alone (CPU accelerator, nothing loads, no GPU).</summary>
    public static async Task<int> RunUnitAsync(string[] args)
    {
        int failures = 0;
        void Check(bool ok, string what) { Console.WriteLine($"TEST: {what.Replace('|', '/')}|{(ok ? "PASS" : "FAIL")}"); if (!ok) failures++; }
        using var context = MLContext.Create().ToContext();
        using var acc = MLContext.CreateCpuAccelerator(context);
        await using var residency = new ModelResidency(acc);
        await using var registry = new ModelRegistry(new OllamaCacheModelProvider(new OllamaModelStore()), acc, 2048, residency);
        var router = NewRouter(registry);
        await UnitChecksAsync(new DotNetCrypto(), router, Check);
        Check(registry.GetState().Resident.Count == 0, "unit: nothing was loaded");
        Console.WriteLine($"RESULTS: Failed: {failures}");
        return failures;
    }

    private static AiApiRouter NewRouter(ModelRegistry registry)
    {
        // The artifact store gives a model-free route with a large JSON response: GET /ai/artifacts/{id} answers { id, mime, label, b64 }.
        var tools = new AiToolRegistry();
        tools.StoreArtifact(new AiToolArtifact(BigArtifactId, "application/octet-stream", RandomBytes(300_000, 42), "300 KB"));
        tools.StoreArtifact(new AiToolArtifact(SmallArtifactId, "application/octet-stream", RandomBytes(1_000, 43), "1 KB"));
        return new AiApiRouter(new AiChatEngine(registry)) { Tools = tools };
    }

    private static async Task UnitChecksAsync(IPortableCrypto crypto, AiApiRouter router, Action<bool, string> Check)
    {
        WireChecks(Check);
        await ReservedRangeChecksAsync(crypto, router, Check);

        // ---- the served pair: routes over Swarm against the direct router call
        using (var b = await BoundPair.ConnectAsync(crypto, router))
        {
            foreach (var path in new[] { "/v1/models", "/api/version" })
            {
                var direct = await DirectAsync(router, "GET", path, null);
                var hive = await b.Client.SendAsync("GET", path).WaitAsync(TimeSpan.FromSeconds(30));
                Check(direct.Count == 2 && direct[1].T == "end" && hive.Status == 200 && hive.Frames.Count == 1 && direct[0].ToJson() == hive.Terminal.ToJson()
                    && b.SentMatchesDelivered(hive) && b.SentEqualsReceived(hive.RequestId),
                    $"unit: GET {path} over Swarm is the direct call's json frame byte for byte, as the server sent it ({hive.Terminal.ToJson().Length} chars)");
            }

            // A ~400 KB JSON frame: over BulkThresholdBytes (Bulk) and over Swarm's MaxFragmentBytes (fragmented, reassembled by Swarm).
            var art = router.Tools!.GetArtifact(BigArtifactId)!;
            long bulkBefore = b.Server.FramesSentBulk;
            var dBig = await DirectAsync(router, "GET", "/ai/artifacts/" + BigArtifactId, null);
            var hBig = await b.Client.SendAsync("GET", "/ai/artifacts/" + BigArtifactId).WaitAsync(TimeSpan.FromSeconds(60));
            b.WaitForSent(hBig.RequestId, 1);
            var bigSent = b.Sent.SingleOrDefault(f => f.RequestId == hBig.RequestId);
            byte[] got = hBig.Body is { } bb ? Convert.FromBase64String(JsonDocument.Parse(bb).RootElement.GetProperty("b64").GetString() ?? "") : Array.Empty<byte>();
            Console.WriteLine($"  big artifact: frame {bigSent.Frame.Length:N0} bytes, payload {bigSent.PayloadBytes:N0} on {bigSent.Channel}, received {got.Length:N0} artifact bytes");
            Check(hBig.Status == 200 && got.AsSpan().SequenceEqual(art.Data) && hBig.Terminal.ToJson() == dBig[0].ToJson()
                && bigSent.Channel == SwarmChannelKind.Bulk && bigSent.PayloadBytes > SwarmSession.MaxFragmentBytes && b.Server.FramesSentBulk == bulkBefore + 1
                && b.SentEqualsReceived(hBig.RequestId),
                $"unit: a {bigSent.Frame.Length:N0}-byte JSON frame (300 KB artifact) goes on Bulk, is fragmented by Swarm (over {SwarmSession.MaxFragmentBytes:N0}) and arrives intact");
            var hSmall = await b.Client.SendAsync("GET", "/ai/artifacts/" + SmallArtifactId).WaitAsync(TimeSpan.FromSeconds(30));
            b.WaitForSent(hSmall.RequestId, 1);
            var smallSent = b.Sent.SingleOrDefault(f => f.RequestId == hSmall.RequestId);
            Check(hSmall.Status == 200 && smallSent.Channel == SwarmChannelKind.Control && smallSent.PayloadBytes <= HiveSwarmWire.BulkThresholdBytes,
                $"unit: red-check of the channel rule: the same route with a 1 KB artifact goes on Control ({smallSent.PayloadBytes:N0}-byte payload on {smallSent.Channel})");

            // A 200 KB request body: Control, fragmented by Swarm; the server gets the bytes the client sent.
            string bigBody = Json(new { pad = new string('x', 200_000), tail = "end" });
            var dNo = await DirectAsync(router, "POST", "/no/such/route", bigBody);
            var hNo = await b.Client.SendAsync("POST", "/no/such/route", bigBody).WaitAsync(TimeSpan.FromSeconds(60));
            Check(hNo.Status == 404 && hNo.Terminal.ToJson() == dNo[0].ToJson() && b.BodyArrived(hNo.RequestId, bigBody),
                $"unit: a {bigBody.Length:N0}-byte request body crosses on Control (fragmented) intact; the unknown route is the direct call's 404 frame");
            // What a peer may not ask, although this router would answer it: the same request made directly is served.
            router.AllowHiveDirectives = router.AllowModelChanges = true;
            var refusedPaths = new List<string>();
            foreach (var (method, path) in new[] { ("GET", "/ai/hive/state"), ("GET", "/ai/hive/state?cached=0"), ("get", "/ai/hive/state/"), ("POST", "/ai/hive/resume"), ("DELETE", "/api/delete"), ("POST", "/api/pull"), ("POST", "/api/warm") })
            {
                var straight = await DirectAsync(router, method, path, method == "GET" ? null : "{}");
                var asked = await b.Client.SendAsync(method, path, method.ToUpperInvariant() == "GET" ? null : "{}").WaitAsync(TimeSpan.FromSeconds(30));
                if (asked.Status == 404 && asked.Terminal.Data!.Contains("unknown route") && straight[0].Data?.Contains("unknown route") != true) refusedPaths.Add(path);
            }
            router.AllowHiveDirectives = router.AllowModelChanges = false;
            // Every path that was asked for and refused, the one that nobody has included. Served comes after the answer is on its way.
            string[] mustBeRefused = ["/ai/hive/resume", "/ai/hive/state", "/ai/hive/state/", "/ai/hive/state?cached=0", "/api/delete", "/api/pull", "/api/warm", "/no/such/route"];
            string[] Told() => [.. b.Served.Where(s => s.Refused).Select(s => s.Path).Order(StringComparer.Ordinal)];
            await WaitUntilAsync(() => Told().Length >= mustBeRefused.Length, TimeSpan.FromSeconds(10));
            Check(Told().SequenceEqual(mustBeRefused) && b.Served.Any(s => !s.Refused), $"unit: the host is told which requests were refused ({string.Join(" ", Told())}; {b.Served.Count} served)");
            Check(refusedPaths.Count == 7, $"unit: a peer cannot steer this server or change its models: unknown routes to it, answered when asked directly ({string.Join(" ", refusedPaths)})");
            Check(b.Server.ProtocolError == null && b.ClientSide.ProtocolError == null && !b.Pair.A.Closed.IsCompleted && !b.Pair.B.Closed.IsCompleted
                && b.Client.InFlight == 0 && b.Server.Host!.InFlight == 0,
                "unit: no protocol error, both sessions open, nothing in flight");

            // The client closes its session: the server's session must close (the transport's job), and the binding then closes the host.
            // 🔴 FAILS on desktop SpawnDev.RTC 2.5.0-local.1 (measured 2026-11-29): SIPSorcery's RTCDataChannel.close() is local only (no SCTP
            // stream reset, RFC 8831 6.7), and a peer connection that goes failed / closed never closes its data channels, so the far
            // SwarmSession never closes (45 s watched after a session close, a pc.Close and a pc.Dispose: B's pc went disconnected at 8.7 s and
            // failed at 17.7 s, its session stayed open and its SendAsync still succeeded). The fix belongs in SpawnDev.RTC / SpawnDev.Swarm.
            b.Pair.B.Close();
            bool hostClosed = await WaitUntilAsync(() => b.Server.Host!.IsClosed, TimeSpan.FromSeconds(10));
            Check(hostClosed && b.Server.CloseReason != null,
                $"unit: the client closing its session closes the server's session and host within 10 s ({b.Server.CloseReason ?? "server session still open"})");
        }

        // ---- the server closing its own session closes its host (the binding's own path)
        using (var b = await BoundPair.ConnectAsync(crypto, router))
        {
            bool openBefore = !b.Server.Host!.IsClosed;
            b.Pair.A.Close();
            bool hostClosed = await WaitUntilAsync(() => b.Server.Host!.IsClosed, TimeSpan.FromSeconds(10));
            Exception? refused = null;
            try { await b.Server.Host!.ServeAsync(new HiveAiRequest(Guid.NewGuid(), "GET", "/v1/models", default)); } catch (Exception ex) { refused = ex; }
            Check(openBefore && hostClosed && b.Server.CloseReason == "Swarm session closed: Local" && refused is InvalidOperationException,
                $"unit: the server closing its own session closes its host, which refuses new requests ({b.Server.CloseReason})");
        }

        // ---- a raw peer (A answers by hand through a real HiveAiServerTransport): reordering across Control / Bulk, Cancel, close
        using (var r = await RawPair.ConnectAsync(crypto))
        {
            string expected = string.Join(",", Enumerable.Range(0, 60));
            foreach (bool reorder in new[] { true, false })
            {
                r.Client.Reorder = reorder;
                var words = new List<string>();
                int before = r.OutOfOrder;
                var call = r.Client.SendAsync("POST", "/synthetic", "{}", f => { if (f.T == "event") words.Add(Word(f)); });
                var req = await r.NextRequestAsync();
                // Every third event carries 200 KB (Bulk, 4 Swarm fragments); the rest are a few bytes (Control), so small frames MAY overtake big
                // ones on the wire. That alone is timing: a run where nothing overtook proved nothing (a flake on a loaded machine, 2026-11-29). So
                // the sender also swaps each pair of consecutive frames (seq n+1 goes out before seq n): the receiver sees out-of-order frames on
                // every run, the reorder buffer must put them back, and with reordering off the delivery is wrong every time.
                (uint Seq, ReadOnlyMemory<byte> Frame)? held = null;
                async Task SendSwapped(uint seq, ReadOnlyMemory<byte> frame, CancellationToken ct)
                {
                    if (held is not { } h) { held = (seq, frame.ToArray()); return; }
                    held = null;
                    await HiveSwarmWire.SendFrameAsync(r.Pair.A, req.RequestId, seq, frame, ct);
                    await HiveSwarmWire.SendFrameAsync(r.Pair.A, req.RequestId, h.Seq, h.Frame, ct);
                }
                var t = new HiveAiServerTransport(req.RequestId, SendSwapped, CancellationToken.None);
                await t.StartEventStreamAsync(AiEventStreamKind.Ndjson);
                for (int i = 0; i < 60; i++)
                    await t.WriteEventAsync(null, new { w = i.ToString(CultureInfo.InvariantCulture), pad = i % 3 == 0 ? new string('p', 200_000) : "" });
                await t.EndAsync();
                if (held is { } last) { held = null; await HiveSwarmWire.SendFrameAsync(r.Pair.A, req.RequestId, last.Seq, last.Frame, CancellationToken.None); }
                HiveAiResponse? resp = null;
                Exception? e = null;
                try { resp = await call.WaitAsync(TimeSpan.FromSeconds(60)); } catch (Exception ex) { e = ex; }
                string gotWords = string.Join(",", words);
                int ooo = r.OutOfOrder - before;
                if (reorder)
                    Check(resp != null && gotWords == expected && ooo > 0,
                        $"unit: 62 frames split across Control and Bulk arrive {ooo} out of order and are reassembled in FrameSeq order{(e == null ? "" : " " + e.Message)}");
                else
                    Check(ooo > 0 && (resp == null || gotWords != expected),
                        $"unit: red-check: with reordering off the same delivery is wrong ({words.Count} events, {ooo} out of order{(e == null ? "" : ", " + e.GetType().Name)})");
                // A red-check call may have failed (and Cancelled) or ended early: let the peer's Cancel land before the next request.
                await Task.Delay(200);
            }
            r.Client.Reorder = true;

            // Cancel crosses to the peer; the peer ends the request and the call completes, Cancelled.
            {
                using var cts = new CancellationTokenSource();
                var call = r.Client.SendAsync("POST", "/x", "{}", cts.Token);
                var req = await r.NextRequestAsync();
                cts.Cancel();
                bool cancelled = await WaitUntilAsync(() => r.Cancels.Contains(req.RequestId), TimeSpan.FromSeconds(10));
                var t = new HiveAiServerTransport(req.RequestId, (seq, frame, ct) => HiveSwarmWire.SendFrameAsync(r.Pair.A, req.RequestId, seq, frame, ct), CancellationToken.None);
                await t.StartEventStreamAsync(AiEventStreamKind.Ndjson);
                await t.EndAsync();
                HiveAiResponse? resp = null;
                try { resp = await call.WaitAsync(TimeSpan.FromSeconds(10)); } catch { }
                Check(cancelled && resp is { Cancelled: true, Terminal.T: "end" }, "unit: cancelling a call sends Cancel { RequestId } over Swarm; the peer ends it and the call completes, Cancelled");
            }

            // A request with pictures: large, so on Bulk. Its cancel goes there as well, since on Control it can arrive before the request it is meant for.
            {
                long small = r.ClientSide.RequestsSentBulk;
                using var cts = new CancellationTokenSource();
                string body = "{\"images\":[\"" + Convert.ToBase64String(RandomBytes(3 << 20, 5)) + "\"]}";
                var call = r.Client.SendAsync("POST", "/x", body, cts.Token);
                var req = await r.NextRequestAsync();
                Check(small == 0 && r.ClientSide.RequestsSentBulk == 1 && req.Body.Span.SequenceEqual(Encoding.UTF8.GetBytes(body)), $"unit: a request of {body.Length:N0} bytes goes over Bulk and arrives whole; those before went over Control");
                cts.Cancel();
                bool both = await WaitUntilAsync(() => r.Cancels.Count(id => id == req.RequestId) == 2, TimeSpan.FromSeconds(10));
                await new HiveAiServerTransport(req.RequestId, (seq, frame, ct) => HiveSwarmWire.SendFrameAsync(r.Pair.A, req.RequestId, seq, frame, ct), CancellationToken.None).EndAsync();
                try { await call.WaitAsync(TimeSpan.FromSeconds(10)); } catch { }
                Check(both, $"unit: its cancel goes over both channels ({r.Cancels.Count(id => id == req.RequestId)} arrived)");

                // One that no message can hold: refused here with a reason. The peer would close the session, and all other calls with it.
                Exception? refused = null;
                int had = r.RequestCount;
                try { await r.Client.SendUtf8Async("POST", "/x", new byte[r.Pair.B.MaxMessageBytes + 1]).WaitAsync(TimeSpan.FromSeconds(30)); } catch (Exception ex) { refused = ex; }
                var next = r.Client.SendAsync("POST", "/after", "{}");
                var after = await r.NextRequestAsync();
                await new HiveAiServerTransport(after.RequestId, (seq, frame, ct) => HiveSwarmWire.SendFrameAsync(r.Pair.A, after.RequestId, seq, frame, ct), CancellationToken.None).EndAsync();
                try { await next.WaitAsync(TimeSpan.FromSeconds(10)); } catch { }
                Check(refused is NotSupportedException && refused.Message.Contains("smaller") && after.Path == "/after" && r.RequestCount == had + 1 && !r.Pair.A.Closed.IsCompleted && !r.Pair.B.Closed.IsCompleted,
                    $"unit: a request larger than a message is refused before it is sent, and the session goes on: {refused?.GetType().Name}: {refused?.Message}");
            }

            // The client closes its own session under an in-flight call (the binding's own path).
            await CloseUnderCallChecksAsync(r, closeServer: false, Check);
        }

        // The peer (server) closes its session under an in-flight call: the client's session must close and fail the call.
        // 🔴 FAILS on desktop SpawnDev.RTC 2.5.0-local.1: the close never reaches the client's session (see the server-host check above).
        using (var r = await RawPair.ConnectAsync(crypto))
            await CloseUnderCallChecksAsync(r, closeServer: true, Check);
    }

    /// <summary>An unanswered call is in flight; one side closes its session; the call fails with HiveChannelClosedException carrying the client session's close reason.</summary>
    private static async Task CloseUnderCallChecksAsync(RawPair r, bool closeServer, Action<bool, string> Check)
    {
        string who = closeServer ? "the server (peer)" : "the client";
        var call = r.Client.SendAsync("POST", "/never-answered", "{}");
        _ = await r.NextRequestAsync();
        await Task.Delay(1000);
        bool pendingWhileOpen = !call.IsCompleted;
        (closeServer ? r.Pair.A : r.Pair.B).Close();
        bool clientClosed = await WaitUntilAsync(() => r.Pair.B.Closed.IsCompleted, TimeSpan.FromSeconds(10));
        Exception? closed = null;
        try { await call.WaitAsync(TimeSpan.FromSeconds(10)); } catch (Exception ex) { closed = ex; }
        string reason = clientClosed ? $"Swarm session closed: {r.Pair.B.Closed.Result}" : "(client session still open after 10 s)";
        Console.WriteLine($"  {who} closed: {closed?.GetType().Name}: {closed?.Message}");
        Check(pendingWhileOpen, $"unit: red-check: an unanswered call stays in flight while the session is open ({who} closes next)");
        Check(clientClosed && closed is HiveChannelClosedException && closed.Message.Contains(reason) && closed.Message.Contains("/never-answered"),
            $"unit: {who} closing its session fails the client's in-flight call with HiveChannelClosedException carrying the close reason ({reason})");
        if (!clientClosed) return;   // the client's session is still open: a further call would only wait for a peer that is gone
        Exception? after = null;
        int requestsBefore = r.RequestCount;
        try { await r.Client.SendAsync("GET", "/v1/models").WaitAsync(TimeSpan.FromSeconds(10)); } catch (Exception ex) { after = ex; }
        Check(after is HiveChannelClosedException && after.Message.Contains(reason) && r.RequestCount == requestsBefore,
            $"unit: after {who} closed, a call fails with HiveChannelClosedException and sends nothing ({after?.GetType().Name})");
    }

    /// <summary>The payload layouts against Swarm's own canonical writer and reader.</summary>
    private static void WireChecks(Action<bool, string> Check)
    {
        var id = Guid.NewGuid();
        var idBytes = new byte[16];
        HiveAiWire.WriteRequestId(id, idBytes);
        var body = Encoding.UTF8.GetBytes("{\"model\":\"m\",\"x\":\"ü中\"}");
        var req = new HiveAiRequest(id, "POST", "/ai/artifacts/ü中", body);
        var mine = HiveSwarmWire.EncodeRequest(req);
        var canon = new CanonicalWriter().Bytes(idBytes).String(req.Method).String(req.Path).Bytes(body).Extensions(null).ToArray();
        Check(mine.AsSpan().SequenceEqual(canon), $"unit: a Request payload is CanonicalWriter's Bytes(id) String(method) String(path) Bytes(body) Extensions(empty) byte for byte ({mine.Length} bytes)");
        var back = HiveSwarmWire.DecodeRequest(canon);
        var cr = new CanonicalReader(mine);
        bool readerAgrees = cr.Bytes().AsSpan().SequenceEqual(idBytes) && cr.String() == req.Method && cr.String() == req.Path && cr.Bytes().AsSpan().SequenceEqual(body)
            && cr.Extensions().Count == 0;
        cr.End();
        Check(back.RequestId == id && back.Method == req.Method && back.Path == req.Path && back.Body.Span.SequenceEqual(body) && readerAgrees,
            "unit: a Request decodes from CanonicalWriter's bytes, and CanonicalReader reads ours");

        var frame = new AiWireFrame { T = "event", Data = "{\"w\":\"1\"}" }.ToUtf8();
        var fMine = HiveSwarmWire.EncodeFrame(id, 7, frame);
        var fCanon = new CanonicalWriter().Bytes(idBytes).U32(7).Bytes(frame).Extensions(null).ToArray();
        var (fid, fseq, fbytes) = HiveSwarmWire.DecodeFrame(fCanon);
        var fr = new CanonicalReader(fMine);
        bool fReaderAgrees = fr.Bytes().AsSpan().SequenceEqual(idBytes) && fr.U32() == 7 && fr.Bytes().AsSpan().SequenceEqual(frame) && fr.Extensions().Count == 0;
        fr.End();
        Check(fMine.AsSpan().SequenceEqual(fCanon) && fid == id && fseq == 7 && fbytes.Span.SequenceEqual(frame) && fReaderAgrees,
            "unit: a Frame payload is CanonicalWriter's Bytes(id) U32(seq) Bytes(frame) Extensions(empty) byte for byte, decodes back, and CanonicalReader reads ours");
        var cMine = HiveSwarmWire.EncodeCancel(id);
        var ccr = new CanonicalReader(cMine);
        bool cReaderAgrees = ccr.Bytes().AsSpan().SequenceEqual(idBytes) && ccr.Extensions().Count == 0;
        ccr.End();
        Check(cMine.AsSpan().SequenceEqual(new CanonicalWriter().Bytes(idBytes).Extensions(null).ToArray()) && HiveSwarmWire.DecodeCancel(cMine) == id && cReaderAgrees,
            "unit: a Cancel payload is CanonicalWriter's Bytes(id) Extensions(empty) byte for byte, decodes back, and CanonicalReader reads ours");

        // Malformed payloads: ours and Swarm's reader both refuse them.
        var bad = new (string What, byte[] Bytes)[]
        {
            ("its last byte cut", mine[..^1]),
            ("a trailing byte", mine.Append((byte)0).ToArray()),
            ("a 15-byte id", new CanonicalWriter().Bytes(idBytes[..15]).String("GET").String("/").Bytes(Array.Empty<byte>()).Extensions(null).ToArray()),
            ("invalid UTF-8 in the path", new CanonicalWriter().Bytes(idBytes).String("GET").Bytes(new byte[] { 0x2f, 0xff }).Bytes(Array.Empty<byte>()).Extensions(null).ToArray()),
        };
        foreach (var (what, bytes) in bad)
        {
            bool oursRefuses = false, swarmRefuses = false;
            try { HiveSwarmWire.DecodeRequest(bytes); } catch (HiveWireFormatException) { oursRefuses = true; }
            try
            {
                var rr = new CanonicalReader(bytes);
                var rid = rr.Bytes(); rr.String(); rr.String(); rr.Bytes(); rr.Extensions(); rr.End();
                if (rid.Length != 16) swarmRefuses = true;   // Swarm checks a 16-byte id itself, as its envelope's MsgId
            }
            catch (CanonicalFormatException) { swarmRefuses = true; }
            Check(oursRefuses && swarmRefuses, $"unit: a Request with {what} is refused (ours and CanonicalReader)");
        }

        ExtensionChecks(Check, id, idBytes, req, body, frame);
        Check(HiveSwarmWire.ChannelFor(HiveSwarmWire.BulkThresholdBytes) == SwarmChannelKind.Control && HiveSwarmWire.ChannelFor(HiveSwarmWire.BulkThresholdBytes + 1) == SwarmChannelKind.Bulk,
            $"unit: a Frame payload of {HiveSwarmWire.BulkThresholdBytes} bytes goes on Control, one byte more on Bulk");
    }

    /// <summary>
    /// Forward compatibility of the payloads (Swarm 0.2.5's extension list, the last field of every hive message): (a) unknown tags are skipped and
    /// the message decodes to the same values, its Body / Frame still a slice of the received payload; ours encodes a non-empty list as
    /// CanonicalWriter.Extensions does; (b) a malformed list is refused, by ours (HiveWireFormatException) and by CanonicalReader alike.
    /// </summary>
    private static void ExtensionChecks(Action<bool, string> Check, Guid id, byte[] idBytes, HiveAiRequest req, byte[] body, byte[] frame)
    {
        // Tags this version does not know (it knows none yet), one of them past 0x8000 so the u16 is read unsigned.
        var unknown = new CanonicalExtension[] { new(7, Encoding.UTF8.GetBytes("a field from the future")), new(0x9001, new byte[] { 0, 1, 2, 255 }) };
        var full = Enumerable.Range(1, HiveSwarmWire.MaxExtensionCount)
            .Select(i => new CanonicalExtension((ushort)(i * 3), new byte[i == 1 ? HiveSwarmWire.MaxExtensionBytes - (HiveSwarmWire.MaxExtensionCount - 1) : 1])).ToArray();

        foreach (var (what, ext) in new[] { ($"2 unknown tags (7, 0x9001)", unknown), ($"{full.Length} unknown tags with {HiveSwarmWire.MaxExtensionBytes} value bytes (the limits exactly)", full) })
        {
            var rq = new CanonicalWriter().Bytes(idBytes).String(req.Method).String(req.Path).Bytes(body).Extensions(ext).ToArray();
            var fr = new CanonicalWriter().Bytes(idBytes).U32(9).Bytes(frame).Extensions(ext).ToArray();
            var cn = new CanonicalWriter().Bytes(idBytes).Extensions(ext).ToArray();
            bool same = false, slices = false, oursEncodes = false;
            string? error = null;
            try
            {
                var r = HiveSwarmWire.DecodeRequest(rq);
                var (fid, fseq, fbytes) = HiveSwarmWire.DecodeFrame(fr);
                var cid = HiveSwarmWire.DecodeCancel(cn);
                same = r.RequestId == id && r.Method == req.Method && r.Path == req.Path && r.Body.Span.SequenceEqual(body)
                    && fid == id && fseq == 9 && fbytes.Span.SequenceEqual(frame) && cid == id;
                // Zero-copy: the Body and the Frame are slices of the received payload, not copies.
                slices = System.Runtime.InteropServices.MemoryMarshal.TryGetArray(r.Body, out var rb) && ReferenceEquals(rb.Array, rq)
                    && System.Runtime.InteropServices.MemoryMarshal.TryGetArray(fbytes, out var fb) && ReferenceEquals(fb.Array, fr);
            }
            catch (Exception ex) { error = $"{ex.GetType().Name}: {ex.Message}"; }
            oursEncodes = HiveSwarmWire.EncodeRequest(req, ext).AsSpan().SequenceEqual(rq) && HiveSwarmWire.EncodeFrame(id, 9, frame, ext).AsSpan().SequenceEqual(fr)
                && HiveSwarmWire.EncodeCancel(id, ext).AsSpan().SequenceEqual(cn);
            Check(same && slices, $"unit: (a) a Request, a Frame and a Cancel carrying {what} decode to the same values, Body and Frame still slices of the payload{(error == null ? "" : " " + error)}");
            Check(oursEncodes, $"unit: (a) ours encodes {what} as CanonicalWriter.Extensions does, byte for byte, in all three messages");
        }

        // Ours refuses to ENCODE what CanonicalWriter refuses (descending tags, over the limits), with its ArgumentException.
        var unordered = new CanonicalExtension[] { new(5, new byte[1]), new(3, new byte[1]) };
        var tooMany = Enumerable.Range(1, HiveSwarmWire.MaxExtensionCount + 1).Select(i => new CanonicalExtension((ushort)i, new byte[1])).ToArray();
        var tooBig = new CanonicalExtension[] { new(1, new byte[HiveSwarmWire.MaxExtensionBytes + 1]) };
        foreach (var (what, ext) in new[] { ("descending tags", unordered), ($"{tooMany.Length} entries", tooMany), ($"{HiveSwarmWire.MaxExtensionBytes + 1} value bytes", tooBig) })
        {
            bool oursRefuses = false, swarmRefuses = false;
            try { HiveSwarmWire.EncodeFrame(id, 1, frame, ext); } catch (ArgumentException) { oursRefuses = true; }
            try { new CanonicalWriter().Extensions(ext); } catch (ArgumentException) { swarmRefuses = true; }
            Check(oursRefuses && swarmRefuses, $"unit: (b) an extension list with {what} is refused at encoding (ours and CanonicalWriter)");
        }

        // (b) Malformed extension lists after valid fields: every message refuses them (HiveWireFormatException), and so does CanonicalReader.
        var messages = new (string Name, byte[] Prefix, Action<byte[]> Ours, Action<CanonicalReader> Fields)[]
        {
            ("Request", new CanonicalWriter().Bytes(idBytes).String(req.Method).String(req.Path).Bytes(body).ToArray(),
                b => HiveSwarmWire.DecodeRequest(b), r => { r.Bytes(); r.String(); r.String(); r.Bytes(); }),
            ("Frame", new CanonicalWriter().Bytes(idBytes).U32(9).Bytes(frame).ToArray(), b => HiveSwarmWire.DecodeFrame(b), r => { r.Bytes(); r.U32(); r.Bytes(); }),
            ("Cancel", new CanonicalWriter().Bytes(idBytes).ToArray(), b => HiveSwarmWire.DecodeCancel(b), r => r.Bytes()),
        };
        var tails = new (string What, byte[] Tail)[]
        {
            ("no extension list (the pre-0.2.5 layout)", Array.Empty<byte>()),
            ("descending tags", new CanonicalWriter().U32(2).U16(5).Bytes(new byte[1]).U16(3).Bytes(new byte[1]).ToArray()),
            ("a repeated tag", new CanonicalWriter().U32(2).U16(5).Bytes(new byte[1]).U16(5).Bytes(new byte[1]).ToArray()),
            ($"{tooMany.Length} entries (over {HiveSwarmWire.MaxExtensionCount})", new CanonicalWriter().Extensions(tooMany, maxCount: tooMany.Length).ToArray()),
            ($"{HiveSwarmWire.MaxExtensionBytes + 1} value bytes (over {HiveSwarmWire.MaxExtensionBytes})", new CanonicalWriter().Extensions(tooBig, maxBytes: HiveSwarmWire.MaxExtensionBytes + 1).ToArray()),
            ("a count with no entries after it", new CanonicalWriter().U32(1).ToArray()),
            ("a value length past the end", new CanonicalWriter().U32(1).U16(1).U32(100).U8(1).U8(2).U8(3).ToArray()),
            ("a cut count", new byte[] { 0, 0 }),
            ("a byte after the list", new CanonicalWriter().Extensions(null).U8(0).ToArray()),
        };
        foreach (var (name, prefix, ours, fields) in messages)
        {
            var refused = new List<string>();
            var missed = new List<string>();
            foreach (var (what, tail) in tails)
            {
                var bytes = prefix.Concat(tail).ToArray();
                bool oursRefuses = false, swarmRefuses = false;
                try { ours(bytes); } catch (HiveWireFormatException) { oursRefuses = true; }
                try { var r = new CanonicalReader(bytes); fields(r); r.Extensions(); r.End(); } catch (CanonicalFormatException) { swarmRefuses = true; }
                (oursRefuses && swarmRefuses ? refused : missed).Add($"{what}{(oursRefuses ? "" : " [ours accepted]")}{(swarmRefuses ? "" : " [CanonicalReader accepted]")}");
            }
            Check(missed.Count == 0, $"unit: (b) a {name} whose extension list is malformed is refused, ours (HiveWireFormatException) and CanonicalReader: {refused.Count}/{tails.Length}"
                + (missed.Count == 0 ? "" : " MISSED: " + string.Join("; ", missed)));
        }
    }

    /// <summary>
    /// Forward compatibility of the session (Swarm 0.2.5's ReserveRange, which every HiveSwarmBinding calls): (c) a message type inside 0x100-0x1FF
    /// with no handler is dropped and counted on both a serving and a calling binding, and the session stays up and serves; (d) a type outside the
    /// range still closes the session (UnknownType); a binding on a started session is refused with a clear error.
    /// </summary>
    private static async Task ReservedRangeChecksAsync(IPortableCrypto crypto, AiApiRouter router, Action<bool, string> Check)
    {
        using (var b = await BoundPair.ConnectAsync(crypto, router))
        {
            await b.Pair.B.SendAsync(0x1F7, new byte[] { 1, 2, 3 }, SwarmChannelKind.Control);
            await b.Pair.B.SendAsync(HiveSwarmWire.LastReservedType, new byte[] { 4 }, SwarmChannelKind.Bulk);
            await b.Pair.A.SendAsync(0x1F7, Array.Empty<byte>(), SwarmChannelKind.Control);
            HiveAiResponse? hive = null;
            Exception? e = null;
            try { hive = await b.Client.SendAsync("GET", "/v1/models").WaitAsync(TimeSpan.FromSeconds(30)); } catch (Exception ex) { e = ex; }
            bool counted = await WaitUntilAsync(() => b.Pair.A.IgnoredMessages == 2 && b.Pair.B.IgnoredMessages == 1, TimeSpan.FromSeconds(10));
            Check(counted && hive?.Status == 200 && !b.Pair.A.Closed.IsCompleted && !b.Pair.B.Closed.IsCompleted && b.Server.ProtocolError == null && b.ClientSide.ProtocolError == null,
                $"unit: (c) unknown types 0x1F7 / 0x1FF sent to a serving binding and 0x1F7 to a calling one are ignored and counted (IgnoredMessages {b.Pair.A.IgnoredMessages} / {b.Pair.B.IgnoredMessages}), "
                + $"both sessions stay up ({b.Pair.A.Closed.Status} {b.Pair.A.CloseDetail} / {b.Pair.B.Closed.Status}) and a request is still served ({hive?.Status.ToString() ?? e?.Message})");

            Exception? late = null;
            try { HiveSwarmBinding.Connect(b.Pair.A); } catch (Exception ex) { late = ex; }
            Check(late is InvalidOperationException && late.Message.Contains("before SwarmSession.Start"),
                $"unit: a binding on a session that already started is refused with a clear error ({late?.GetType().Name}: {late?.Message})");
        }

        using (var b = await BoundPair.ConnectAsync(crypto, router))
        {
            const ushort outside = HiveSwarmWire.LastReservedType + 1;
            await b.Pair.B.SendAsync(outside, new byte[] { 1 }, SwarmChannelKind.Control);
            bool closed = await WaitUntilAsync(() => b.Pair.A.Closed.IsCompleted, TimeSpan.FromSeconds(10));
            Check(closed && b.Pair.A.Closed.Result == SwarmCloseReason.UnknownType && b.Pair.A.IgnoredMessages == 0,
                $"unit: (d) an unknown type outside 0x100-0x1FF (0x{outside:X}) still closes the session ({(closed ? b.Pair.A.Closed.Result.ToString() : "still open after 10 s")}, IgnoredMessages {b.Pair.A.IgnoredMessages})");
        }
    }

    // ---------------------------------------------------------------------------------------------------- pairs

    /// <summary>A Swarm pair with A serving the router (HiveSwarmBinding.Serve) and B calling it (HiveSwarmBinding.Connect), with taps on both.</summary>
    private sealed class BoundPair : IDisposable
    {
        public required SwarmPair Pair { get; init; }
        public required HiveSwarmBinding Server { get; init; }
        public required HiveSwarmBinding ClientSide { get; init; }
        public HiveAiClient Client => ClientSide.Client!;
        public ConcurrentQueue<HiveSwarmFrame> Sent { get; } = new();
        public ConcurrentQueue<HiveSwarmFrame> Received { get; } = new();
        public ConcurrentQueue<HiveAiRequest> Requests { get; } = new();
        public ConcurrentQueue<HiveAiServed> Served { get; } = new();

        public static async Task<BoundPair> ConnectAsync(IPortableCrypto crypto, AiApiRouter router)
        {
            var pair = await SwarmPair.ConnectAsync(crypto);
            var b = new BoundPair { Pair = pair, Server = HiveSwarmBinding.Serve(pair.A, router), ClientSide = HiveSwarmBinding.Connect(pair.B) };
            b.Server.FrameSent += b.Sent.Enqueue;
            b.Server.RequestReceived += b.Requests.Enqueue;
            b.Server.Host!.Served += b.Served.Enqueue;
            b.ClientSide.FrameReceived += b.Received.Enqueue;
            pair.Start();
            return b;
        }

        /// <summary>
        /// The server notes a frame once Swarm has taken it (<see cref="HiveSwarmBinding.FrameSent"/>), and in one process the client can have the answer before that: 3 of 400 runs on a busy PC
        /// looked too early and found nothing sent.
        /// </summary>
        public void WaitForSent(Guid requestId, int frames) => SpinWait.SpinUntil(() => Sent.Count(s => s.RequestId == requestId) >= frames, TimeSpan.FromSeconds(10));

        /// <summary>The client's frames, re-serialized, against the bytes the server handed Swarm for that request, in FrameSeq order.</summary>
        public bool SentMatchesDelivered(HiveAiResponse r)
        {
            WaitForSent(r.RequestId, r.Frames.Count);
            var sent = Sent.Where(s => s.RequestId == r.RequestId).OrderBy(s => s.FrameSeq).ToList();
            return sent.Count == r.Frames.Count && sent.Select((s, i) => s.FrameSeq == i && s.Frame.Span.SequenceEqual(r.Frames[i].ToUtf8())).All(x => x);
        }

        /// <summary>Every frame the server sent for the request arrived once, as the same bytes, and nothing else arrived for it.</summary>
        public bool SentEqualsReceived(Guid requestId)
        {
            WaitForSent(requestId, Received.Count(s => s.RequestId == requestId));
            var sent = Sent.Where(s => s.RequestId == requestId).OrderBy(s => s.FrameSeq).ToList();
            var got = Received.Where(s => s.RequestId == requestId).OrderBy(s => s.FrameSeq).ToList();
            return sent.Count > 0 && sent.Count == got.Count
                && sent.Zip(got).All(p => p.First.FrameSeq == p.Second.FrameSeq && p.First.Channel == p.Second.Channel && p.First.Frame.Span.SequenceEqual(p.Second.Frame.Span));
        }

        /// <summary>The server received this request with exactly the body the client sent.</summary>
        public bool BodyArrived(Guid requestId, string body)
            => Requests.SingleOrDefault(q => q.RequestId == requestId) is { } q && q.Body.Span.SequenceEqual(Encoding.UTF8.GetBytes(body));

        public void Dispose() => Pair.Dispose();
    }

    /// <summary>
    /// A Swarm pair with B calling (HiveSwarmBinding.Connect) and A answering by hand: A's session registers Request and Cancel itself and records
    /// them; the checks write a real HiveAiServerTransport into HiveSwarmWire.SendFrameAsync on A. The system under test is the client binding,
    /// the frame send and Swarm, not a router.
    /// </summary>
    private sealed class RawPair : IDisposable
    {
        private readonly object _lock = new();
        private readonly Dictionary<Guid, uint> _highest = new();
        private readonly System.Threading.Channels.Channel<HiveAiRequest> _requests = System.Threading.Channels.Channel.CreateUnbounded<HiveAiRequest>();
        private int _outOfOrder, _requestCount;
        public required SwarmPair Pair { get; init; }
        public required HiveSwarmBinding ClientSide { get; init; }
        public HiveAiClient Client => ClientSide.Client!;
        public ConcurrentBag<Guid> Cancels { get; } = new();
        public int OutOfOrder => Volatile.Read(ref _outOfOrder);
        public int RequestCount => Volatile.Read(ref _requestCount);

        public static async Task<RawPair> ConnectAsync(IPortableCrypto crypto)
        {
            var pair = await SwarmPair.ConnectAsync(crypto);
            var r = new RawPair { Pair = pair, ClientSide = HiveSwarmBinding.Connect(pair.B) };
            HiveSwarmWire.Reserve(pair.A);   // a hand-registered hive peer reserves the range like a binding does
            pair.A.Register(HiveSwarmWire.RequestType, SwarmRole.Worker, m =>
            {
                Interlocked.Increment(ref r._requestCount);
                r._requests.Writer.TryWrite(HiveSwarmWire.DecodeRequest(m.Payload));
                return Task.CompletedTask;
            });
            pair.A.Register(HiveSwarmWire.CancelType, SwarmRole.Worker, m => { r.Cancels.Add(HiveSwarmWire.DecodeCancel(m.Payload)); return Task.CompletedTask; });
            r.ClientSide.FrameReceived += f =>
            {
                lock (r._lock)
                {
                    if (r._highest.TryGetValue(f.RequestId, out var hi) && f.FrameSeq < hi) r._outOfOrder++;
                    else r._highest[f.RequestId] = f.FrameSeq;
                }
            };
            pair.Start();
            return r;
        }

        public async Task<HiveAiRequest> NextRequestAsync() => await _requests.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));

        public void Dispose() => Pair.Dispose();
    }

    // ---------------------------------------------------------------------------------------------------- helpers

    /// <summary>The worker path: the router through AiWorkerServer.FrameTransport and the shared serving, frames in write order.</summary>
    internal static async Task<List<AiWireFrame>> DirectAsync(AiApiRouter router, string method, string path, string? body)
    {
        var frames = new List<AiWireFrame>();
        var t = new AiWorkerServer.FrameTransport(json => frames.Add(AiWireFrame.FromJson(json)), CancellationToken.None);
        await AiWireFrameTransport.ServeAsync(t, () => Task.FromResult(router), method, path, () => AiWireFrameTransport.ParseBody(body));
        return frames;
    }

    private static byte[] RandomBytes(int n, int seed)
    {
        var b = new byte[n];
        new Random(seed).NextBytes(b);
        return b;
    }

    private static string Word(AiWireFrame f) => f is { T: "event", Data: { } d } ? JsonDocument.Parse(d).RootElement.GetProperty("w").GetString() ?? "" : "";

    private static string ApiChatContent(string? json)
        => json != null && JsonDocument.Parse(json).RootElement is var root && root.TryGetProperty("message", out var m) && m.TryGetProperty("content", out var c) ? c.GetString() ?? "" : "";

    private static (string Text, string Done, int Eval) NdjsonText(IEnumerable<AiWireFrame> frames)
    {
        var sb = new StringBuilder();
        string done = "";
        int eval = -1;
        foreach (var f in frames)
        {
            if (f.T != "event" || f.Data == null) continue;
            var root = JsonDocument.Parse(f.Data).RootElement;
            if (root.TryGetProperty("message", out var m) && m.TryGetProperty("content", out var c)) sb.Append(c.GetString());
            if (root.TryGetProperty("done", out var d) && d.ValueKind == JsonValueKind.True)
            {
                done = root.TryGetProperty("done_reason", out var dr) ? dr.GetString() ?? "" : "";
                eval = root.TryGetProperty("eval_count", out var ec) ? ec.GetInt32() : -1;
            }
        }
        return (sb.ToString(), done, eval);
    }

    /// <summary>A chat completion's per-call fields (its random id and its created time) blanked, so two calls compare.</summary>
    private static string? MaskCompletion(string? json) => json == null ? null
        : Regex.Replace(Regex.Replace(json, "\"id\":\"chatcmpl-[0-9a-f]+\"", "\"id\":\"chatcmpl-x\""), "\"created\":\\d+", "\"created\":0");

    private static string Json(object o) => JsonSerializer.Serialize(o, J);

    private static async Task<bool> WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            if (clock.Elapsed > timeout) return false;
            await Task.Delay(10);
        }
        return true;
    }
}
