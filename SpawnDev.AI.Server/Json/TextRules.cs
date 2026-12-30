namespace SpawnDev.AI.Server.Json;

/// <summary>
/// A rule for the bytes of a text: a set of bytes, rules one after the other, a choice, a repetition. Rules can refer to each other in circles
/// (<see cref="Later"/>), so they describe nested texts such as JSON.
/// </summary>
internal abstract class TextRule
{
    /// <summary>One byte of a set.</summary>
    public sealed class Byte(UInt128 low, UInt128 high) : TextRule
    {
        public bool Has(byte b) => ((b < 128 ? low >> b : high >> (b - 128)) & 1) != 0;
    }

    /// <summary>One rule after the other.</summary>
    public sealed class Row(TextRule[] parts) : TextRule { public readonly TextRule[] Parts = parts; }

    /// <summary>One of several rules.</summary>
    public sealed class Either(TextRule[] options) : TextRule { public readonly TextRule[] Options = options; }

    /// <summary>A rule <paramref name="least"/> to <paramref name="most"/> times.</summary>
    public sealed class Repeat(TextRule what, int least, int most) : TextRule
    {
        public readonly TextRule What = what; public readonly int Least = least, Most = most;
    }

    /// <summary>A rule that is given later.</summary>
    public sealed class Later : TextRule { public TextRule? Rule; }

    public const int NoLimit = int.MaxValue;
    public static readonly TextRule Nothing = new Row([]);

    public static TextRule Bytes(params (int From, int To)[] ranges)
    {
        UInt128 low = 0, high = 0;
        foreach (var (from, to) in ranges)
            for (int b = from; b <= to; b++) if (b < 128) low |= UInt128.One << b; else high |= UInt128.One << (b - 128);
        return new Byte(low, high);
    }
    public static TextRule OneOf(string ascii) => Bytes(ascii.Select(c => ((int)c, (int)c)).ToArray());
    public static TextRule Text(string text) => Text(System.Text.Encoding.UTF8.GetBytes(text));
    public static TextRule Text(byte[] text) => text.Length == 1 ? Bytes((text[0], text[0])) : new Row(text.Select(b => Bytes((b, b))).ToArray());
    public static TextRule Then(params TextRule[] parts) => parts.Length == 1 ? parts[0] : new Row(parts);
    public static TextRule Or(params TextRule[] options) => options.Length == 1 ? options[0] : new Either(options);
    public static TextRule Maybe(TextRule rule) => new Either([rule, Nothing]);
    public static TextRule Times(TextRule rule, int least, int most = NoLimit) => new Repeat(rule, least, most);
}

/// <summary>
/// Follows a text byte by byte along a <see cref="TextRule"/>. A place in the text (<see cref="Place"/>) knows which bytes may come next and
/// whether the text may end. Places never change and are kept, so going back to one costs nothing and the second walk over the same place is an
/// array access. Not for several threads at once.
/// </summary>
internal sealed class TextWalker
{
    // What is still to come after the current rule: "go on in this row at Index" or "this repetition has run Index times".
    private sealed class Rest(int id, TextRule rule, int index, Rest? next)
    {
        public readonly int Id = id; public readonly TextRule Rule = rule; public readonly int Index = index; public readonly Rest? Next = next;
    }

    /// <summary>A place in a text.</summary>
    public sealed class Place
    {
        internal (TextRule.Byte Byte, int Then)[] Awaits = [];
        internal Place?[]? Following;
        internal ulong[]? Fitting;
        /// <summary>The text may end here.</summary>
        public bool CanEnd { get; internal set; }
        /// <summary>The text can only end here.</summary>
        public bool MustEnd => Awaits.Length == 0;
    }

    private readonly Dictionary<(TextRule, int, int), int> _restIds = [];
    private readonly List<Rest> _rests = [];
    private readonly Dictionary<string, Place> _places = [];
    private static readonly Place Impossible = new();

    /// <summary>The start of the text.</summary>
    public Place Start { get; }

    public TextWalker(TextRule rule)
    {
        var found = new Finding();
        Enter(rule, -1, found);
        Start = Keep(found);
    }

    /// <summary>The place after <paramref name="next"/>, or null when it does not fit.</summary>
    public Place? After(Place place, byte next)
    {
        var following = place.Following ??= new Place?[256];
        if (following[next] is { } known) return ReferenceEquals(known, Impossible) ? null : known;
        var found = new Finding();
        foreach (var (rule, rest) in place.Awaits) if (rule.Has(next)) Leave(rest, found);
        var after = found.Awaits.Count == 0 && !found.CanEnd ? null : Keep(found);
        following[next] = after ?? Impossible;
        return after;
    }

    /// <summary>The place after a whole text, or null when it does not fit.</summary>
    public Place? After(Place place, ReadOnlySpan<byte> text)
    {
        Place? at = place;
        foreach (byte b in text) if ((at = After(at, b)) == null) return null;
        return at;
    }

    private sealed class Finding
    {
        public readonly List<(TextRule.Byte Byte, int Then)> Awaits = [];
        public readonly HashSet<(TextRule, int, int)> Seen = [];
        public bool CanEnd;
    }

    private int RestOf(TextRule rule, int index, int next)
    {
        if (_restIds.TryGetValue((rule, index, next), out int id)) return id;
        id = _rests.Count;
        _rests.Add(new(id, rule, index, next < 0 ? null : _rests[next]));
        _restIds.Add((rule, index, next), id);
        return id;
    }

    // Finds every byte with which the rule can begin
    private void Enter(TextRule rule, int rest, Finding found)
    {
        switch (rule)
        {
            case TextRule.Byte one:
                if (found.Seen.Add((rule, 0, rest))) found.Awaits.Add((one, rest));
                break;
            case TextRule.Row row: EnterRow(row, 0, rest, found); break;
            case TextRule.Either either:
                if (found.Seen.Add((rule, 0, rest))) foreach (var option in either.Options) Enter(option, rest, found);
                break;
            case TextRule.Repeat repeat: EnterRepeat(repeat, 0, rest, found); break;
            case TextRule.Later later:   // seen already: a rule that is only itself, with which no text begins
                if (found.Seen.Add((rule, 0, rest))) Enter(later.Rule ?? throw new InvalidOperationException("a rule was never given"), rest, found);
                break;
            default: throw new InvalidOperationException(rule.GetType().Name);
        }
    }

    private void EnterRow(TextRule.Row row, int index, int rest, Finding found)
    {
        if (index == row.Parts.Length) Leave(rest, found);
        // the last part needs no return to its row, so rules that end in themselves do not pile up
        else Enter(row.Parts[index], index == row.Parts.Length - 1 ? rest : RestOf(row, index + 1, rest), found);
    }

    private void EnterRepeat(TextRule.Repeat repeat, int count, int rest, Finding found)
    {
        // without an upper limit only "often enough" counts, so a long text does not make new places
        if (repeat.Most == TextRule.NoLimit && count > repeat.Least) count = repeat.Least;
        if (!found.Seen.Add((repeat, count, rest))) return;
        if (count < repeat.Most) Enter(repeat.What, RestOf(repeat, repeat.Most == TextRule.NoLimit ? Math.Min(count + 1, repeat.Least) : count + 1, rest), found);
        if (count >= repeat.Least) Leave(rest, found);
    }

    private void Leave(int rest, Finding found)
    {
        if (rest < 0) { found.CanEnd = true; return; }
        var back = _rests[rest];
        if (back.Rule is TextRule.Row row) EnterRow(row, back.Index, back.Next?.Id ?? -1, found);
        else EnterRepeat((TextRule.Repeat)back.Rule, back.Index, back.Next?.Id ?? -1, found);
    }

    private Place Keep(Finding found)
    {
        var awaits = found.Awaits.Select(a => (a.Byte, a.Then, Id: ByteId(a.Byte))).OrderBy(a => a.Id).ThenBy(a => a.Then).ToArray();
        var key = string.Join(' ', awaits.Select(a => $"{a.Id}.{a.Then}")) + (found.CanEnd ? "!" : "");
        if (!_places.TryGetValue(key, out var place))
            _places.Add(key, place = new() { Awaits = awaits.Select(a => (a.Byte, a.Then)).ToArray(), CanEnd = found.CanEnd });
        return place;
    }

    private readonly Dictionary<TextRule, int> _byteIds = [];
    private int ByteId(TextRule rule) { if (!_byteIds.TryGetValue(rule, out int id)) _byteIds.Add(rule, id = _byteIds.Count); return id; }

    /// <summary>How many places are kept (for tests).</summary>
    internal int Places => _places.Count;
}
