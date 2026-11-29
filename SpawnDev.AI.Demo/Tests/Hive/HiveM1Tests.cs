using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using SpawnDev.AI.Hive;
using SpawnDev.AI.Server;
using SpawnDev.SpawnJS;
using SpawnDev.SpawnJS.Cryptography;
using SpawnDev.Swarm.Handshake;
using SpawnDev.Swarm.Identity;
using SpawnDev.Swarm.Registry;
using SpawnDev.Swarm.Transport;

namespace SpawnDev.AI.Demo.Tests.Hive;

/// <summary>
/// SpawnDev.Hive M1, the browser half: this tab is a hive client of a DESKTOP host (SpawnDev.AI.Hive.Gate `hive-m1-test`, another process) over
/// real SpawnDev.RTC through SpawnDev.Swarm's SwarmConnector and a local WebTorrent-protocol tracker. The tab generates its own Ed25519 device
/// key with the browser's SubtleCrypto; the gate (the hive owner) enrolls the public key and hands back the owner-signed registry, the hive id and
/// the root key to pin. Each test makes its own connector and session, so the tests do not depend on each other's order.
/// </summary>
/// <remarks>
/// The gate serves this page and its control endpoints under <c>/hive-gate/</c> on the same origin: <c>info</c>, <c>enroll</c>, <c>state</c> (the
/// host's sessions, handshake failures, registry state and served requests), <c>direct</c> (the same request made directly against the desktop
/// router, or the last request of a path replayed with the exact body the host received) and <c>close-sessions</c> (the host closes every hive
/// session it holds). Only built with <c>-p:SpawnDevAIHive=true</c> (SpawnDev.AI.Demo.csproj).
/// </remarks>
public sealed class HiveM1Tests
{
    private static readonly JsonSerializerOptions J = new(JsonSerializerDefaults.Web);
    // One enrolled device per page: the key never leaves this tab, only its public half goes to the gate.
    private static SwarmKey? _device;
    private static Enrollment? _enrollment;

    private readonly HttpClient _http;
    private readonly IPortableCrypto _crypto;

    /// <summary>New instance.</summary>
    public HiveM1Tests(HttpClient http, SpawnJSRuntime js)
    {
        _http = http;
        _crypto = new BrowserWASMCrypto(js);
    }

    private sealed record Enrollment(byte[] HiveId, byte[] Root, byte[] Registry);

    // ------------------------------------------------------------------------------------------------ model-free

    /// <summary>The enrolled tab meets the desktop host through the tracker and gets an authenticated session with the host's device key; /v1/models and
    /// /api/version over the hive are the direct router call's frames byte for byte; the tab closing its session closes the host's (RemoteClosed).</summary>
    [AiTest(Timeout = 120_000)]
    public async Task Hive_EnrolledBrowser_GetsSession_ModelsMatchDirect()
    {
        var info = await InfoAsync();
        var link = await ConnectAsync(await DeviceAsync());
        string myKey = B64(_device!.PublicKey);
        try
        {
            Expect(link.Session.PeerDevicePublicKey.AsSpan().SequenceEqual(Convert.FromBase64String(info.GetProperty("hostDevicePublicKey").GetString()!)),
                "the session is not with the host's device key");
            var hostSide = await WaitForAsync(s => HostSession(s, myKey) is { } h && h.GetProperty("open").GetBoolean(), TimeSpan.FromSeconds(10));
            Expect(hostSide != null, "the host holds no open session for this tab's device key");

            foreach (var path in new[] { "/v1/models", "/api/version" })
            {
                var hive = await link.Client.SendAsync("GET", path).WaitAsync(TimeSpan.FromSeconds(30));
                var direct = await DirectAsync(new { method = "GET", path });
                Console.WriteLine($"[HiveM1] GET {path} over the hive: {hive.Status}, {hive.Terminal.ToJson().Length} chars");
                Expect(hive.Status == 200 && hive.Frames.Count == 1 && direct.Count == 2 && direct[1].T == "end" && direct[0].ToJson() == hive.Terminal.ToJson(),
                    $"GET {path} over the hive is not the direct call's json frame (hive {hive.Status}, {hive.Frames.Count} frames; direct {direct.Count} frames)");
            }
            Expect(link.Binding.ProtocolError == null, $"protocol error: {link.Binding.ProtocolError}");
        }
        finally { await link.DisposeAsync(); }

        // The tab closed its session: the host's must close too, with the goodbye's reason.
        var closed = await WaitForAsync(s => HostSession(s, myKey) is { } h && !h.GetProperty("open").GetBoolean(), TimeSpan.FromSeconds(10));
        string reason = closed is { } st && HostSession(st, myKey) is { } hs ? hs.GetProperty("closeReason").GetString() ?? "" : "(still open)";
        Expect(reason == "RemoteClosed", $"the tab closing its session should close the host's with RemoteClosed within 10 s, got {reason}");
    }

    /// <summary>Red-check of the enrollment: a device the owner did NOT enroll, holding the same (public) registry, reaches the host through the same
    /// tracker room and is refused: the host reports PeerNotEnrolled, and neither side gets a session.</summary>
    [AiTest(Timeout = 120_000)]
    public async Task Hive_NotEnrolledBrowser_IsRefused()
    {
        var info = await InfoAsync();
        _ = await DeviceAsync();   // the registry the stranger holds is the real one, with the real tab enrolled in it
        var stranger = await SwarmKey.GenerateAsync(_crypto);
        string strangerKey = B64(stranger.PublicKey);
        int refusedBefore = Refusals(await StateAsync());

        var sessions = 0;
        var ownFailures = new List<string>();
        var verifier = await VerifierAsync(_enrollment!);
        var connector = new SwarmConnector(_crypto, stranger, verifier, info.GetProperty("trackerUrl").GetString()!)
        {
            OnSession = s => { sessions++; s.Close(); return Task.CompletedTask; },
        };
        connector.OnHandshakeFailed += r => ownFailures.Add($"{r.Failure}: {r.Detail}");
        try
        {
            await connector.StartAsync();
            var refused = await WaitForAsync(s => Refusals(s) > refusedBefore, TimeSpan.FromSeconds(45));
            Expect(refused != null, "the host never reported PeerNotEnrolled for the stranger within 45 s (was it introduced by the tracker at all?)");
            await Task.Delay(2000);
            var state = await StateAsync();
            Console.WriteLine($"[HiveM1] stranger refused by the host; the stranger's own handshake: {(ownFailures.Count == 0 ? "(no failure reported)" : string.Join(" | ", ownFailures))}");
            Expect(sessions == 0, $"the stranger got {sessions} session(s)");
            Expect(HostSession(state, strangerKey) == null, "the host created a session for a device that is not enrolled");
        }
        finally { await connector.DisposeAsync(); }
    }

    /// <summary>A chat for a model the planner did not assign to the desktop host is refused across the hive with 409 model_not_assigned and the
    /// host's assigned list, on both chat protocols and through the client API, and nothing loads on the host.</summary>
    [AiTest(Timeout = 120_000)]
    public async Task Hive_UnassignedModel_Gets409()
    {
        var info = await InfoAsync();
        string model = info.GetProperty("unassignedModel").GetString()!;
        var before = await StateAsync();
        var assigned = Strings(before.GetProperty("assigned"));
        Expect(!assigned.Contains(model), $"test setup: {model} is assigned");
        var link = await ConnectAsync(await DeviceAsync());
        try
        {
            var messages = new object[] { new { role = "user", content = "Hi" } };
            foreach (var (path, body) in new (string, object)[]
            {
                ("/api/chat", new { model, messages, stream = true }),
                ("/v1/chat/completions", new { model, messages, stream = true }),
            })
            {
                var r = await link.Client.SendAsync("POST", path, JsonSerializer.Serialize(body, J)).WaitAsync(TimeSpan.FromSeconds(30));
                Console.WriteLine($"[HiveM1] {path} for {model}: {r.Status} {r.Body}");
                bool ok = r.Status == 409 && r.Body is { } b && JsonDocument.Parse(b).RootElement is var j
                    && j.GetProperty("error").GetString() == "model_not_assigned" && j.GetProperty("model").GetString() == model
                    && Strings(j.GetProperty("assigned")).SequenceEqual(assigned);
                Expect(ok, $"{path} for an unassigned model: expected 409 model_not_assigned with assigned [{string.Join(", ", assigned)}], got {r.Status} {r.Body}");
            }
            HttpRequestException? thrown = null;
            try { await link.Client.ChatStreamAsync(model, new[] { new AiChatMessage("user", "Hi") }).WaitAsync(TimeSpan.FromSeconds(30)); }
            catch (HttpRequestException ex) { thrown = ex; }
            Expect(thrown is { StatusCode: HttpStatusCode.Conflict } && thrown.Message.Contains("model_not_assigned"),
                $"HiveAiClient.ChatStreamAsync for an unassigned model should throw HttpRequestException 409 model_not_assigned, got {thrown?.StatusCode} {thrown?.Message}");
        }
        finally { await link.DisposeAsync(); }
        var after = await StateAsync();
        Expect(after.GetProperty("loadGeneration").GetInt64() == before.GetProperty("loadGeneration").GetInt64()
            && Strings(after.GetProperty("resident")).SequenceEqual(Strings(before.GetProperty("resident"))),
            "a refused request changed what the host holds");
    }

    /// <summary>The desktop host closes its hive sessions: the tab's session closes with the host's goodbye (RemoteClosed), and a call on it fails with
    /// HiveChannelClosedException without sending. (The mid-stream version, with a model, is <see cref="Hive_HostClosesMidStream_FailsBrowserRequest"/>.)</summary>
    [AiTest(Timeout = 120_000)]
    public async Task Hive_HostCloses_ClosesBrowserSession()
    {
        var link = await ConnectAsync(await DeviceAsync());
        try
        {
            var first = await link.Client.SendAsync("GET", "/api/version").WaitAsync(TimeSpan.FromSeconds(30));
            Expect(first.Status == 200, $"red-check: a call on the open session is served ({first.Status})");
            await PostAsync("/hive-gate/close-sessions", new { });
            var done = await Task.WhenAny(link.Session.Closed, Task.Delay(10_000));
            Expect(done == link.Session.Closed, "the host closed its sessions and this tab's session is still open after 10 s");
            var reason = link.Session.Closed.Result;
            Expect(reason is SwarmCloseReason.RemoteClosed or SwarmCloseReason.ConnectionLost, $"the session closed with {reason} ({link.Session.CloseDetail})");
            Exception? after = null;
            try { await link.Client.SendAsync("GET", "/v1/models").WaitAsync(TimeSpan.FromSeconds(10)); } catch (Exception ex) { after = ex; }
            Console.WriteLine($"[HiveM1] host closed: session {reason}; then {after?.GetType().Name}: {after?.Message}");
            Expect(after is HiveChannelClosedException && after.Message.Contains(reason.ToString()),
                $"a call after the host closed should fail with HiveChannelClosedException carrying {reason}, got {after?.GetType().Name}: {after?.Message}");
        }
        finally { await link.DisposeAsync(); }
    }

    // ------------------------------------------------------------------------------------------------ with a model (the gate loads it by LoadAsync)

    /// <summary>A greedy chat over the hive equals the same request made directly against the desktop router: non-streamed /v1/chat/completions frame
    /// byte for byte (its random id and created time masked), and a streamed /api/chat through HiveAiClient.ChatStreamAsync in text, done reason and
    /// token count (the direct call replays the exact body the host received).</summary>
    [AiTest(Timeout = 300_000, Heavy = true)]
    public async Task Hive_StreamedChat_EqualsDirectRouter()
    {
        string model = await AssignedModelAsync();
        var link = await ConnectAsync(await DeviceAsync());
        try
        {
            var messages = new object[] { new { role = "system", content = "Answer in one short sentence." }, new { role = "user", content = "Name three colors of the rainbow." } };
            string body = JsonSerializer.Serialize(new { model, messages, temperature = 0, max_tokens = 32 }, J);
            var hive = await link.Client.SendAsync("POST", "/v1/chat/completions", body).WaitAsync(TimeSpan.FromMinutes(4));
            var direct = await DirectAsync(new { method = "POST", path = "/v1/chat/completions", body });
            string content = hive.Body is { } hb ? JsonDocument.Parse(hb).RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString() ?? "" : "";
            Console.WriteLine($"[HiveM1] greedy completion over the hive: \"{content}\"");
            Expect(hive.Status == 200 && content.Length > 0 && direct.Count > 0
                && Mask(hive.Terminal) == Mask(direct[0]),
                $"the non-streamed completion over the hive is not the direct router call's frame (status {hive.Status})");

            var sb = new StringBuilder();
            AiChatUsage? usage = null;
            var aiMessages = new[] { new AiChatMessage("system", "Answer in one short sentence."), new AiChatMessage("user", "Name three colors of the rainbow.") };
            var greedy = new AiGenerationOptions { Strategy = "greedy", Temperature = 0, MaxOutputTokens = 48 };
            string done = await link.Client.ChatStreamAsync(model, aiMessages, greedy, d => sb.Append(d), onUsage: u => usage = u).WaitAsync(TimeSpan.FromMinutes(4));
            var replay = await DirectAsync(new { replayLast = "/api/chat" });
            var (dText, dDone, dEval) = NdjsonText(replay);
            Console.WriteLine($"[HiveM1] streamed over the hive: \"{sb}\" ({usage?.GeneratedTokens} tokens, {done}); direct: \"{dText}\" ({dEval}, {dDone})");
            Expect(dText.Length > 0 && sb.ToString() == dText && done == dDone && usage?.GeneratedTokens == dEval,
                "the streamed /api/chat over the hive differs from the direct router call");
            Expect(link.Binding.ProtocolError == null, $"protocol error: {link.Binding.ProtocolError}");
        }
        finally { await link.DisposeAsync(); }
    }

    /// <summary>Cancel from the tab mid-stream stops the desktop decode: the stream ends early with done_reason stop (red-check: the same request without
    /// Cancel runs to num_predict), the host's request was Cancelled, the host's decode gate is free, and the next request is served promptly.</summary>
    [AiTest(Timeout = 300_000, Heavy = true)]
    public async Task Hive_CancelMidStream_StopsDesktopDecode()
    {
        string model = await AssignedModelAsync();
        var link = await ConnectAsync(await DeviceAsync());
        try
        {
            var count = new[] { new AiChatMessage("user", "Count from 1 to 300, separated by commas.") };
            var longOptions = new AiGenerationOptions { Strategy = "greedy", Temperature = 0, MaxOutputTokens = 160 };
            // The host records a request when its serving ends, which can be just after the tab got the terminal frame: index the records, never "the last".
            int servedStart = Served(await StateAsync()).Count;
            AiChatUsage? full = null;
            string fullDone = await link.Client.ChatStreamAsync(model, count, longOptions, _ => { }, onUsage: u => full = u).WaitAsync(TimeSpan.FromMinutes(4));
            Expect(fullDone == "length" && full?.GeneratedTokens == 160, $"red-check: without Cancel the request should run to num_predict ({fullDone}, {full?.GeneratedTokens} tokens)");

            Expect(await WaitForAsync(s => Served(s).Count >= servedStart + 1, TimeSpan.FromSeconds(30)) != null, "the host never recorded the uncancelled request");
            using var cts = new CancellationTokenSource();
            int deltas = 0;
            var sinceCancel = new Stopwatch();
            AiChatUsage? cut = null;
            string cutDone = await link.Client.ChatStreamAsync(model, count, longOptions,
                _ => { if (++deltas == 8) { sinceCancel.Start(); cts.Cancel(); } }, ct: cts.Token, onUsage: u => cut = u).WaitAsync(TimeSpan.FromMinutes(4));
            sinceCancel.Stop();
            var st = await WaitForAsync(s => Served(s).Count >= servedStart + 2, TimeSpan.FromSeconds(30));
            var rec = st == null ? (JsonElement?)null : Served(st.Value)[servedStart + 1];
            Console.WriteLine($"[HiveM1] cancelled after 8 deltas: {cut?.GeneratedTokens} tokens, {cutDone}, ended {sinceCancel.Elapsed.TotalMilliseconds:F0} ms after Cancel; host: {rec}");
            Expect(cutDone == "stop" && cut is { GeneratedTokens: >= 8 and < 160 } && sinceCancel.Elapsed < TimeSpan.FromSeconds(10),
                $"the cancelled stream should end early with done_reason stop within 10 s ({cutDone}, {cut?.GeneratedTokens} of 160 tokens, {sinceCancel.Elapsed.TotalMilliseconds:F0} ms)");
            Expect(rec is { } r && r.GetProperty("cancelled").GetBoolean() && r.GetProperty("sendFailure").ValueKind == JsonValueKind.Null,
                $"the host's request was not ended by the Cancel ({rec})");
            var idle = await WaitForAsync(s => s.GetProperty("active").GetInt32() == 0, TimeSpan.FromSeconds(10));
            Expect(idle != null, "the host's decode gate is still held 10 s after the Cancel");
            var clock = Stopwatch.StartNew();
            var next = await link.Client.SendAsync("POST", "/api/chat", JsonSerializer.Serialize(new
            {
                model,
                messages = new object[] { new { role = "user", content = "Say hi." } },
                stream = false,
                options = new { temperature = 0, num_predict = 8 },
            }, J)).WaitAsync(TimeSpan.FromMinutes(2));
            clock.Stop();
            Expect(next.Status == 200 && clock.Elapsed < TimeSpan.FromSeconds(30),
                $"after the Cancel the next request should be served promptly (status {next.Status}, {clock.Elapsed.TotalMilliseconds:F0} ms)");
        }
        finally { await link.DisposeAsync(); }
    }

    /// <summary>The desktop host closes its hive sessions mid-stream: the tab's request fails with HiveChannelClosedException (RemoteClosed or
    /// ConnectionLost), the host's request saw the close and stopped, and its decode gate is free.</summary>
    [AiTest(Timeout = 300_000, Heavy = true)]
    public async Task Hive_HostClosesMidStream_FailsBrowserRequest()
    {
        string model = await AssignedModelAsync();
        var link = await ConnectAsync(await DeviceAsync());
        try
        {
            var count = new[] { new AiChatMessage("user", "Count from 1 to 300, separated by commas.") };
            var longOptions = new AiGenerationOptions { Strategy = "greedy", Temperature = 0, MaxOutputTokens = 160 };
            var quiet = await WaitForAsync(s => s.GetProperty("active").GetInt32() == 0, TimeSpan.FromSeconds(10));
            Expect(quiet != null, "test setup: the host is still decoding an earlier request");
            int servedBefore = Served(quiet!.Value).Count;
            Task? closing = null;
            int deltas = 0;
            Exception? failed = null;
            try
            {
                await link.Client.ChatStreamAsync(model, count, longOptions,
                    _ => { if (++deltas == 8) closing = PostAsync("/hive-gate/close-sessions", new { }); }).WaitAsync(TimeSpan.FromSeconds(60));
            }
            catch (Exception ex) { failed = ex; }
            if (closing != null) await closing;
            Console.WriteLine($"[HiveM1] host closed mid-stream after {deltas} deltas: {failed?.GetType().Name}: {failed?.Message}");
            Expect(failed is HiveChannelClosedException && (failed.Message.Contains("RemoteClosed") || failed.Message.Contains("ConnectionLost")) && failed.Message.Contains("/api/chat"),
                $"the tab's request should fail with HiveChannelClosedException (RemoteClosed or ConnectionLost), got {failed?.GetType().Name}: {failed?.Message}");
            var st = await WaitForAsync(s => Served(s).Count > servedBefore, TimeSpan.FromSeconds(30));
            var rec = st == null ? (JsonElement?)null : Served(st.Value)[servedBefore];
            Expect(rec is { } r && r.GetProperty("channelClosed").GetBoolean() && r.GetProperty("framesSent").GetUInt32() < 160,
                $"the host's request should see its session close and stop ({rec})");
            Expect(await WaitForAsync(s => s.GetProperty("active").GetInt32() == 0, TimeSpan.FromSeconds(10)) != null, "the host's decode gate is still held 10 s after the close");
        }
        finally { await link.DisposeAsync(); }
    }

    // ------------------------------------------------------------------------------------------------ plumbing

    private sealed class HiveLink(SwarmConnector connector, HiveSwarmBinding binding) : IAsyncDisposable
    {
        public SwarmConnector Connector { get; } = connector;
        public HiveSwarmBinding Binding { get; } = binding;
        public HiveAiClient Client => Binding.Client!;
        public SwarmSession Session => Binding.Session;

        public async ValueTask DisposeAsync()
        {
            Session.Close();
            await Connector.DisposeAsync();
        }
    }

    /// <summary>A connector for <paramref name="key"/> through the gate's tracker; returns once the handshake gave a session (bound as a hive client, started).</summary>
    private async Task<HiveLink> ConnectAsync(SwarmKey key)
    {
        var info = await InfoAsync();
        var bound = new TaskCompletionSource<HiveSwarmBinding>(TaskCreationOptions.RunContinuationsAsynchronously);
        var failures = new List<string>();
        var connector = new SwarmConnector(_crypto, key, await VerifierAsync(_enrollment!), info.GetProperty("trackerUrl").GetString()!)
        {
            OnSession = s =>
            {
                // One session per test: a second one (a re-announce meeting the host again) is closed, unused.
                if (bound.Task.IsCompleted) { s.Close(); return Task.CompletedTask; }
                var b = HiveSwarmBinding.Connect(s);
                s.Start();
                bound.TrySetResult(b);
                return Task.CompletedTask;
            },
        };
        connector.OnHandshakeFailed += r => failures.Add($"{r.Failure}: {r.Detail}");
        try
        {
            await connector.StartAsync();
            var done = await Task.WhenAny(bound.Task, Task.Delay(45_000));
            if (done != bound.Task)
                throw new Exception($"no hive session with the desktop host within 45 s (handshake failures: {(failures.Count == 0 ? "none" : string.Join(" | ", failures))})");
            return new HiveLink(connector, await bound.Task);
        }
        catch
        {
            await connector.DisposeAsync();
            throw;
        }
    }

    /// <summary>This tab's device key, enrolled once per page: the gate signs a registry with it and the host's key as Workers.</summary>
    private async Task<SwarmKey> DeviceAsync()
    {
        if (_device != null && _enrollment != null) return _device;
        _device = await SwarmKey.GenerateAsync(_crypto);
        var e = await PostAsync("/hive-gate/enroll", new { devicePublicKey = B64(_device.PublicKey) });
        _enrollment = new Enrollment(
            Convert.FromBase64String(e.GetProperty("hiveId").GetString()!),
            Convert.FromBase64String(e.GetProperty("root").GetString()!),
            Convert.FromBase64String(e.GetProperty("registry").GetString()!));
        Console.WriteLine($"[HiveM1] enrolled device {B64(_device.PublicKey)[..12]}... in hive {B64(_enrollment.HiveId)[..12]}...");
        return _device;
    }

    private async Task<RegistryVerifier> VerifierAsync(Enrollment e)
    {
        var v = new RegistryVerifier(_crypto, e.HiveId, e.Root);
        var d = await v.AcceptAsync(e.Registry);
        if (d != RegistryDecision.Accepted) throw new Exception($"the owner-signed registry from the gate was rejected: {d}");
        return v;
    }

    private async Task<string> AssignedModelAsync()
    {
        var info = await InfoAsync();
        string? model = info.GetProperty("model").GetString();
        Expect(!string.IsNullOrEmpty(model), "this test needs the gate to have loaded a model (hive-m1-test without --no-model)");
        Expect(Strings((await StateAsync()).GetProperty("assigned")).Count > 0, $"the gate reports {model} but nothing is assigned on the host");
        return model!;
    }

    private Task<JsonElement> InfoAsync() => GetAsync("/hive-gate/info");
    private Task<JsonElement> StateAsync() => GetAsync("/hive-gate/state");

    private async Task<List<AiWireFrame>> DirectAsync(object request)
    {
        var r = await PostAsync("/hive-gate/direct", request);
        return r.GetProperty("frames").EnumerateArray().Select(f => AiWireFrame.FromJson(f.GetString()!)).ToList();
    }

    private async Task<JsonElement> GetAsync(string path)
    {
        using var resp = await _http.GetAsync(path);
        string text = await resp.Content.ReadAsStringAsync();
        if (!resp.IsSuccessStatusCode) throw new Exception($"GET {path}: {(int)resp.StatusCode} {text}");
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    private async Task<JsonElement> PostAsync(string path, object body)
    {
        using var content = new StringContent(JsonSerializer.Serialize(body, J), Encoding.UTF8, "application/json");
        using var resp = await _http.PostAsync(path, content);
        string text = await resp.Content.ReadAsStringAsync();
        if (!resp.IsSuccessStatusCode) throw new Exception($"POST {path}: {(int)resp.StatusCode} {text}");
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    /// <summary>Polls the host's state until <paramref name="condition"/> holds; null on timeout.</summary>
    private async Task<JsonElement?> WaitForAsync(Func<JsonElement, bool> condition, TimeSpan timeout)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            var s = await StateAsync();
            if (condition(s)) return s;
            if (clock.Elapsed > timeout) return null;
            await Task.Delay(250);
        }
    }

    private static JsonElement? HostSession(JsonElement state, string peerB64)
    {
        foreach (var s in state.GetProperty("sessions").EnumerateArray())
            if (s.GetProperty("peer").GetString() == peerB64) return s;
        return null;
    }

    private static int Refusals(JsonElement state)
        => state.GetProperty("handshakeFailures").EnumerateArray().Count(f => f.GetProperty("failure").GetString() == nameof(HandshakeFailure.PeerNotEnrolled));

    private static List<JsonElement> Served(JsonElement state) => state.GetProperty("served").EnumerateArray().ToList();

    private static List<string> Strings(JsonElement array) => array.EnumerateArray().Select(e => e.GetString() ?? "").ToList();

    private static string B64(byte[] b) => Convert.ToBase64String(b);

    /// <summary>A chat completion frame with its per-call fields (random id, created time) blanked, so two calls compare.</summary>
    private static string Mask(AiWireFrame f) => (f with
    {
        Data = f.Data == null ? null
            : Regex.Replace(Regex.Replace(f.Data, "\"id\":\"chatcmpl-[0-9a-f]+\"", "\"id\":\"chatcmpl-x\""), "\"created\":\\d+", "\"created\":0"),
    }).ToJson();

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

    private static void Expect(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }
}
