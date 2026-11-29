using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ILGPU.Runtime;
using SpawnDev.AI;
using SpawnDev.AI.Server;
using SpawnDev.ILGPU.ML;

/// <summary>
/// `hive-transport-test [model] [cuda|opencl|cpu]`: the hive peer transport (HiveAiServerTransport + HiveAiServerHost + HiveAiClient) over a real
/// in-process byte channel (InMemoryHivePipe, two channels, out-of-order delivery, closable) with the real router and a real model (default
/// smollm2:360m-instruct-q8_0 from the local Ollama cache). Checks, after the model-free ones of `hive-transport-unit`:
/// (a) /v1/models and a greedy non-streamed /v1/chat/completions give the same frame JSON over the hive as through the worker's FrameTransport
/// (the completion's random id and created time masked), and the frames the client reassembled are byte for byte the frames the peer sent;
/// (b) a streamed /api/chat (NDJSON, through HiveAiClient.ChatStreamAsync) and /v1/chat/completions (SSE) reassemble to the direct call's text while
/// the pipe delivers them out of order (red-check: with the client's reordering off the same delivery gives a wrong text or fails);
/// (c) Cancel mid-stream trips the request's Aborted: the stream ends early with done_reason "stop" (red-check: the same request without Cancel runs
/// to num_predict, "length"), and the next request is served promptly (the decode gate was freed);
/// (d) closing the pipe mid-stream fails the call with HiveChannelClosedException, the peer's request sees the close, and the decode gate is freed;
/// (e) a Managed-mode 503 (Drain) carries Retry-After in the client-visible headers (red-check: without the "h" field it is lost);
/// (f) backpressure: a slow reader fills the pipe and the peer's sends wait (red-check: with room for every frame no send waits), same text.
/// </summary>
/// <remarks>`hive-transport-unit` runs only the model-free checks (frame format, the client's reorder buffer, error mapping, /v1/models, the 503):
/// a CPU accelerator, nothing loads, no GPU.</remarks>
internal static class HiveTransportChecks
{
    private static readonly JsonSerializerOptions J = new(JsonSerializerDefaults.Web);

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
        var chat = new AiChatEngine(registry);
        var router = new AiApiRouter(chat);
        _ = await registry.Provider.ResolveAsync(model) ?? throw new FileNotFoundException($"{model} is not in the Ollama cache");

        await UnitChecksAsync(router, registry, Check);

        var messages = new object[] { new { role = "system", content = "Answer in one short sentence." }, new { role = "user", content = "Name three colors of the rainbow." } };
        var aiMessages = new[] { new AiChatMessage("system", "Answer in one short sentence."), new AiChatMessage("user", "Name three colors of the rainbow.") };
        var greedy = new AiGenerationOptions { Strategy = "greedy", Temperature = 0, MaxOutputTokens = 48 };

        // ---- (a) buffered responses: the same frame JSON over the hive as through the worker's FrameTransport, and the bytes the peer sent
        await using (var pipe = new InMemoryHivePipe(router, shuffle: true, seed: 11))
        {
            var direct = await DirectAsync(router, "GET", "/v1/models", null);
            var hive = await pipe.Client.SendAsync("GET", "/v1/models");
            Check(direct.Count == 2 && direct[1].T == "end" && hive.Status == 200 && hive.Frames.Count == 1 && direct[0].ToJson() == hive.Terminal.ToJson(),
                $"(a) /v1/models over the hive is the FrameTransport's json frame byte for byte, and no end frame follows it ({hive.Terminal.ToJson().Length} chars)");
            Check(SentMatchesDelivered(pipe, hive), "(a) /v1/models: the frame the client reassembled is byte for byte the frame the peer sent");

            string body = Json(new { model, messages, temperature = 0, max_tokens = 32 });
            var d2 = await DirectAsync(router, "POST", "/v1/chat/completions", body);
            var h2 = await pipe.Client.SendAsync("POST", "/v1/chat/completions", body);
            string md = (d2[0] with { Data = MaskCompletion(d2[0].Data) }).ToJson(), mh = (h2.Terminal with { Data = MaskCompletion(h2.Terminal.Data) }).ToJson();
            string content = h2.Body is { } hb ? JsonDocument.Parse(hb).RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString() ?? "" : "";
            Console.WriteLine($"  greedy completion: \"{content}\"");
            Check(h2.Status == 200 && content.Length > 0 && md == mh,
                "(a) a greedy non-streamed /v1/chat/completions over the hive is the FrameTransport's frame byte for byte (its random id and created time masked)");
            Check(SentMatchesDelivered(pipe, h2), "(a) /v1/chat/completions: the frame the client reassembled is byte for byte the frame the peer sent");
        }

        // ---- (b) streams reassemble in order although the pipe delivers them out of order
        string dText;
        await using (var pipe = new InMemoryHivePipe(router, shuffle: true, seed: 7))
        {
            var sb = new StringBuilder();
            AiChatUsage? usage = null;
            string done = await pipe.Client.ChatStreamAsync(model, aiMessages, greedy, d => sb.Append(d), onUsage: u => usage = u);
            // The direct reference gets the very body ChatStreamAsync sent.
            string chatBody = Encoding.UTF8.GetString(pipe.SentRequests.Last().Body.Span);
            var direct = await DirectAsync(router, "POST", "/api/chat", chatBody);
            (dText, string dDone, int dEval) = NdjsonText(direct);
            Console.WriteLine($"  /api/chat: \"{sb}\" ({usage?.GeneratedTokens} tokens, {done}; out-of-order deliveries {pipe.OutOfOrderDeliveries} of {pipe.Delivered})");
            Check(dText.Length > 0 && sb.ToString() == dText && done == dDone && usage?.GeneratedTokens == dEval && pipe.OutOfOrderDeliveries > 0,
                $"(b) a streamed /api/chat (NDJSON) through HiveAiClient.ChatStreamAsync gives the direct call's text, done reason and count with {pipe.OutOfOrderDeliveries} frames delivered out of order");

            string sseBody = Json(new { model, messages, stream = true, temperature = 0, max_tokens = 48 });
            var dSse = await DirectAsync(router, "POST", "/v1/chat/completions", sseBody);
            int before = pipe.OutOfOrderDeliveries;
            var hSse = await pipe.Client.SendAsync("POST", "/v1/chat/completions", sseBody);
            string hs = SseText(hSse.Frames), ds = SseText(dSse);
            Check(hSse.StreamKind == "sse" && hSse.Terminal.T == "end" && hSse.Frames.Count >= 3 && hSse.Frames[^2] is { T: "raw", Data: "data: [DONE]\n\n" }
                && ds.Length > 0 && hs == ds && pipe.OutOfOrderDeliveries > before,
                $"(b) a streamed /v1/chat/completions (SSE) reassembles to the direct call's text, [DONE] then end, with {pipe.OutOfOrderDeliveries - before} frames delivered out of order");
        }
        await using (var pipe = new InMemoryHivePipe(router, shuffle: true, seed: 7))
        {
            pipe.Client.Reorder = false;
            var sb = new StringBuilder();
            Exception? redEx = null;
            try { await pipe.Client.ChatStreamAsync(model, aiMessages, greedy, d => sb.Append(d)); } catch (Exception ex) { redEx = ex; }
            Console.WriteLine($"  red-check text: \"{sb}\" ({redEx?.GetType().Name ?? "no exception"})");
            Check(pipe.OutOfOrderDeliveries > 0 && (redEx != null || sb.ToString() != dText),
                $"(b) red-check: with the client's reordering off, the same out-of-order delivery gives a wrong text or fails ({pipe.OutOfOrderDeliveries} out of order)");
        }

        // ---- (c) Cancel mid-stream trips Aborted; the stream ends early; the next request is served promptly
        var countMessages = new[] { new AiChatMessage("user", "Count from 1 to 300, separated by commas.") };
        var longOptions = new AiGenerationOptions { Strategy = "greedy", Temperature = 0, MaxOutputTokens = 160 };
        await using (var pipe = new InMemoryHivePipe(router, shuffle: true, seed: 5))
        {
            var served = new ConcurrentQueue<HiveAiServed>();
            pipe.Host.Served += served.Enqueue;
            AiChatUsage? full = null;
            string fullDone = await pipe.Client.ChatStreamAsync(model, countMessages, longOptions, _ => { }, onUsage: u => full = u);
            Check(fullDone == "length" && full?.GeneratedTokens == 160, $"(c) red-check: without Cancel the request runs to num_predict ({fullDone}, {full?.GeneratedTokens} tokens)");

            using var cts = new CancellationTokenSource();
            int deltas = 0;
            var sinceCancel = new Stopwatch();
            AiChatUsage? cut = null;
            string cutDone = await pipe.Client.ChatStreamAsync(model, countMessages, longOptions,
                _ => { if (++deltas == 8) { sinceCancel.Start(); cts.Cancel(); } }, ct: cts.Token, onUsage: u => cut = u);
            sinceCancel.Stop();
            bool sawServed = await WaitUntilAsync(() => served.Count == 2, TimeSpan.FromSeconds(30));
            var rec = served.LastOrDefault();
            Console.WriteLine($"  cancelled after 8 deltas: {cut?.GeneratedTokens} tokens, {cutDone}, ended {sinceCancel.Elapsed.TotalMilliseconds:F0} ms after Cancel, peer: {rec}");
            Check(cutDone == "stop" && cut is { GeneratedTokens: >= 8 and < 160 } && sawServed && rec is { Cancelled: true, SendFailure: null } && sinceCancel.Elapsed < TimeSpan.FromSeconds(10),
                $"(c) Cancel mid-stream trips the peer's Aborted and the stream ends early with done_reason stop ({cut?.GeneratedTokens} of 160 tokens, {sinceCancel.Elapsed.TotalMilliseconds:F0} ms)");
            bool idle = await WaitUntilAsync(() => registry.GetState().Active == 0, TimeSpan.FromSeconds(10));
            var nextClock = Stopwatch.StartNew();
            var next = await pipe.Client.SendAsync("POST", "/api/chat", Json(new { model, messages, stream = false, options = new { temperature = 0, num_predict = 8 } }));
            nextClock.Stop();
            Check(idle && next.Status == 200 && nextClock.Elapsed < TimeSpan.FromSeconds(30),
                $"(c) after the Cancel the decode gate is free and the next request is served promptly (status {next.Status}, {nextClock.Elapsed.TotalMilliseconds:F0} ms)");
        }

        // ---- (d) closing the channel mid-stream fails the call with a clear exception; the peer's request sees it
        await using (var pipe = new InMemoryHivePipe(router, shuffle: true, seed: 3))
        {
            var served = new ConcurrentQueue<HiveAiServed>();
            pipe.Host.Served += served.Enqueue;
            Exception? closed = null;
            int deltas = 0;
            try
            {
                await pipe.Client.ChatStreamAsync(model, countMessages, longOptions,
                    delta => { if (++deltas == 8) _ = Task.Run(() => pipe.Close("the peer went away (test)")); });
            }
            catch (Exception ex) { closed = ex; }
            Console.WriteLine($"  close mid-stream: {closed?.GetType().Name}: {closed?.Message}");
            Check(closed is HiveChannelClosedException && closed.Message.Contains("closed") && closed.Message.Contains("/api/chat"),
                "(d) closing the pipe mid-stream fails the call with HiveChannelClosedException naming the channel close and the request");
            bool sawServed = await WaitUntilAsync(() => !served.IsEmpty, TimeSpan.FromSeconds(30));
            var rec = served.FirstOrDefault();
            Console.WriteLine($"  peer: {rec}");
            Check(sawServed && rec is { ChannelClosed: true } && rec.FramesSent < 160, $"(d) the peer's request saw the close (Aborted) and stopped ({rec?.FramesSent} frames sent)");
            Check(await WaitUntilAsync(() => registry.GetState().Active == 0, TimeSpan.FromSeconds(10)), "(d) after the close the decode gate is free");
            Exception? after = null;
            try { await pipe.Client.SendAsync("GET", "/v1/models"); } catch (Exception ex) { after = ex; }
            Check(after is HiveChannelClosedException, $"(d) a call on the closed channel fails with HiveChannelClosedException ({after?.GetType().Name})");
        }

        // ---- (e) Managed-mode 503 (Drain) carries Retry-After in the client-visible headers
        await registry.SetModeAsync(ResidencyMode.Managed);
        await registry.LoadAsync(new ModelRef(model));
        await registry.DrainAsync().WaitAsync(TimeSpan.FromSeconds(60));
        await using (var pipe = new InMemoryHivePipe(router, shuffle: true, seed: 9))
        {
            await DrainHeaderChecksAsync(pipe, router, registry, model, "(e) Managed with the model loaded", Check);
        }
        registry.Resume();
        await registry.UnloadAsync(new ModelRef(model));
        await registry.SetModeAsync(ResidencyMode.OnDemand);

        // ---- (f) backpressure: a slow reader fills the pipe and the peer's sends wait for it
        string slowText = "", fastText = "";
        await using (var pipe = new InMemoryHivePipe(router, capacity: 4))
        {
            var sb = new StringBuilder();
            await pipe.Client.ChatStreamAsync(model, aiMessages, greedy, d => { sb.Append(d); Thread.Sleep(20); });
            slowText = sb.ToString();
            Check(pipe.BlockedSends > 0 && pipe.PeakQueued <= 4 && slowText == dText,
                $"(f) a slow reader fills the 4-frame pipe and the peer's sends wait ({pipe.BlockedSends} sends waited, peak {pipe.PeakQueued}), the text unchanged");
        }
        await using (var pipe = new InMemoryHivePipe(router, capacity: 1024))
        {
            var sb = new StringBuilder();
            await pipe.Client.ChatStreamAsync(model, aiMessages, greedy, d => { sb.Append(d); Thread.Sleep(20); });
            fastText = sb.ToString();
            Check(pipe.BlockedSends == 0 && fastText == slowText, $"(f) red-check: with room for every frame the same slow reader never makes a send wait ({pipe.BlockedSends})");
        }

        Console.WriteLine($"RESULTS: Failed: {failures}");
        return failures;
    }

    /// <summary>`hive-transport-unit`: the model-free checks alone (CPU accelerator, nothing loads, no GPU).</summary>
    public static async Task<int> RunUnitAsync(string[] args)
    {
        int failures = 0;
        void Check(bool ok, string what) { Console.WriteLine($"TEST: {what.Replace('|', '/')}|{(ok ? "PASS" : "FAIL")}"); if (!ok) failures++; }
        using var context = MLContext.Create().ToContext();
        using var acc = MLContext.CreateCpuAccelerator(context);
        await using var residency = new ModelResidency(acc);
        await using var registry = new ModelRegistry(new OllamaCacheModelProvider(new OllamaModelStore()), acc, 2048, residency);
        var router = new AiApiRouter(new AiChatEngine(registry));
        await UnitChecksAsync(router, registry, Check);
        Check(registry.GetState().Resident.Count == 0, "unit: nothing was loaded");
        Console.WriteLine($"RESULTS: Failed: {failures}");
        return failures;
    }

    /// <summary>The model-free checks: wire format, the client's reorder buffer and cancel / close, the shared error mapping, /v1/models and the 503.</summary>
    private static async Task UnitChecksAsync(AiApiRouter router, ModelRegistry registry, Action<bool, string> Check)
    {
        // ---- the frame format: "h" is optional both ways
        var old = AiWireFrame.FromJson("{\"t\":\"json\",\"s\":503,\"k\":null,\"n\":null,\"d\":\"{}\"}");
        Check(old.Headers == null && old.Status == 503 && old.Data == "{}", "unit: an old frame without h parses (Headers null)");
        Check(new AiWireFrame { T = "end" }.ToJson() == "{\"t\":\"end\",\"s\":0,\"k\":null,\"n\":null,\"d\":null}",
            "unit: a frame without headers serializes byte for byte as before the h field");
        var withH = new AiWireFrame { T = "json", Status = 503, Data = "{}", Headers = new() { ["Retry-After"] = "10" } };
        var back = AiWireFrame.FromUtf8(withH.ToUtf8());
        Check(back.Headers is { } bh && bh["Retry-After"] == "10" && withH.ToJson().EndsWith(",\"h\":{\"Retry-After\":\"10\"}}") && Encoding.UTF8.GetString(withH.ToUtf8()) == withH.ToJson(),
            "unit: headers round-trip in h (UTF-8 and string forms identical)");

        // ---- the client's reorder buffer, fed by a real HiveAiServerTransport's frames
        var frames = await TransportFramesAsync(async t =>
        {
            await t.StartEventStreamAsync(AiEventStreamKind.Ndjson);
            foreach (var w in new[] { "a", "b", "c" }) await t.WriteEventAsync(null, new { w });
            await t.EndAsync();
        });
        Check(frames.Count == 5 && frames.Select(f => f.Seq).SequenceEqual(new uint[] { 0, 1, 2, 3, 4 }), $"unit: the transport numbers its frames 0..4 ({frames.Count} frames)");
        int[] order = { 2, 0, 4, 1, 3 };
        var (ordered, _, _) = await FeedAsync(frames, order, reorder: true);
        Check(ordered != null && string.Concat(ordered.Frames.Select(Word)) == "abc" && ordered.Frames.Count == 5 && ordered.StreamKind == "ndjson",
            $"unit: frames delivered {string.Join(",", order)} are reassembled in FrameSeq order ({(ordered == null ? "failed" : string.Concat(ordered.Frames.Select(Word)))})");
        var (unordered, _, _) = await FeedAsync(frames, order, reorder: false);
        Check(unordered == null || string.Concat(unordered.Frames.Select(Word)) != "abc",
            $"unit: red-check: with reordering off the same delivery is wrong ({(unordered == null ? "failed" : string.Concat(unordered.Frames.Select(Word)))})");
        var (_, dupError, dupCancels) = await FeedAsync(frames, new[] { 0, 0 }, reorder: true);
        Check(dupError is HiveProtocolException && dupError.Message.Contains("duplicate") && dupCancels == 1, $"unit: a duplicate FrameSeq fails the call and Cancels it on the peer ({dupError?.Message})");
        var (_, gapError, _) = await FeedAsync(frames, new[] { 4 }, reorder: true, window: 4);
        Check(gapError is HiveProtocolException && gapError.Message.Contains("reorder window"), $"unit: a frame past the reorder window fails the call ({gapError?.Message})");
        var (inWindow, _, _) = await FeedAsync(frames, new[] { 3, 2, 1, 0, 4 }, reorder: true, window: 4);
        Check(inWindow != null && string.Concat(inWindow.Frames.Select(Word)) == "abc", "unit: frames up to the window ahead are buffered, not refused");

        // ---- the client's close and cancel
        {
            var (client, requests, cancels) = NewClient();
            var call = client.SendAsync("POST", "/x", "{}");
            client.OnChannelClosed("unit close");
            Exception? closed = null;
            try { await call.WaitAsync(TimeSpan.FromSeconds(5)); } catch (Exception ex) { closed = ex; }
            Check(closed is HiveChannelClosedException && closed.Message.Contains("unit close") && closed.Message.Contains("POST /x"),
                $"unit: a channel close fails the in-flight call with HiveChannelClosedException ({closed?.Message})");
            Exception? after = null;
            try { await client.SendAsync("GET", "/y"); } catch (Exception ex) { after = ex; }
            Check(after is HiveChannelClosedException && requests.Count == 1, "unit: a call on a closed channel fails and sends nothing");
        }
        {
            var (client, requests, cancels) = NewClient();
            using var cts = new CancellationTokenSource();
            var call = client.SendAsync("POST", "/x", "{}", cts.Token);
            var id = requests[^1].RequestId;
            client.OnFrame(id, 0, frames[0].Bytes);
            cts.Cancel();
            bool cancelSent = cancels.Contains(id);
            foreach (var f in frames.Skip(1)) client.OnFrame(id, f.Seq, f.Bytes);
            var r = await call.WaitAsync(TimeSpan.FromSeconds(5));
            Check(cancelSent && r.Cancelled && r.Terminal.T == "end" && string.Concat(r.Frames.Select(Word)) == "abc",
                "unit: cancelling a call sends Cancel and still completes with the frames the peer sent (Cancelled set)");
            client.OnFrame(id, 9, frames[4].Bytes);
            Check(client.DroppedFrames == 1 && client.InFlight == 0, "unit: a frame after the terminal one is dropped");
        }
        {
            var (client, requests, cancels) = NewClient();
            client.CancelGrace = TimeSpan.FromMilliseconds(200);
            using var cts = new CancellationTokenSource();
            var call = client.SendAsync("POST", "/x", "{}", cts.Token);
            cts.Cancel();
            Exception? grace = null;
            try { await call.WaitAsync(TimeSpan.FromSeconds(5)); } catch (Exception ex) { grace = ex; }
            Check(grace is OperationCanceledException && client.InFlight == 0, $"unit: a cancelled call the peer never ends fails after CancelGrace ({grace?.GetType().Name})");
        }

        // ---- the shared serving and error mapping (AiWireFrameTransport.ServeAsync), worker shape vs hive shape
        {
            var worker = await DirectAsync(router, "GET", "/no/such/route", null);
            var hive = await TransportFramesAsync(t => AiWireFrameTransport.ServeAsync(t, () => Task.FromResult(router), "GET", "/no/such/route", () => null));
            Check(worker.Count == 2 && worker[0] is { T: "json", Status: 404 } && worker[1].T == "end" && hive.Count == 1 && hive[0].Frame.ToJson() == worker[0].ToJson(),
                "unit: an unknown route is the same 404 json frame on both transports; the worker adds end, the hive frame is terminal alone");
            var bad = await TransportFramesAsync(t => AiWireFrameTransport.ServeAsync(t, () => Task.FromResult(router), "POST", "/api/chat",
                () => AiWireFrameTransport.ParseBody(Encoding.UTF8.GetBytes("{not json"))));
            Check(bad.Count == 1 && bad[0].Frame is { T: "error", Status: 500 }, $"unit: a malformed body is one error frame over the hive ({bad.FirstOrDefault().Frame?.ToJson()})");
        }

        // ---- a 200-frame stream through the real pipe: out of order across its two channels, a slow reader, 4 frames of room
        string expected = string.Join(",", Enumerable.Range(0, 200));
        foreach (bool reorder in new[] { true, false })
        {
            await using var pipe = new InMemoryHivePipe(router, capacity: 4, shuffle: true, seed: 4) { ServeRequests = false };
            pipe.Client.Reorder = reorder;
            var words = new List<string>();
            var call = pipe.Client.SendAsync("POST", "/synthetic", "{}", f => { if (f.T == "event") words.Add(Word(f)); Thread.Sleep(1); });
            var id = pipe.SentRequests.Last().RequestId;
            var t = new HiveAiServerTransport(id, (seq, frame, ct) => pipe.SendFrameAsync(id, seq, frame, ct), CancellationToken.None);
            var writer = Task.Run(async () =>
            {
                await t.StartEventStreamAsync(AiEventStreamKind.Ndjson);
                for (int i = 0; i < 200; i++) await t.WriteEventAsync(null, new { w = i.ToString(CultureInfo.InvariantCulture) });
                await t.EndAsync();
            });
            HiveAiResponse? r = null;
            Exception? e = null;
            try { r = await call.WaitAsync(TimeSpan.FromSeconds(60)); } catch (Exception ex) { e = ex; }
            try { await writer.WaitAsync(TimeSpan.FromSeconds(60)); } catch (Exception ex) { e ??= ex; }
            string got = string.Join(",", words);
            if (reorder)
                Check(r != null && got == expected && pipe.OutOfOrderDeliveries > 0 && pipe.BlockedSends > 0 && pipe.PeakQueued <= 4,
                    $"unit: 200 frames through the pipe arrive in order ({pipe.OutOfOrderDeliveries} delivered out of order, {pipe.BlockedSends} sends waited, peak {pipe.PeakQueued} of 4){(e == null ? "" : " " + e.Message)}");
            else
                Check(pipe.OutOfOrderDeliveries > 0 && (r == null || got != expected),
                    $"unit: red-check: with reordering off the same 200-frame delivery is wrong ({words.Count} events, {pipe.OutOfOrderDeliveries} out of order)");
        }

        // ---- /v1/models over the pipe (shuffled; one frame) and the host's Cancel of an unknown request
        await using (var pipe = new InMemoryHivePipe(router, shuffle: true, seed: 1))
        {
            var direct = await DirectAsync(router, "GET", "/v1/models", null);
            var hive = await pipe.Client.SendAsync("GET", "/v1/models");
            Check(hive.Status == 200 && hive.Frames.Count == 1 && hive.Terminal.ToJson() == direct[0].ToJson() && SentMatchesDelivered(pipe, hive),
                "unit: /v1/models over the pipe is the FrameTransport's frame byte for byte, as the peer sent it");
            Check(!pipe.Host.Cancel(Guid.NewGuid()) && pipe.Host.InFlight == 0, "unit: the host's Cancel of a request it is not serving is false");
        }

        // ---- the 503 of a draining Managed server, before any model loads
        await registry.SetModeAsync(ResidencyMode.Managed);
        await registry.DrainAsync().WaitAsync(TimeSpan.FromSeconds(30));
        await using (var pipe = new InMemoryHivePipe(router, shuffle: true, seed: 2))
        {
            await DrainHeaderChecksAsync(pipe, router, registry, "smollm2:360m-instruct-q8_0", "unit: Managed, nothing loaded", Check);
        }
        registry.Resume();
        await registry.SetModeAsync(ResidencyMode.OnDemand);
    }

    private static async Task DrainHeaderChecksAsync(InMemoryHivePipe pipe, AiApiRouter router, ModelRegistry registry, string model, string label, Action<bool, string> Check)
    {
        string body = Json(new { model, messages = new object[] { new { role = "user", content = "Hi" } } });
        string expected = registry.DrainRetryAfterSeconds.ToString(CultureInfo.InvariantCulture);
        var r = await pipe.Client.SendAsync("POST", "/api/chat", body);
        Check(r.Status == 503 && r.Headers.TryGetValue("retry-after", out var ra) && ra == expected && r.Body is { } b && b.Contains("\"draining\""),
            $"{label}: a draining server's 503 reaches the hive client with Retry-After {expected} in its headers (status {r.Status}, {r.Body})");
        var direct = await DirectAsync(router, "POST", "/api/chat", body);
        Check(direct[0].Headers is { } dh && dh.TryGetValue("Retry-After", out var dra) && dra == expected, $"{label}: the worker's FrameTransport carries Retry-After in h too");
        pipe.Host.CarryHeaders = false;
        var red = await pipe.Client.SendAsync("POST", "/api/chat", body);
        pipe.Host.CarryHeaders = true;
        Check(red.Status == 503 && red.Headers.Count == 0 && red.Body is { } rb && rb.Contains("retry_after"),
            $"{label}: red-check: without the h field the same 503 arrives with no Retry-After header (only the body's retry_after)");
    }

    // ---------------------------------------------------------------------------------------------------- helpers

    /// <summary>The worker path: the router through AiWorkerServer.FrameTransport and the shared serving, frames in write order.</summary>
    private static async Task<List<AiWireFrame>> DirectAsync(AiApiRouter router, string method, string path, string? body)
    {
        var frames = new List<AiWireFrame>();
        var t = new AiWorkerServer.FrameTransport(json => frames.Add(AiWireFrame.FromJson(json)), CancellationToken.None);
        await AiWireFrameTransport.ServeAsync(t, () => Task.FromResult(router), method, path, () => AiWireFrameTransport.ParseBody(body));
        return frames;
    }

    /// <summary>Frames a real HiveAiServerTransport sends for <paramref name="write"/>: (seq, bytes, parsed).</summary>
    private static async Task<List<(uint Seq, byte[] Bytes, AiWireFrame Frame)>> TransportFramesAsync(Func<HiveAiServerTransport, Task> write)
    {
        var sent = new List<(uint, byte[], AiWireFrame)>();
        var t = new HiveAiServerTransport(Guid.NewGuid(), (seq, frame, ct) =>
        {
            var bytes = frame.ToArray();
            sent.Add((seq, bytes, AiWireFrame.FromUtf8(bytes)));
            return Task.CompletedTask;
        }, CancellationToken.None);
        await write(t);
        return sent;
    }

    private static (HiveAiClient Client, List<HiveAiRequest> Requests, List<Guid> Cancels) NewClient()
    {
        var requests = new List<HiveAiRequest>();
        var cancels = new List<Guid>();
        var client = new HiveAiClient((r, ct) => { requests.Add(r); return Task.CompletedTask; }, id => { cancels.Add(id); return Task.CompletedTask; });
        return (client, requests, cancels);
    }

    /// <summary>One call on a fresh client fed <paramref name="frames"/> in <paramref name="order"/>: the response, or the call's exception, and the Cancels it sent.</summary>
    private static async Task<(HiveAiResponse? Response, Exception? Error, int Cancels)> FeedAsync(
        List<(uint Seq, byte[] Bytes, AiWireFrame Frame)> frames, int[] order, bool reorder, int window = 1024)
    {
        var (client, requests, cancels) = NewClient();
        client.Reorder = reorder;
        client.MaxReorderWindow = window;
        var call = client.SendAsync("POST", "/x", "{}");
        var id = requests[^1].RequestId;
        foreach (var i in order) client.OnFrame(id, frames[i].Seq, frames[i].Bytes);
        try { return (await call.WaitAsync(TimeSpan.FromSeconds(5)), null, cancels.Count); }
        catch (Exception ex) { return (null, ex, cancels.Count); }
    }

    private static string Word(AiWireFrame f) => f is { T: "event", Data: { } d } ? JsonDocument.Parse(d).RootElement.GetProperty("w").GetString() ?? "" : "";

    /// <summary>The client's frames, re-serialized, against the bytes the peer handed the pipe for that request, in FrameSeq order.</summary>
    private static bool SentMatchesDelivered(InMemoryHivePipe pipe, HiveAiResponse r)
    {
        var sent = pipe.SentFrames.Where(s => s.Id == r.RequestId).OrderBy(s => s.Seq).ToList();
        return sent.Count == r.Frames.Count && sent.Select((s, i) => s.Seq == i && s.Frame.AsSpan().SequenceEqual(r.Frames[i].ToUtf8())).All(x => x);
    }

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

    private static string SseText(IEnumerable<AiWireFrame> frames)
    {
        var sb = new StringBuilder();
        foreach (var f in frames)
        {
            if (f.T != "event" || f.Data == null) continue;
            var choice = JsonDocument.Parse(f.Data).RootElement.GetProperty("choices")[0];
            if (choice.GetProperty("delta").TryGetProperty("content", out var c)) sb.Append(c.GetString());
        }
        return sb.ToString();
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
