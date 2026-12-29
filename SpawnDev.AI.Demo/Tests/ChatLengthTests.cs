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
