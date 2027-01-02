using SpawnDev.ILGPU.ML.Pipelines;

namespace SpawnDev.AI.Server;

public sealed partial class AiChatEngine
{
    /// <summary>
    /// Reads a chat while its user still types: the question then waits for its own words only. For a chat that is opened again, with its messages; and when a picture is attached, with a last message that has the picture and no words yet: it is
    /// looked at, and read up to and including it. On a small graphics chip a picture takes 20 s, in a browser more than a minute (Worf, 2026-12-29). Nothing is answered. The question of this chat can come at any time and goes on
    /// behind this, since it needs the same work. Any other message goes first and stops it.
    /// </summary>
    /// <remarks>What a new model has to compile for writing is not done here: <see cref="EnsureReadyAsync"/> comes first, without a system text.</remarks>
    /// <param name="request">
    /// The request that the question will be, without its words: everything before them has to be the same (system text, tools, <see cref="AiChatRequest.Think"/>, options, the messages before). A last message of the user without a picture is left out.
    /// </param>
    /// <param name="ct">Stops it, for example when the picture is taken away again, or another chat is opened. It does not throw then.</param>
    /// <exception cref="AiPictureException">The model cannot see, or a picture cannot be read. The question would fail in the same way.</exception>
    public async Task<AiReadAhead> ReadAheadAsync(AiChatRequest request, CancellationToken ct = default)
    {
        long asked = KeptChats.Now; IReadOnlyList<AiChatMessage> known = request.Messages;
        bool attached = known.Count > 0 && known[^1] is { Role: "user", Pictures.Count: > 0 };
        if (!attached && known.Count > 0 && known[^1].Role == "user") known = [.. known.SkipLast(1)];
        if (known.Count == 0) return new(0, 0, 0, false);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var load = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var reading = new Warming(request.Model, stop, load) { Reads = known };
        lock (_warming)
        {
            // The answer that is written now belongs to the chat, or another chat would lose its place in the model's memory: neither can go on from here.
            if (_answering.Count > 0) return new(0, 0, 0, true);
            _warming.Add(reading);
        }
        int seen = 0;
        ModelRegistry.Lease? lease = null;
        try
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            // A message for this model does not stop its load, it would have to begin it again (as in EnsureReadyAsync)
            lease = await _registry.AcquireAsync(request.Model, RequestAdapter(request), load.Token).ConfigureAwait(false);
            stop.Token.ThrowIfCancellationRequested();
            bool think = request.Think ?? !SuppressThinking;
            var tools = CallableTools(request, out _);
            // The words of the question that is not there yet. Two that begin differently, for a chat: what both prompts have in common is what every question will have.
            var messages = ToolPicturesAsWords(lease.Model, attached ? known : [.. known, new("user", "A")]);
            var pictures = await SeeAsync(lease.Model, request.Model, messages, stop.Token).ConfigureAwait(false);
            seen = pictures?.Count ?? 0;
            stop.Token.ThrowIfCancellationRequested();     // (what was seen stays)
            (lease, pictures, var whole, _) = await GrowForAsync(lease, request, messages, tools, think, pictures, load.Token).ConfigureAwait(false);
            stop.Token.ThrowIfCancellationRequested();
            var lm = lease.Model; if (seen > 0) await lm.MakeRoomForExpertsAsync(stop.Token, whole.Length).ConfigureAwait(false);       // (a part that is loaded and not needed goes before the answer)

            var prompt = FitPrompt(lm, request.Options, messages, tools, request.LongPrompt, think, pictures, whole);
            int end;
            if (attached) end = VisionPart.LastPicture(lm, prompt.Ids) + 1;
            else
            {
                var other = FitPrompt(lm, request.Options, [.. messages.SkipLast(1), new("user", "\n\n1")], tools, request.LongPrompt, think, pictures);
                end = prompt.Ids.AsSpan().CommonPrefixLength(other.Ids);
            }
            if (end <= 0) return new(seen, 0, 0, false);
            int shown = prompt.Pictures == null ? 0 : VisionPart.PicturesIn(lm, prompt.Ids.AsSpan(0, end));
            // One token of an answer, which nobody gets: it is not run, so the chat stands right where the question's words begin. A model with a state of its own (Qwen3.5) can only go on from exactly there.
            var res = await KeepingAsync(lm, request.KeepAs, asked, prompt.Ids[..end], () => lm.Generator.GenerateAsync(prompt.Ids[..end], ToConfig(new AiGenerationOptions { MaxOutputTokens = 1, Strategy = "greedy" }, lm.Generator.Engine), [], prompt.Stops, null, stop.Token,
                shown == 0 ? null : [.. prompt.Pictures!.Take(shown)]), stop.Token).ConfigureAwait(false);
            if (res.Stop == StopReason.Cancelled) throw new OperationCanceledException(stop.Token);
            PerfLog?.Invoke($"[AiChatEngine] read ahead: {seen} pictures, {res.PromptTokens} tokens ({lm.Generator.LastReusedPrefix} known) in {clock.Elapsed.TotalSeconds:F1}s");
            return new(seen, res.PromptTokens, res.PromptTokens - lm.Generator.LastReusedPrefix, false);
        }
        catch (AiPromptTooLongException) { return new(seen, 0, 0, false); }     // the question would be refused
        catch (OperationCanceledException)
        {
            PerfLog?.Invoke($"[AiChatEngine] reading ahead ended: {(ct.IsCancellationRequested ? "it was stopped" : "a message came, and goes first")}");
            return new(seen, 0, 0, true);
        }
        finally
        {
            if (lease != null) await lease.DisposeAsync().ConfigureAwait(false);
            lock (_warming) _warming.Remove(reading);
        }
    }

    // Whether this question goes on from the chat that is read: the same messages first, and the last one of a picture has its words now
    private static bool GoesOn(IReadOnlyList<AiChatMessage> read, IReadOnlyList<AiChatMessage> question)
    {
        if (question.Count < read.Count) return false;
        for (int i = 0; i < read.Count; i++)
        {
            var (a, b) = (read[i], question[i]);
            bool open = i == read.Count - 1 && a.Role == "user";
            if (a.Role != b.Role || !open && a.Content != b.Content || !(a.Pictures ?? []).Select(p => p.Id).SequenceEqual((b.Pictures ?? []).Select(p => p.Id))) return false;
        }
        return true;
    }
}
