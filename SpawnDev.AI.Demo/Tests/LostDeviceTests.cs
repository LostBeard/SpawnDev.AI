using System.Text.Json;
using ILGPU.Runtime;
using SpawnDev.AI.Server;
using SpawnDev.ILGPU.ML.Hub;
using SpawnDev.ILGPU.WebGPU;

namespace SpawnDev.AI.Demo.Tests;

/// <summary>A browser can take the graphics device away from a page (seen on an iPhone 17, 2026-12-31: every later question failed). The worker's server then has to go on with a new one.</summary>
public sealed class LostDeviceTests(IModelSource source, HttpClient http)
{
    private const string Model = "qwen3:0.6b-q8_0";

    private AiWorkerServer Server(bool watches)
    {
        var options = new AiWorkerServerOptions { MaxSeqLen = 1024, VramBudgetBytes = 1_200_000_000 };
        options.Models.Add(new(Model, "Qwen/Qwen3-0.6B-GGUF", "Qwen3-0.6B-Q8_0.gguf", 639_000_000));
        return new AiWorkerServer(source, http, options) { WatchesDevice = watches };
    }

    private static async Task<(string Said, string Problem)> AskAsync(AiWorkerServer server)
    {
        string text = "", problem = "";
        await server.HandleRequestAsync("POST", "/api/chat", JsonSerializer.Serialize(new
        {
            model = Model, stream = false, think = false, options = new { num_predict = 24, temperature = 0 },
            messages = new[] { new { role = "user", content = "What is the capital of France? Answer with one word." } },
        }), f => { var frame = AiWireFrame.FromJson(f); if (frame.T == "error" || frame.Status >= 400) problem = $"{frame.Status}: {frame.Data}"; else text += frame.Data; }, default);
        return problem.Length > 0 ? ("", problem) : (JsonDocument.Parse(text).RootElement.GetProperty("message").GetProperty("content").GetString() ?? "", "");
    }

    private static void Destroy(AiWorkerServer server)
    {
        if (server.Inside?.Device is not WebGPUAccelerator { NativeAccelerator.NativeDevice: { } gpu }) throw new SkipTestException("no WebGPU device");
        gpu.Destroy();
    }

    /// <summary>The browser says that the device is gone: the next question is answered on a new one, and the one after that needs none.</summary>
    [AiTest(Heavy = true, Timeout = 900_000)]
    public async Task ALostDeviceIsReplaced()
    {
        await using var server = Server(watches: true);
        var first = await AskAsync(server);
        if (!first.Said.Contains("Paris")) throw new Exception($"no right answer before: {first}");
        Destroy(server); await Task.Delay(500);
        for (int i = 0; i < 2; i++)
        {
            var next = await AskAsync(server);
            if (next.Said != first.Said) throw new Exception($"question {i + 1} on the new device: '{next.Said}' {next.Problem}, before '{first.Said}'");
        }
        if (server.DevicesReplaced != 1) throw new Exception($"{server.DevicesReplaced} devices replaced instead of 1");
    }

    /// <summary>A question that is being answered when the device goes ends with an error, soon, and does not wait for ever. The next one is answered.</summary>
    [AiTest(Heavy = true, Timeout = 900_000)]
    public async Task AQuestionUnderWayEndsWithItsDevice()
    {
        await using var server = Server(watches: true);
        var first = await AskAsync(server);
        if (!first.Said.Contains("Paris")) throw new Exception($"no right answer before: {first}");
        string problem = ""; int pieces = 0, ends = 0; var writing = new TaskCompletionSource();
        var asked = server.HandleRequestAsync("POST", "/api/chat", JsonSerializer.Serialize(new
        {
            model = Model, stream = true, think = false, options = new { num_predict = 700, temperature = 0 }, messages = new[] { new { role = "user", content = "Count from 1 to 300, one number per line." } },
        }), f =>
        {
            var frame = AiWireFrame.FromJson(f);
            if (frame.T == "end") ends++; else if (frame.T == "error" || frame.Data?.Contains("\"error\"") == true) problem = frame.Data ?? "?"; else if (++pieces == 20) writing.TrySetResult();
        }, default);
        if (await Task.WhenAny(writing.Task, asked, Task.Delay(120_000)) != writing.Task) throw new Exception($"no long answer to interrupt: {pieces} pieces, {problem}");
        Destroy(server);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        if (await Task.WhenAny(asked, Task.Delay(20_000)) != asked) throw new Exception($"the question still waits after 20 s, {pieces} pieces");
        await asked;
        Console.WriteLine($"[LostDeviceTests] ended {clock.ElapsedMilliseconds} ms after its device, {pieces} pieces: {problem}");
        if (problem.Length == 0 || ends != 1) throw new Exception($"no error was told, or the end not once: '{problem}', {ends} ends");
        var next = await AskAsync(server);
        if (next.Said != first.Said || server.DevicesReplaced != 1) throw new Exception($"after it: '{next.Said}' {next.Problem}, {server.DevicesReplaced} devices replaced");
    }

    /// <summary>Chrome fails what waits for a lost device. Safari on an iPhone never answers: the question has to end all the same, once, and what its work still writes later is not passed on.</summary>
    [AiTest(Heavy = true, Timeout = 900_000)]
    public async Task AQuestionThatWouldWaitForEverEnds()
    {
        await using var server = Server(watches: true);
        await server.GetStatusAsync();
        var never = new TaskCompletionSource(); server.Hold = never.Task;
        var frames = new List<AiWireFrame>();
        var asked = server.HandleRequestAsync("GET", "/api/tags", null, f => frames.Add(AiWireFrame.FromJson(f)), default);
        await Task.Delay(200);
        if (asked.IsCompleted) throw new Exception("the request did not wait: this test would prove nothing");
        server.Hold = null;        // the second try does not wait
        Destroy(server);
        if (await Task.WhenAny(asked, Task.Delay(20_000)) != asked) throw new Exception("the request still waits after 20 s");
        await asked;
        if (frames is not [{ T: "json", Status: 200 }, { T: "end" }]) throw new Exception($"not one answer and one end: {string.Join(" | ", frames.Select(f => f.ToJson()))}");
        never.SetResult(); await Task.Delay(500);
        if (frames.Count != 2) throw new Exception($"written after the end: {string.Join(" | ", frames.Select(f => f.ToJson()))}");
        var next = await AskAsync(server);
        if (!next.Said.Contains("Paris") || server.DevicesReplaced != 1) throw new Exception($"after it: '{next.Said}' {next.Problem}, {server.DevicesReplaced} devices replaced");
    }

    /// <summary>The browser says nothing: the question that meets the dead device is asked again on a new one by itself, and its caller sees an answer only.</summary>
    [AiTest(Heavy = true, Timeout = 900_000)]
    public async Task ADeviceThatDiedUnseenCostsNoQuestion()
    {
        await using var server = Server(watches: false);
        var first = await AskAsync(server);
        if (!first.Said.Contains("Paris")) throw new Exception($"no right answer before: {first}");
        Destroy(server);
        for (int i = 0; i < 2; i++)
        {
            var next = await AskAsync(server);
            if (next.Said != first.Said) throw new Exception($"question {i + 1} after it: '{next.Said}' {next.Problem}, before '{first.Said}'");
        }
        if (server.DevicesReplaced != 1) throw new Exception($"{server.DevicesReplaced} devices replaced instead of 1");
    }

    /// <summary>After a loss a browser may need some seconds. The server waits for WebGPU and takes no other backend. If it does not come back, as in Safari 26, every request says so, and only the first one waits.</summary>
    [AiTest(Heavy = true, Timeout = 900_000)]
    public async Task ANewDeviceIsWaitedFor()
    {
        var js = SpawnDev.SpawnJS.SpawnJSRuntime.Instance!;
        await using var server = Server(watches: true);
        var first = await AskAsync(server);
        if (!first.Said.Contains("Paris")) throw new Exception($"no right answer before: {first}");
        var patience = AiWorkerServer.NewDevicePatience;
        js.CallVoid("eval", "globalThis.__adapter = GPU.prototype.requestAdapter; globalThis.__none = 0; GPU.prototype.requestAdapter = function (...a) { return Date.now() < globalThis.__none ? Promise.resolve(null) : globalThis.__adapter.apply(this, a); }; 0");
        try
        {
            js.CallVoid("eval", "globalThis.__none = Date.now() + 3000; 0");
            Destroy(server); await Task.Delay(300);
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var next = await AskAsync(server);
            if (next.Said != first.Said || server.Inside?.Device is not WebGPUAccelerator) throw new Exception($"with WebGPU back after 3 s: '{next.Said}' {next.Problem} on {server.Inside?.Device.AcceleratorType}");
            if (clock.ElapsedMilliseconds < 2_000) throw new Exception($"answered after {clock.ElapsedMilliseconds} ms: WebGPU was not gone, and this test proves nothing");
            js.CallVoid("eval", "globalThis.__none = Date.now() + 3600000; 0");
            AiWorkerServer.NewDevicePatience = TimeSpan.FromSeconds(2);
            Destroy(server); await Task.Delay(300);
            var none = await AskAsync(server);
            if (!none.Problem.Contains("Reload the page")) throw new Exception($"without WebGPU: '{none.Said}' '{none.Problem}'");
            clock.Restart(); var frames = new List<AiWireFrame>();
            for (int i = 0; i < 3; i++) await server.HandleRequestAsync("GET", "/api/tags", null, f => frames.Add(AiWireFrame.FromJson(f)), default);
            if (frames.Count(f => f is { T: "error", Name: AiWireFrame.DeviceGone }) != 3 || frames.Count != 6) throw new Exception($"the app cannot see why: {string.Join(" | ", frames.Select(f => f.ToJson()))}");
            if (clock.ElapsedMilliseconds > 1_500) throw new Exception($"3 more requests without WebGPU took {clock.ElapsedMilliseconds} ms");
            js.CallVoid("eval", "globalThis.__none = 0; 0");
            var last = await AskAsync(server);
            if (last.Said != first.Said) throw new Exception($"with WebGPU again: '{last.Said}' {last.Problem}");
        }
        finally { AiWorkerServer.NewDevicePatience = patience; js.CallVoid("eval", "GPU.prototype.requestAdapter = globalThis.__adapter; 0"); }
    }

    /// <summary>
    /// As on an iPhone 17 (Worf, 2026-12-31): the request fails before the browser says that the device is gone, reading back from it never ends, and another request takes the new device first. The request is done again all the same.
    /// </summary>
    [AiTest(Heavy = true, Timeout = 900_000)]
    public async Task ARequestThatFailsBeforeTheBrowserSaysSoIsDoneAgain()
    {
        var js = SpawnDev.SpawnJS.SpawnJSRuntime.Instance!;
        await using var server = Server(watches: true);
        await server.GetStatusAsync();
        var broken = new TaskCompletionSource(); server.Hold = broken.Task;
        var frames = new List<AiWireFrame>();
        var asked = server.HandleRequestAsync("GET", "/api/tags", null, f => frames.Add(AiWireFrame.FromJson(f)), default);
        await Task.Delay(200); server.Hold = null;
        js.CallVoid("eval", "globalThis.__map = GPUBuffer.prototype.mapAsync; GPUBuffer.prototype.mapAsync = function () { return new Promise(() => { }); }; 0");
        try
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            broken.SetException(new Exception("Unable to make shader module."));
            await Task.Delay(300);
            if (asked.IsCompleted || frames.Count > 0) throw new Exception("the request was not looked into: this test would prove nothing");
            Destroy(server);
            var other = server.HandleRequestAsync("GET", "/api/tags", null, _ => { }, default);
            await Task.WhenAny(Task.WhenAll(asked, other), Task.Delay(8_000));
            if (!asked.IsCompleted || !other.IsCompleted) throw new Exception($"still waiting after {clock.ElapsedMilliseconds} ms");
            if (frames is not [{ T: "json", Status: 200 }, { T: "end" }]) throw new Exception($"not one answer and one end: {string.Join(" | ", frames.Select(f => f.ToJson()))}");
            if (server.DevicesReplaced != 1) throw new Exception($"{server.DevicesReplaced} devices replaced instead of 1");
        }
        finally { js.CallVoid("eval", "GPUBuffer.prototype.mapAsync = globalThis.__map; 0"); }
    }

    /// <summary>A request that fails on a good device costs nothing: the model stays.</summary>
    [AiTest(Heavy = true, Timeout = 900_000)]
    public async Task AFailedRequestKeepsAGoodDevice()
    {
        await using var server = Server(watches: true);
        if (!(await AskAsync(server)).Said.Contains("Paris")) throw new Exception("no right answer before");
        var device = server.Inside!.Value.Device;
        server.Doubt();
        if (!(await AskAsync(server)).Said.Contains("Paris")) throw new Exception("no right answer after");
        if (server.DevicesReplaced != 0 || !ReferenceEquals(device, server.Inside!.Value.Device)) throw new Exception("a good device was replaced");
    }
}
