using SpawnDev.AI.Server;
using SpawnDev.ILGPU.WebGPU;
using SpawnDev.SpawnJS;
using SpawnDev.SpawnJS.WebWorkers;

namespace SpawnDev.AI.Demo.Tests;

/// <summary>A browser can end a worker that needs too much memory (Safari: a shared one with about 1.5 GB on the graphics card, found on 2027-01-01). The page heard nothing of it and waited for ever.</summary>
public sealed class EndedWorkerTests(WebWorkerService workers)
{
    /// <summary>Runs in the worker.</summary>
    public static void End() => SpawnJSRuntime.Instance.CallVoid("close");

    /// <summary>An answer under way ends with an error that says why, and the next question is answered by a new worker.</summary>
    [AiTest(Heavy = true, Timeout = 600_000)]
    public async Task AnAnswerEndsWithItsWorker_AndTheNextHasANewOne()
    {
        var client = new AiWorkerClient(workers) { SharedWorkerName = "ended-worker-test", PreferSharedWorker = true, SharedWorkerInSafari = true };
        if (!client.UsesSharedWorker) throw new SkipTestException("no shared workers here");
        int gone = 0, events = 0; client.OnWorkerGone += () => gone++; await client.InitAsync();
        using var second = await workers.GetSharedWebWorker(client.SharedWorkerName) ?? throw new Exception("no second connection");
        const string Body = """{"model":"smollm2:360m-instruct-q8_0","stream":true,"options":{"num_predict":400,"temperature":0},"messages":[{"role":"user","content":"Once upon a time"}]}""";
        var frames = new List<AiWireFrame>(); Task? ending = null;
        var asked = client.SendAsync("POST", "/api/chat", Body, f =>
        {
            frames.Add(f); if (f.T is "raw" or "event") events++;
            if (events == 3) ending ??= second.Run(() => End());
        });
        if (await Task.WhenAny(asked, Task.Delay(120_000)) != asked) throw new Exception($"the page still waits; {events} parts came, the worker {(ending == null ? "was not" : "was")} told to end");
        await asked;
        if (ending == null || frames.Count(f => f is { T: "error", Name: AiWireFrame.WorkerGone, Status: 500 }) != 1 || frames[^1].T != "end") throw new Exception($"after {events} parts: " + string.Join("; ", frames.TakeLast(3).Select(f => $"{f.T} {f.Name} {f.Status} {f.Data}")));
        if (gone != 1 || client.Ready) throw new Exception($"the app was told {gone} times, ready: {client.Ready}");
        var next = await client.RequestJsonAsync("POST", "/api/chat", Body.Replace("\"stream\":true", "\"stream\":false").Replace("400", "20"));
        if (!next.Contains("\"content\"") || !client.Ready) throw new Exception("no answer from the new worker: " + next);
        using var third = await workers.GetSharedWebWorker(client.SharedWorkerName); _ = third?.Run(() => End()); await Task.Delay(500);      // (it still answers the connection)
    }

    /// <summary>Runs in the worker: as in Safari 26 its graphics device is taken, and it gets none any more.</summary>
    public static void TakeTheDevice([FromServices] IAiWorkerApi server)
    {
        SpawnJSRuntime.Instance.CallVoid("eval", "GPU.prototype.requestAdapter = () => Promise.resolve(null); 0"); AiWorkerServer.NewDevicePatience = TimeSpan.FromSeconds(1);
        ((WebGPUAccelerator)((AiWorkerServer)server).Inside!.Value.Device).NativeAccelerator.NativeDevice!.Destroy();
    }

    /// <summary>A worker of the page's own that lost its device for good is replaced: the question says so, the next one is answered, and the app has nothing to do. So with calls that are no requests.</summary>
    [AiTest(Heavy = true, Timeout = 600_000)]
    public async Task AWorkerWithoutADeviceIsReplaced()
    {
        using var client = new Own(workers); int gone = 0, device = 0; client.It.OnWorkerGone += () => gone++; client.It.OnDeviceGone += () => device++;
        const string Body = """{"model":"smollm2:360m-instruct-q8_0","stream":false,"options":{"num_predict":20,"temperature":0},"messages":[{"role":"user","content":"Once upon a time"}]}""";
        string first = await client.It.RequestJsonAsync("POST", "/api/chat", Body);
        for (int round = 1; round <= 2; round++)
        {
            await client.It.Worker!.Run(() => TakeTheDevice(default!)); var frames = new List<AiWireFrame>(); string direct = "";
            if (round == 1) await client.It.SendAsync("POST", "/api/chat", Body, frames.Add);
            else try { await client.It.TranscribeAsync(new float[16_000], 16_000, new AiTranscribeOptions()); } catch (AiWorkerGoneException) { direct = "gone"; } catch (Exception ex) { direct = $"{ex.GetType().Name}: {ex.Message}"; }
            if (round == 1 ? frames is not [{ T: "error", Name: AiWireFrame.WorkerGone }, { T: "end" }] : direct != "gone") throw new Exception($"round {round}: {direct} " + string.Join("; ", frames.Select(f => f.ToJson())));
            if (gone != round || device != 0 || client.It.Ready || client.It.DeviceGone) throw new Exception($"round {round}: told of {gone} ended workers and {device} lost devices, ready: {client.It.Ready}");
            string next = await client.It.RequestJsonAsync("POST", "/api/chat", Body); static string Said(string json) => System.Text.Json.JsonDocument.Parse(json).RootElement.GetProperty("message").GetProperty("content").GetString()!;
            if (Said(next) != Said(first) || Said(first).Length == 0) throw new Exception($"round {round}: '{Said(next)}' after it, '{Said(first)}' before");
        }
    }

    /// <summary>A page that the browser keeps for a return gives its own worker up, and after the return the next question is answered by a new one. A page that is not kept changes nothing (it is over), nor does a worker that all tabs share.</summary>
    [AiTest(Heavy = true, Timeout = 600_000)]
    public async Task APageThatIsKeptGivesItsWorkerUp()
    {
        static void Leave(bool kept) => SpawnJSRuntime.Instance.CallVoid("eval", $"dispatchEvent(new PageTransitionEvent('pagehide', {{ persisted: {(kept ? "true" : "false")} }})); 0");
        using var client = new Own(workers); int gone = 0; client.It.OnWorkerGone += () => gone++;
        const string Body = """{"model":"smollm2:360m-instruct-q8_0","stream":false,"options":{"num_predict":20,"temperature":0},"messages":[{"role":"user","content":"Once upon a time"}]}""";
        string first = await client.It.RequestJsonAsync("POST", "/api/chat", Body); var worker = client.It.Worker; if (!first.Contains("\"content\"")) throw new Exception("no answer: " + first);
        Leave(false); if (gone != 0 || !ReferenceEquals(worker, client.It.Worker)) throw new Exception("the worker of a page that is not kept was ended");
        Leave(true); if (gone != 1 || client.It.Worker != null || client.It.Ready) throw new Exception($"the page is kept: told {gone} times, worker {(client.It.Worker == null ? "gone" : "there")}, ready: {client.It.Ready}");
        string next = await client.It.RequestJsonAsync("POST", "/api/chat", Body); if (!next.Contains("\"content\"") || !client.It.Ready || ReferenceEquals(worker, client.It.Worker)) throw new Exception("no answer from a new worker: " + next);
        var shared = new AiWorkerClient(workers) { SharedWorkerName = "kept-page-test", PreferSharedWorker = true, SharedWorkerInSafari = true }; if (!shared.UsesSharedWorker) return;
        int lost = 0; shared.OnWorkerGone += () => lost++; await shared.InitAsync(); Leave(true); bool there = shared.Worker != null && lost == 0;
        using var last = await workers.GetSharedWebWorker(shared.SharedWorkerName); _ = last?.Run(() => End()); await Task.Delay(500);
        if (!there) throw new Exception("a worker that other tabs use was given up");
    }

    private sealed class Own(WebWorkerService workers) : IDisposable
    {
        public AiWorkerClient It { get; } = new(workers) { PreferSharedWorker = false };
        public void Dispose() => It.Worker?.Dispose();
    }

    /// <summary>Which browsers give every page a worker of its own.</summary>
    [AiTest]
    public Task SafariIsRecognized()
    {
        const string Safari = "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/26.4 Safari/605.1.15", Phone = "Mozilla/5.0 (iPhone; CPU iPhone OS 18_7 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) CriOS/143.0.0.0 Mobile/15E148 Safari/604.1",
            Chrome = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/143.0.0.0 Safari/537.36", Firefox = "Mozilla/5.0 (Windows NT 10.0; Win64; x64; rv:145.0) Gecko/20100101 Firefox/145.0";
        if (!AiWorkerClient.InSafari(Safari) || !AiWorkerClient.InSafari(Phone) || AiWorkerClient.InSafari(Chrome) || AiWorkerClient.InSafari(Firefox) || AiWorkerClient.InSafari(null)) throw new Exception("a browser was taken for another");
        return Task.CompletedTask;
    }
}
