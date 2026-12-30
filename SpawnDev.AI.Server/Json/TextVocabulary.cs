using System.Runtime.InteropServices;

namespace SpawnDev.AI.Server.Json;

/// <summary>
/// The tokens of a model in the order of their bytes, to find all that fit at a place in a text: tokens that begin alike are walked once, and when a
/// beginning does not fit, all tokens with it are passed over. One for each loaded model.
/// </summary>
internal sealed class TextVocabulary
{
    private readonly byte[][] _bytes;   // by id
    private readonly int[] _order;      // the ids, ordered by their bytes
    private readonly int[] _same;       // how many bytes a token shares with the one before it in that order

    /// <param name="count">The number of tokens.</param>
    /// <param name="bytesOf">The bytes a token adds to the text; none for a token that must never come inside of it.</param>
    public TextVocabulary(int count, Func<int, byte[]> bytesOf)
    {
        _bytes = new byte[count][];
        for (int id = 0; id < count; id++) _bytes[id] = bytesOf(id);
        _order = Enumerable.Range(0, count).Where(id => _bytes[id].Length > 0).ToArray();
        // By the first eight bytes as one number, which needs no call for each comparison (a browser interprets this), then what is alike in them
        var first = new ulong[_order.Length];
        for (int i = 0; i < first.Length; i++)
        {
            var token = _bytes[_order[i]];
            for (int at = 0; at < 8; at++) first[i] = first[i] << 8 | (at < token.Length ? token[at] : 0u);
        }
        System.Array.Sort(first, _order);
        for (int from = 0, to; from < first.Length; from = to)
        {
            for (to = from + 1; to < first.Length && first[to] == first[from]; to++) { }
            if (to - from > 1) System.Array.Sort(_order, from, to - from, Comparer<int>.Create((a, b) => _bytes[a].AsSpan().SequenceCompareTo(_bytes[b])));
        }
        _same = new int[_order.Length];
        for (int i = 1; i < _order.Length; i++) _same[i] = _bytes[_order[i - 1]].AsSpan().CommonPrefixLength(_bytes[_order[i]]);
    }

    internal ReadOnlySpan<int> Order => _order;
    public int Count => _bytes.Length;
    public ReadOnlySpan<byte> BytesOf(int token) => (uint)token < (uint)_bytes.Length ? _bytes[token] : [];

    /// <summary>The tokens that fit at a place, one bit for each. Kept with the place.</summary>
    public ReadOnlySpan<ulong> Fitting(TextWalker walker, TextWalker.Place place)
    {
        if (place.Fitting is { } known) return known;
        var fits = new ulong[(_bytes.Length + 63) / 64];
        var path = new List<TextWalker.Place> { place };   // path[n]: after the first n bytes of the current token
        int failed = int.MaxValue;                          // the current beginning of this many bytes does not fit
        for (int i = 0; i < _order.Length; i++)
        {
            int shared = _same[i];
            if (shared >= failed) continue;
            failed = int.MaxValue;
            CollectionsMarshal.SetCount(path, Math.Min(path.Count, shared + 1));
            var bytes = _bytes[_order[i]];
            for (int at = path.Count - 1; at < bytes.Length; at++)
            {
                if (walker.After(path[at], bytes[at]) is not { } next) { failed = at + 1; break; }
                path.Add(next);
            }
            if (failed == int.MaxValue) fits[_order[i] >> 6] |= 1UL << (_order[i] & 63);
        }
        return place.Fitting = fits;
    }
}
