using SpawnDev.AI.Server;
using SpawnDev.ILGPU.ML.Preprocessing;

namespace SpawnDev.AI.Demo.Tests;

/// <summary>
/// The thinking filter removes exactly the reasoning, whatever way the deltas happen to be cut.
/// </summary>
/// <remarks>
/// ⚠️ NOT heavy - pure string logic, no model. That is deliberate and it covers something the model-backed
/// gate CANNOT: <c>&lt;think&gt;</c> is a single token in Qwen3's vocabulary, so a real stream almost never
/// splits it, and the delta-boundary handling - the subtle half of this filter - would go permanently
/// unexercised by any number of live runs.
/// </remarks>
public sealed class ThinkingFilterTests
{
    /// <summary>Blocks are removed, and text outside them survives intact.</summary>
    [AiTest(Timeout = 30_000)]
    public Task ThinkBlocksAreRemovedAndTheAnswerSurvives()
    {
        Check("<think>I should be brief.</think>Hello there.", "Hello there.");
        Check("Before.<think>hmm</think>After.", "Before.After.");
        Check("<think>one</think>A<think>two</think>B", "AB");
        // Nothing to strip must come back byte-identical - the filter is on every reply from every model,
        // so a non-reasoning model must not have its text reshaped in passing.
        Check("Plain answer with no markup.", "Plain answer with no markup.");
        Check("", "");
        // A lone closer: the prompt had opened the block (DeepSeek R1), and what stands before it was reasoning.
        Check("I should be brief.</think>\n\nHello there.", "Hello there.");

        // 🔴 UNCLOSED: the budget ran out mid-monologue. Everything after the opener is a severed
        // half-thought, not an answer, and showing it would put the model's private deliberation on screen.
        Check("<think>I was still reasoning when the budget ran", "");
        Check("Some answer.<think>then it kept going", "Some answer.");

        // 🔴 GEMMA4'S OWN MARKUP. Its reasoning arrives as a channel, not a <think> tag - MEASURED from
        // gemma4:12b: "<|channel>thought <channel|>Jupiter is the largest planet in our solar system."
        // A filter that knew only Qwen3's tag let that straight through to the screen and the TTS.
        Check("<|channel>thought <channel|>Jupiter is the largest planet.", "Jupiter is the largest planet.");
        Check("<|channel>thought reasoning<channel|>The answer.", "The answer.");
        Check("Before.<|channel>x<channel|>After.", "Before.After.");
        Check("<|channel>never closed", "");
        // Mixed families in one reply, in either order.
        Check("<think>a</think><|channel>b<channel|>Answer.", "Answer.");
        Check("<|channel>b<channel|><think>a</think>Answer.", "Answer.");
        // Mistral, Seed, gpt-oss: until 1.6.2 their reasoning went to the screen.
        Check("[THINK]I should be brief.[/THINK]Hello there.", "Hello there.");
        Check("<seed:think>I should be brief.</seed:think>Hello there.", "Hello there.");
        Check("<|channel|>analysis<|message|>I should be brief.<|end|><|start|>assistant<|channel|>final<|message|>Hello there.", "Hello there.");
        return Task.CompletedTask;
    }

    /// <summary>
    /// Streaming produces exactly what a whole-string strip would, at EVERY possible delta boundary.
    /// </summary>
    /// <remarks>
    /// 🔴 THE REAL GUARD. The filter has to decide what is safe to emit before it has seen the rest, so the
    /// failure mode is a tag split across two deltas: "&lt;thi" + "nk&gt;" flashes the opener on screen and
    /// then leaks the entire monologue, and "&lt;/thin" + "k&gt;" never closes so the answer is swallowed.
    /// Splitting at one arbitrary point would test one of hundreds of boundaries; this walks all of them,
    /// which is the only way the property is actually established.
    /// </remarks>
    [AiTest(Timeout = 30_000)]
    public async Task StreamingMatchesAWholeStringStripAtEverySplit()
    {
        string[] cases =
        {
            "<think>reasoning here</think>The answer.",
            "Lead in.<think>a</think>tail",
            "<think>x</think><think>y</think>done",
            "no markup at all",
            "<think>unclosed and truncated",
            "answer first<think>trailing thought</think>",
            // gemma4's channel markup, split at every boundary too: "<|chan" + "nel>" is the same class
            // of leak as "<thi" + "nk>", and its opener is longer so it has more places to split.
            "<|channel>thought <channel|>Jupiter is the largest planet.",
            "Before.<|channel>x<channel|>After.",
            "<|channel>unclosed channel",
            "<think>a</think><|channel>b<channel|>both families",
        };

        foreach (var text in cases)
        {
            var expected = AiChatEngine.StripThinking(text);

            // Every single-cut split, plus per-character deltas - the worst case a tokenizer can produce.
            for (int cut = 0; cut <= text.Length; cut++)
                await AssertStream(text, new[] { text[..cut], text[cut..] }, expected, $"split at {cut}");

            await AssertStream(text, text.Select(c => c.ToString()).ToArray(), expected, "per character");
        }
    }

    /// <summary>The reasoning itself, for a request that asked for it: without markup, without space around it, and the same however the deltas are cut.</summary>
    [AiTest(Timeout = 30_000)]
    public async Task TheReasoningArrivesApartFromTheAnswerAtEverySplit()
    {
        (string Text, bool Inside, string Thinking, string Answer)[] cases =
        [
            ("<think>\nFirst this.\n\nThen that.\n</think>\n\nThe answer.", false, "First this.\n\nThen that.", "The answer."),
            ("First this.\n</think>\n\nThe answer.", true, "First this.", "The answer."), // the prompt opened the block (Qwen4, DeepSeek R1)
            ("<think>\n\n</think>\n\nThe answer.", false, "", "The answer."),
            ("<think>one</think>A<think>two</think> B", false, "one\n\ntwo", "A B"),
            ("<think>a < b and </thin air", false, "a < b and </thin air", ""), // never closed: no answer
            ("<|channel>thought\nLarge planets.\n<channel|>Jupiter.", false, "Large planets.", "Jupiter."), // gemma4 names the channel first
            ("<|channel>thought <channel|>Jupiter.", false, "", "Jupiter."),
            ("[THINK]First this.[/THINK]The answer.", false, "First this.", "The answer."),
            ("<|channel|>analysis<|message|>First this.<|end|><|start|>assistant<|channel|>final<|message|>The answer.", false, "First this.", "The answer."),
            (" An indented answer.", false, "", " An indented answer."),
        ];
        foreach (var (text, inside, thinking, answer) in cases)
        {
            for (int cut = 0; cut <= text.Length; cut++) await Assert([text[..cut], text[cut..]], $"split at {cut}");
            await Assert([.. text.Select(c => c.ToString())], "per character");

            async Task Assert(string[] deltas, string how)
            {
                var (thought, said) = ("", "");
                var filter = new ReplyStreamer(new ChatReplyReader(null, inside ? "assistant\n<think>\n" : ""), d => { said += d; return Task.CompletedTask; }, t => { thought += t; return Task.CompletedTask; });
                foreach (var d in deltas) await filter.PushAsync(d);
                var reply = await filter.FinishAsync();
                if (thought != thinking || said != answer || reply.Reasoning != thinking || reply.Answer != answer) throw new Exception($"\"{text}\" ({how}): thought \"{thought}\", said \"{said}\"");
            }
        }
    }

    /// <summary>Calls of tools never reach the stream, in whatever form a model writes them, and what is no call does, all of it. The same at every split.</summary>
    [AiTest(Timeout = 60_000)]
    public async Task CallsStayOutOfTheStreamAtEverySplit()
    {
        string[] weather = ["""{"type":"function","function":{"name":"weather","parameters":{"type":"object","properties":{"city":{"type":"string"}}}}}"""];
        (string Text, bool Tools, string Answer, int Calls)[] cases =
        [
            ("Let me look.\n<tool_call>\n{\"name\": \"weather\", \"arguments\": {\"city\": \"Oslo\"}}\n</tool_call>", true, "Let me look.", 1),
            ("<tool_call>\n<function=weather>\n<parameter=city>\nOslo\n</parameter>\n</function>\n</tool_call>", true, "", 1),
            ("[TOOL_CALLS]weather[ARGS]{\"city\": \"Oslo\"}", true, "", 1),
            ("<|channel|>commentary to=functions.weather<|constrain|>json<|message|>{\"city\": \"Oslo\"}<|call|>", true, "", 1),
            ("{\"name\": \"weather\", \"arguments\": {\"city\": \"Oslo\"}}", true, "", 1),
            ("```json\n{\"name\": \"weather\", \"arguments\": {\"city\": \"Oslo\"}}\n```", true, "", 1),
            ("Sure:\n```json\n{\"name\": \"weather\", \"arguments\": {\"city\": \"Oslo\"}}\n```", true, "Sure:", 1),
            ("<think>Maybe <tool_call>{\"name\": \"weather\", \"arguments\": {}}</tool_call>? No.</think>It is cold in Oslo.", true, "It is cold in Oslo.", 0), // only considered
            ("Like this:\n```csharp\nvar a = 1;\n```\nDone.", true, "Like this:\n```csharp\nvar a = 1;\n```\nDone.", 0), // a real code block
            ("{ is a brace, and ` a tick", true, "{ is a brace, and ` a tick", 0),
            (" orange, and \"red\".", true, " orange, and \"red\".", 0), // a resumed answer: the space at the splice
            ("Let me look. <tool_call>{\"name\": \"weather\", \"argu", true, "Let me look.\n<tool_call>{\"name\": \"weather\", \"argu", 0), // the length limit cut it: shown, not silently gone
            ("Hi. <tool_call>{\"name\": \"weather\", \"arguments\": {}}</tool_call>", false, "Hi.\n<tool_call>\n{\"name\": \"weather\", \"arguments\": {}}\n</tool_call>", 0), // nobody offered a tool: text
        ];
        // A reasoning without a beginning, whose end comes when it is out already: nothing of the answer behind it may be missing.
        var late = "";
        var taken = new ReplyStreamer(new ChatReplyReader(weather), d => { late += d; return Task.CompletedTask; }, tools: true);
        foreach (var c in "I should show it.</think>Like this:\n```\na\n```\nDone.") await taken.PushAsync(c.ToString());
        var whole = (await taken.FinishAsync()).Answer;
        if (whole != "Like this:\n```\na\n```\nDone." || !late.EndsWith(whole)) throw new Exception($"after a reasoning without a beginning: streamed \"{late}\", said \"{whole}\"");
        // A call that nobody can read is text at the end of the answer, and told as what it is when tools were offered. One with its brackets in the wrong order can be read.
        foreach (var (written, offered, calls, unread) in new[]
        {
            ("<tool_call>{\"name\": \"weather\", \"arguments\": {\"city\": \"Par", true, 0, true), ("<tool_call>{\"name\": \"weather\", \"arguments\": {\"city\": \"Par", false, 0, false),
            ("<tool_call>{\"name\": \"weather\", \"arguments\": {\"city\": [\"Paris\"}]}</tool_call>", true, 1, false), ("It rains.", true, 0, false),
        })
        {
            var said = ""; var streamer = new ReplyStreamer(new ChatReplyReader(offered ? weather : null), d => { said += d; return Task.CompletedTask; }, tools: offered);
            await streamer.PushAsync(written); var reply = await streamer.FinishAsync();
            if (reply.Calls.Count != calls || (streamer.UnreadCall != null) != unread || unread && (!reply.Answer.EndsWith(streamer.UnreadCall!) || said != reply.Answer)) throw new Exception($"\"{written}\", tools {offered}: {reply.Calls.Count} calls, unread \"{streamer.UnreadCall}\", said \"{said}\"");
        }
        foreach (var (text, tools, answer, calls) in cases)
        {
            for (int cut = 0; cut <= text.Length; cut++) await Assert([text[..cut], text[cut..]], $"split at {cut}");
            await Assert([.. text.Select(c => c.ToString())], "per character");

            async Task Assert(string[] deltas, string how)
            {
                var said = "";
                var filter = new ReplyStreamer(new ChatReplyReader(tools ? weather : null), d => { said += d; return Task.CompletedTask; }, tools: tools);
                foreach (var d in deltas) await filter.PushAsync(d);
                var reply = await filter.FinishAsync();
                if (said != answer || reply.Answer != answer || reply.Calls.Count != calls) throw new Exception($"\"{text}\" ({how}): streamed \"{said}\", said \"{reply.Answer}\", {reply.Calls.Count} calls");
            }
        }
    }

    private static async Task AssertStream(string text, string[] deltas, string expected, string how)
    {
        var got = "";
        var filter = new ReplyStreamer(new ChatReplyReader(), d => { got += d; return Task.CompletedTask; });
        foreach (var d in deltas) await filter.PushAsync(d);
        await filter.FinishAsync();

        // TrimStart: the whole-string strip trims leading space left where a block was removed, and the
        // streaming path cannot - it has already emitted. Compare on the same footing.
        if (got.TrimStart() != expected)
            throw new Exception($"streaming ({how}) gave \"{got}\" but a whole-string strip of "
                + $"\"{text}\" gives \"{expected}\" - a tag split across deltas is mishandled");
    }

    private static void Check(string input, string expected)
    {
        var got = AiChatEngine.StripThinking(input);
        if (got != expected)
            throw new Exception($"StripThinking(\"{input}\") = \"{got}\", expected \"{expected}\"");
    }
}
