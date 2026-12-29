using System.Text.Json;
using SpawnDev.AI.Server;
using SpawnDev.ILGPU.ML.Hub;
using SpawnDev.SpawnJS.JSObjects;

namespace SpawnDev.AI.Demo.Tests;

/// <summary>
/// Pictures in a chat on a real browser's device: the browser reads the file (JPEG and WebP too, which .NET cannot), the model says what is on it, and a second question about it reads nothing again.
/// </summary>
/// <remarks>The small Qwen3.5 with its vision part, 0.7 GB. The pictures are drawn here, a circle in a known colour, all of one size, so that a mix-up of two shows.</remarks>
public sealed class ChatPictureTests
{
    private const string Model = "qwen3.5-0.8b-seeing", Repo = "unsloth/Qwen3.5-0.8B-GGUF";
    private const string Which = "What colour is the circle in this picture? Answer with one word.";
    private readonly IModelSource _source;
    private readonly HttpClient _http;
    private readonly AiWorkerServerOptions _options;
    private readonly AiWorkerClient _client;

    /// <summary>New instance.</summary>
    public ChatPictureTests(IModelSource source, HttpClient http, AiWorkerServerOptions options, AiWorkerClient client) => (_source, _http, _options, _client) = (source, http, options, client);

    private static async Task<byte[]> CircleAsync(string colour, string type, int wide = 256, int high = 256)
    {
        using var canvas = new OffscreenCanvas(wide, high);
        using var context = canvas.Get2DContext();
        context.FillStyle = "white";
        context.FillRect(0, 0, wide, high);
        context.FillStyle = colour;
        context.BeginPath();
        context.Arc(wide / 2, high / 2, high * 5 / 16, 0, Math.PI * 2);
        context.Fill();
        using var blob = await canvas.ConvertToBlob(new ConvertToBlobOptions { Type = type, Quality = 0.9f });
        using var buffer = await blob.ArrayBuffer();
        if (blob.Type != type) throw new Exception($"this browser writes {blob.Type}, not {type}: the test would prove nothing");
        return buffer.ReadBytes();
    }

    /// <summary>The picture is read while the user still types, in the worker as on a real page: the question then has only its own words to wait for.</summary>
    [AiTest(Heavy = true, Timeout = 1_800_000)]
    public async Task APictureIsReadWhileTheUserTypes()
    {
        const string Added = "added-seeing";
        await _client.RequestJsonAsync("POST", "/ai/models", JsonSerializer.Serialize(new { name = Added, repo = Repo, file = "Qwen3.5-0.8B-Q4_K_M.gguf", sizeBytes = 533_000_000, visionFile = "mmproj-F16.gguf", visionBytes = 205_000_000 }));
        await _client.RequestJsonAsync("POST", "/api/pull", JsonSerializer.Serialize(new { model = Added, stream = false }));
        var options = new AiGenerationOptions { MaxOutputTokens = 24, Temperature = 0 };
        AiChatMessage Show(byte[] file, string text) => new("user", text) { Pictures = [AiChatPicture.FromFile(file)] };
        async Task<(string Text, double First, AiChatUsage Usage)> Ask(byte[] file)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            string text = ""; double first = 0; AiChatUsage? usage = null;
            await _client.ChatStreamAsync(Added, [Show(file, Which)], options, d => { if (first == 0) first = clock.Elapsed.TotalMilliseconds; text += d; }, onUsage: u => usage = u, think: false);
            return (text, first, usage!);
        }
        // The size of a photo. Both ways once without counting: the load, and the kernels, which are others for a short rest of a prompt
        const int Wide = 1152, High = 864;
        await Ask(await CircleAsync("black", "image/png", Wide, High));
        var yellow = await CircleAsync("yellow", "image/png", Wide, High);
        await _client.ReadAheadAsync(Added, [Show(yellow, "")], options, think: false);
        await Ask(yellow);

        var without = await Ask(await CircleAsync("red", "image/png", Wide, High));
        var blue = await CircleAsync("blue", "image/jpeg", Wide, High);
        var ahead = await _client.ReadAheadAsync(Added, [Show(blue, "")], options, think: false);
        var with = await Ask(blue);
        Console.WriteLine($"[ChatPictureTests] first word {without.First:F0} ms without and {with.First:F0} ms with reading ahead; prompt {without.Usage.Timings?.PromptEvalMs:F0} and {with.Usage.Timings?.PromptEvalMs:F0} ms; {ahead}");
        if (ahead is not { Pictures: 1, Stopped: false } || ahead.PromptTokens < 500 || ahead.ReadTokens != ahead.PromptTokens) throw new Exception($"read ahead: {ahead}");
        if (!with.Text.Contains("blue", StringComparison.OrdinalIgnoreCase) || !without.Text.Contains("red", StringComparison.OrdinalIgnoreCase)) throw new Exception($"answers: '{without.Text}', '{with.Text}'");
        if (with.First > without.First / 2) throw new Exception($"the first word came after {with.First:F0} ms, and after {without.First:F0} without reading ahead");

        using var stop = new CancellationTokenSource();
        var green = await CircleAsync("green", "image/webp");
        var reading = _client.ReadAheadAsync(Added, [Show(green, "")], options, think: false, ct: stop.Token);
        stop.Cancel();
        try { var ended = await reading; if (!ended.Stopped) throw new Exception($"stopped at once, and it was read all the same: {ended}"); } catch (OperationCanceledException) { }
        var then = await Ask(green);
        if (!then.Text.Contains("green", StringComparison.OrdinalIgnoreCase)) throw new Exception($"after a stop: '{then.Text}'");
    }

    /// <summary>One circle after the other in every format, then both in one chat, then one by its id.</summary>
    [AiTest(Heavy = true, Timeout = 1_800_000)]
    public async Task AModelSeesWhatTheBrowserReads()
    {
        await RunAsync(true);      // the part that sees is fetched, and loaded with the model
        await RunAsync(null);      // it is here now, and loaded with the first picture
    }

    /// <summary>
    /// The way of a real page: it adds a model with its part that sees, pulls both, and asks the worker, which reads the pictures. The other tests answer in the page itself, and a worker is another place: it has no window
    /// (Worf, 2026-12-29: no picture was read in a worker, and no test here noticed).
    /// </summary>
    [AiTest(Heavy = true, Timeout = 1_800_000)]
    public async Task TheWorkerSeesWithAModelThatThePageAdded()
    {
        const string Added = "added-seeing";
        await _client.RequestJsonAsync("POST", "/ai/models", JsonSerializer.Serialize(new { name = Added, repo = Repo, file = "Qwen3.5-0.8B-Q4_K_M.gguf", sizeBytes = 533_000_000, visionFile = "mmproj-F16.gguf", visionBytes = 205_000_000 }));
        await _client.RequestJsonAsync("POST", "/api/pull", JsonSerializer.Serialize(new { model = Added, stream = false }));
        foreach (var (colour, type) in new[] { ("red", "image/png"), ("blue", "image/jpeg"), ("green", "image/webp") })
        {
            var answer = await _client.RequestJsonAsync("POST", "/api/chat", JsonSerializer.Serialize(new { model = Added, stream = false, think = false, options = new { num_predict = 24, temperature = 0 },
                messages = new[] { new { role = "user", content = Which, images = new[] { Convert.ToBase64String(await CircleAsync(colour, type)) } } } }));
            var said = JsonDocument.Parse(answer).RootElement.GetProperty("message").GetProperty("content").GetString() ?? "";
            if (!said.Contains(colour, StringComparison.OrdinalIgnoreCase)) throw new Exception($"{type} in the worker: '{said}', not {colour}");
        }
    }

    /// <summary>
    /// A model that was downloaded before versions knew of its part that sees. A picture downloads nothing and says what is missing, a pull brings it, and the next picture is seen although the model was in memory all the time.
    /// With <see cref="ModelSettings.Pictures"/> = true the load fetches it.
    /// </summary>
    [AiTest(Heavy = true, Timeout = 1_800_000)]
    public async Task AnOlderModelGetsItsPartThatSees()
    {
        var caching = (ICachingModelSource)_source;
        string eye = caching.CacheKey(Repo, "mmproj-F16.gguf"), red = Convert.ToBase64String(await CircleAsync("red", "image/png"));
        foreach (bool? pictures in new bool?[] { null, true })
        {
            await caching.Store.RemoveAsync(eye);
            var options = new AiWorkerServerOptions { VramBudgetBytes = _options.VramBudgetBytes, MaxSeqLen = 2048, HuggingFace = new(_http), SettingsFor = _ => new() { Pictures = pictures } };
            options.Models.Add(new(Model, Repo, "Qwen3.5-0.8B-Q4_K_M.gguf", 533_000_000));
            await using var server = new AiWorkerServer(_source, _http, options);
            async Task<(int Status, string Text)> Ask(string path, object body)
            {
                AiWireFrame? last = null;
                await server.HandleRequestAsync("POST", path, JsonSerializer.Serialize(body), f => { var frame = AiWireFrame.FromJson(f); if (frame.T is "json" or "text" or "error") last = frame; }, default);
                return (last?.Status ?? 0, last?.Data ?? "");
            }
            Task<(int Status, string Text)> Show() => Ask("/api/chat", new { model = Model, stream = false, think = false, options = new { num_predict = 24, temperature = 0 }, messages = new[] { new { role = "user", content = Which, images = new[] { red } } } });
            if (pictures == null)
            {
                var blind = await Show();
                if (blind.Status != 400 || !blind.Text.Contains("Pull the model again")) throw new Exception($"without the file: {blind}");
                if (await caching.Store.ExistsAsync(eye)) throw new Exception("a picture downloaded the file that nobody had agreed to");
                var pull = await Ask("/api/pull", new { model = Model, stream = false });
                if (pull.Status != 200 || !await caching.Store.ExistsAsync(eye)) throw new Exception($"the pull did not bring the file: {pull}");
            }
            var seen = await Show();
            if (seen.Status != 200 || !seen.Text.Contains("red", StringComparison.OrdinalIgnoreCase)) throw new Exception($"pictures = {pictures?.ToString() ?? "null"}, the file is there: {seen}");
            Console.WriteLine($"[ChatPictureTests] an older model, pictures = {pictures?.ToString() ?? "null"}: {seen.Text}");
        }
    }

    private async Task RunAsync(bool? pictures)
    {
        var options = new AiWorkerServerOptions { VramBudgetBytes = _options.VramBudgetBytes, MaxSeqLen = 2048, SettingsFor = _ => new() { Pictures = pictures } };
        options.Models.Add(new(Model, Repo, "Qwen3.5-0.8B-Q4_K_M.gguf", 533_000_000) { VisionFile = "mmproj-F16.gguf", VisionBytes = 205_000_000 });
        await using var server = new AiWorkerServer(_source, _http, options);

        async Task<JsonElement> Ask(string method, string path, object? body = null)
        {
            AiWireFrame? last = null;
            await server.HandleRequestAsync(method, path, body is null ? null : JsonSerializer.Serialize(body), f => { var frame = AiWireFrame.FromJson(f); if (frame.T is "json" or "text" or "error") last = frame; }, default);
            if (last is null || last.Status is < 200 or >= 300) throw new Exception($"{method} {path} -> {last?.Status}: {last?.Data}");
            return JsonDocument.Parse(string.IsNullOrEmpty(last.Data) ? "{}" : last.Data).RootElement;
        }
        async Task<string> Say(params object[] messages) => (await Ask("POST", "/api/chat", new { model = Model, stream = false, think = false, options = new { num_predict = 24, temperature = 0 }, messages }))
            .GetProperty("message").GetProperty("content").GetString() ?? "";
        object Show(string text, string image) => new { role = "user", content = text, images = new[] { image } };
        static void Expect(string answer, string colour, string what) { if (!answer.Contains(colour, StringComparison.OrdinalIgnoreCase)) throw new Exception($"{what}: '{answer}', not {colour}"); }

        byte[] red = await CircleAsync("red", "image/png"), blue = await CircleAsync("blue", "image/jpeg"), green = await CircleAsync("green", "image/webp");
        string Data(byte[] file) => Convert.ToBase64String(file);
        var words = await Say(new { role = "user", content = "What is the capital of France? Answer with one word." });
        Expect(words, "Paris", "a chat without pictures");
        var first = await Say(Show(Which, Data(red)));
        Expect(first, "red", "a PNG");
        var running = (await Ask("GET", $"/ai/models/settings?name={Uri.EscapeDataString(Model)}")).GetProperty("running");
        if (!running.GetProperty("pictures").GetBoolean()) throw new Exception($"it answered, but says it cannot see: {running}");
        Expect(await Say(Show(Which, Data(blue))), "blue", "a JPEG");
        Expect(await Say(Show(Which, Data(green))), "green", "a WebP");
        var two = await Say(Show(Which, Data(red)), new { role = "assistant", content = first }, Show("And in this one? Answer with one word.", Data(blue)));
        Expect(two, "blue", "the second of two");
        Expect(await Say(Show(Which, AiChatPicture.IdOf(green))), "green", "one by its id");
        Console.WriteLine($"[ChatPictureTests] pictures = {pictures?.ToString() ?? "null"}: {words} | {first} | {two} | {running}");
    }
}
