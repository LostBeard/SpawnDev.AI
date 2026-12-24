using SpawnDev.AI.Server;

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
        // A lone closer is not a block. Removing it would eat text on a model that merely mentions the tag.
        Check("An answer </think> with a stray closer.", "An answer </think> with a stray closer.");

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
            ("<|channel>thoughtful words<channel|>Jupiter.", false, "thoughtful words", "Jupiter."),
            (" An indented answer.", false, "", " An indented answer."),
        ];
        foreach (var (text, inside, thinking, answer) in cases)
        {
            for (int cut = 0; cut <= text.Length; cut++) await Assert([text[..cut], text[cut..]], $"split at {cut}");
            await Assert([.. text.Select(c => c.ToString())], "per character");

            async Task Assert(string[] deltas, string how)
            {
                var (thought, said) = ("", "");
                var filter = new AiChatEngine.ThinkingStreamer(d => { said += d; return Task.CompletedTask; }, t => { thought += t; return Task.CompletedTask; }, inside);
                foreach (var d in deltas) await filter.PushAsync(d);
                await filter.FlushTailAsync();
                if (thought != thinking || said != answer) throw new Exception($"\"{text}\" ({how}): thought \"{thought}\", said \"{said}\"");
            }
        }
    }

    private static async Task AssertStream(string text, string[] deltas, string expected, string how)
    {
        var got = "";
        var filter = new AiChatEngine.ThinkingStreamer(d => { got += d; return Task.CompletedTask; });
        foreach (var d in deltas) await filter.PushAsync(d);
        await filter.FlushTailAsync();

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
