using System.Text;

namespace SpawnDev.AI.Server;

/// <summary>
/// Cuts a model's output into what it reasoned and what it answers, while it arrives. The parts come without the markup, and without the space around the reasoning. The same
/// parser reads a stream and a whole text, so both give the same.
/// </summary>
/// <param name="inside">The prompt has opened the block already: the text begins with reasoning.</param>
internal sealed class ThinkingParser(bool inside = false)
{
    // One filter, several families: Qwen3 and its kin, and gemma4's channels. A new family means looking at what ITS reasoning looks like (gemma4's went straight
    // through while only the first was known).
    static readonly (string Open, string Close)[] Pairs = [("<think>", "</think>"), ("<|channel>", "<channel|>")];

    /// <summary>What gemma4 writes behind the opening tag: the channel's name, not a thought.</summary>
    const string Channel = "thought";

    string _pending = "";       // not decided yet
    int _pair = inside ? 0 : -1; // the open block, or -1
    bool _named;                // the open block's channel name is behind us
    bool _began;                // some of the open block was given out
    string _space = "";         // space inside the reasoning, until a word follows it
    bool _thought, _spoke;      // some reasoning, some of the answer was given out

    /// <summary>Whether there was a block.</summary>
    public bool Found { get; private set; } = inside;

    /// <summary>The parts that <paramref name="delta"/> decides, in order. With <paramref name="final"/> nothing is held back any more.</summary>
    public List<(bool Thinking, string Text)> Push(string delta, bool final = false)
    {
        _pending += delta;
        var parts = new List<(bool, string)>();
        while (_pair >= 0 ? Inside(parts, final) : Outside(parts, final)) { }
        return parts;
    }

    // Both return whether there is more to look at.
    bool Inside(List<(bool, string)> parts, bool final)
    {
        var close = Pairs[_pair].Close;
        int end = _pending.IndexOf(close, StringComparison.OrdinalIgnoreCase);
        bool complete = final || end >= 0;
        int known = end >= 0 ? end : final ? _pending.Length : _pending.Length - PartialTag(_pending, close);
        if (_pair == 1 && !_named)
        {
            var name = _pending[..known].TrimStart();
            if (!complete && name.Length <= Channel.Length && Channel.StartsWith(name, StringComparison.OrdinalIgnoreCase)) return false; // may still become the name
            _named = true;
            if (name.StartsWith(Channel, StringComparison.OrdinalIgnoreCase) && (name.Length == Channel.Length || char.IsWhiteSpace(name[Channel.Length])))
            {
                _pending = name[Channel.Length..] + _pending[known..];
                return true;
            }
        }
        var text = _space + _pending[..known];
        if (!_began) text = text.TrimStart();
        var words = text.TrimEnd();
        _space = text[words.Length..];
        if (words.Length > 0)
        {
            parts.Add((true, !_began && _thought ? "\n\n" + words : words)); // two blocks are two paragraphs
            _began = _thought = true;
        }
        _pending = _pending[known..];
        if (end < 0) return false;
        _pending = _pending[close.Length..];
        (_pair, _named, _began, _space) = (-1, false, false, "");
        return true;
    }

    bool Outside(List<(bool, string)> parts, bool final)
    {
        if (Found && !_spoke) _pending = _pending.TrimStart();
        // The earliest opener of any family wins, so one family's tag cannot hide inside another's.
        int at = -1;
        for (int i = 0; i < Pairs.Length; i++)
            if (_pending.IndexOf(Pairs[i].Open, StringComparison.OrdinalIgnoreCase) is >= 0 and var here && (at < 0 || here < at)) (at, _pair) = (here, i);
        // None: what could still become one waits, or a tag that comes in two pieces would leak the block behind it.
        int known = at >= 0 ? at : final ? _pending.Length : _pending.Length - Pairs.Max(p => PartialTag(_pending, p.Open));
        if (known > 0) { parts.Add((false, _pending[..known])); _spoke = true; }
        _pending = _pending[known..];
        if (at < 0) return false;
        _pending = _pending[Pairs[_pair].Open.Length..];
        return Found = true;
    }

    /// <summary>How much of the text's end is the beginning of <paramref name="tag"/>.</summary>
    static int PartialTag(string text, string tag)
    {
        for (int length = Math.Min(tag.Length - 1, text.Length); length > 0; length--)
            if (text.AsSpan(text.Length - length).Equals(tag.AsSpan(0, length), StringComparison.OrdinalIgnoreCase)) return length;
        return 0;
    }

    /// <summary>
    /// A whole text. A block that never closes is all reasoning: the model ran out of tokens while it was still at it, and what is there is half a thought and no answer.
    /// </summary>
    public static (string Thinking, string Answer) Split(string text, bool inside = false)
    {
        var parser = new ThinkingParser(inside);
        var (thinking, answer) = (new StringBuilder(), new StringBuilder());
        foreach (var (isThinking, part) in parser.Push(text, final: true)) (isThinking ? thinking : answer).Append(part);
        return (thinking.ToString(), parser.Found ? answer.ToString().TrimStart() : text);
    }
}
