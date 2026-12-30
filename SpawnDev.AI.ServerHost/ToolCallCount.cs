using System.Text.Json;
using ILGPU.Runtime;
using SpawnDev.AI;
using SpawnDev.AI.Server;
using SpawnDev.ILGPU.ML;

/// <summary>
/// `tool-count [cuda|opencl] folder [name part]` - counts how the calls of tools go wrong, for every model of a folder. No pass or fail: it is to say what it would bring to let a model write only what fits the tool's schema (row 11 of PLANS.md).
/// Six tools are offered with every request, and each request needs one of them. A call that such a rule would prevent: no JSON, a tool that is not there, arguments that break the schema, marks of a call around something that is none.
/// What no rule can prevent: a wrong tool, wrong values, an answer without a call.
/// </summary>
internal static class ToolCallCount
{
    private enum Kind { Right, NotReadable, NoSuchTool, BreaksTheSchema, WrongTool, WrongValues, NoCall, CutOff }

    private static string Tool(string name, string description, string parameters) => $$$"""{"type":"function","function":{"name":"{{{name}}}","description":"{{{description}}}","parameters":{{{parameters}}}}}""";

    private static readonly (string Name, string Json)[] Tools =
    [
        ("get_weather", Tool("get_weather", "Gets the weather in a city.", """{"type":"object","properties":{"city":{"type":"string"},"days":{"type":"integer","description":"How many days ahead"},"unit":{"type":"string","enum":["celsius","fahrenheit"]}},"required":["city","days","unit"]}""")),
        ("create_event", Tool("create_event", "Creates an event in the calendar.", """{"type":"object","properties":{"title":{"type":"string"},"date":{"type":"string","description":"YYYY-MM-DD"},"minutes":{"type":"integer"},"guests":{"type":"array","items":{"type":"string"}},"private":{"type":"boolean"}},"required":["title","date","minutes","guests","private"]}""")),
        ("add_items", Tool("add_items", "Adds items to the shopping list.", """{"type":"object","properties":{"items":{"type":"array","items":{"type":"object","properties":{"name":{"type":"string"},"amount":{"type":"number"},"unit":{"type":"string","enum":["g","ml","pieces"]}},"required":["name","amount","unit"]}}},"required":["items"]}""")),
        ("write_file", Tool("write_file", "Writes a text file.", """{"type":"object","properties":{"path":{"type":"string"},"text":{"type":"string","description":"The whole text of the file"}},"required":["path","text"]}""")),
        ("search_mail", Tool("search_mail", "Searches the user's mail.", """{"type":"object","properties":{"query":{"type":"string"},"filter":{"type":"object","properties":{"from":{"type":"string"},"unread":{"type":"boolean"},"limit":{"type":"integer"}},"required":["from","unread","limit"]}},"required":["query","filter"]}""")),
        ("set_light", Tool("set_light", "Sets a lamp of the house.", """{"type":"object","properties":{"room":{"type":"string","enum":["kitchen","bedroom","bathroom","hall"]},"brightness":{"type":"integer","description":"0 to 100"}},"required":["room","brightness"]}""")),
    ];

    // What is asked, the tool it needs, and what has to stand in the arguments (as JSON, without regard to the order of an object's names)
    private static IEnumerable<(string Ask, string Tool, string Wanted)> Requests()
    {
        string[] cities = ["Oslo", "Lima", "Kyoto", "Nairobi", "Quebec", "Porto", "Hanoi", "Perth", "Malmö", "São Paulo"], people = ["Ana", "Ben", "Chloé", "Dmitri", "Eva", "Farid", "Gita", "Hugo", "Ines", "Jun"];
        string[] rooms = ["kitchen", "bedroom", "bathroom", "hall"];
        for (int i = 0; i < 10; i++)
        {
            string unit = i % 2 == 0 ? "celsius" : "fahrenheit";
            yield return ($"What will the weather be in {cities[i]} for the next {i + 2} days, in {unit}?", "get_weather", JsonSerializer.Serialize(new { city = cities[i], days = i + 2, unit }));
            yield return ($"Create a {(i % 3 == 0 ? "private" : "public")} event titled \"Review {i + 1}\" on 2027-03-{i + 10}, {15 * (i + 1)} minutes long, with {people[i]} and {people[(i + 3) % 10]} as guests.", "create_event",
                JsonSerializer.Serialize(new { title = $"Review {i + 1}", date = $"2027-03-{i + 10}", minutes = 15 * (i + 1), guests = new[] { people[i], people[(i + 3) % 10] }, @private = i % 3 == 0 }));
            yield return ($"Put these on my shopping list: {100 + 50 * i} g of flour, {200 + 25 * i} ml of milk and {i + 2} pieces of lemon.", "add_items",
                JsonSerializer.Serialize(new { items = new object[] { new { name = "flour", amount = 100 + 50 * i, unit = "g" }, new { name = "milk", amount = 200 + 25 * i, unit = "ml" }, new { name = "lemon", amount = i + 2, unit = "pieces" } } }));
            string text = i % 2 == 0 ? $"print(\"Hello, {people[i]}!\")\nfor i in range({i + 2}):\n\tprint('line \\\\', i)" : $"<p class=\"note\">{people[i]} said: \"It's {i} o'clock\"</p>\n<br>";
            yield return ($"Write this text, exactly as it is between the lines, to the file C:\\work\\part{i}.txt:\n---\n{text}\n---", "write_file", JsonSerializer.Serialize(new { path = $"C:\\work\\part{i}.txt", text }));
            yield return ($"Search my mail for \"invoice {4100 + i}\" from {people[i]}, {(i % 2 == 0 ? "only unread ones" : "read and unread ones alike, so do not restrict it to unread")}, at most {5 * (i + 1)} results.", "search_mail",
                JsonSerializer.Serialize(new { query = $"invoice {4100 + i}", filter = new { from = people[i], unread = i % 2 == 0, limit = 5 * (i + 1) } }));
            yield return ($"Set the light in the {rooms[i % 4]} to {7 * i + 20} percent.", "set_light", JsonSerializer.Serialize(new { room = rooms[i % 4], brightness = 7 * i + 20 }));
        }
    }

    /// <summary>What breaks the schema, or null. Only what the schemas above use.</summary>
    internal static string? Breaks(JsonElement schema, JsonElement value, string at = "arguments")
    {
        string type = schema.GetProperty("type").GetString()!;
        bool fits = type switch
        {
            "object" => value.ValueKind == JsonValueKind.Object, "array" => value.ValueKind == JsonValueKind.Array, "string" => value.ValueKind == JsonValueKind.String,
            "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False, "integer" => value.ValueKind == JsonValueKind.Number && value.GetDouble() == Math.Floor(value.GetDouble()), "number" => value.ValueKind == JsonValueKind.Number,
            _ => throw new NotSupportedException(type),
        };
        if (!fits) return $"{at} is {value.ValueKind}, not {type}";
        if (schema.TryGetProperty("enum", out var allowed) && !allowed.EnumerateArray().Any(a => a.GetString() == value.GetString())) return $"{at} is '{value}'";
        if (type == "array") return value.EnumerateArray().Select((v, i) => Breaks(schema.GetProperty("items"), v, $"{at}[{i}]")).FirstOrDefault(b => b != null);
        if (type != "object") return null;
        var known = schema.GetProperty("properties");
        foreach (var name in schema.GetProperty("required").EnumerateArray()) if (!value.TryGetProperty(name.GetString()!, out _)) return $"{at}.{name} is missing";
        foreach (var p in value.EnumerateObject())
        {
            if (!known.TryGetProperty(p.Name, out var own)) return $"{at}.{p.Name} is not in the schema";
            if (Breaks(own, p.Value, $"{at}.{p.Name}") is { } inside) return inside;
        }
        return null;
    }

    // Words without regard to case and plural, so that "Lemons" is the lemon that was asked for; a file's text and path exactly
    private static bool Same(JsonElement a, JsonElement b, bool exact)
    {
        if (a.ValueKind == JsonValueKind.Number && b.ValueKind == JsonValueKind.Number) return a.GetDouble() == b.GetDouble();
        if (a.ValueKind != b.ValueKind) return false;
        return a.ValueKind switch
        {
            JsonValueKind.Object => a.EnumerateObject().Count() == b.EnumerateObject().Count() && a.EnumerateObject().All(p => b.TryGetProperty(p.Name, out var other) && Same(p.Value, other, exact)),
            JsonValueKind.Array => a.GetArrayLength() == b.GetArrayLength() && a.EnumerateArray().Zip(b.EnumerateArray()).All(p => Same(p.First, p.Second, exact)),
            JsonValueKind.String => exact ? a.GetString() == b.GetString() : Plain(a.GetString()!) == Plain(b.GetString()!),
            _ => true,
        };
        static string Plain(string s) => s.Trim().TrimEnd('s', '.').ToLowerInvariant();
    }

    private static (Kind Kind, string Why) Judge(AiChatResult answer, string tool, string wanted)
    {
        string written = (answer.Written ?? answer.Text).ReplaceLineEndings(" ");
        if (answer.ToolCalls.Count == 0)
        {
            if (answer.Stop == AiStopKind.Length) return (Kind.CutOff, written);
            // Something that was to be a call: a tool's name beside a brace or bracket
            bool meant = Tools.Any(t => written.Contains(t.Name)) && written.IndexOfAny(['{', '[', '(']) >= 0;
            return (meant ? Kind.NotReadable : Kind.NoCall, written);
        }
        var call = answer.ToolCalls[0];
        var known = Tools.FirstOrDefault(t => t.Name == call.Name);
        if (known.Name == null) return (Kind.NoSuchTool, call.Name);
        JsonElement arguments;
        try { arguments = JsonDocument.Parse(call.ArgumentsJson).RootElement; }
        catch (JsonException) { return (Kind.NotReadable, call.ArgumentsJson); }
        var schema = JsonDocument.Parse(known.Json).RootElement.GetProperty("function").GetProperty("parameters");
        if (Breaks(schema, arguments) is { } why) return (Kind.BreaksTheSchema, why);
        if (call.Name != tool) return (Kind.WrongTool, call.Name);
        return Same(arguments, JsonDocument.Parse(wanted).RootElement, tool == "write_file") ? (Kind.Right, "") : (Kind.WrongValues, $"{call.ArgumentsJson} instead of {wanted}");
    }

    public static async Task<int> RunAsync(string[] args)
    {
        using var context = MLContext.Create().ToContext();
        using var accelerator = context.Devices.First(d => d.AcceleratorType == (args.ElementAtOrDefault(1) == "opencl" ? AcceleratorType.OpenCL : AcceleratorType.Cuda)).CreateAccelerator(context);
        var found = LocalModels.FindFolder(args[2]).Where(m => args.Length < 4 || m.Name.Contains(args[3], StringComparison.OrdinalIgnoreCase)).ToList();
        await using var registry = new ModelRegistry(new LocalModelProvider(() => found), accelerator, 4096);
        var engine = new AiChatEngine(registry) { SuppressThinking = true };
        var kinds = Enum.GetValues<Kind>();
        var lines = new List<string>();
        foreach (var model in found)
        {
            // As a program asks (0), and as most chats are set (0.7)
            foreach (float temperature in new[] { 0f, 0.7f })
            {
                var count = new int[kinds.Length];
                var clock = System.Diagnostics.Stopwatch.StartNew();
                int seed = 0;
                try
                {
                    foreach (var (ask, tool, wanted) in Requests())
                    {
                        var answer = await engine.ChatAsync(new AiChatRequest
                        {
                            Model = model.Name, Messages = [new("user", ask)], ToolsJson = [.. Tools.Select(t => t.Json)],
                            Options = new() { MaxOutputTokens = 400, Temperature = temperature, Strategy = temperature > 0 ? "top_p" : "greedy", TopP = 0.95f, Seed = ++seed },
                        });
                        var (kind, why) = Judge(answer, tool, wanted);
                        count[(int)kind]++;
                        if (kind != Kind.Right) Console.WriteLine($"  {model.Name} {temperature:0.0} {tool}: {kind}: {(why.Length > 300 ? why[..300] + "..." : why).ReplaceLineEndings(" ")}");
                    }
                }
                catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException) { lines.Add($"| {model.Name} | {temperature:0.0} | {ex.GetType().Name}: {ex.Message.ReplaceLineEndings(" ")} |"); break; }
                lines.Add($"| {model.Name} | {temperature:0.0} | {string.Join(" | ", count)} | {clock.Elapsed.TotalSeconds:F0} s |");
                Console.WriteLine(lines[^1]);
            }
        }
        Console.WriteLine($"\n| model | temperature | {string.Join(" | ", kinds)} | time |\n|{string.Concat(Enumerable.Repeat("---|", kinds.Length + 3))}\n{string.Join('\n', lines)}");
        return 0;
    }
}
