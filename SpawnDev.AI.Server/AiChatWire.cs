using System.Text.Json;

namespace SpawnDev.AI.Server;

/// <summary>
/// The client half of the Ollama /api/chat surface over <see cref="AiWireFrame"/>s, shared by every frame client
/// (<see cref="AiWorkerClient"/>, <see cref="HiveAiClient"/>) so the request body and the frame reading are written once.
/// </summary>
internal static class AiChatWire
{
    /// <summary>The /api/chat request body (stream = true). Serialize it as the transport needs (a string for the worker, UTF-8 for a hive channel).</summary>
    /// <param name="model">The model.</param>
    /// <param name="messages">The conversation.</param>
    /// <param name="options">Sampling and length (Ollama's options).</param>
    /// <param name="toolsJson">Tool definitions, embedded as parsed JSON.</param>
    /// <param name="resumeFinalMessage">Sends <c>resume_final_message: true</c> (<see cref="AiChatRequest.ResumeFinalMessage"/>); false sends null (absent).</param>
    /// <param name="think"><see cref="AiChatRequest.Think"/>.</param>
    /// <param name="longPrompt"><see cref="AiChatRequest.LongPrompt"/>: Refuse sends Ollama's <c>truncate: false</c>.</param>
    /// <param name="ahead">Nothing is answered: the chat is read up to the words of its next question (<see cref="AiChatEngine.ReadAheadAsync"/>).</param>
    public static object ChatRequest(string model, IReadOnlyList<AiChatMessage> messages, AiGenerationOptions options, IReadOnlyList<string>? toolsJson,
        bool resumeFinalMessage = false, bool? think = null, AiLongPrompt longPrompt = AiLongPrompt.DropOldest, bool ahead = false) => new
    {
        model,
        format = options.Format is null or "json" ? (object?)options.Format : JsonSerializer.Deserialize<JsonElement>(options.Format),
        truncate = longPrompt == AiLongPrompt.Refuse ? false : (bool?)null,
        think,
        messages = messages.Select(m => new { role = m.Role, content = m.Content, images = m.Pictures?.Select(p => p.File is { } file ? Convert.ToBase64String(file) : p.Id) }),
        // Embedded as parsed JSON, not as strings: the router requires a real array of tool objects
        // and would read an array of quoted strings as no tools at all - silently, since absent tools
        // is a legitimate state.
        tools = toolsJson?.Select(t => JsonSerializer.Deserialize<JsonElement>(t)).ToList(),
        stream = !ahead,
        ahead = ahead ? true : (bool?)null,
        resume_final_message = resumeFinalMessage ? true : (bool?)null,
        options = new
        {
            num_predict = options.MaxOutputTokens,
            temperature = options.Temperature,
            top_p = options.TopP,
            top_k = options.Strategy == "top_k" ? options.TopK : (int?)null,
            repeat_penalty = options.RepetitionPenalty != 1.0f ? options.RepetitionPenalty : (float?)null,
            min_p = options.MinP != 0f ? options.MinP : (float?)null,
            presence_penalty = options.PresencePenalty != 0f ? options.PresencePenalty : (float?)null,
            repeat_last_n = options.RepeatLastN,
            seed = options.Seed,
        },
    };

    /// <summary>The answer to a request with <c>ahead</c>.</summary>
    public static AiReadAhead ReadAhead(string? body)
    {
        using var doc = JsonDocument.Parse(body is { Length: > 0 } ? body : "{}");
        // A server that does not know the field has answered the chat instead
        if (!doc.RootElement.TryGetProperty("ahead", out var a)) throw new NotSupportedException("this server cannot read a chat ahead: its SpawnDev.AI is older");
        return new(a.GetProperty("pictures").GetInt32(), doc.RootElement.GetProperty("prompt_eval_count").GetInt32(), a.GetProperty("read").GetInt32(), a.GetProperty("stopped").GetBoolean());
    }

    /// <summary>Ollama's final-frame usage: counts, and the *_duration fields (nanoseconds) when the server sent them.</summary>
    public static AiChatUsage ReadUsage(JsonElement root)
    {
        static int Int(JsonElement r, string n) => r.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : 0;
        static double? Ms(JsonElement r, string n) => r.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt64() / 1_000_000.0 : null;
        var total = Ms(root, "total_duration");
        var timings = total is { } tot ? new AiChatTimings(Ms(root, "load_duration") ?? 0, Ms(root, "prompt_eval_duration"), Ms(root, "eval_duration"), tot) : null;
        return new AiChatUsage(Int(root, "prompt_eval_count"), Int(root, "eval_count"), timings);
    }
}

/// <summary>Reads one /api/chat response's frames in order: deltas to <c>onDelta</c>, tool calls, the done reason, usage, and a protocol error.</summary>
internal sealed class AiChatStreamReader(Action<string>? onDelta, Action<AiChatUsage>? onUsage, Action<string>? onThinking = null, Action<AiToolCall>? onToolCall = null)
{
    private void Call(JsonElement message)
    {
        if (onToolCall == null || !message.TryGetProperty("tool_calls", out var calls) || calls.ValueKind != JsonValueKind.Array) return;
        foreach (var call in calls.EnumerateArray())
            if (call.TryGetProperty("function", out var f) && f.TryGetProperty("name", out var name) && name.GetString() is { Length: > 0 } tool)
                onToolCall(new AiToolCall(tool, f.TryGetProperty("arguments", out var arguments) ? arguments.GetRawText() : "{}"));
    }

    private void Think(JsonElement message)
    {
        if (onThinking != null && message.TryGetProperty("thinking", out var t) && t.ValueKind == JsonValueKind.String && t.GetString() is { Length: > 0 } thought) onThinking(thought);
    }

    /// <summary>The final frame's done_reason ("stop" until one says otherwise).</summary>
    public string DoneReason { get; private set; } = "stop";

    /// <summary>The body of an error response (non-2xx json, or an error frame), else null.</summary>
    public string? Error { get; private set; }

    /// <summary>All of the error as JSON, with its code, where the server sent one.</summary>
    public string? ErrorBody { get; private set; }

    /// <summary>The status of an error response.</summary>
    public int ErrorStatus { get; private set; }

    public void OnFrame(AiWireFrame f)
    {
        switch (f.T)
        {
            case "event" when f.Data != null:
                using (var doc = JsonDocument.Parse(f.Data))
                {
                    var root = doc.RootElement;
                    // An error after the stream started (Ollama's { "error": message }; this server adds "code"): the response failed. Was ignored,
                    // so the call returned "stop" with a cut reply and no sign of why. The router's codes map back to the status the same refusal
                    // has before a stream starts.
                    if (root.TryGetProperty("error", out var err) && err.ValueKind != JsonValueKind.Null)
                    {
                        Error = err.ValueKind == JsonValueKind.String ? err.GetString() : err.GetRawText();
                        ErrorBody = root.GetRawText();
                        ErrorStatus = (root.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.String ? code.GetString() : null) switch
                        {
                            "model_not_assigned" => 409,
                            "draining" => 503,
                            AiRequestException.NoRoom => 409,
                            "invalid_request" or AiRequestException.TooLong => 400,
                            _ => 500,
                        };
                        break;
                    }
                    if (root.TryGetProperty("message", out var msg)) { Think(msg); Call(msg); }
                    if (msg.ValueKind == JsonValueKind.Object
                        && msg.TryGetProperty("content", out var c)
                        && c.GetString() is { Length: > 0 } delta)
                        onDelta?.Invoke(delta);
                    if (root.TryGetProperty("done", out var d) && d.ValueKind == JsonValueKind.True)
                    {
                        if (root.TryGetProperty("done_reason", out var dr))
                            DoneReason = dr.GetString() ?? "stop";
                        if (onUsage != null) onUsage(AiChatWire.ReadUsage(root));
                    }
                }
                break;
            // An older server answers a turn with tools as ONE non-streamed message, not as events. Without
            // this the call would succeed, deliver nothing to onDelta, and report "stop" - a reply
            // that silently vanished.
            case "json" when f.Status is >= 200 and < 300 && f.Data != null:
                using (var doc = JsonDocument.Parse(f.Data))
                {
                    var root = doc.RootElement;
                    if (root.TryGetProperty("message", out var m)) { Think(m); Call(m); }
                    if (m.ValueKind == JsonValueKind.Object
                        && m.TryGetProperty("content", out var mc)
                        && mc.GetString() is { Length: > 0 } whole)
                        onDelta?.Invoke(whole);
                    if (root.TryGetProperty("done_reason", out var dr2))
                        DoneReason = dr2.GetString() ?? "stop";
                    if (onUsage != null) onUsage(AiChatWire.ReadUsage(root));
                }
                break;
            case "json" or "error" when f.Status is not (>= 200 and < 300) && f.Status != 0:
                Error = ErrorBody = f.Data;
                ErrorStatus = f.Status;
                break;
        }
    }
}
