using SpawnDev.ILGPU.ML.Pipelines;

namespace SpawnDev.AI.Server;

public sealed partial class AiChatEngine
{
    /// <summary>
    /// Looks at the pictures of a chat and reads it up to and including the last of them, while its user still types: the question then waits for its own words only. On a small graphics chip a picture takes 20 s, in a browser more than a
    /// minute (Worf, 2026-12-29). Nothing is answered. A message that comes meanwhile goes first, and one with the same pictures goes on from where this has come to.
    /// </summary>
    /// <param name="request">
    /// The request that the question will be, without its words: everything in front of the picture has to be the same (system text, tools, <see cref="AiChatRequest.Think"/>, the messages before).
    /// </param>
    /// <param name="ct">Stops it, for example when the picture is taken away again. It does not throw then.</param>
    /// <exception cref="AiPictureException">The model cannot see, or a picture cannot be read. The question would fail in the same way.</exception>
    public async Task<AiReadAhead> ReadAheadAsync(AiChatRequest request, CancellationToken ct = default)
    {
        var pictures = request.Messages.SelectMany(m => m.Pictures ?? []).Select(p => p.Id).ToHashSet(StringComparer.Ordinal);
        if (pictures.Count == 0) return new(0, 0, 0, false);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var load = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var look = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var reading = new Warming(request.Model, stop, load) { Look = look, Pictures = pictures };
        lock (_warming)
        {
            // The answer that is written now belongs to the chat, or another chat would lose its place in the model's memory: neither can go on from here.
            if (_answering.Count > 0) return new(0, 0, 0, true);
            _warming.Add(reading);
        }
        int seen = 0;
        try
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            await (await _registry.AcquireAsync(request.Model, RequestAdapter(request), load.Token).ConfigureAwait(false)).DisposeAsync().ConfigureAwait(false);     // (as in EnsureReadyAsync: a message for this model does not stop its load)
            look.Token.ThrowIfCancellationRequested();
            await using var lease = await _registry.AcquireAsync(request.Model, RequestAdapter(request), look.Token).ConfigureAwait(false);
            var lm = lease.Model;
            var messages = ToolPicturesAsWords(lm, request.Messages);
            if (await SeeAsync(lm, request.Model, messages, look.Token).ConfigureAwait(false) is not { } known) return new(0, 0, 0, false);
            seen = pictures.Count;
            stop.Token.ThrowIfCancellationRequested();

            bool think = request.Think ?? !SuppressThinking;
            var whole = Build(lm, messages, CallableTools(request, out _), think, known);
            int last = VisionPart.LastPicture(lm.Tokenizer, whole.Ids);
            // A chat that has to be shortened, or that gets a longer model with its question, will not begin like this one
            if (last < 0 || lm.ContextLength > 0 && whole.Length + ThinkBlock + Math.Min(AnswerTokens(request.Options), lm.ContextLength / 2) > lm.ContextLength - 1) return new(seen, 0, 0, false);
            // One token of an answer, which nobody gets: it is not run, so the chat stands right behind the picture. A model with a state of its own (Qwen3.5) can only go on from exactly there.
            var res = await lm.Generator.GenerateAsync(whole.Ids[..(last + 1)], ToConfig(new AiGenerationOptions { MaxOutputTokens = 1, Strategy = "greedy" }, lm.Generator.Engine), [], whole.Stops, null, stop.Token, whole.Pictures).ConfigureAwait(false);
            if (res.Stop == StopReason.Cancelled) throw new OperationCanceledException(stop.Token);
            PerfLog?.Invoke($"[AiChatEngine] read ahead: {seen} pictures, {res.PromptTokens} tokens ({lm.Generator.LastReusedPrefix} known) in {clock.Elapsed.TotalSeconds:F1}s");
            return new(seen, res.PromptTokens, res.PromptTokens - lm.Generator.LastReusedPrefix, false);
        }
        catch (OperationCanceledException)
        {
            PerfLog?.Invoke($"[AiChatEngine] reading ahead ended: {(ct.IsCancellationRequested ? "it was stopped" : "a message came, and goes first")}");
            return new(seen, 0, 0, true);
        }
        finally { lock (_warming) _warming.Remove(reading); }
    }
}
