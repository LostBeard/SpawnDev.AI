using System.Text.Json;

namespace SpawnDev.AI.Server;

// OpenAI's other two ways to ask for text: /v1/completions, the oldest, and /v1/responses, the newest. /v1/chat/completions is with the others.
public sealed partial class AiApiRouter
{
    /// <summary>One prompt and its answer. As with Ollama the prompt is a question put to the model, in the form of its chat template, and not a text to go on with.</summary>
    private async Task V1Completions(JsonElement req, IAiServerTransport t)
    {
        string model = GetString(req, "model") ?? "";
        if (await ServedAsync(model, t.Aborted) == null)
        { await OpenAiError(t, $"model '{model}' not found", 404); return; }
        if (GetStringArray(req, "prompt") is not [{ Length: > 0 } prompt])
        { await OpenAiError(t, "'prompt' must be a text, or a list with one", 400); return; }
        if (GetString(req, "suffix") is { Length: > 0 })
        { await OpenAiError(t, "'suffix' (filling in a gap) is not supported", 400); return; }
        var options = ReadOpenAiOptions(req);
        if (SamplingError(options) is string samplingError) { await OpenAiError(t, samplingError, 400); return; }
        options.Stops = GetStringArray(req, "stop");
        string id = "cmpl-" + Guid.NewGuid().ToString("N")[..24];
        long created = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var adapter = ReadChatAdapter(req);
        var request = new AiChatRequest { Model = model, Messages = [new AiChatMessage("user", prompt)], Options = options, KeepAs = KeepAsOf(req), Adapter = adapter?.NameOrPath, AdapterStrength = adapter?.Strength, LongPrompt = AiLongPrompt.Refuse };
        object Frame(string text, string? finish) => new { id, @object = "text_completion", created, model, choices = new[] { new { text, index = 0, logprobs = (object?)null, finish_reason = finish } } };

        if (GetBool(req, "stream") != true)
        {
            var res = await _engine.ChatAsync(request, t.Aborted);
            await t.WriteJsonAsync(200, new
            {
                id, @object = "text_completion", created, model,
                choices = new[] { new { text = res.Text, index = 0, logprobs = (object?)null, finish_reason = FinishReason(res) } },
                usage = OpenAiUsage(res),
            });
            return;
        }

        await using var alive = new PulsingTransport(t, StreamPulse, quiet => quiet.WriteRawAsync(": still working\n\n"));
        t = alive;
        var start = Once(() => t.StartEventStreamAsync(AiEventStreamKind.Sse));
        alive.StartWithin(StreamStartsWithin, start);
        var streamed = await _engine.ChatStreamAsync(request, async delta => { await start(); await t.WriteEventAsync(null, Frame(delta, null)); }, start, t.Aborted);
        await start();
        await t.WriteEventAsync(null, Frame("", FinishReason(streamed)));
        if (WantsUsage(req)) await t.WriteEventAsync(null, new { id, @object = "text_completion", created, model, choices = Array.Empty<object>(), usage = OpenAiUsage(streamed) });
        await alive.DisposeAsync();
        await t.WriteRawAsync("data: [DONE]\n\n");
    }

    /// <summary>
    /// The Responses API, without a memory: a request brings the whole conversation (<c>input</c>), and nothing of it is kept. What would change the answer and is not
    /// there is refused with a 400: earlier responses by their id, pictures and files, a JSON schema, work in the background. Tools that OpenAI runs itself (web search and the
    /// like) are left out, and the answer's <c>tools</c> name those the model really had.
    /// </summary>
    private async Task V1Responses(JsonElement req, IAiServerTransport t)
    {
        string model = GetString(req, "model") ?? "";
        if (await ServedAsync(model, t.Aborted) == null)
        { await OpenAiError(t, $"model '{model}' not found", 404); return; }
        bool Has(string name) => req.TryGetProperty(name, out var v) && v.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined);
        if (Has("previous_response_id") || Has("conversation"))
        { await OpenAiError(t, "this server keeps no conversations: send all of it in 'input'", 400); return; }
        if (GetBool(req, "background") == true) { await OpenAiError(t, "'background' is not supported", 400); return; }

        var messages = ResponsesMessages(req);
        if (messages.Count == 0) { await OpenAiError(t, "'input' is required", 400); return; }
        var options = new AiGenerationOptions { MaxOutputTokens = GetInt(req, "max_output_tokens") ?? _engine.DefaultOutputTokens };
        ApplySampling(options, GetFloat(req, "temperature"), GetFloat(req, "top_p"), null, null);
        if (FormatError(ReadFormat(req), options) is string formatError) { await OpenAiError(t, formatError, 400); return; }
        if (SamplingError(options) is string samplingError) { await OpenAiError(t, samplingError, 400); return; }
        var given = RulesToolsOut(req) ? [] : ResponsesFunctions(req);
        var adapter = ReadChatAdapter(req);
        var request = new AiChatRequest
        {
            Model = model, Messages = messages, Options = options, ToolsJson = RulesToolsOut(req) ? [] : given.Count == 0 ? null : given.Select(tool => ChatTool(tool, "parameters")).ToList(),
            KeepAs = KeepAsOf(req), Adapter = adapter?.NameOrPath, AdapterStrength = adapter?.Strength, LongPrompt = AiLongPrompt.Refuse, Think = ReadThink(req),
        };
        string thoughtId = "rs_" + Guid.NewGuid().ToString("N");
        object SummaryPart(string text) => new { type = "summary_text", text };
        object Reasoning(string? text) => new { id = thoughtId, type = "reasoning", status = text == null ? "in_progress" : "completed", summary = text == null ? Array.Empty<object>() : [SummaryPart(text)] };
        string id = "resp_" + Guid.NewGuid().ToString("N"), messageId = "msg_" + Guid.NewGuid().ToString("N");
        long created = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        object Text(string text) => new { type = "output_text", text, annotations = Array.Empty<object>(), logprobs = Array.Empty<object>() };
        object Message(string text, string status) => new { id = messageId, type = "message", status, role = "assistant", content = status == "in_progress" ? Array.Empty<object>() : [Text(text)] };
        object Call(AiToolCall call, string itemId, string callId, bool done) =>
            new { id = itemId, type = "function_call", status = done ? "completed" : "in_progress", call_id = callId, name = call.Name, arguments = done ? call.ArgumentsJson : "" };
        object Response(string status, IReadOnlyList<object> output, AiChatResult? res, string? error = null) => new Dictionary<string, object?>
        {
            ["id"] = id, ["object"] = "response", ["created_at"] = created, ["completed_at"] = res == null ? null : (long?)DateTimeOffset.UtcNow.ToUnixTimeSeconds(), ["status"] = status,
            ["incomplete_details"] = status == "incomplete" ? new { reason = "max_output_tokens" } : null, ["error"] = error == null ? null : new { code = "server_error", message = error },
            ["model"] = model, ["previous_response_id"] = null, ["instructions"] = GetString(req, "instructions"), ["output"] = output,
            ["tools"] = given, ["tool_choice"] = req.TryGetProperty("tool_choice", out var choice) ? (object)choice : "auto", ["parallel_tool_calls"] = true, ["truncation"] = "disabled",
            ["text"] = new { format = new { type = "text" } }, ["temperature"] = GetFloat(req, "temperature"), ["top_p"] = GetFloat(req, "top_p"), ["max_output_tokens"] = GetInt(req, "max_output_tokens"),
            ["reasoning"] = new { effort = req.TryGetProperty("reasoning", out var reasoning) && reasoning.ValueKind == JsonValueKind.Object ? GetString(reasoning, "effort") : null, summary = (string?)null }, ["store"] = false, ["background"] = false, ["service_tier"] = "default", ["metadata"] = new { },
            ["usage"] = res == null ? null : new
            {
                input_tokens = res.PromptTokens, output_tokens = res.GeneratedTokens, total_tokens = res.PromptTokens + res.GeneratedTokens,
                input_tokens_details = new { cached_tokens = res.ReusedPromptTokens }, output_tokens_details = new { reasoning_tokens = 0 },
            },
        };
        static string Status(AiChatResult res) => res.Stop == AiStopKind.Length && res.ToolCalls.Count == 0 ? "incomplete" : "completed";
        static (string Item, string Call) Ids() => ("fc_" + Guid.NewGuid().ToString("N"), "call_" + Guid.NewGuid().ToString("N")[..24]);

        if (GetBool(req, "stream") != true)
        {
            var res = await _engine.ChatAsync(request, t.Aborted);
            var output = new List<object>();
            if (res.Thinking != null) output.Add(Reasoning(res.Thinking));
            string text = res.ToolCalls.Count > 0 ? res.TextWithoutToolCalls : res.Text;
            if (text.Length > 0 || res.ToolCalls.Count == 0) output.Add(Message(text, Status(res)));
            foreach (var call in res.ToolCalls) { var ids = Ids(); output.Add(Call(call, ids.Item, ids.Call, true)); }
            await t.WriteJsonAsync(200, Response(Status(res), output, res));
            return;
        }

        await using var alive = new PulsingTransport(t, StreamPulse, quiet => quiet.WriteRawAsync(": still working\n\n"));
        t = alive;
        int number = 0;
        bool started = false, writing = false;
        var (said, thought) = (new System.Text.StringBuilder(), new System.Text.StringBuilder());
        var items = new List<object>();
        // Every event has its name twice and a number: clients put them in order by it.
        Task Event(string type, Dictionary<string, object?> with) { with["type"] = type; with["sequence_number"] = number++; return t.WriteEventAsync(type, with); }
        var start = Once(async () =>
        {
            await t.StartEventStreamAsync(AiEventStreamKind.Sse);
            started = true;
            await Event("response.created", new() { ["response"] = Response("in_progress", [], null) });
            await Event("response.in_progress", new() { ["response"] = Response("in_progress", [], null) });
        });
        alive.StartWithin(StreamStartsWithin, start);
        request.OnThinking = async part =>
        {
            await start();
            if (thought.Length == 0)
            {
                await Event("response.output_item.added", new() { ["output_index"] = 0, ["item"] = Reasoning(null) });
                await Event("response.reasoning_summary_part.added", new() { ["item_id"] = thoughtId, ["output_index"] = 0, ["summary_index"] = 0, ["part"] = SummaryPart("") });
            }
            thought.Append(part);
            await Event("response.reasoning_summary_text.delta", new() { ["item_id"] = thoughtId, ["output_index"] = 0, ["summary_index"] = 0, ["delta"] = part });
        };
        var thoughtEnds = Once(async () =>
        {
            if (thought.Length == 0) return;
            var whole = thought.ToString();
            await Event("response.reasoning_summary_text.done", new() { ["item_id"] = thoughtId, ["output_index"] = 0, ["summary_index"] = 0, ["text"] = whole });
            await Event("response.reasoning_summary_part.done", new() { ["item_id"] = thoughtId, ["output_index"] = 0, ["summary_index"] = 0, ["part"] = SummaryPart(whole) });
            items.Add(Reasoning(whole));
            await Event("response.output_item.done", new() { ["output_index"] = 0, ["item"] = items[0] });
        });
        int at = 0; // the message's place in the output
        var open = Once(async () =>
        {
            await thoughtEnds();
            (writing, at) = (true, items.Count);
            await Event("response.output_item.added", new() { ["output_index"] = at, ["item"] = Message("", "in_progress") });
            await Event("response.content_part.added", new() { ["item_id"] = messageId, ["output_index"] = at, ["content_index"] = 0, ["part"] = Text("") });
        });
        try
        {
            var res = await _engine.ChatStreamAsync(request, async delta =>
            {
                await start();
                await open();
                said.Append(delta);
                await Event("response.output_text.delta", new() { ["item_id"] = messageId, ["output_index"] = at, ["content_index"] = 0, ["delta"] = delta, ["logprobs"] = Array.Empty<object>() });
            }, start, t.Aborted);
            await start();
            if (res.ToolCalls.Count == 0) await open(); // an empty answer is one too
            else await thoughtEnds();
            if (writing)
            {
                var whole = said.ToString();
                await Event("response.output_text.done", new() { ["item_id"] = messageId, ["output_index"] = at, ["content_index"] = 0, ["text"] = whole, ["logprobs"] = Array.Empty<object>() });
                await Event("response.content_part.done", new() { ["item_id"] = messageId, ["output_index"] = at, ["content_index"] = 0, ["part"] = Text(whole) });
                items.Add(Message(whole, Status(res)));
                await Event("response.output_item.done", new() { ["output_index"] = at, ["item"] = items[^1] });
            }
            foreach (var call in res.ToolCalls)
            {
                var (item, callId) = Ids();
                int index = items.Count;
                await Event("response.output_item.added", new() { ["output_index"] = index, ["item"] = Call(call, item, callId, false) });
                await Event("response.function_call_arguments.delta", new() { ["item_id"] = item, ["output_index"] = index, ["delta"] = call.ArgumentsJson });
                await Event("response.function_call_arguments.done", new() { ["item_id"] = item, ["output_index"] = index, ["name"] = call.Name, ["arguments"] = call.ArgumentsJson });
                items.Add(Call(call, item, callId, true));
                await Event("response.output_item.done", new() { ["output_index"] = index, ["item"] = items[^1] });
            }
            await alive.DisposeAsync();
            await Event("response." + Status(res), new() { ["response"] = Response(Status(res), items, res) });
        }
        catch (Exception ex) when (started && ex is NotSupportedException or ModelNotAssignedException or ModelDrainingException or ModelNoRoomException && !t.Aborted.IsCancellationRequested)
        {
            // Before the start it is an error status (RefusalsAsBadRequest, ChatRoute). Now only this protocol's own last word is understood.
            await start();      // a timer may be at it (StartWithin): its two events come first
            await Event("response.failed", new() { ["response"] = Response("failed", items, null, ex.Message) });
        }
    }

    /// <summary>The functions of the request as they are. What has another type is a tool that OpenAI runs itself, or one without a schema.</summary>
    private static List<JsonElement> ResponsesFunctions(JsonElement req) => req.TryGetProperty("tools", out var tools) && tools.ValueKind == JsonValueKind.Array
        ? [.. tools.EnumerateArray().Where(tool => tool.ValueKind == JsonValueKind.Object && GetString(tool, "type") == "function" && GetString(tool, "name") is { Length: > 0 })] : [];

    /// <summary>In the form chat templates know: here the name stands beside the type, there it is one level down.</summary>
    private static string ChatTool(JsonElement tool, string schema) => JsonSerializer.Serialize(new
    {
        type = "function",
        function = new
        {
            name = GetString(tool, "name"), description = GetString(tool, "description") ?? "",
            parameters = tool.TryGetProperty(schema, out var parameters) && parameters.ValueKind == JsonValueKind.Object ? (object)parameters : new { type = "object", properties = new { } },
        },
    });

    /// <summary>
    /// <c>input</c>, a text or a list of items, as messages. Function calls and their results become the markup that <see cref="ParseMessages"/> makes of them. Reasoning is
    /// left out, as models want it. Instructions and the system messages before the first answer are one system message (see AnthropicMessages).
    /// </summary>
    private static List<AiChatMessage> ResponsesMessages(JsonElement req)
    {
        var list = new List<AiChatMessage>();
        if (!req.TryGetProperty("input", out var input)) return list;
        if (input.ValueKind == JsonValueKind.String) { if (input.GetString() is { Length: > 0 } question) list.Add(new("user", question)); }
        else if (input.ValueKind == JsonValueKind.Array)
            foreach (var item in input.EnumerateArray())
            {
                string type = item.ValueKind == JsonValueKind.Object ? GetString(item, "type") ?? (GetString(item, "role") != null ? "message" : "") : "";
                switch (type)
                {
                    case "message":
                        string role = GetString(item, "role") ?? "user";
                        Say(role == "developer" ? "system" : role, item.TryGetProperty("content", out var content) ? ResponsesText(content) : "", PicturesOf(item));
                        break;
                    case "function_call":
                        string arguments = GetString(item, "arguments") is { Length: > 0 } json ? json : "{}";
                        Say("assistant", $"\n<tool_call>\n{{\"name\": {JsonSerializer.Serialize(GetString(item, "name") ?? "")}, \"arguments\": {arguments}}}\n</tool_call>");
                        break;
                    case "function_call_output":
                        list.Add(new("user", $"<tool_response>\n{(item.TryGetProperty("output", out var output) ? ResponsesText(output) : "")}\n</tool_response>") { Pictures = output.ValueKind == JsonValueKind.Array ? PicturesOf(JsonSerializer.SerializeToElement(new { content = output })) : null });
                        break;
                    case "reasoning": break;
                    default: throw new NotSupportedException($"input of the type '{type}' is not supported");
                }
            }
        // One turn of the assistant comes as several items: its text, then each of its calls.
        void Say(string role, string text, List<AiChatPicture>? pictures = null)
        {
            if (role == "assistant" && list.Count > 0 && list[^1].Role == role) list[^1] = new(role, list[^1].Content + text);
            else list.Add(new(role, text) { Pictures = pictures });
        }
        return list.Count == 0 ? list : WithInstructions(list, GetString(req, "instructions") ?? "");
    }

    private static string ResponsesText(JsonElement content)
    {
        if (content.ValueKind == JsonValueKind.Array)
            foreach (var part in content.EnumerateArray())
                if (part.ValueKind == JsonValueKind.Object && GetString(part, "type") is { } type && type is not ("input_text" or "output_text" or "text" or "refusal" or "input_image"))
                    throw new NotSupportedException($"content of the type '{type}' is not supported");
        return ExtractContent(content);
    }
}
