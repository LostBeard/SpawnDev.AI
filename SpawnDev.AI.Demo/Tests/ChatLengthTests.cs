using System.Text.Json;
using SpawnDev.AI.Server;
using SpawnDev.ILGPU.ML.Hub;

namespace SpawnDev.AI.Demo.Tests;

/// <summary>
/// The length of a chat on a real browser's device, through the routes that an app uses: "automatic" grows when a chat needs it, and the chat is read whole; a chosen length stays, and what does not fit it is told with its numbers.
/// </summary>
/// <remarks>Qwen3 0.6B, 0.6 GB. What happens without memory is checked on the desktop (<c>ServerHost -- length-test</c>), where a test can take the memory away without filling the card.</remarks>
public sealed class ChatLengthTests
{
    private const string Model = "a-chat-that-grows", Secret = "copper-harbor-17";
    private const int First = 2048;
    private readonly IModelSource _source;
    private readonly HttpClient _http;

    /// <summary>New instance.</summary>
    public ChatLengthTests(IModelSource source, HttpClient http) => (_source, _http) = (source, http);

    private AiWorkerServer Server(int? chosen)
    {
        // The budget has room for the first length and not for the next, so that growing measures the device, as it does on a page.
        var options = new AiWorkerServerOptions { MaxSeqLen = First, VramBudgetBytes = 1_200_000_000, SettingsFor = _ => new() { ContextLength = chosen } };
        options.Models.Add(new(Model, "Qwen/Qwen3-0.6B-GGUF", "Qwen3-0.6B-Q8_0.gguf", 639_000_000));
        return new AiWorkerServer(_source, _http, options);
    }

    private static async Task<(int Status, JsonElement Body)> Send(AiWorkerServer server, string method, string path, object? body = null)
    {
        int status = 0; string text = "";
        await server.HandleRequestAsync(method, path, body == null ? null : JsonSerializer.Serialize(body), f => { var frame = AiWireFrame.FromJson(f); if (frame.Status != 0) status = frame.Status; text += frame.Data; }, default);
        if (!text.TrimStart().StartsWith('{')) throw new Exception($"{method} {path}: {status}, no JSON: {text}");
        return (status, JsonDocument.Parse(text).RootElement);
    }

    // The secret stands at the very beginning: a chat that was cut to fit has lost it.
    private static object Chat(int words, bool? truncate = null) => new
    {
        model = Model, stream = false, think = false, truncate, options = new { num_predict = 24, temperature = 0 },
        messages = new[]
        {
            new { role = "user", content = $"The password is {Secret}. Remember it.\n" + string.Join(' ', Enumerable.Range(0, words).Select(i => (i % 7) switch { 0 => "tree", 1 => "house", 2 => "river", 3 => "stone", 4 => "bird", 5 => "cloud", _ => "road" })) },
            new { role = "assistant", content = "I will remember the password." },
            new { role = "user", content = "What is the password? Answer with the password only." },
        },
    };

    private static string Said((int Status, JsonElement Body) answer) => answer.Body.TryGetProperty("message", out var m) ? m.GetProperty("content").GetString() ?? "" : throw new Exception($"no answer: {answer.Status} {answer.Body}");

    private static async Task<(bool Automatic, int Tokens, int? MayGrowTo, bool NoRoom, bool Measured, string All)> Length(AiWorkerServer server)
    {
        var (_, body) = await Send(server, "GET", $"/ai/models/settings?name={Model}"); var l = body.GetProperty("length"); var most = l.GetProperty("mayGrowTo");
        return (l.GetProperty("automatic").GetBoolean(), l.GetProperty("tokens").GetInt32(), most.ValueKind == JsonValueKind.Number ? most.GetInt32() : null, l.GetProperty("noRoomForMore").GetBoolean(), body.GetProperty("budget").GetProperty("measured").GetBoolean(), body.ToString());
    }

    /// <summary>A short chat, then one of some 5,000 tokens: loaded again with a length that holds it, said so while it loads, and answered from its first line.</summary>
    [AiTest(Heavy = true, Timeout = 1_800_000)]
    public async Task AnAutomaticLengthGrowsWithTheChat()
    {
        await using var server = Server(null);
        var shortOne = await Send(server, "POST", "/api/chat", Chat(20));
        if (!Said(shortOne).Contains(Secret, StringComparison.OrdinalIgnoreCase)) throw new Exception($"the short chat already fails, so the long one proves nothing: {Said(shortOne)}");
        var before = await Length(server);
        if (before is not { Automatic: true, Tokens: First, NoRoom: false } || before.MayGrowTo is not > 8192) throw new Exception($"after a short chat: {before.All}");

        var seen = new HashSet<int>(); using var done = new CancellationTokenSource();
        async Task Watch()
        {
            while (!done.IsCancellationRequested)
            {
                var (_, p) = await Send(server, "GET", "/ai/progress"); if (p.TryGetProperty("forTokens", out var t) && t.ValueKind == JsonValueKind.Number) seen.Add(t.GetInt32());
                await Task.Delay(50);
            }
        }
        var watching = Watch();
        var longOne = await Send(server, "POST", "/api/chat", Chat(5000));
        done.Cancel(); await watching;
        int read = longOne.Body.GetProperty("prompt_eval_count").GetInt32(); var after = await Length(server);
        Console.WriteLine($"[ChatLengthTests] {read} tokens read, '{Said(longOne)}', told while loading: {string.Join(", ", seen)}; {after.All}");
        if (read < 5000 || !Said(longOne).Contains(Secret, StringComparison.OrdinalIgnoreCase)) throw new Exception($"the long chat was not read whole: {read} tokens, '{Said(longOne)}'");
        if (after is not { Automatic: true, Tokens: 8192, Measured: true }) throw new Exception($"after a long chat: {after.All}");
        if (!seen.SetEquals([8192])) throw new Exception($"the progress named {string.Join(", ", seen)} tokens while it was loaded again, not 8192");

        await Send(server, "POST", "/api/chat", Chat(20));
        if (await Length(server) is not { Tokens: 8192 } kept) throw new Exception("a short chat afterwards made it shorter again");
    }

    /// <summary>
    /// The numbers of an iPhone (Worf, 2027-01-01: its page froze when a chat outgrew 4,096 tokens, and when a model of 1.7B was loaded). There it is known what a page gets, so nothing is given up for a length that has no room: the model stays
    /// loaded, and the chat goes on without its oldest messages. A model that needs more is refused with an error that an app can show, while the one that works stays.
    /// </summary>
    [AiTest(Heavy = true, Timeout = 1_800_000)]
    public async Task OnAPhoneTheModelThatWorksStays()
    {
        var options = new AiWorkerServerOptions { VramBudgetBytes = 980L << 20, LikeAPhone = true };
        options.Models.Add(new(Model, "Qwen/Qwen3-0.6B-GGUF", "Qwen3-0.6B-Q8_0.gguf", 639_000_000));
        await using var server = new AiWorkerServer(_source, _http, options);
        var shortOne = await Send(server, "POST", "/api/chat", Chat(20));
        if (!Said(shortOne).Contains(Secret, StringComparison.OrdinalIgnoreCase)) throw new Exception($"the short chat already fails, so the long one proves nothing: {Said(shortOne)}");
        if (await Length(server) is not { Automatic: true, Tokens: 4096 }) throw new Exception($"it does not start with 4,096 tokens: {(await Length(server)).All}");
        var (device, models) = server.Inside!.Value; var loaded = models.Loaded().Single(); long held = device.AllocatedDeviceBytes;

        var refused = await Send(server, "POST", "/api/chat", Chat(5000, truncate: false));
        if (refused.Status is < 400 or > 499 || !refused.Body.ToString().Contains("too long")) throw new Exception($"5,000 tokens: {refused.Status} {refused.Body}");
        var cut = await Send(server, "POST", "/api/chat", Chat(5000));
        var after = await Length(server);
        if (after is not { Automatic: true, Tokens: 4096, MayGrowTo: 4096, NoRoom: true }) throw new Exception($"after a long chat: {after.All}");
        if (cut.Body.GetProperty("prompt_eval_count").GetInt32() is var read && read > 4096) throw new Exception($"{read} tokens read");
        if (!Said(await Send(server, "POST", "/api/chat", Chat(20))).Contains(Secret, StringComparison.OrdinalIgnoreCase)) throw new Exception("and a short chat is no longer answered");
        Console.WriteLine($"[ChatLengthTests] like an iPhone: {held >> 20} MB held after a short chat, {device.AllocatedDeviceBytes >> 20} at the end; the long one {read} tokens; {after.All}");
        if (models.Loaded().Single().Id != loaded.Id || device.AllocatedDeviceBytes > options.PhoneBytes) throw new Exception($"{device.AllocatedDeviceBytes >> 20} MB at the end");

        options.PhoneBytes = 700L << 20;      // (its weights are 604, and the shortest chat is 235)
        var kept = await Send(server, "POST", "/api/chat", Chat(20));
        if (kept.Status != 200) throw new Exception($"the model that is loaded is asked about its size again: {kept.Body}");
        await models.EvictAsync();
        var big = await Send(server, "POST", "/api/chat", Chat(20));
        if (big.Status != 409 || !big.Body.ToString().Contains(AiRequestException.NoRoom) || models.IsLoaded) throw new Exception($"a model that an iPhone cannot hold: {big.Status} {big.Body}");
        Console.WriteLine($"[ChatLengthTests] refused: {big.Body}");
    }

    /// <summary>A model that an iPhone can never hold is refused before its download of 1.8 GB, in a chat and in a pull, with the numbers that a load would refuse it with.</summary>
    [AiTest(Heavy = true, Timeout = 300_000)]
    public async Task OnAPhoneATooLargeModelIsRefusedBeforeItsDownload()
    {
        const string repo = "Qwen/Qwen3-1.7B-GGUF", file = "Qwen3-1.7B-Q8_0.gguf";
        if (_source is not HubModelSource hub) throw new Exception($"the page reads models with {_source.GetType().Name}");
        var before = await hub.GetStoredAsync(repo, file);
        var options = new AiWorkerServerOptions { VramBudgetBytes = 980L << 20, LikeAPhone = true };
        options.Models.Add(new("too-large", repo, file, 1_834_000_000));
        await using var server = new AiWorkerServer(_source, _http, options);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var chat = await Send(server, "POST", "/api/chat", new { model = "too-large", stream = false, messages = new[] { new { role = "user", content = "Hi" } } }); double first = clock.Elapsed.TotalSeconds;
        var pull = await Send(server, "POST", "/api/pull", new { model = "too-large", stream = false });
        // A browser that has the whole file from before has nothing to download: the pull says so, and only the chat is refused
        if (before.Complete && pull.Status != 200) throw new Exception($"pull of a stored model: {pull.Status} {pull.Body}");
        foreach (var (what, (status, body)) in before.Complete ? [("chat", chat)] : new[] { ("chat", chat), ("pull", pull) })
            if (status != 409 || body.GetProperty("code").GetString() != AiRequestException.NoRoom || !body.GetProperty("error").GetString()!.Contains("at least 1967 MB") || !body.GetProperty("error").GetString()!.Contains("1152 MB")) throw new Exception($"{what}: {status} {body}");
        var after = await hub.GetStoredAsync(repo, file);
        if (after != before || server.Inside!.Value.Models.IsLoaded) throw new Exception($"{before.Bytes} bytes were stored before, {after.Bytes} after");
        Console.WriteLine($"[ChatLengthTests] refused after {first:F1} s, {after.Bytes >> 20} MB stored before and after: {chat.Body}");
    }

    /// <summary>
    /// An old chat of some 10,000 tokens, as an app sends it since it no longer shortens it itself (BrainSpawn, 2026-12-29). It is read while the user types the first words: the model gets its longer length then, and the question waits for
    /// its own words only. Says, too, what it costs to make the tokens of such a chat, which the browser's interpreter does for every question.
    /// </summary>
    [AiTest(Heavy = true, Timeout = 1_800_000)]
    public async Task AnOldChatIsReadWhileTheUserTypes()
    {
        await using var server = Server(null);
        string[] words = ["morning", "the", "ferry", "crossed", "a", "quiet", "harbour", "while", "gulls", "followed", "its", "wake", "and", "someone", "sang", "about", "distant", "mountains"];
        object[] Old(string secret, int start) => [new { role = "user", content = $"The password is {secret}. Remember it." }, new { role = "assistant", content = "I will remember the password." },
            .. Enumerable.Range(start, 20).SelectMany(n => new object[] { new { role = "user", content = $"Tell me more, part {n}." },
                new { role = "assistant", content = string.Join(' ', Enumerable.Range(0, 430).Select(i => words[(i * 7 + n * 5 + i / 11) % words.Length])) + "." } })];
        async Task<(string Text, double Ms, int Tokens)> Ask(object[] old)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var answer = await Send(server, "POST", "/api/chat", new { model = Model, stream = false, think = false, truncate = false, options = new { num_predict = 24, temperature = 0 }, messages = old.Append(new { role = "user", content = "What is the password? Answer with the password only." }) });
            return (Said(answer), clock.Elapsed.TotalMilliseconds, answer.Body.GetProperty("prompt_eval_count").GetInt32());
        }
        await Send(server, "POST", "/api/chat", Chat(20));
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var first = await Ask(Old("silver-lantern-42", 0));          // it grows, and compiles what long prompts need
        var length = await Length(server);
        var without = await Ask(Old("amber-compass-58", 100));
        var chat = Old(Secret, 200);
        clock.Restart();
        var (status, body) = await Send(server, "POST", "/api/chat", new { model = Model, ahead = true, think = false, truncate = false, options = new { num_predict = 24, temperature = 0 }, messages = chat });
        double reading = clock.Elapsed.TotalMilliseconds;
        var with = await Ask(chat);
        clock.Restart();
        var (_, counted) = await Send(server, "POST", "/v1/messages/count_tokens", new { model = Model, messages = chat });
        double tokens = clock.Elapsed.TotalMilliseconds;
        Console.WriteLine($"[ChatLengthTests] an old chat of {with.Tokens} tokens, {length.Tokens} have room: its question takes {first.Ms:F0} ms the first time, {without.Ms:F0} without and {with.Ms:F0} with reading ahead ({reading:F0} ms: {body.GetProperty("ahead")}); "
            + $"making its {counted.GetProperty("input_tokens").GetInt32()} tokens alone {tokens:F0} ms");
        if (length.Tokens < 16384 || with.Tokens < 8192) throw new Exception($"the chat has {with.Tokens} tokens, and the model room for {length.Tokens}: this test is about a longer one");
        if (status != 200 || body.GetProperty("ahead").GetProperty("stopped").GetBoolean() || with.Tokens - body.GetProperty("prompt_eval_count").GetInt32() is < 1 or > 40) throw new Exception($"read ahead: {status} {body}, the question has {with.Tokens} tokens");
        if (!without.Text.Contains("amber-compass-58", StringComparison.OrdinalIgnoreCase) || !with.Text.Contains(Secret, StringComparison.OrdinalIgnoreCase)) throw new Exception($"answers: '{without.Text}', '{with.Text}'");
        if (with.Ms > without.Ms / 2) throw new Exception($"the question took {with.Ms:F0} ms, and {without.Ms:F0} without reading ahead");
    }

    /// <summary>The user chose a length: nothing loads again, and an app that wants to know gets an error with the numbers instead of a chat without its beginning.</summary>
    [AiTest(Heavy = true, Timeout = 1_800_000)]
    public async Task AChosenLengthStaysAndTheAppIsTold()
    {
        await using var server = Server(First);
        var refused = await Send(server, "POST", "/api/chat", Chat(5000, truncate: false));
        if (refused.Status != 400 || refused.Body.GetProperty("code").GetString() != "context_length_exceeded" || refused.Body.GetProperty("tokens").GetInt32() < 5000 || refused.Body.GetProperty("maximum").GetInt32() is not (> 0 and < First))
            throw new Exception($"too long for the chosen length: {refused.Status} {refused.Body}");
        var length = await Length(server);
        if (length is not { Automatic: false, Tokens: First, NoRoom: false }) throw new Exception($"the chosen length: {length.All}");
        var fits = await Send(server, "POST", "/api/chat", Chat(20, truncate: false));
        if (!Said(fits).Contains(Secret, StringComparison.OrdinalIgnoreCase)) throw new Exception($"a chat that fits: {fits.Status} {fits.Body}");
    }
}
