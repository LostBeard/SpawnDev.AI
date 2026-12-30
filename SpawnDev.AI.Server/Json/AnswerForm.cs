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
/// <param name="leaves">Which of the marks may take the reply out of its answer, when <paramref name="marks"/> allows it at all. Null: each.</param>
/// <param name="needed">Whether the reply cannot end without an answer, in its reasoning or behind it: no tools were offered, whose call would be all of it.</param>
internal sealed class AnswerForm(TextWalker walker, TextVocabulary vocabulary, IReadOnlyCollection<int> ends, Func<int, bool> isMark, bool marks,
    Func<int, bool>? inAnswer = null, bool answering = true, Func<int, bool>? leaves = null, bool needed = false)
{
    private readonly HashSet<int> _ends = [.. ends];
    private TextWalker.Place _place = walker.Start;
    private bool _answering = answering, _begun, _left;

    /// <summary>The form is complete: nothing but the end can follow.</summary>
    public bool Complete => _answering && _place.MustEnd && _place.CanEnd;

    /// <summary>The answer has begun: from here on the reply is the text of the form, whatever marks a string of the JSON contains.</summary>
    public bool Begun => _begun;

    /// <summary>How many characters the reply had before its answer began (<see cref="Begun"/>): reasoning, calls of tools, empty lines.</summary>
    public int Before { get; private set; }

    /// <summary>The first character of the answer that is no white space.</summary>
    public char First { get; private set; }

    private readonly System.Text.Decoder _decoder = System.Text.Encoding.UTF8.GetDecoder();     // a token can end inside of a character
    private char[] _chars = new char[64];

    /// <summary>Goes on with an answer whose beginning was written before.</summary>
    /// <returns>Whether that beginning fits the form.</returns>
    public bool Resume(string text)
    {
        if (walker.After(walker.Start, System.Text.Encoding.UTF8.GetBytes(text)) is not { } place) return false;
        (_place, _answering, _begun, Resumed) = (place, true, true, true);
        return true;
    }

    /// <summary>The answer goes on with a text that was written before (<see cref="Resume"/>).</summary>
    public bool Resumed { get; private set; }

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
        if (_ends.Contains(token)) return !_answering ? !needed : _begun ? _place.CanEnd : _left && !needed || _place.CanEnd;
        // no text: it brings the reply no further, and a model could write such tokens for ever
        var bytes = vocabulary.BytesOf(token);
        if (bytes.Length == 0) return false;
        if (!_answering) return true;
        if (isMark(token)) return marks && !_begun && leaves?.Invoke(token) != false;
        return walker.After(_place, bytes) != null;
    }

    /// <summary><paramref name="token"/>, which fits, was written.</summary>
    public void Add(int token)
    {
        if (_ends.Contains(token)) return;
        if (_answering && !isMark(token))
        {
            var bytes = vocabulary.BytesOf(token);
            _place = walker.After(_place, bytes) ?? throw new InvalidOperationException($"token {token} does not fit, and was written");
            if (_begun) return;
            int first = bytes.IndexOfAnyExcept(" \t\r\n"u8);
            if (first < 0) { Count(token); inAnswer?.Invoke(token); return; }
            (First, _begun) = ((char)bytes[first], true);       // JSON begins with an ASCII character
            return;
        }
        bool was = _answering;
        Count(token);
        _answering = inAnswer?.Invoke(token) ?? true;
        if (!was || !_answering) _left = true;      // a mark can also change nothing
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

    private void Count(int token)
    {
        var bytes = vocabulary.BytesOf(token);
        if (_chars.Length < bytes.Length + 2) _chars = new char[bytes.Length + 2];
        Before += _decoder.GetChars(bytes, _chars, false);
    }
}
