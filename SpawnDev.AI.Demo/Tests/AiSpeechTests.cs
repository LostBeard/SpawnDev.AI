using SpawnDev.AI.Demo.Pages;
using SpawnDev.AI.Server;

namespace SpawnDev.AI.Demo.Tests;

/// <summary>
/// Speech-to-text through the in-browser worker: real audio in, a real transcript out.
/// </summary>
/// <remarks>
/// The fixture is a 4.0 s / 16 kHz / mono LibriVox excerpt whose transcript is KNOWN rather than
/// transcribed - "All LibriVox recordings are in the public domain", the standardized LibriVox preamble.
/// That is the whole reason it was chosen upstream (see <c>wwwroot/test-audio/PROVENANCE.md</c>): a
/// reference clip whose text came from a transcription can only ever prove agreement with another model,
/// not correctness. Creative Commons Public Domain Mark 1.0.
/// <para>
/// ⚠️ The assertion is a WORD ERROR RATE against that known text, not "the transcript is non-empty".
/// Whisper-tiny will not be perfect and should not be required to be, but a non-emptiness check would pass
/// on any garbage the decoder produced - which is exactly how the chat tests in this suite were vacuous
/// until 2026-08-30.
/// </para>
/// </remarks>
public sealed class AiSpeechTests
{
    private readonly AiWorkerClient _client;
    private readonly HttpClient _http;

    /// <summary>What the fixture actually says, verbatim.</summary>
    private const string KnownTranscript = "All LibriVox recordings are in the public domain.";

    private const string FixtureUrl = "test-audio/librivox-public-domain.wav";

    /// <summary>New instance.</summary>
    /// <param name="client">The window-side client the UI itself uses.</param>
    /// <param name="http">App-base-addressed client, for fetching the fixture.</param>
    public AiSpeechTests(AiWorkerClient client, HttpClient http)
    {
        _client = client;
        _http = http;
    }

    /// <summary>
    /// The fixture decodes to plausible audio before any model is involved.
    /// </summary>
    /// <remarks>
    /// Cheap and model-free on purpose: if the WAV parse is wrong, every transcription test below fails for
    /// a reason that has nothing to do with speech recognition, and this test says so in milliseconds.
    /// </remarks>
    [AiTest(Timeout = 60_000)]
    public async Task FixtureDecodesToPlausiblePcm()
    {
        var (samples, sampleRate) = await LoadFixtureAsync();

        if (sampleRate != 16000)
            throw new Exception($"fixture sample rate is {sampleRate}, expected 16000");
        var seconds = samples.Length / (double)sampleRate;
        if (seconds is < 3.0 or > 5.0)
            throw new Exception($"fixture is {seconds:F2}s of audio, expected ~4s ({samples.Length} samples)");

        float peak = 0, sumSq = 0;
        foreach (var v in samples)
        {
            var a = Math.Abs(v);
            if (a > peak) peak = a;
            sumSq += v * v;
            if (!float.IsFinite(v)) throw new Exception("fixture decoded to non-finite samples");
            if (a > 1.0001f) throw new Exception($"fixture sample {v} is outside [-1,1] - wrong PCM scaling");
        }
        var rms = Math.Sqrt(sumSq / samples.Length);
        // Silence and a decode that produced constant zeros are the same shape; require real signal.
        if (peak < 0.05f) throw new Exception($"fixture peak is {peak:F4} - decoded to near-silence");
        if (rms < 0.005) throw new Exception($"fixture RMS is {rms:F5} - decoded to near-silence");

        Console.WriteLine($"[AiSpeechTests] fixture ok: {seconds:F2}s @ {sampleRate}Hz, "
                        + $"peak={peak:F3} rms={rms:F4}");
    }

    /// <summary>
    /// Transcribe the fixture and require the transcript to MATCH its known text.
    /// </summary>
    /// <remarks>
    /// TWO assertions, because either alone is the wrong test.
    /// <list type="number">
    /// <item><description>The sentence FRAME must survive: the content words that are not proper nouns
    /// ("recordings", "public", "domain"). A transcript that loses those is a broken decode however good
    /// its word count looks.</description></item>
    /// <item><description>A word error rate bound, to catch a transcript that keeps those words inside
    /// something wrong.</description></item>
    /// </list>
    /// <para>
    /// ⚠️ The bound is 0.40 rather than something tighter for a MEASURED reason: whisper-tiny renders
    /// "LibriVox" as "legal box" (observed 2026-08-30 - "All legal box recordings are in the public
    /// domain.", WER 25.0%). That is a small model missing an unusual proper noun, not a defect in this
    /// pipeline, and it eats two of the eight words on its own. A threshold with no headroom above a known
    /// benign miss turns the next equally benign miss into a red build - and a test that cries wolf gets
    /// muted, which is worse than a slightly loose bound. The frame check is what keeps this honest: it is
    /// what actually fails on garbage.
    /// </para>
    /// </remarks>
    [AiTest(Heavy = true, Timeout = 900_000)]
    public async Task TranscribesKnownAudio()
    {
        await _client.InitAsync();
        var (samples, sampleRate) = await LoadFixtureAsync();

        var (text, model, ms) = await _client.TranscribeAsync(samples, sampleRate);
        Console.WriteLine($"[AiSpeechTests] {model} in {ms:F0}ms -> '{text}'");

        if (string.IsNullOrWhiteSpace(text))
            throw new Exception("transcription returned EMPTY text for 4s of clear speech");

        // 1. the sentence frame - the words a working decode cannot lose
        var heard = Words(text);
        foreach (var required in new[] { "recordings", "public", "domain" })
            if (!heard.Contains(required))
                throw new Exception(
                    $"transcript is missing the content word '{required}', so the decode did not survive. " +
                    $"expected ~'{KnownTranscript}' got '{text}'");

        // 2. and it must not bury those words inside something wrong
        var wer = WordErrorRate(KnownTranscript, text);
        Console.WriteLine($"[AiSpeechTests] WER vs known transcript = {wer:P1}");
        if (wer > 0.40)
            throw new Exception(
                $"transcript does not match the fixture's KNOWN text (WER {wer:P1}). " +
                $"expected ~'{KnownTranscript}' got '{text}'");
    }

    /// <summary>The worker says when each sentence was said, for subtitles: the clip, two seconds of nothing, the clip again. And a model that there is not is named in the error.</summary>
    [AiTest(Heavy = true, Timeout = 900_000)]
    public async Task TheTimesOfTheSentences()
    {
        await _client.InitAsync();
        var (clip, rate) = await LoadFixtureAsync(); double length = clip.Length / (double)rate, second = length + 2;
        float[] both = [.. clip, .. new float[2 * rate], .. clip];
        if ((await _client.TranscribeAsync(both, rate, new AiTranscribeOptions())).Sentences.Count != 0) throw new Exception("times that nobody asked for");
        var heard = await _client.TranscribeAsync(both, rate, new AiTranscribeOptions { Times = true, Model = "whisper-tiny" });
        string said = string.Join("; ", heard.Sentences.Select(s => FormattableString.Invariant($"{s.Start:F2} to {s.End:F2} s '{s.Text}'"))); Console.WriteLine($"[AiSpeechTests] times: {said}");
        if (heard.Sentences.Count != 2) throw new Exception($"{heard.Sentences.Count} sentences instead of 2: {said}");
        for (int i = 0; i < 2; i++)
        {
            var s = heard.Sentences[i]; double from = i * second, to = from + length;
            if (!s.Text.Contains("recordings are in the public domain", StringComparison.OrdinalIgnoreCase) || s.Start < from - 0.1 || s.Start > from + 0.6 || s.End < to - 0.9 || s.End > to + 0.2) throw new Exception($"sentence {i + 1}, said between {from:F2} and {to:F2} s: {said}");
        }
        try { await _client.TranscribeAsync(both, rate, new AiTranscribeOptions { Model = "no-such-model" }); }
        catch (Exception ex) when (ex.Message.Contains("no-such-model") && ex.Message.Contains("whisper-tiny")) { return; }
        throw new Exception("a model that does not exist was accepted");
    }

    /// <summary>
    /// Transcribing TWICE gives the same transcript - the speech path is deterministic and its cache is
    /// reusable.
    /// </summary>
    /// <remarks>
    /// The second call must not re-load the model, so it also exercises the resident-model path. A differing
    /// second transcript would point at state left behind by the first decode - the same class of defect
    /// that made LFM2's per-step cache answer one prompt two ways.
    /// </remarks>
    /// <summary>
    /// The transcript must survive the quiet margin the ENDPOINTER actually leaves on an utterance.
    /// </summary>
    /// <remarks>
    /// <para>
    /// 🔴 THE PRODUCT NEVER HANDS WHISPER A TIGHTLY CROPPED CLIP. What reaches the recogniser in hands-free
    /// is whatever span Silero closed, and that span is not the utterance - it carries `SpeechPad` at the
    /// front and however long the endpointer took to decide at the back. Every other transcription test in
    /// this file feeds the bare 4.0 s fixture, so the ONE audio shape the product actually produces was
    /// never covered.
    /// </para>
    /// <para>
    /// ⚠️ MEASURED 2026-09-08, tools/drive-hands-free.cs --turns 4, injecting the IDENTICAL clip each turn.
    /// The span the endpointer closed, and the word overlap that followed:
    /// 3.98 s -> 88%, 4.88 s -> 50%, 4.49 s -> 62%, 4.75 s -> 38%. The clocks were NOT drifting
    /// (`span start=672`, `_micBufferStart=0`, every turn) - only the span LENGTH varied, and
    /// intelligibility fell with it. RepeatedTranscriptionIsStable already proves the recogniser returns the
    /// same text for the same samples, so the audio is what differs. This test asks the question that
    /// isolates: does the quiet margin ALONE do this?
    /// </para>
    /// <para>
    /// ⚠️ The padding is low-level noise at the level a real microphone's room tone actually sits at
    /// (peak ~0.005, measured on the capture path), NOT digital zero. Zeros are not what a microphone
    /// produces and a recogniser can treat the two very differently - the same trap
    /// tools/probe-fake-mic.cs was written for.
    /// </para>
    /// </remarks>
    [AiTest(Heavy = true, Timeout = 900_000)]
    public async Task TranscriptionSurvivesTheEndpointersQuietMargin()
    {
        await _client.InitAsync();
        var (samples, sampleRate) = await LoadFixtureAsync();

        // Deterministic room tone, so a failure is reproducible rather than a draw.
        var rng = new Random(20260908);
        float[] Quiet(int n)
        {
            var q = new float[n];
            for (int i = 0; i < n; i++) q[i] = (float)((rng.NextDouble() * 2 - 1) * 0.005);
            return q;
        }
        float[] Pad(double leadSeconds, double tailSeconds)
        {
            var lead = Quiet((int)(leadSeconds * sampleRate));
            var tail = Quiet((int)(tailSeconds * sampleRate));
            var outp = new float[lead.Length + samples.Length + tail.Length];
            Array.Copy(lead, 0, outp, 0, lead.Length);
            Array.Copy(samples, 0, outp, lead.Length, samples.Length);
            Array.Copy(tail, 0, outp, lead.Length + samples.Length, tail.Length);
            return outp;
        }

        // The BARE clip is the control. Without it a failure below cannot be told from a bad fixture or a
        // bad model - and its WER is the number every padded variant is judged against.
        var (bare, _, _) = await _client.TranscribeAsync(samples, sampleRate);
        var bareWer = WordErrorRate(KnownTranscript, bare ?? "");
        Console.WriteLine($"[AiSpeechTests] margin 0.00s+0.00s (control): WER {bareWer:P1} -> '{bare}'");

        var failures = new List<string>();
        // Spans seen in the wild: a tight close, and the 0.5-0.9 s of trailing quiet turns 2+ produced.
        foreach (var (lead, tail) in new[] { (0.0, 0.5), (0.0, 0.9), (0.04, 0.9), (0.5, 0.9) })
        {
            var padded = Pad(lead, tail);
            var (text, _, ms) = await _client.TranscribeAsync(padded, sampleRate);
            var wer = WordErrorRate(KnownTranscript, text ?? "");
            var heard = Words(text ?? "");
            var missing = new[] { "recordings", "public", "domain" }.Where(w => !heard.Contains(w)).ToArray();
            Console.WriteLine($"[AiSpeechTests] margin {lead:F2}s+{tail:F2}s "
                            + $"({padded.Length / (double)sampleRate:F2}s total, {ms:F0}ms): "
                            + $"WER {wer:P1}{(missing.Length > 0 ? $" MISSING {string.Join(",", missing)}" : "")} "
                            + $"-> '{text}'");
            if (wer > 0.40 || missing.Length > 0)
                failures.Add($"{lead:F2}s+{tail:F2}s: WER {wer:P1}"
                           + (missing.Length > 0 ? $", missing {string.Join(",", missing)}" : "")
                           + $", heard '{text}'");
        }

        if (failures.Count > 0)
            throw new Exception(
                $"quiet margin alone destroys the transcript in {failures.Count} of 4 shapes, while the "
              + $"SAME clip untouched scores WER {bareWer:P1}. This is the audio the hands-free endpointer "
              + "actually hands over, so this is what the product hears: "
              + string.Join(" | ", failures));
    }

    [AiTest(Heavy = true, Timeout = 900_000)]
    public async Task RepeatedTranscriptionIsStable()
    {
        await _client.InitAsync();
        var (samples, sampleRate) = await LoadFixtureAsync();

        var (first, _, firstMs) = await _client.TranscribeAsync(samples, sampleRate);
        var (second, _, secondMs) = await _client.TranscribeAsync(samples, sampleRate);

        if (string.IsNullOrWhiteSpace(first) || string.IsNullOrWhiteSpace(second))
            throw new Exception($"empty transcript (first='{first}' second='{second}')");
        if (!string.Equals(first.Trim(), second.Trim(), StringComparison.Ordinal))
            throw new Exception(
                $"the same audio transcribed DIFFERENTLY twice - first='{first}' second='{second}'");

        Console.WriteLine($"[AiSpeechTests] stable across two runs ({firstMs:F0}ms then {secondMs:F0}ms, "
                        + $"warm should be faster): '{first}'");
    }

    /// <summary>
    /// STRICT word error rate of <paramref name="heard"/> against <paramref name="expected"/>, 0 to 1.
    /// </summary>
    /// <remarks>
    /// Levenshtein distance over words (substitutions + deletions + insertions) divided by the expected word
    /// count, after lowercasing and stripping punctuation.
    /// <para>
    /// ⚠️ Deliberately NOT <c>SpawnDev.ILGPU.ML.Pipelines.SpokenTextCheck.WordErrorRate</c>, even though it
    /// exists and is public. Its own remarks say it "skips freely at the head and tail of the transcript"
    /// because ZipVoice regenerates its reference clip's speech ahead of the requested line - leniency that
    /// is correct for scoring a TTS clone and WRONG for scoring a recogniser on a 4 s clip, where a
    /// hallucinated preamble is a real error and should be charged. A test that owns its metric also cannot
    /// be broken by a package it does not control.
    /// </para>
    /// </remarks>
    /// <param name="expected">Known reference text.</param>
    /// <param name="heard">Transcript under test.</param>
    /// <returns>0 for a perfect match; 1 when nothing matches. Can exceed 1 if the transcript inserts
    /// heavily, so callers comparing against a threshold see runaway output as a failure.</returns>
    private static double WordErrorRate(string expected, string heard)
    {
        var e = Words(expected);
        var h = Words(heard);
        if (e.Length == 0) return h.Length == 0 ? 0 : 1;

        // Classic edit-distance table over WORDS.
        var d = new int[e.Length + 1, h.Length + 1];
        for (var i = 0; i <= e.Length; i++) d[i, 0] = i;
        for (var j = 0; j <= h.Length; j++) d[0, j] = j;
        for (var i = 1; i <= e.Length; i++)
            for (var j = 1; j <= h.Length; j++)
            {
                var cost = e[i - 1] == h[j - 1] ? 0 : 1;
                d[i, j] = Math.Min(Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1), d[i - 1, j - 1] + cost);
            }
        return d[e.Length, h.Length] / (double)e.Length;
    }

    /// <summary>Lowercase, drop punctuation, split on whitespace.</summary>
    private static string[] Words(string text)
    {
        var sb = new System.Text.StringBuilder(text.Length);
        foreach (var ch in text)
            sb.Append(char.IsLetterOrDigit(ch) || ch == '\'' ? char.ToLowerInvariant(ch) : ' ');
        return sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries);
    }

    /// <summary>Fetch and decode the fixture to mono float PCM.</summary>
    private async Task<(float[] Samples, int SampleRate)> LoadFixtureAsync()
    {
        var wav = await _http.GetByteArrayAsync(FixtureUrl);
        return WavCodec.Decode(wav);
    }



    /// <summary>Whisper's narration of noise never reaches the composer, let alone gets sent.</summary>
    /// <remarks>
    /// 🔴 GIVEN SILENCE OR ROOM TONE, WHISPER DOES NOT RETURN NOTHING. It returns a bracketed description
    /// of what it thinks it heard - "(clicking)", "(coughs)", "[BLANK_AUDIO]". Only [BLANK_AUDIO] was
    /// handled, so everything else was treated as something the user said. Captain saw one arrive while
    /// the robot's microphone was open: "(c" in the outgoing text box.
    ///
    /// ⚠️ In hands-free an annotation is not merely typed, it is SENT, and the assistant answers a noise -
    /// which is the entire interaction model for a Reachy in another room, listening continuously.
    ///
    /// ⭐ Pure string work: no model, no microphone, runs everywhere in milliseconds.
    /// </remarks>
    [AiTest(Timeout = 30_000)]
    public Task NoiseNarrationIsNotTreatedAsSpeech()
    {
        void Nothing(string input)
        {
            var got = Home.StripNonSpeechAnnotations(input);
            if (got.Length != 0)
                throw new Exception($"\"{input}\" is Whisper describing a noise, but it came back as "
                    + $"\"{got}\" - in hands-free that is sent as a question");
        }

        void Keeps(string input, string expected)
        {
            var got = Home.StripNonSpeechAnnotations(input);
            if (got != expected)
                throw new Exception($"\"{input}\" should reduce to \"{expected}\", got \"{got}\"");
        }

        Nothing("(c");                       // the case that started this - truncated mid-annotation
        Nothing("[BLANK_AUDIO]");
        Nothing("(clicking)");
        Nothing("  (car door closes)  ");
        Nothing("[ Silence ]");
        Nothing("");
        Nothing("   ");

        // Real speech survives, including speech that merely sits next to an annotation.
        Keeps("hello there", "hello there");
        Keeps("(clicking) put the kettle on", "put the kettle on");
        Keeps("(coughs) hello there (clears throat)", "hello there");

        // ⚠️ A parenthesis INSIDE a sentence is not an annotation - dropping it would delete words the
        // person actually said.
        Keeps("tell me about SpawnDev (the library) please", "tell me about SpawnDev (the library) please");

        return Task.CompletedTask;
    }
}
