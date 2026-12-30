using System.Diagnostics;
using System.Text.Json;
using SpawnDev.AI.Server;

namespace SpawnDev.AI.Demo.Tests;

/// <summary>Answers in the form of a JSON schema (<see cref="AiGenerationOptions.Format"/>), written by a model in the worker, as the UI asks for them.</summary>
public sealed class JsonAnswerTests(AiWorkerClient client)
{
    private const string Model = "qwen3:0.6b-q8_0";

    private const string Schema = """
        {"type":"object","properties":{"city":{"type":"string"},"country":{"type":"string"},"size":{"enum":["small","large"]},"known_for":{"type":"array","items":{"type":"string"},"minItems":2,"maxItems":3}},
        "required":["city","country","size","known_for"],"additionalProperties":false}
        """;

    /// <summary>Greedy and with a temperature at which the model alone writes nonsense: each answer is what the schema asks for, and what was streamed is that answer.</summary>
    [AiTest(Heavy = true, Timeout = 600_000)]
    public async Task AnswerHasTheFormOfTheSchema()
    {
        await client.InitAsync();
        var ask = new List<AiChatMessage> { new("user", "Tell me about Paris as JSON with the city, its country, its size and two or three things it is known for.") };
        async Task<(string Text, string Reason, double Seconds, AiChatUsage? Usage)> Ask(string? format, float temperature, int seed)
        {
            var text = new System.Text.StringBuilder(); AiChatUsage? usage = null; var time = Stopwatch.StartNew();
            string reason = await client.ChatStreamAsync(Model, ask, new() { MaxOutputTokens = 250, Temperature = temperature, Strategy = temperature == 0 ? "greedy" : "top_p", TopP = 1f, Seed = seed, Format = format },
                d => text.Append(d), onUsage: u => usage = u, think: false);
            return (text.ToString(), reason, time.Elapsed.TotalSeconds, usage);
        }

        var before = await Ask(null, 0, 1);   // loads the model
        before = await Ask(null, 0, 1);
        var first = await Ask(Schema, 0, 1);  // orders the vocabulary
        var again = await Ask(Schema, 0, 1);
        if (first.Text != again.Text) throw new Exception($"two greedy answers differ: {first.Text} | {again.Text}");
        var answers = new List<(string Text, string Reason, double Seconds, AiChatUsage? Usage)> { first };
        for (int seed = 1; seed <= 4; seed++) answers.Add(await Ask(Schema, 1.7f, seed));

        int whole = 0;
        foreach (var (text, reason, _, _) in answers)
        {
            if (reason == "length") continue;   // cut off: no whole JSON
            whole++;
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            bool fits = root.EnumerateObject().Select(p => p.Name).Order().SequenceEqual(["city", "country", "known_for", "size"])
                && root.GetProperty("city").ValueKind == JsonValueKind.String && root.GetProperty("country").ValueKind == JsonValueKind.String
                && root.GetProperty("size").GetString() is "small" or "large"
                && root.GetProperty("known_for").GetArrayLength() is 2 or 3 && root.GetProperty("known_for").EnumerateArray().All(e => e.ValueKind == JsonValueKind.String);
            if (!fits) throw new Exception($"not what the schema asks for: {text}");
        }
        if (first.Reason == "length" || whole < 3) throw new Exception($"only {whole} of {answers.Count} answers came to their end: {string.Join(" | ", answers.Select(a => a.Text))}");

        var after = await Ask(null, 0, 1);
        if (after.Text != before.Text) throw new Exception($"an answer without a form is another one after answers with one: {before.Text} | {after.Text}");
        static string Rate((string Text, string Reason, double Seconds, AiChatUsage? Usage) a) => $"{a.Seconds:F2} s for {a.Usage?.GeneratedTokens} tokens";
        Console.WriteLine($"[JsonAnswerTests] no form {Rate(before)}; the first with a form {Rate(first)}, again {Rate(again)}; at temperature 1.7 {string.Join(", ", answers.Skip(1).Select(Rate))}; {whole} of {answers.Count} whole: {first.Text}");
    }
}
