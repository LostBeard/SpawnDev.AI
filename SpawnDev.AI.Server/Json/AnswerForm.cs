namespace SpawnDev.AI.Server.Json;

/// <summary>
/// Holds one answer of a model to a form: says of each token whether it may come next. What comes before the answer, such as the model's
/// reasoning, is free.
/// </summary>
/// <param name="walker">The rules of the form. Can serve several answers, one after the other.</param>
/// <param name="vocabulary">The tokens of the model.</param>
/// <param name="ends">The tokens that end a reply. They fit when the text is complete.</param>
/// <param name="isMark">Whether a token is a mark that splits a reply into its parts (reasoning, calls of tools). Such a token never belongs to the text.</param>
/// <param name="marks">Whether the reply may leave its answer for another part before the text begins: a model that thinks, or that was offered tools.</param>
/// <param name="inAnswer">Gets each new piece of text outside of the form and says whether the reply is in its answer after it. Null: the answer begins at once.</param>
/// <param name="answering">Whether the reply begins in its answer.</param>
internal sealed class AnswerForm(TextWalker walker, TextVocabulary vocabulary, IReadOnlyCollection<int> ends, Func<int, bool> isMark, bool marks,
    Func<int, bool>? inAnswer = null, bool answering = true)
{
    private readonly HashSet<int> _ends = [.. ends];
    private TextWalker.Place _place = walker.Start;
    private bool _answering = answering, _begun, _left;

    /// <summary>The form is complete: nothing but the end can follow.</summary>
    public bool Complete => _answering && _place.MustEnd && _place.CanEnd;

    /// <summary>
    /// The text of the answer so far. This IS the answer: whoever looks for marks in it (a reasoning, a call of a tool) would find those that a string of the
    /// JSON contains, and split it there.
    /// </summary>
    public string Text => _text.ToString();

    /// <summary>The answer has begun: from here on the reply is <see cref="Text"/>.</summary>
    public bool Begun => _begun;

    /// <summary>The text that came since the last call.</summary>
    public string Take()
    {
        var more = _text.ToString(_taken, _text.Length - _taken);
        _taken = _text.Length;
        return more;
    }

    private readonly System.Text.StringBuilder _text = new();
    private readonly System.Text.Decoder _decoder = System.Text.Encoding.UTF8.GetDecoder();     // a token can end inside of a character
    private int _taken;

    /// <summary>How many tokens did not fit (a measure for how much the form costs).</summary>
    public int Misfits { get; private set; }

    /// <summary>Whether <paramref name="token"/> may come next.</summary>
    public bool Fits(int token)
    {
        bool fits = Allows(token);
        if (!fits) Misfits++;
        return fits;
    }

    private bool Allows(int token)
    {
        // An answer that never came is an answer too when the reply went elsewhere: a call of a tool, or reasoning that ends with the reply
        if (_ends.Contains(token)) return !_answering || (_begun ? _place.CanEnd : _left || _place.CanEnd);
        // no text: it brings the reply no further, and a model could write such tokens for ever
        var bytes = vocabulary.BytesOf(token);
        if (bytes.Length == 0) return false;
        if (!_answering) return true;
        if (isMark(token)) return marks && !_begun;
        return walker.After(_place, bytes) != null;
    }

    /// <summary><paramref name="token"/>, which fits, was written.</summary>
    public void Add(int token)
    {
        if (_ends.Contains(token)) return;
        if (_answering && !isMark(token))
        {
            _place = walker.After(_place, vocabulary.BytesOf(token)) ?? throw new InvalidOperationException($"token {token} does not fit, and was written");
            if (!_begun && !IsSpace(vocabulary.BytesOf(token))) _begun = true;
            if (!_begun) { inAnswer?.Invoke(token); return; }
            var bytes = vocabulary.BytesOf(token);
            var chars = new char[bytes.Length + 2];
            _text.Append(chars, 0, _decoder.GetChars(bytes, chars, false));
            return;
        }
        _left = true;
        _answering = inAnswer?.Invoke(token) ?? true;
        if (_answering) _place = walker.Start;
    }

    /// <summary>Sets the logit of every token that does not fit to minus infinity.</summary>
    /// <exception cref="InvalidOperationException">No token of this vocabulary fits, which ends the answer.</exception>
    public void LeaveOut(Span<float> logits)
    {
        if (!_answering)
        {
            for (int id = 0; id < logits.Length; id++) if (!Allows(id)) logits[id] = float.NegativeInfinity;
            return;
        }
        var fitting = vocabulary.Fitting(walker, _place);
        bool any = false;
        for (int id = 0; id < logits.Length; id++)
        {
            bool fits = id >> 6 < fitting.Length && (fitting[id >> 6] >> (id & 63) & 1) != 0;
            // ends and marks are few and follow rules of their own
            if (_ends.Contains(id) || isMark(id)) fits = Allows(id);
            if (fits) any = true; else logits[id] = float.NegativeInfinity;
        }
        if (!any) throw new InvalidOperationException("no token of this model can continue the text in the form that was asked for");
    }

    private static bool IsSpace(ReadOnlySpan<byte> text) { foreach (byte b in text) if (b is not (0x20 or 0x09 or 0x0A or 0x0D)) return false; return true; }
}
