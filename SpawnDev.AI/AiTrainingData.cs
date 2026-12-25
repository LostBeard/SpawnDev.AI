using System.Buffers;
using System.Text;
using System.Text.Json;

namespace SpawnDev.AI;

/// <summary>What a model is to learn from: a conversation. It learns to say every answer of the assistant in it, and nothing of the rest.</summary>
/// <param name="Messages">As the model is told them in a chat. A tool that it uses is in its answer as it writes that itself, in <c>&lt;tool_call&gt;</c>, and what came of it in a message of the user, in
/// <c>&lt;tool_response&gt;</c>.</param>
public sealed record AiTrainingExample(IReadOnlyList<AiChatMessage> Messages)
{
    /// <summary>The places in <see cref="Messages"/> of answers that are there because of the others. They are not learned.</summary>
    public IReadOnlySet<int> OnlyShown { get; init; } = System.Collections.Frozen.FrozenSet<int>.Empty;

    /// <summary>The definitions of the tools that the assistant has, as <see cref="AiChatRequest.ToolsJson"/> takes them. Null: none.</summary>
    public IReadOnlyList<string>? ToolsJson { get; init; }

    /// <summary>The model is asked to think first. An answer to be learned then begins with the thoughts, in <c>&lt;think&gt;</c>.</summary>
    public bool Think { get; init; }
}

/// <summary>What was read from a file.</summary>
/// <param name="Format">What it was taken for, for the user.</param>
/// <param name="Problems">What was left out and why, with its place in the file. At most <see cref="AiTrainingData.MostProblems"/>.</param>
/// <param name="LeftOut">How many were left out.</param>
public sealed record AiTrainingSet(IReadOnlyList<AiTrainingExample> Examples, string Format, IReadOnlyList<string> Problems, int LeftOut);

/// <summary>
/// Reads examples for a training from the files that people have: JSON Lines, a JSON list, or CSV with a line of names. An example is a chat (<c>messages</c> with <c>role</c> and <c>content</c>, or
/// <c>conversations</c> with <c>from</c> and <c>value</c>) or a question and its answer (<c>prompt</c> and <c>completion</c>, <c>instruction</c>, <c>input</c> and <c>output</c>, and other usual names).
/// Of a chat it also reads <c>tools</c>, <c>tool_calls</c> and the <c>weight</c> of an answer as OpenAI writes them, and <c>enable_thinking</c> in <c>chat_template_kwargs</c>.
/// </summary>
public static class AiTrainingData
{
    /// <summary>So many problems are told in words.</summary>
    public const int MostProblems = 20;

    private static readonly string[] Chats = ["messages", "conversations", "conversation"], Systems = ["system", "system_prompt"], Questions = ["prompt", "instruction", "question", "input", "user"],
        Answers = ["completion", "output", "response", "answer", "assistant"];

    /// <summary>Reads a file. One wrong line does not spoil the others.</summary>
    /// <param name="most">Reading ends after so many examples.</param>
    /// <exception cref="FormatException">It is none of these formats. The message says what is missing.</exception>
    public static async Task<AiTrainingSet> ReadAsync(Stream file, int most = 100_000, CancellationToken ct = default)
    {
        using var text = new StreamReader(file, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
        var (examples, problems, leftOut) = (new List<AiTrainingExample>(), new List<string>(), 0);
        void Add(string place, Func<AiTrainingExample> read)
        {
            try { examples.Add(read()); }
            catch (Exception ex) when (ex is FormatException or JsonException)
            {
                leftOut++;
                if (problems.Count < MostProblems) problems.Add($"{place}: {(ex is JsonException ? "this is not valid JSON." : ex.Message)}");
            }
        }

        var (line, number) = ("", 0);
        while (string.IsNullOrWhiteSpace(line))
        {
            number++;
            if (await text.ReadLineAsync(ct).ConfigureAwait(false) is not { } next) throw new FormatException("The file is empty.");
            line = next;
        }

        if (line.TrimStart()[0] == '{' && IsJson(line))
        {
            for (var next = line; next != null && examples.Count < most; next = await text.ReadLineAsync(ct).ConfigureAwait(false), number++)
                if (!string.IsNullOrWhiteSpace(next)) Add($"Line {number}", () => { using var json = JsonDocument.Parse(next); return Example(json.RootElement); });
            return new(examples, "JSON Lines", problems, leftOut);
        }

        if (line.TrimStart()[0] is '[' or '{')
        {
            JsonDocument all;
            try { all = JsonDocument.Parse(line + "\n" + await text.ReadToEndAsync(ct).ConfigureAwait(false)); }
            catch (JsonException ex) { throw new FormatException($"The file looks like JSON, but it is not valid: line {number + (ex.LineNumber ?? 0)} is wrong.", ex); }
            using var _ = all;
            // A list, or an object with one list in it, or a single example.
            var list = all.RootElement;
            if (list.ValueKind == JsonValueKind.Object && Find(list, Chats) == null && list.EnumerateObject().Where(p => p.Value.ValueKind == JsonValueKind.Array).ToList() is [var only]) list = only.Value;
            if (list.ValueKind == JsonValueKind.Object) Add("Example 1", () => Example(list));
            else foreach (var (element, at) in list.EnumerateArray().Take(most).Select((e, i) => (e, i + 1))) Add($"Example {at}", () => Example(element));
            return new(examples, "JSON", problems, leftOut);
        }

        // CSV: the first line has the names, and says what is between the columns.
        var between = new[] { ',', ';', '\t' }.MaxBy(c => line.Count(x => x == c));
        var names = (await RowAsync(line).ConfigureAwait(false)).Row.Select(n => n.Trim().ToLowerInvariant()).ToList();
        int Column(string[] of) => of.Select(n => names.IndexOf(n)).FirstOrDefault(i => i >= 0, -1);
        var (system, question, answer) = (Column(Systems), Column(Questions), Column(Answers));
        var more = question >= 0 && names[question] == "instruction" ? names.IndexOf("input") : -1;
        if (question < 0 || answer < 0)
            throw new FormatException($"This is no JSON, and as a table it has no column for the {(question < 0 ? "question" : "answer")}. Its first line has to name the columns, for example \"prompt,completion\".");
        while (examples.Count < most && await text.ReadLineAsync(ct).ConfigureAwait(false) is { } next)
        {
            var at = ++number;
            if (string.IsNullOrWhiteSpace(next)) continue;
            var (row, closed) = await RowAsync(next).ConfigureAwait(false);
            string? Cell(int column) => column >= 0 && column < row.Count ? row[column] : null;
            Add($"Line {at}", () => !closed ? throw new FormatException("a quotation mark is opened here and never closed.")
                : row.Count != names.Count ? throw new FormatException($"it has {row.Count} columns, and the first line has {names.Count}.")
                : Pair(Cell(system), Cell(question), Cell(more), Cell(answer)));
        }
        return new(examples, "CSV", problems, leftOut);

        // A cell in quotation marks may go on over several lines.
        async Task<(List<string> Row, bool Closed)> RowAsync(string next)
        {
            var (row, cell, quoted) = (new List<string>(), new StringBuilder(), false);
            while (true)
            {
                for (var i = 0; i < next.Length; i++)
                {
                    var c = next[i];
                    if (quoted && c == '"' && i + 1 < next.Length && next[i + 1] == '"') { cell.Append('"'); i++; }
                    else if (c == '"' && (quoted || cell.Length == 0)) quoted = !quoted;
                    else if (c == between && !quoted) { row.Add(cell.ToString()); cell.Clear(); }
                    else cell.Append(c);
                }
                if (!quoted) break;
                if (await text.ReadLineAsync(ct).ConfigureAwait(false) is not { } more) { row.Add(cell.ToString()); return (row, false); }
                cell.Append('\n');
                next = more;
                number++;
            }
            row.Add(cell.ToString());
            return (row, true);
        }
    }

    /// <summary>Writes examples as JSON Lines, as <see cref="ReadAsync"/> and others read them.</summary>
    public static async Task WriteAsync(Stream file, IEnumerable<AiTrainingExample> examples, CancellationToken ct = default)
    {
        var line = new ArrayBufferWriter<byte>();
        foreach (var example in examples)
        {
            line.Clear();
            using (var json = new Utf8JsonWriter(line, Plain)) Write(json, example);
            line.Write("\n"u8);
            await file.WriteAsync(line.WrittenMemory, ct).ConfigureAwait(false);
        }
    }

    private static readonly JsonWriterOptions Plain = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static void Write(Utf8JsonWriter json, AiTrainingExample example)
    {
        json.WriteStartObject();
        json.WriteStartArray("messages");
        for (var i = 0; i < example.Messages.Count; i++)
        {
            json.WriteStartObject();
            json.WriteString("role", example.Messages[i].Role);
            json.WriteString("content", example.Messages[i].Content);
            if (example.OnlyShown.Contains(i)) json.WriteNumber("weight", 0);
            json.WriteEndObject();
        }
        json.WriteEndArray();
        if (example.ToolsJson is { Count: > 0 } tools)
        {
            json.WriteStartArray("tools");
            foreach (var tool in tools) json.WriteRawValue(tool);
            json.WriteEndArray();
        }
        if (example.Think)
        {
            json.WriteStartObject("chat_template_kwargs");
            json.WriteBoolean("enable_thinking", true);
            json.WriteEndObject();
        }
        json.WriteEndObject();
    }

    private static bool IsJson(string line)
    {
        try { using var json = JsonDocument.Parse(line); return true; }
        // A broken first line of many: the next ones would be thrown away with it if this were taken for one large object.
        catch (JsonException) { return line.TrimEnd().EndsWith('}'); }
    }

    private static JsonElement? Find(JsonElement of, string[] names)
    {
        foreach (var name in names)
            foreach (var property in of.EnumerateObject())
                if (property.Name.Equals(name, StringComparison.OrdinalIgnoreCase) && property.Value.ValueKind != JsonValueKind.Null) return property.Value;
        return null;
    }

    private static AiTrainingExample Example(JsonElement of)
    {
        if (of.ValueKind != JsonValueKind.Object) throw new FormatException("this is no example: it has no names.");
        var system = Find(of, Systems) is { } s ? Text(s) : null;
        if (Find(of, Chats) is not { } chat)
        {
            var question = Find(of, Questions) ?? throw new FormatException("it has neither \"messages\" nor a question (\"prompt\", \"instruction\", \"question\").");
            var answer = Find(of, Answers) ?? throw new FormatException("it has no answer (\"completion\", \"output\", \"response\", \"answer\").");
            return Pair(system, Text(question), Find(of, ["instruction"]) != null && Find(of, ["prompt"]) == null && Find(of, ["input"]) is { } input ? Text(input) : null, Text(answer));
        }
        if (chat.ValueKind != JsonValueKind.Array) throw new FormatException("its \"messages\" are no list.");
        var (messages, shown) = (new List<AiChatMessage>(), new HashSet<int>());
        if (!string.IsNullOrWhiteSpace(system)) messages.Add(new("system", system));
        foreach (var message in chat.EnumerateArray())
        {
            if (message.ValueKind != JsonValueKind.Object || Find(message, ["role", "from"]) is not { ValueKind: JsonValueKind.String } who) throw new FormatException("a message in it does not say who wrote it (\"role\" or \"from\").");
            var role = who.GetString()!.ToLowerInvariant() switch
            {
                "assistant" or "gpt" or "bot" or "model" or "chatgpt" => "assistant",
                "user" or "human" => "user",
                "system" or "developer" => "system",
                "tool" => "tool",
                var other => throw new FormatException($"a message in it is from \"{other}\". Only \"system\", \"user\", \"assistant\" and \"tool\" are known."),
            };
            if (Find(message, ["function_call"]) != null) throw new FormatException("the assistant uses a tool in it in the old way (\"function_call\"). \"tool_calls\" can be read.");
            var calls = Find(message, ["tool_calls"]) is { ValueKind: JsonValueKind.Array } list && list.GetArrayLength() > 0 ? Calls(list) : null;
            if (calls != null && role != "assistant") throw new FormatException("somebody other than the assistant uses a tool in it.");
            if (Find(message, ["weight"]) is { } weight)
            {
                if (role != "assistant" || weight.ValueKind != JsonValueKind.Number || weight.GetDouble() is not (0 or 1)) throw new FormatException("a \"weight\" in it is not 0 or 1, or not that of an answer.");
                if (weight.GetDouble() == 0) shown.Add(messages.Count);
            }
            var content = Find(message, ["content", "value", "text"]) is { } said ? Text(said) : calls != null ? "" : throw new FormatException("a message in it is empty.");
            messages.Add(role == "tool" ? new("user", $"<tool_response>\n{content}\n</tool_response>") : new(role, calls == null ? content : content.Length == 0 ? calls : $"{content}\n{calls}"));
        }
        if (Find(of, ["tools"]) is { } given && (given.ValueKind != JsonValueKind.Array || given.EnumerateArray().Any(t => t.ValueKind != JsonValueKind.Object))) throw new FormatException("its \"tools\" are no list of tools.");
        return Whole(messages) is var whole && messages.Select((m, i) => m.Role == "assistant" && !shown.Contains(i)).Any(learned => learned) ? whole with
        {
            OnlyShown = shown,
            ToolsJson = Find(of, ["tools"]) is { } tools && tools.GetArrayLength() > 0 ? [.. tools.EnumerateArray().Select(t => t.GetRawText())] : null,
            Think = Find(of, ["chat_template_kwargs"]) is { ValueKind: JsonValueKind.Object } asked && Find(asked, ["enable_thinking"]) is { ValueKind: JsonValueKind.True },
        } : throw new FormatException("all of its answers have the weight 0, so there is nothing to learn.");
    }

    /// <summary>As a model writes them, and as a chat over the API is retold to it.</summary>
    private static string Calls(JsonElement of) => string.Join("\n", of.EnumerateArray().Select(call =>
    {
        if (call.ValueKind != JsonValueKind.Object || Find(call, ["function"]) is not { ValueKind: JsonValueKind.Object } function || Find(function, ["name"]) is not { ValueKind: JsonValueKind.String } name)
            throw new FormatException("a \"tool_calls\" in it does not say which function is used.");
        var arguments = Find(function, ["arguments"]) is not { } given ? "{}" : given.ValueKind == JsonValueKind.String ? given.GetString()! : given.GetRawText();
        return $"<tool_call>\n{{\"name\": \"{name.GetString()}\", \"arguments\": {(string.IsNullOrWhiteSpace(arguments) ? "{}" : arguments)}}}\n</tool_call>";
    }));

    private static string Text(JsonElement of) => of.ValueKind switch
    {
        JsonValueKind.String => of.GetString()!,
        JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => of.GetRawText(),
        // OpenAI's way to write a message with several parts.
        JsonValueKind.Array => string.Concat(of.EnumerateArray().Select(part => part.ValueKind == JsonValueKind.Object && Find(part, ["text"]) is { ValueKind: JsonValueKind.String } text ? text.GetString()
            : throw new FormatException("a message in it has a picture or something else that is no text."))),
        _ => throw new FormatException("a text in it is no text."),
    };

    private static AiTrainingExample Pair(string? system, string? question, string? more, string? answer)
        => Whole([.. string.IsNullOrWhiteSpace(system) ? Array.Empty<AiChatMessage>() : [new("system", system)],
            new("user", string.IsNullOrWhiteSpace(more) ? question ?? "" : $"{question}\n\n{more}"), new("assistant", answer ?? "")]);

    private static AiTrainingExample Whole(IReadOnlyList<AiChatMessage> messages)
        => messages.All(m => m.Role != "assistant") ? throw new FormatException("there is no answer in it.")
            : messages.Any(m => m.Role == "assistant" && string.IsNullOrWhiteSpace(m.Content)) ? throw new FormatException("an answer in it is empty.")
            : messages.First(m => m.Role != "system").Role == "assistant" ? throw new FormatException("it begins with an answer. There has to be a question before it.")
            : new(messages);
}
