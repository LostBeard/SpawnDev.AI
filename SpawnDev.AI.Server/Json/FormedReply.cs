namespace SpawnDev.AI.Server.Json;

/// <summary>
/// Splits a reply that is held to a form where its answer begins. What comes before goes to the reader that knows reasoning and calls of tools; the answer goes
/// on as it is: a reader would find the marks that a string of the JSON contains, and split it there.
/// </summary>
/// <param name="form">The form. It has to know a token before the text of that token comes here.</param>
/// <param name="before">Gets the text before the answer, without the white space between the two: its reader would keep that until the end, and it would come behind the answer.</param>
/// <param name="answer">Gets the answer, without white space before it.</param>
internal sealed class FormedReply(AnswerForm form, Func<string, Task> before, Func<string, Task>? answer)
{
    private readonly System.Text.StringBuilder _reply = new(), _answer = new();
    private int _passed;        // so much of the reply went to one of the two
    private int _begins = -1;   // where the answer begins in it

    /// <summary>The answer so far. It is all of the reply that is one: with <see cref="Begun"/> false there is none.</summary>
    public string Answer => _answer.ToString();
    public bool Begun => _begins >= 0;

    /// <summary>The next text of the reply.</summary>
    public async Task PushAsync(string text)
    {
        _reply.Append(text);
        // The form can be some tokens further than the text (a round with drafts): until the text gets to the place where the answer begins, all of it is before that
        if (_begins < 0 && form.Begun && _reply.Length >= form.Before)
        {
            _begins = form.Before;
            // A decoder can drop the space that its vocabulary puts before a text (SentencePiece): then all of it is one character further to the front
            if (_begins > 0 && _reply[_begins - 1] == form.First) _begins--;
        }
        if (_begins < 0 || _passed < _begins)
        {
            int to = _begins < 0 ? _reply.Length : _begins;
            int said = to;
            while (said > _passed && char.IsWhiteSpace(_reply[said - 1])) said--;
            if (said > _passed) await before(_reply.ToString(_passed, said - _passed)).ConfigureAwait(false);
            _passed = _begins < 0 ? said : to;
        }
        if (_begins < 0 || _passed == _reply.Length) return;
        // An answer that goes on (AnswerForm.Resume) can do that inside of a string, where a space counts
        if (_answer.Length == 0 && !form.Resumed) while (_passed < _reply.Length && char.IsWhiteSpace(_reply[_passed])) _passed++;
        if (_passed == _reply.Length) return;
        var more = _reply.ToString(_passed, _reply.Length - _passed);
        _passed = _reply.Length;
        _answer.Append(more);
        if (answer != null) await answer(more).ConfigureAwait(false);
    }

    /// <summary>The reply is complete: passes on the white space at the end of one without an answer.</summary>
    public async Task FinishAsync()
    {
        if (_begins >= 0 || _passed == _reply.Length) return;
        await before(_reply.ToString(_passed, _reply.Length - _passed)).ConfigureAwait(false);
        _passed = _reply.Length;
    }
}
