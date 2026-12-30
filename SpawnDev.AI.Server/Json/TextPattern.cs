using System.Text;
using static SpawnDev.AI.Server.Json.TextRule;

namespace SpawnDev.AI.Server.Json;

/// <summary>
/// A regular expression as a rule for the inside of a JSON string: characters, classes (<c>[a-z]</c>, <c>\d \w \s .</c>), groups, <c>|</c>, <c>* + ? {n,m}</c>, and
/// <c>^</c> and <c>$</c> at the ends. As in JSON Schema, a pattern without <c>^</c> or <c>$</c> can begin or end anywhere in the text. What looks around itself or back
/// (<c>(?=...)</c>, <c>\b</c>, <c>\1</c>) is refused.
/// </summary>
internal sealed class TextPattern
{
    private const int LastCharacter = 0x10FFFF;
    private static readonly (int, int)[] Digits = [('0', '9')], Words = [('0', '9'), ('A', 'Z'), ('_', '_'), ('a', 'z')], Spaces = [(9, 13), (' ', ' '), (0xA0, 0xA0), (0x2028, 0x2029), (0xFEFF, 0xFEFF)];
    private readonly string _text;
    private int _at;

    private TextPattern(string text) => _text = text;

    /// <summary>The formats of a string that a schema can name.</summary>
    public static string? OfFormat(string? format) => format switch
    {
        "date" => $"^{Date}$",
        "time" => $"^{Time}$",
        "date-time" => $"^{Date}T{Time}$",
        "duration" => $"^P(\\d{{1,6}}W|(\\d{{1,6}}Y(\\d{{1,6}}M)?(\\d{{1,6}}D)?|\\d{{1,6}}M(\\d{{1,6}}D)?|\\d{{1,6}}D)(T{Hours})?|T{Hours})$",
        "uuid" => "^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$",
        "email" => $"^[A-Za-z0-9_%+-]+(\\.[A-Za-z0-9_%+-]+)*@({Label}\\.)+[A-Za-z]{{2,24}}$",
        "hostname" => $"^{Label}(\\.{Label})*$",
        "ipv4" => $"^{Part4}(\\.{Part4}){{3}}$",
        "ipv6" => "^(([0-9a-f]{1,4}:){7}[0-9a-f]{1,4}|([0-9a-f]{1,4}:){1,7}:|([0-9a-f]{1,4}:){1,6}:[0-9a-f]{1,4}|([0-9a-f]{1,4}:){1,5}(:[0-9a-f]{1,4}){1,2}|([0-9a-f]{1,4}:){1,4}(:[0-9a-f]{1,4}){1,3}"
            + "|([0-9a-f]{1,4}:){1,3}(:[0-9a-f]{1,4}){1,4}|([0-9a-f]{1,4}:){1,2}(:[0-9a-f]{1,4}){1,5}|[0-9a-f]{1,4}:(:[0-9a-f]{1,4}){1,6}|:((:[0-9a-f]{1,4}){1,7}|:))$",
        "uri" => "^[A-Za-z][A-Za-z0-9+.-]*:[A-Za-z0-9._~:/?#@!$&'()*+,;=%\\[\\]-]+$",
        _ => null,
    };
    private const string Date = "\\d{4}-((0[13578]|1[02])-(0[1-9]|[12]\\d|3[01])|(0[469]|11)-(0[1-9]|[12]\\d|30)|02-(0[1-9]|1\\d|2[0-8]))";     // February 29 needs a leap year: left out
    private const string Time = "([01]\\d|2[0-3]):[0-5]\\d:[0-5]\\d(\\.\\d{1,6})?(Z|[+-]([01]\\d|2[0-3]):[0-5]\\d)";
    private const string Hours = "(\\d{1,6}H(\\d{1,6}M)?(\\d{1,6}S)?|\\d{1,6}M(\\d{1,6}S)?|\\d{1,6}S)";
    private const string Label = "[A-Za-z0-9]([A-Za-z0-9-]{0,61}[A-Za-z0-9])?", Part4 = "(25[0-5]|2[0-4]\\d|1\\d\\d|[1-9]?\\d)";

    /// <summary>The rule for the text between the quotes.</summary>
    public static TextRule Read(string pattern, string where)
    {
        var reader = new TextPattern(pattern);
        try
        {
            var rule = reader.Choice(true);
            return reader._at == pattern.Length ? rule : throw reader.Wrong("')' without '('");
        }
        catch (JsonSchemaException e) { throw new JsonSchemaException($"'pattern' in {where}: {e.Message}"); }
    }

    private JsonSchemaException Wrong(string what) => new($"{what}, at {_at + 1} of {_text}");
    private bool Next(char c) { if (_at < _text.Length && _text[_at] == c) { _at++; return true; } return false; }

    // outer: not inside a group, where a pattern without ^ or $ goes on to both sides
    private TextRule Choice(bool outer)
    {
        var options = new List<TextRule>();
        do options.Add(Sequence(outer)); while (Next('|'));
        return Or(options.ToArray());
    }

    private TextRule Sequence(bool outer)
    {
        TextRule anything = Times(Written([(0, LastCharacter)]), 0);
        var parts = new List<TextRule>();
        bool begins = Next('^'), ends = false;
        if (begins && !outer) throw Wrong("'^' inside of a group is not supported");
        while (_at < _text.Length && _text[_at] is not ('|' or ')'))
        {
            if (Next('$'))
            {
                if (!outer || (_at < _text.Length && _text[_at] != '|')) throw Wrong("'$' that is not at the end is not supported");
                ends = true;
                break;
            }
            parts.Add(Repeated(One()));
        }
        if (outer && !begins) parts.Insert(0, anything);
        if (outer && !ends) parts.Add(anything);
        return Then(parts.ToArray());
    }

    private TextRule Repeated(TextRule rule)
    {
        while (_at < _text.Length)
        {
            int least, most;
            if (Next('*')) (least, most) = (0, NoLimit);
            else if (Next('+')) (least, most) = (1, NoLimit);
            else if (Next('?')) (least, most) = (0, 1);
            else if (_text[_at] == '{' && Counts(out least, out most)) { }
            else break;
            Next('?');      // as few as possible: the same texts
            if (most < least) throw Wrong("a repetition with more at least than at most");
            rule = Times(rule, least, most);
        }
        return rule;
    }

    // {n}, {n,}, {n,m}; anything else in braces means itself
    private bool Counts(out int least, out int most)
    {
        least = most = 0;
        int end = _text.IndexOf('}', _at);
        if (end < 0) return false;
        var counts = _text[(_at + 1)..end].Split(',');
        if (counts.Length > 2 || !int.TryParse(counts[0], out least) || least < 0) return false;
        most = counts.Length == 1 ? least : NoLimit;
        if (counts.Length == 2 && counts[1].Length > 0 && (!int.TryParse(counts[1], out most) || most < 0)) return false;
        _at = end + 1;
        return true;
    }

    private TextRule One()
    {
        if (Next('('))
        {
            if (Next('?'))
            {
                if (_at + 1 < _text.Length && _text[_at] is 'P' or '<' && !_text[_at..].StartsWith("<=") && !_text[_at..].StartsWith("<!") && _text.IndexOf('>', _at) is > 0 and int close) _at = close + 1;
                else if (!Next(':')) throw Wrong("a group that looks around itself is not supported");
            }
            var inside = Choice(false);
            return Next(')') ? inside : throw Wrong("'(' without ')'");
        }
        if (Next('[')) return Written(Class());
        if (Next('.')) return Written(Except([('\n', '\n'), ('\r', '\r'), (0x2028, 0x2029)]));
        if (_text[_at] is '*' or '+' or '?') throw Wrong("a repetition of nothing");
        return Written(Characters(false));
    }

    // What one character of the pattern, or one escape, stands for
    private (int, int)[] Characters(bool inClass)
    {
        if (!Next('\\'))
        {
            var rune = Rune.GetRuneAt(_text, _at);
            _at += rune.Utf16SequenceLength;
            return [(rune.Value, rune.Value)];
        }
        if (_at == _text.Length) throw Wrong("a '\\' at the end");
        char c = _text[_at++];
        switch (c)
        {
            case 'd': return Digits;
            case 'D': return Except(Digits);
            case 'w': return Words;
            case 'W': return Except(Words);
            case 's': return Spaces;
            case 'S': return Except(Spaces);
            case 'n': return [('\n', '\n')];
            case 'r': return [('\r', '\r')];
            case 't': return [('\t', '\t')];
            case 'f': return [('\f', '\f')];
            case 'v': return [('\v', '\v')];
            case 'b' when inClass: return [('\b', '\b')];
            case 'x' or 'u':
                int length = c == 'x' ? 2 : 4, value = 0;
                if (_at + length > _text.Length || !int.TryParse(_text.AsSpan(_at, length), System.Globalization.NumberStyles.AllowHexSpecifier, null, out value)) throw Wrong($"'\\{c}' without its number");
                _at += length;
                if (value is >= 0xD800 and < 0xE000) throw Wrong("half of a character");
                return [(value, value)];
            default:
                if (char.IsAsciiLetterOrDigit(c)) throw Wrong($"'\\{c}' is not supported");
                return [(c, c)];
        }
    }

    private (int, int)[] Class()
    {
        bool except = Next('^');
        var all = new List<(int From, int To)>();
        while (!Next(']'))
        {
            if (_at >= _text.Length) throw Wrong("'[' without ']'");
            var first = Characters(true);
            if (first is [var (from, same)] && from == same && _at + 1 < _text.Length && _text[_at] == '-' && _text[_at + 1] != ']')
            {
                _at++;
                var last = Characters(true);
                if (last is not [var (to, end)] || to != end || to < from) throw Wrong("a range that does not go up");
                all.Add((from, to));
            }
            else all.AddRange(first);
        }
        var given = all.ToArray();
        return except ? Except(given) : given;
    }

    private static (int, int)[] Except((int From, int To)[] ranges)
    {
        var left = new List<(int, int)>();
        int next = 0;
        foreach (var (from, to) in ranges.OrderBy(r => r.From)) { if (from > next) left.Add((next, from - 1)); next = Math.Max(next, to + 1); }
        if (next <= LastCharacter) left.Add((next, LastCharacter));
        return left.ToArray();
    }

    /// <summary>One character of a set, as it is written inside a JSON string: with <c>\</c> only where JSON needs it.</summary>
    private TextRule Written((int From, int To)[] set)
    {
        bool Has(int c) { foreach (var (from, to) in set) if (c >= from && c <= to) return true; return false; }
        var options = new List<TextRule>();
        var plain = Enumerable.Range(0x20, 0x60).Where(c => c is not ('"' or '\\') && Has(c)).Select(c => (c, c)).ToArray();
        if (plain.Length > 0) options.Add(Bytes(plain));
        foreach (var (c, written) in new[] { ('"', "\\\""), ('\\', "\\\\"), ('\n', "\\n"), ('\r', "\\r"), ('\t', "\\t"), ('\b', "\\b"), ('\f', "\\f") }) if (Has(c)) options.Add(Text(written));
        for (int c = 0; c < 0x20; c++) if (Has(c) && c is not ('\n' or '\r' or '\t' or '\b' or '\f')) options.Add(Text($"\\u{c:x4}"));
        // beyond ASCII, in stretches whose UTF-8 has one length and no halves of characters
        foreach (var (low, high) in new[] { (0x80, 0x7FF), (0x800, 0xD7FF), (0xE000, 0xFFFF), (0x10000, LastCharacter) })
            foreach (var (from, to) in set)
                if (Math.Max(from, low) is var a && Math.Min(to, high) is var b && a <= b) options.Add(Range(Encoding.UTF8.GetBytes(char.ConvertFromUtf32(a)), Encoding.UTF8.GetBytes(char.ConvertFromUtf32(b))));
        return options.Count > 0 ? Or(options.ToArray()) : throw Wrong("a class without any character");
    }

    // All UTF-8 texts of one character from low to high, both of the same length
    private static TextRule Range(ReadOnlySpan<byte> low, ReadOnlySpan<byte> high)
    {
        if (low.Length == 1) return Bytes((low[0], high[0]));
        if (low[0] == high[0]) return Then(Text([low[0]]), Range(low[1..], high[1..]));
        Span<byte> least = stackalloc byte[low.Length - 1], most = stackalloc byte[low.Length - 1];
        least.Fill(0x80); most.Fill(0xBF);
        var parts = new List<TextRule> { Then(Text([low[0]]), Range(low[1..], most)) };
        if (high[0] - low[0] > 1) parts.Add(Then(Bytes((low[0] + 1, high[0] - 1)), Range(least, most)));
        parts.Add(Then(Text([high[0]]), Range(least, high[1..])));
        return Or(parts.ToArray());
    }
}
