using SpawnDev.AI.Server;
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
