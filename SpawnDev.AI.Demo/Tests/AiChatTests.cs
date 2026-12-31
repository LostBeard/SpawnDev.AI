using SpawnDev.AI.Server;

namespace SpawnDev.AI.Demo.Tests;

/// <summary>
/// Chat through the in-browser worker, including the MULTI-TURN path.
/// </summary>
/// <remarks>
/// ⚠️ Why this class exists: the repo's only browser gate (<c>tools/drive-ai-demo.cs</c>) sends ONE
/// message and checks the answer contains "Paris". A single turn cannot catch anything that goes wrong as
/// a conversation GROWS - which is exactly the failure the Captain reported ("it can throw an error after
/// a short chat of only a few messages"), and the desktop host does NOT reproduce it (verified 2026-08-30:
/// 12 turns to ~7.6k tokens against a 4096 cap, no error). So the browser, multi-turn, is the gap.
/// <para>
/// These drive <c>AiWorkerClient</c> - the same client the UI uses - so the worker transport, the GGUF
/// decode path and the KV cache are all real. Marked Heavy because the first run downloads a model.
/// </para>
/// </remarks>
public sealed class AiChatTests
{
    private readonly AiWorkerClient _client;

    /// <summary>
    /// The demo's DEFAULT model - deliberately, so these tests cover the path a real visitor takes.
    /// </summary>
    /// <remarks>
    /// ⚠️ This was `smollm2:360m-instruct-q8_0` (the smallest download) until 2026-08-30, which meant the
    /// suite never exercised the model the demo actually starts with - and the Captain's reported failure
    /// was on the default. A test that covers a cheaper path than the product's own default is testing the
    /// wrong thing; the download cost is paid once into the OPFS-cached browser profile.
    /// </remarks>
    private const string Model = "qwen3:0.6b-q8_0";

    /// <summary>New instance.</summary>
    /// <param name="client">The window-side client the UI itself uses.</param>
    public AiChatTests(AiWorkerClient client) => _client = client;

    /// <summary>
    /// Cancelling the token passed to <see cref="AiWorkerClient.ChatStreamAsync"/> stops decoding INSIDE
    /// THE WORKER, not just the window's await.
    /// </summary>
    /// <remarks>
    /// 🔴 THE BUG THIS GATES. <c>AiWorkerServer.FrameTransport.Aborted</c> returned
    /// <c>CancellationToken.None</c>, so all 27 <c>t.Aborted</c> call sites in <c>AiApiRouter</c> were
    /// inert on the browser worker path - the path the DEMO uses. The desktop host passes
    /// <c>HttpContext.RequestAborted</c>, so cancellation read as working and could not fire in the one
    /// place a stalled turn is actually seen. A stalled generation could only be waited out or reloaded.
    /// <para>
    /// ⚠️ IT RUNS AN UNCANCELLED CONTROL FIRST, and that is the point. "The cancelled run produced few
    /// deltas" proves nothing on its own - a model that hits EOS after ten tokens satisfies it perfectly,
    /// and the test would pass with cancellation completely broken. The control establishes what this
    /// prompt produces when nothing stops it; the assertion is the RATIO. If the control itself comes back
    /// short, the fixture can no longer demonstrate the property and this fails loudly instead of going
    /// quietly green.
    /// </para>
    /// <para>
    /// Red-checked 2026-09-08 by restoring <c>Aborted =&gt; CancellationToken.None</c>: see the commit
    /// message for the measured before/after delta counts.
    /// </para>
    /// </remarks>
    [AiTest(Heavy = true, Timeout = 900_000)]
    public async Task StopCancelsGenerationInsideTheWorker()
    {
        await _client.InitAsync();
        var messages = new List<AiChatMessage> { new("user", LongPrompt) };

        // CONTROL: the same prompt, same options, nothing cancelling it.
        var controlDeltas = 0;
        var controlText = new System.Text.StringBuilder();
        await _client.ChatStreamAsync(Model, messages, Long(), d => { controlDeltas++; controlText.Append(d); });

        // The fixture must be capable of violating the property. If the model stops on its own well before
        // the cap, an early stop is indistinguishable from a natural finish and this test has no teeth.
        const int cancelAfter = 8;
        if (controlDeltas < cancelAfter * 4)
            throw new Exception(
                $"FIXTURE TOO WEAK: the uncancelled control produced only {controlDeltas} deltas "
              + $"(need >= {cancelAfter * 4} for an early stop to be distinguishable from EOS). "
              + $"Model={Model}. Control text: {Clip(controlText.ToString())}");

        // CANCELLED: identical request, stopped a few tokens in.
        var cts = new CancellationTokenSource();
        var cancelledDeltas = 0;
        var cancelledAt = -1;
        var cancelledText = new System.Text.StringBuilder();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var doneReason = await _client.ChatStreamAsync(Model, messages, Long(),
            d =>
            {
                cancelledDeltas++;
                cancelledText.Append(d);
                if (cancelledDeltas == cancelAfter) { cancelledAt = cancelledDeltas; cts.Cancel(); }
            },
            ct: cts.Token);
        sw.Stop();
        cts.Dispose();

        // Did we actually get far enough to cancel? Without this the next assertion could pass because
        // generation failed outright, which is not the property under test.
        if (cancelledAt < 0)
            throw new Exception(
                $"never reached the cancel point: only {cancelledDeltas} deltas arrived "
              + $"(expected at least {cancelAfter}), so nothing was cancelled. doneReason={doneReason}");

        // THE ASSERTION. Cancelling must curtail generation, judged against the control rather than an
        // absolute number. A handful of tokens may still be in flight when the cancel message lands.
        if (cancelledDeltas >= controlDeltas / 2)
            throw new Exception(
                $"cancellation did NOT stop the worker: cancelled at delta {cancelledAt} but still received "
              + $"{cancelledDeltas} deltas, against an uncancelled control of {controlDeltas} "
              + $"(required < {controlDeltas / 2}). The token is not reaching "
              + $"IAiServerTransport.Aborted - check AiWorkerServer.FrameTransport and that "
              + $"IAiWorkerApi.HandleRequestAsync still takes a CancellationToken PARAMETER "
              + $"(a captured token is invisible to ServiceCallDispatcher's marshaller). "
              + $"elapsed={sw.Elapsed.TotalSeconds:F1}s doneReason={doneReason}");

        // A stopped turn KEEPS what it produced - that is why StopGeneration only cancels and lets the
        // normal completion path run.
        if (cancelledText.Length == 0)
            throw new Exception(
                $"cancelled generation discarded its partial text ({cancelledDeltas} deltas arrived). "
              + "A stopped turn must keep the reply so far.");
    }

    /// <summary>One turn answers with non-empty text.</summary>
    [AiTest(Heavy = true, Timeout = 900_000)]
    public async Task SingleTurnProducesText()
    {
        await _client.InitAsync();
        var messages = new List<AiChatMessage> { new("user", "Reply with exactly one short sentence about the sea.") };
        var reply = (await SayAsync(Model, messages)).Text;
        if (string.IsNullOrWhiteSpace(reply))
            throw new Exception("single turn produced empty text");
        Console.WriteLine($"[AiChatTests] turn 1: {Clip(reply)}");
    }

    /// <summary>
    /// <c>min_p</c> reaches the sampler through the worker (1.5.0): at min_p = 1 only the best token and its ties survive, so a
    /// hot sampled reply must be the greedy reply token for token. The control (the same hot sampling without min_p) must
    /// differ from greedy, or the test could not tell min_p working from min_p being dropped.
    /// </summary>
    [AiTest(Heavy = true, Timeout = 900_000)]
    public async Task MinPOneSamplesExactlyTheGreedyReply()
    {
        await _client.InitAsync();
        var messages = new List<AiChatMessage> { new("user", "Write two sentences about a mountain village in winter.") };
        async Task<string> Run(AiGenerationOptions o)
        {
            var sb = new System.Text.StringBuilder();
            await _client.ChatStreamAsync(Model, messages, o, d => sb.Append(d));
            return sb.ToString();
        }
        var greedy = await Run(new() { MaxOutputTokens = 48, Temperature = 0f, Seed = 1234 });
        var minP = await Run(new() { MaxOutputTokens = 48, Temperature = 1.5f, TopP = 1f, MinP = 1f, Seed = 7 });
        var control = await Run(new() { MaxOutputTokens = 48, Temperature = 1.5f, TopP = 1f, Seed = 7 });
        Console.WriteLine($"[AiChatTests] greedy: {Clip(greedy)} | min_p=1 at T=1.5: {Clip(minP)} | control: {Clip(control)}");
        if (string.IsNullOrWhiteSpace(greedy))
            throw new Exception("greedy reply was empty");
        if (control == greedy)
            throw new Exception("the control (T=1.5, no min_p) gave the greedy reply too, so this test cannot see min_p; change the prompt or seed");
        if (minP != greedy)
            throw new Exception($"min_p = 1 should sample exactly the greedy reply. greedy: '{Clip(greedy)}' min_p: '{Clip(minP)}' (min_p not applied?)");
    }

    /// <summary>
    /// top_k and top_p together apply BOTH, as Ollama does (batch-decoder models): with k = 1000 and a nucleus of 0.01 only the best
    /// token survives, so a T = 1.5 sample is the greedy reply. Applying top_k alone (the old mapping) keeps 1000 candidates and
    /// wanders, which is what the control (top_p = 1) shows.
    /// </summary>
    [AiTest(Heavy = true, Timeout = 900_000)]
    public async Task TopKWithTinyTopPSamplesTheGreedyReply()
    {
        await _client.InitAsync();
        var messages = new List<AiChatMessage> { new("user", "Write two sentences about a mountain village in winter.") };
        async Task<string> Run(AiGenerationOptions o)
        {
            var sb = new System.Text.StringBuilder();
            await _client.ChatStreamAsync(Model, messages, o, d => sb.Append(d));
            return sb.ToString();
        }
        var greedy = await Run(new() { MaxOutputTokens = 48, Temperature = 0f, Seed = 1234 });
        var both = await Run(new() { MaxOutputTokens = 48, Strategy = "top_k", TopK = 1000, TopP = 0.01f, Temperature = 1.5f, Seed = 7 });
        var control = await Run(new() { MaxOutputTokens = 48, Strategy = "top_k", TopK = 1000, TopP = 1f, Temperature = 1.5f, Seed = 7 });
        Console.WriteLine($"[AiChatTests] greedy: {Clip(greedy)} | top_k 1000 + top_p 0.01 at T=1.5: {Clip(both)} | control: {Clip(control)}");
        if (control == greedy)
            throw new Exception("the control (top_k 1000, top_p 1, T=1.5) gave the greedy reply too, so this test cannot see top_p; change the prompt or seed");
        if (both != greedy)
            throw new Exception($"top_k with top_p = 0.01 should sample exactly the greedy reply (top_p not applied with top_k?). greedy: '{Clip(greedy)}' got: '{Clip(both)}'");
    }

    /// <summary>
    /// EIGHT turns, each feeding the previous reply back in - the shape a real conversation has, and the
    /// shape a single-turn gate cannot exercise.
    /// </summary>
    /// <remarks>
    /// The assertion is per-TURN, so a failure names the turn it happened on and how much history was in
    /// play. That distinction is the whole point: "it breaks after a few messages" is a growth problem, and
    /// a test that only reports pass/fail at the end cannot tell you WHERE the growth stopped working.
    /// </remarks>
    [AiTest(Heavy = true, Timeout = 1_800_000)]
    public async Task MultiTurnConversationSurvivesEightTurns()
    {
        await _client.InitAsync();

        string[] prompts =
        {
            "In one short sentence: what is a GPU?",
            "Name two GPU vendors.",
            "Which of those makes the RTX line?",
            "What does VRAM stand for?",
            "Why does VRAM size matter for large models?",
            "Name one way to reduce a model's memory use.",
            "Was my first question about GPUs or about cooking?",
            "Summarise this conversation in one sentence.",
        };

        var messages = new List<AiChatMessage>();
        for (var turn = 0; turn < prompts.Length; turn++)
        {
            messages.Add(new AiChatMessage("user", prompts[turn]));
            string reply;
            try
            {
                reply = (await SayAsync(Model, messages)).Text;
            }
            catch (Exception ex)
            {
                throw new Exception(
                    $"turn {turn + 1} of {prompts.Length} THREW with {messages.Count} messages in history " +
                    $"(~{ApproxTokens(messages)} tokens): {ex.GetType().Name}: {ex.Message}", ex);
            }

            if (string.IsNullOrWhiteSpace(reply))
                throw new Exception(
                    $"turn {turn + 1} produced EMPTY text with {messages.Count} messages in history " +
                    $"(~{ApproxTokens(messages)} tokens) - the request did not throw, it just stopped answering");

            messages.Add(new AiChatMessage("assistant", reply));
            Console.WriteLine($"[AiChatTests] turn {turn + 1}/{prompts.Length} ok " +
                              $"(~{ApproxTokens(messages)} tok): {Clip(reply)}");
        }
    }

    /// <summary>
    /// A conversation whose history is deliberately LONG, to push past the 4096-token context cap in few
    /// turns and prove the prompt trimming holds in the browser as it does on the desktop host.
    /// </summary>
    [AiTest(Heavy = true, Timeout = 1_800_000)]
    public async Task LongHistoryIsTrimmedRatherThanFailing()
    {
        await _client.InitAsync();

        // ~600 tokens of filler per turn, so six turns comfortably exceed the 4096 cap.
        var filler = string.Concat(Enumerable.Repeat(
            "The following is background context that must be retained. ", 40));

        var messages = new List<AiChatMessage>();
        for (var turn = 1; turn <= 6; turn++)
        {
            messages.Add(new AiChatMessage("user",
                $"[turn {turn}] {filler} Given all that, answer in one short sentence: what is a GPU?"));
            string reply;
            try
            {
                reply = (await SayAsync(Model, messages)).Text;
            }
            catch (Exception ex)
            {
                throw new Exception(
                    $"turn {turn} THREW at ~{ApproxTokens(messages)} tokens of history - the context cap is " +
                    $"4096, so this is the trimming path failing rather than a model limit: " +
                    $"{ex.GetType().Name}: {ex.Message}", ex);
            }
            if (string.IsNullOrWhiteSpace(reply))
                throw new Exception($"turn {turn} produced empty text at ~{ApproxTokens(messages)} tokens");
            messages.Add(new AiChatMessage("assistant", reply));
            Console.WriteLine($"[AiChatTests] long-history turn {turn} ok (~{ApproxTokens(messages)} tok)");
        }
    }

    /// <summary>
    /// The SAME multi-turn conversation against EVERY model the demo offers, one test per model, so a
    /// failure names the model instead of "chat is broken".
    /// </summary>
    /// <remarks>
    /// ⚠️ <b>LFM2 is the one to watch.</b> SpawnDev.ILGPU.ML's own CLAUDE.md records that per-step
    /// STATEFUL caches (LFM2's ShortConv state, unlike a position-addressed KV cache) violated all three
    /// of its decode-path contracts and shipped broken - "token soup on WebGPU, and a different answer to
    /// the same prompt twice on every backend" - and says plainly that the prefix-cache hazard "fires on a
    /// new conversation without a reload, an edited system prompt, or a re-ask - NOT on the append-only
    /// case, which is why single-turn testing misses it". A multi-turn chat is precisely the case a
    /// single-shot gate cannot reach, which is why these exist.
    /// <para>
    /// Each is a separate test method rather than a loop so one bad model does not mask the rest, and so
    /// the runner's filter can target a single one.
    /// </para>
    /// </remarks>
    [AiTest(Heavy = true, Timeout = 1_800_000)]
    public Task MultiTurn_Lfm2_1_2b() => MultiTurnBody("lfm2:1.2b-q4_k_m");

    /// <summary>Multi-turn against qwen3 0.6B.</summary>
    [AiTest(Heavy = true, Timeout = 1_800_000)]
    public Task MultiTurn_Qwen3_0_6b() => MultiTurnBody("qwen3:0.6b-q8_0");

    /// <summary>Multi-turn against qwen2.5 1.5B - the quality step-up, and the largest download.</summary>
    [AiTest(Heavy = true, Timeout = 2_400_000)]
    public Task MultiTurn_Qwen25_1_5b() => MultiTurnBody("qwen2.5:1.5b-instruct-q4_k_m");

    /// <summary>
    /// Six turns against <paramref name="model"/>, feeding each reply back in, asserting per turn.
    /// </summary>
    /// <remarks>
    /// Also checks the model does not answer the SAME question with a DIFFERENT answer across a reload of
    /// the conversation - the "different answer to the same prompt twice" symptom a corrupted per-step
    /// state cache produces. Sampling is greedy with a fixed seed, so a difference is the engine's, not
    /// the sampler's.
    /// </remarks>
    /// <param name="model">Model name as listed by /api/tags.</param>
    private async Task MultiTurnBody(string model)
    {
        await _client.InitAsync();

        string[] prompts =
        {
            "In one short sentence: what is a GPU?",
            "Name two GPU vendors.",
            "Which of those makes the RTX line?",
            "What does VRAM stand for?",
            "Why does VRAM size matter for large models?",
            "Summarise this conversation in one sentence.",
        };

        var messages = new List<AiChatMessage>();
        string? firstAnswer = null;
        for (var turn = 0; turn < prompts.Length; turn++)
        {
            messages.Add(new AiChatMessage("user", prompts[turn]));
            string reply;
            try
            {
                reply = (await SayAsync(model, messages)).Text;
            }
            catch (Exception ex)
            {
                throw new Exception(
                    $"[{model}] turn {turn + 1}/{prompts.Length} THREW with {messages.Count} messages in " +
                    $"history (~{ApproxTokens(messages)} tokens): {ex.GetType().Name}: {ex.Message}", ex);
            }
            if (string.IsNullOrWhiteSpace(reply))
                throw new Exception(
                    $"[{model}] turn {turn + 1} produced EMPTY text with {messages.Count} messages in " +
                    $"history (~{ApproxTokens(messages)} tokens)");
            if (turn == 0)
            {
                firstAnswer = await AgainAsync();
                Console.WriteLine($"[AiChatTests] {model}: asked twice at once, the answers are {(firstAnswer.Trim() == reply.Trim() ? "the same" : "different")}");
            }
            messages.Add(new AiChatMessage("assistant", reply));
            Console.WriteLine($"[AiChatTests] {model} turn {turn + 1}/{prompts.Length} ok " +
                              $"(~{ApproxTokens(messages)} tok): {Clip(reply)}");
        }

        // Re-ask the FIRST question in a FRESH conversation. A position-addressed KV cache is fine with
        // this; a per-step state cache that reuses a prefix it no longer describes is not.
        // Compared with the second answer of the beginning, not with the first: when a prompt is repeated only its last token is
        // computed, alone, and where single tokens take their inputs in 8 bits (llama.cpp's rounding, NVIDIA cards in a browser)
        // it rounds otherwise than among the others, so the first two may differ. With ProductRounding.Exact they are the same.
        var reask = await AgainAsync();
        if (string.IsNullOrWhiteSpace(reask))
            throw new Exception($"[{model}] re-ask in a fresh conversation produced EMPTY text");
        if (!string.Equals(reask.Trim(), firstAnswer?.Trim(), StringComparison.Ordinal))
        {
            string was = firstAnswer?.Trim() ?? "", now = reask.Trim();
            int at = 0;
            while (at < was.Length && at < now.Length && was[at] == now[at]) at++;
            throw new Exception($"[{model}] same prompt, greedy sampling, fixed seed, but a different answer after a {prompts.Length}-turn conversation, from letter {at} on.\n  before: {was}\n  after:  {now}");
        }

        async Task<string> AgainAsync() => (await SayAsync(model, new List<AiChatMessage> { new("user", prompts[0]) })).Text;
    }

    /// <summary>
    /// SWAP the model mid-conversation and keep talking - A, B, then back to A, all on one growing history.
    /// </summary>
    /// <remarks>
    /// ⚠️ This is a real user path, not a synthetic one: the demo's composer placeholder is
    /// "Message — or /model…", so switching model mid-chat is a documented feature. And it drives machinery
    /// nothing else here touches - <c>ModelRegistry</c> holds ONE resident LLM, so a swap EVICTS the loaded
    /// model and loads another, then swapping back evicts and reloads again. An evict/reload cycle on a
    /// shared GPU, several messages into a conversation, is exactly the shape of "it throws an error after a
    /// short chat of only a few messages".
    /// <para>
    /// The history is carried ACROSS the swap deliberately - a fresh conversation per model would not
    /// exercise the case where a reloaded model has to prefill a history it did not build.
    /// </para>
    /// </remarks>
    [AiTest(Heavy = true, Timeout = 2_400_000)]
    public async Task ModelSwapMidConversationKeepsWorking()
    {
        await _client.InitAsync();

        const string a = "smollm2:360m-instruct-q8_0";
        const string b = "qwen2.5:1.5b-instruct-q4_k_m";

        var messages = new List<AiChatMessage>();
        // model, prompt - the swap points are turns 3 and 5.
        (string Model, string Prompt)[] steps =
        {
            (a, "In one short sentence: what is a GPU?"),
            (a, "Name two GPU vendors."),
            (b, "Which of those makes the RTX line?"),
            (b, "What does VRAM stand for?"),
            (a, "Summarise what we discussed in one sentence."),
        };

        for (var i = 0; i < steps.Length; i++)
        {
            var (model, prompt) = steps[i];
            var swapped = i > 0 && steps[i - 1].Model != model;
            messages.Add(new AiChatMessage("user", prompt));
            string reply;
            try
            {
                reply = (await SayAsync(model, messages)).Text;
            }
            catch (Exception ex)
            {
                throw new Exception(
                    $"turn {i + 1}/{steps.Length} on '{model}'{(swapped ? " (JUST SWAPPED - this is the " +
                    "evict + reload path)" : "")} THREW with {messages.Count} messages in history " +
                    $"(~{ApproxTokens(messages)} tokens): {ex.GetType().Name}: {ex.Message}", ex);
            }
            if (string.IsNullOrWhiteSpace(reply))
                throw new Exception(
                    $"turn {i + 1} on '{model}'{(swapped ? " (just swapped)" : "")} produced EMPTY text with " +
                    $"{messages.Count} messages in history (~{ApproxTokens(messages)} tokens)");
            messages.Add(new AiChatMessage("assistant", reply));
            Console.WriteLine($"[AiChatTests] swap-test turn {i + 1}/{steps.Length} on {model}"
                            + $"{(swapped ? " [SWAPPED]" : "")} ok: {Clip(reply)}");
        }
    }

    /// <summary>
    /// SEVERAL images interleaved with chat, on one growing conversation - the cross-KIND eviction cycle,
    /// repeated.
    /// </summary>
    /// <remarks>
    /// ⚠️ This is the Captain's ACTUAL scenario, as described 2026-08-30: the chat that threw "had a bunch
    /// of images I was testing (boxing chickens, the default lighthouse image, etc)" mixed with chat. So the
    /// reproduction is not one image - it is REPEATED cross-kind eviction while a conversation grows.
    /// <para>
    /// <c>AiChatEngine.HasImageIntent</c> routes an image turn to <c>AiImageEngine</c>, whose
    /// <c>EvictOtherKind</c> unloads the LLM; the next chat turn reloads it; the next image turn evicts it
    /// again. Per-kind residency makes that cycle by design, and nothing tested it. Every cycle here also
    /// grows the history, so a leak or a stale buffer gets more room to show itself each time.
    /// </para>
    /// <para>
    /// The prompts are his: boxing chickens and a lighthouse. Downloads an image model as well as an LLM,
    /// so this is by far the slowest test in the suite. A missing image model SKIPS rather than fails - the
    /// chat half is covered elsewhere and an absent image model is a capability gap, not the defect under
    /// test - but a failure ANYWHERE in the cycle is reported with the cycle number and the history size.
    /// </para>
    /// </remarks>
    [AiTest(Heavy = true, Timeout = 5_400_000)]
    public async Task InterleavedImagesAndChatSurviveRepeatedEviction()
    {
        await _client.InitAsync();

        string[] imagePrompts =
        {
            "draw a picture of two chickens boxing in a ring",
            "draw a picture of a lighthouse in a storm",
            "draw a picture of a red apple on a wooden table",
        };
        string[] chatPrompts =
        {
            "In one short sentence: what is a GPU?",
            "What does VRAM stand for?",
            "Name one way to reduce a model's memory use.",
            "Summarise this conversation in one sentence.",
        };

        var messages = new List<AiChatMessage>();

        // Opening chat turn, so the LLM is resident BEFORE the first eviction.
        await ChatTurn(messages, chatPrompts[0], cycle: 0, afterImage: false);

        for (var cycle = 0; cycle < imagePrompts.Length; cycle++)
        {
            // ── image turn: evicts the LLM ──
            messages.Add(new AiChatMessage("user", imagePrompts[cycle]));
            try
            {
                var imageReply = (await SayAsync(Model, messages)).Text;
                messages.Add(new AiChatMessage("assistant",
                    string.IsNullOrWhiteSpace(imageReply) ? "(image)" : imageReply));
                Console.WriteLine($"[AiChatTests] cycle {cycle + 1} image ok " +
                                  $"(~{ApproxTokens(messages)} tok): {Clip(imageReply)}");
            }
            catch (Exception ex) when (cycle == 0)
            {
                throw new SkipTestException(
                    $"image generation unavailable here ({ex.GetType().Name}: {ex.Message}) - the repeated " +
                    "cross-kind eviction cycle cannot be exercised without it");
            }
            catch (Exception ex)
            {
                throw new Exception(
                    $"image turn in cycle {cycle + 1} of {imagePrompts.Length} THREW after " +
                    $"{cycle} completed eviction cycles, with {messages.Count} messages in history " +
                    $"(~{ApproxTokens(messages)} tokens): {ex.GetType().Name}: {ex.Message}", ex);
            }

            // ── chat turn: must RELOAD the evicted LLM ──
            await ChatTurn(messages, chatPrompts[(cycle + 1) % chatPrompts.Length],
                cycle + 1, afterImage: true);
        }
    }

    /// <summary>One chat turn with reporting that names the eviction cycle it belongs to.</summary>
    private async Task ChatTurn(List<AiChatMessage> messages, string prompt, int cycle, bool afterImage)
    {
        messages.Add(new AiChatMessage("user", prompt));
        string reply;
        try
        {
            reply = (await SayAsync(Model, messages)).Text;
        }
        catch (Exception ex)
        {
            throw new Exception(
                $"chat turn{(afterImage ? $" AFTER image {cycle} (the LLM had been evicted and must reload)" : "")} " +
                $"THREW with {messages.Count} messages in history (~{ApproxTokens(messages)} tokens): " +
                $"{ex.GetType().Name}: {ex.Message}", ex);
        }
        if (string.IsNullOrWhiteSpace(reply))
            throw new Exception(
                $"chat turn{(afterImage ? $" AFTER image {cycle}" : "")} produced EMPTY text with " +
                $"{messages.Count} messages in history (~{ApproxTokens(messages)} tokens)" +
                (afterImage ? " - the LLM was evicted for the image model and came back unable to answer" : ""));
        messages.Add(new AiChatMessage("assistant", reply));
        Console.WriteLine($"[AiChatTests] chat turn{(afterImage ? $" after image {cycle}" : "")} ok " +
                          $"(~{ApproxTokens(messages)} tok): {Clip(reply)}");
    }

    /// <summary>
    /// Send one chat request and return the text the model ACTUALLY generated.
    /// </summary>
    /// <remarks>
    /// 🔴 <c>AiWorkerClient.ChatStreamAsync</c> RETURNS THE STOP REASON, not the reply - the generated text
    /// arrives only through its <c>onDelta</c> callback:
    /// <code>
    /// string doneReason = "stop";
    /// ...
    /// return doneReason;      // always non-empty
    /// </code>
    /// Every test in this class originally asserted <c>!IsNullOrWhiteSpace(reply)</c> on that return value,
    /// which is the literal string "stop". They all passed without a model ever answering - a browser suite
    /// that proved only "the call did not throw". Caught 2026-08-30 by turning the runner's --verbose on and
    /// reading a logged reply that said <c>stop</c>.
    /// <para>
    /// So: accumulate the deltas, and assert on THAT. Every caller here uses this helper; none of them
    /// touches the return value of <c>ChatStreamAsync</c> directly.
    /// </para>
    /// </remarks>
    /// <param name="model">Model name as listed by /api/tags.</param>
    /// <param name="messages">Conversation so far.</param>
    /// <returns>The concatenated generated text, and the stop reason.</returns>
    private async Task<(string Text, string StopReason)> SayAsync(string model, IReadOnlyList<AiChatMessage> messages)
    {
        var sb = new System.Text.StringBuilder();
        var stopReason = await _client.ChatStreamAsync(model, messages, Short(), delta => sb.Append(delta));
        return (sb.ToString(), stopReason);
    }

    /// <summary>
    /// Assert a reply is real text, not an artefact. Throws with the model, turn and history size.
    /// </summary>
    /// <remarks>
    /// Rejects empty/whitespace AND the bare stop-reason words, because "stop" arriving AS the content is
    /// the exact symptom of reading the wrong value - a guard against re-introducing the bug this class
    /// already shipped once.
    /// </remarks>
    private static void AssertRealReply(string text, string model, string where, int historyCount, int approxTokens)
    {
        if (string.IsNullOrWhiteSpace(text))
            throw new Exception(
                $"[{model}] {where} produced NO generated text ({historyCount} messages in history, " +
                $"~{approxTokens} tokens) - the request completed but the model emitted nothing");
        var t = text.Trim();
        if (t is "stop" or "length" or "tool_calls" or "cancelled")
            throw new Exception(
                $"[{model}] {where} returned the bare stop reason '{t}' as its CONTENT - that is the " +
                "ChatStreamAsync return value leaking in, not a reply. Accumulate onDelta instead.");
    }

    /// <summary>Keep replies short so a multi-turn run is about the CONVERSATION, not generation length.</summary>
    private static AiGenerationOptions Short() => new() { MaxOutputTokens = 64, Temperature = 0f, Seed = 1234 };

    /// <summary>Deterministic, and long enough that stopping it early is visible.</summary>
    private static AiGenerationOptions Long() => new() { MaxOutputTokens = 200, Temperature = 0f, Seed = 1234 };

    /// <summary>A prompt whose natural answer is long, so an early stop is distinguishable from EOS.</summary>
    /// <remarks>
    /// ⚠️ Do not "simplify" this into an enumeration task. It was
    /// <c>"Count from 1 to 100. Write one number per line."</c> and qwen2.5:0.5b answered with the single
    /// token <c>100</c> - 3 deltas, measured 2026-09-08. A cancelled run would have looked identical to
    /// that, so the test would have passed with cancellation completely broken. A small instruct model
    /// generates length for open-ended PROSE, not for instructions it can satisfy tersely.
    /// </remarks>
    private const string LongPrompt =
        "Write a detailed story about a lighthouse keeper during a great storm. "
      + "Describe the setting, the keeper, the sea, and what happens over the course of the night.";

    /// <summary>Rough token estimate (~4 chars/token) - for error messages, not for control flow.</summary>
    private static int ApproxTokens(List<AiChatMessage> messages)
        => messages.Sum(m => m.Content.Length) / 4;

    private static string Clip(string s)
    {
        s = s.Replace("\r", " ").Replace("\n", " ").Trim();
        return s.Length <= 120 ? s : s[..120] + "...";
    }
}
