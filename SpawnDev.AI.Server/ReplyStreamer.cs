using System.Text;
using System.Text.Json;
using SpawnDev.ILGPU.ML.Preprocessing;

namespace SpawnDev.AI.Server;

/// <summary>
/// Passes a model's reply on while it is written: the answer to one side, the reasoning to the other, tool calls to neither. What is what says SpawnDev.ILGPU.ML's <see cref="ChatReplyReader"/>, which knows the forms of the models.
/// The answer that <see cref="FinishAsync"/> returns is what was passed on, whatever way the deltas were cut.
/// </summary>
/// <param name="reader">The reader for this reply (<see cref="ChatTemplates.ReaderFor"/>).</param>
/// <param name="onAnswer">Gets the answer. Null: nobody waits for it.</param>
/// <param name="onThinking">Gets the reasoning. Null: it is dropped.</param>
/// <param name="tools">Tools were offered. Small models write a call as JSON in a code block, which only the end tells from a real one, so the text from a code block on waits for the end. Without tools nobody could answer a call: it is text.</param>
public sealed class ReplyStreamer(ChatReplyReader reader, Func<string, Task>? onAnswer, Func<string, Task>? onThinking = null, bool tools = false)
{
    const string Fence = "```";
    readonly StringBuilder _answer = new();
    int _passed;

    /// <summary>After <see cref="FinishAsync"/>: what was a call of a tool and cannot be read, where tools were offered. It is the end of the answer, too.</summary>
    public string? UnreadCall { get; private set; }

    /// <summary>The next text of the reply.</summary>
    public Task PushAsync(string delta) => PassAsync(reader.Push(delta));

    /// <summary>The reply is complete: passes on what waited, and returns its parts.</summary>
    public async Task<ChatReply> FinishAsync()
    {
        var (reply, last) = reader.Finish();
        await PassAsync(last).ConfigureAwait(false);
        // A call nobody can read (the length limit cut it, mostly) is no call. The caller gets to see it, not an empty answer.
        if (tools && reply.UnreadCalls.Length > 0) UnreadCall = reply.UnreadCalls;
        if (reply.Calls.Count == 0 && reply.UnreadCalls.Length > 0) reply = reply with { Answer = reply.Answer.Length > 0 ? reply.Answer + "\n" + reply.UnreadCalls : reply.UnreadCalls };
        if (!tools && reply.Calls.Count > 0) reply = reply with { Answer = WithCalls(reply.Answer, reply.Calls), Calls = [] };
        // What was held back and is no call. When the end took back something that is out already, there is nothing to add to it.
        if (reply.Answer.StartsWith(_answer.ToString(0, _passed), StringComparison.Ordinal) && _passed < reply.Answer.Length && onAnswer != null) await onAnswer(reply.Answer[_passed..]).ConfigureAwait(false);
        return reply;
    }

    /// <summary>An answer with its calls behind it, all in one form, whichever the model used.</summary>
    internal static string WithCalls(string answer, IEnumerable<ChatTemplates.ParsedToolCall> calls)
        => string.Join("\n", calls.Select(c => $"<tool_call>\n{{\"name\": {JsonSerializer.Serialize(c.Name)}, \"arguments\": {c.ArgumentsJson}}}\n</tool_call>").Prepend(answer).Where(part => part.Length > 0));

    async Task PassAsync(ChatReplyReader.Piece piece)
    {
        if (piece.TakeBack) { _answer.Clear(); _passed = 0; }
        if (piece.Reasoning.Length > 0 && onThinking != null) await onThinking(piece.Reasoning).ConfigureAwait(false);
        if (piece.Answer.Length == 0) return;
        _answer.Append(piece.Answer);
        int end = _answer.Length;
        if (tools)
        {
            var text = _answer.ToString();
            int fence = text.IndexOf(Fence, StringComparison.Ordinal);
            if (fence >= 0) end = fence;
            else for (int n = Fence.Length - 1; n > 0; n--) if (text.EndsWith(Fence[..n], StringComparison.Ordinal)) { end -= n; break; }
            if (end < text.Length) while (end > 0 && char.IsWhiteSpace(text[end - 1])) end--;       // the space before it belongs to it
        }
        if (end <= _passed) return;
        var more = _answer.ToString(_passed, end - _passed);
        _passed = end;
        if (onAnswer != null) await onAnswer(more).ConfigureAwait(false);
    }
}
