using System.Text;
using System.Text.Json;
using ILGPU.Runtime;
using SpawnDev.AI;
using SpawnDev.AI.Server;
using SpawnDev.ILGPU.ML;
using SpawnDev.ILGPU.ML.Pipelines;
using SpawnDev.ILGPU.ML.Preprocessing;

/// <summary>
/// `resume-test [model[,model...]] [cuda|opencl|cpu]`: <c>resume_final_message</c> (AiChatRequest.ResumeFinalMessage), the continuation a hive router's
/// failover resends to the next peer. On real models, by default smollm2:360m-instruct-q8_0 (a byte-level BPE vocab, the batch decoder) and gemma3:270m (a
/// SentencePiece vocab, the session engine: the smallest cached model whose ML tokenizer has ByteLevelBpe false), each through the real router (the worker path):
/// <list type="bullet">
/// <item>each model's vocabulary kind is asserted, not assumed: the default pair must be one byte-level and one SentencePiece model;</item>
/// <item>a greedy streamed /api/chat is cut after k deltas (several k, a length-capped run included); the request resent with those deltas as a
/// trailing assistant message and the flag continues it: prefix + continuation is the uninterrupted text, and done_reason and eval_count are the
/// uninterrupted run's (the cap counts the resumed tokens);</item>
/// <item>resumed past the cap: nothing more is generated, done_reason length;</item>
/// <item>the same resume on /v1/chat/completions and /v1/messages (non-streamed): prefix + content is the full text (the field is protocol-agnostic);</item>
/// <item>red-check: the same trailing assistant message WITHOUT the flag is a closed turn, and prefix + reply is not the uninterrupted text;</item>
/// <item>the splice space (GenerationConfig.Continuation, SpawnDev.ILGPU.ML 5.8.47): resumed at a delta that starts with a space, the resumed pass's own
/// prompt ids generated again on the model's generator with Continuation true give exactly the pass's text (the pair), and with Continuation false
/// (red-check) a SentencePiece vocab gives that text without its leading space, so prefix + it is NOT the uninterrupted text; a byte-level vocab gives
/// the same text either way (unchanged).</item>
/// </list>
/// `resume-unit [model[,model...]]`: the model-free half (CPU, nothing loads): the field's 400s on every chat route, its acceptance (an unknown model's 404, not
/// a 400), and each default model's vocabulary kind read from its GGUF header (smollm2 byte-level, gemma3:270m SentencePiece).
/// </summary>
internal static class ResumeChecks
{
    private static readonly JsonSerializerOptions J = new(JsonSerializerDefaults.Web);

    /// <summary>The default models: one byte-level BPE vocab (batch decoder) and one SentencePiece vocab (session engine).</summary>
    private const string DefaultModels = "smollm2:360m-instruct-q8_0,gemma3:270m";

    public static async Task<int> RunAsync(string[] args)
    {
        bool defaults = args.Length <= 1;
        var models = (defaults ? DefaultModels : args[1]).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var which = args.Length > 2 ? args[2] : "cuda";
        int failures = 0;
        void Check(bool ok, string what) { Console.WriteLine($"TEST: {what.Replace('|', '/')}|{(ok ? "PASS" : "FAIL")}"); if (!ok) failures++; }

        using var context = MLContext.Create().ToContext();
        using var acc = which switch
        {
            "opencl" => context.Devices.First(d => d.AcceleratorType == AcceleratorType.OpenCL).CreateAccelerator(context),
            "cpu" => MLContext.CreateCpuAccelerator(context),
            _ => context.Devices.First(d => d.AcceleratorType == AcceleratorType.Cuda).CreateAccelerator(context),
        };
        Console.WriteLine($"accelerator: {acc.Name} ({acc.AcceleratorType}), models {string.Join(", ", models)}");
        await using var residency = new ModelResidency(acc);
        await using var registry = new ModelRegistry(new OllamaCacheModelProvider(new OllamaModelStore()), acc, 4096, residency);
        var chat = new AiChatEngine(registry) { PerfLog = l => { if (l.StartsWith("resuming")) Console.WriteLine("  " + l); } };
        var router = new AiApiRouter(chat);
        foreach (var m in models) _ = await registry.Provider.ResolveAsync(m) ?? throw new FileNotFoundException($"{m} is not in the Ollama cache");

        await UnitChecksAsync(router, models[0], Check);
        var kinds = new List<bool>();
        foreach (var model in models) kinds.Add(await ModelChecksAsync(registry, chat, router, model, Check));
        if (defaults)
            Check(kinds.Count == 2 && kinds[0] && !kinds[1], $"the default models cover both vocabulary kinds: {models[0]} byte-level BPE, {models[1]} SentencePiece "
                + $"(ByteLevelBpe {string.Join(" / ", kinds)})");

        Console.WriteLine($"RESULTS: Failed: {failures}");
        return failures;
    }

    // One model's checks (see the class summary). Returns its tokenizer's ByteLevelBpe.
    private static async Task<bool> ModelChecksAsync(ModelRegistry registry, AiChatEngine chat, AiApiRouter router, string model, Action<bool, string> Check)
    {
        bool byteLevel;
        GgufEngine engine;
        await using (var lease = await registry.AcquireAsync(model)) { byteLevel = lease.Model.Tokenizer.ByteLevelBpe; engine = lease.Model.Generator.Engine; }
        Console.WriteLine($"model {model}: {(byteLevel ? "byte-level BPE" : "SentencePiece")} vocabulary, {engine}");

        var cases = new (string Name, object[] Messages, int NumPredict, double[] Cuts)[]
        {
            ("rainbow", new object[] { new { role = "system", content = "Answer in one short sentence." }, new { role = "user", content = "Name three colors of the rainbow." } }, 48, new[] { 0.05, 0.34, 0.5, 0.9 }),
            ("count (length cap)", new object[] { new { role = "user", content = "Count from 1 to 300, separated by commas." } }, 40, new[] { 0.1, 0.5, 0.97 }),
            ("explain", new object[] { new { role = "user", content = "Explain in two sentences why the sky is blue." } }, 64, new[] { 0.25, 0.6 }),
        };
        foreach (var c in cases)
        {
            var full = await StreamAsync(router, Json(new { model, messages = c.Messages, stream = true, options = new { temperature = 0, num_predict = c.NumPredict } }));
            string fullText = string.Concat(full.Deltas);
            Console.WriteLine($"  {c.Name}: {full.Deltas.Count} deltas, {full.Done}, eval_count {full.Eval}: \"{Short(fullText)}\"");
            Check(full.Deltas.Count >= 4 && full.Error == null, $"{c.Name}: the uninterrupted greedy stream has text ({full.Deltas.Count} deltas, {full.Done})");
            foreach (var frac in c.Cuts)
            {
                int k = Math.Clamp((int)(full.Deltas.Count * frac), 1, full.Deltas.Count - 1);
                string prefix = string.Concat(full.Deltas.Take(k));
                var withPrefix = c.Messages.Append(new { role = "assistant", content = prefix }).ToArray();
                var resumed = await StreamAsync(router, Json(new { model, messages = withPrefix, stream = true, resume_final_message = true, options = new { temperature = 0, num_predict = c.NumPredict } }));
                string spliced = prefix + string.Concat(resumed.Deltas);
                bool same = spliced == fullText;
                if (!same) Console.WriteLine($"    cut {k}: resumed \"{Short(string.Concat(resumed.Deltas))}\"; first difference at char {FirstDiff(spliced, fullText)}");
                Check(same && resumed.Done == full.Done && resumed.Eval == full.Eval && resumed.Error == null,
                    $"{c.Name}: resumed after {k} of {full.Deltas.Count} deltas, prefix + continuation is the uninterrupted text (done {resumed.Done} vs {full.Done}, eval_count {resumed.Eval} vs {full.Eval})");

                if (frac == c.Cuts[1])
                {
                    // Red-check: the same body without the flag. The trailing assistant message is a closed turn, and the model answers after it.
                    var closed = await StreamAsync(router, Json(new { model, messages = withPrefix, stream = true, options = new { temperature = 0, num_predict = c.NumPredict } }));
                    Check(prefix + string.Concat(closed.Deltas) != fullText,
                        $"{c.Name}: red-check: without resume_final_message the trailing assistant message is a closed turn, and prefix + reply is not the uninterrupted text (\"{Short(string.Concat(closed.Deltas))}\")");

                    // The same resume on the other two protocol surfaces (non-streamed): the field is the router's, not one protocol's.
                    var oa = await DirectAsync(router, "POST", "/v1/chat/completions", Json(new { model, messages = withPrefix, temperature = 0, max_tokens = c.NumPredict, resume_final_message = true }));
                    string oaText = oa[0].Status == 200 ? JsonDocument.Parse(oa[0].Data!).RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString() ?? "" : "";
                    Check(prefix + oaText == fullText, $"{c.Name}: /v1/chat/completions with resume_final_message continues the message (status {oa[0].Status})");
                    // Anthropic's system is a top-level field: the same conversation only for the case whose system line is that field.
                    if (c.Name == "rainbow")
                    {
                        var an = await DirectAsync(router, "POST", "/v1/messages", Json(new
                        {
                            model, max_tokens = c.NumPredict, temperature = 0, resume_final_message = true, system = "Answer in one short sentence.",
                            messages = withPrefix.Skip(1).ToArray(),
                        }));
                        string anText = an[0].Status == 200 ? string.Concat(JsonDocument.Parse(an[0].Data!).RootElement.GetProperty("content").EnumerateArray().Select(b => b.GetProperty("text").GetString())) : "";
                        Check(prefix + anText == fullText, $"{c.Name}: /v1/messages with resume_final_message continues the message (status {an[0].Status})");
                    }
                }
            }

            if (full.Done == "length")
            {
                // Resumed with every token already generated: the cap is reached, nothing more comes, done_reason length.
                var all = c.Messages.Append(new { role = "assistant", content = fullText }).ToArray();
                var past = await StreamAsync(router, Json(new { model, messages = all, stream = true, resume_final_message = true, options = new { temperature = 0, num_predict = c.NumPredict } }));
                Check(past.Deltas.Count == 0 && past.Done == "length" && past.Eval == full.Eval,
                    $"{c.Name}: resumed with the whole capped text, nothing more is generated (done {past.Done}, {past.Deltas.Count} deltas, eval_count {past.Eval})");
            }

            if (c.Name == "explain") await SpliceSpaceChecksAsync(registry, chat, router, model, byteLevel, c.Messages, c.NumPredict, full, Check);
        }
        return byteLevel;
    }

    /// <summary>
    /// The space at the splice (GenerationConfig.Continuation): cut where the next delta starts with a space (the one nearest the middle), resume through the
    /// router, then generate the resumed pass's own prompt ids (AiChatPass.PromptTokenIds, the same end-of-turn ids and token budget) on the model's generator
    /// with Continuation true (the pair: exactly the pass's text) and false (the red-check: a SentencePiece vocab drops the leading space, so prefix + that text
    /// is not the uninterrupted text; a byte-level vocab is the same either way).
    /// </summary>
    private static async Task SpliceSpaceChecksAsync(ModelRegistry registry, AiChatEngine chat, AiApiRouter router, string model, bool byteLevel, object[] messages,
        int numPredict, Streamed full, Action<bool, string> Check)
    {
        string fullText = string.Concat(full.Deltas);
        int mid = full.Deltas.Count / 2, k = -1;
        for (int d = 0; d < full.Deltas.Count && k < 0; d++)
            foreach (int i in new[] { mid + d, mid - d })
                if (i >= 1 && i < full.Deltas.Count && full.Deltas[i].StartsWith(' ')) { k = i; break; }
        Check(k > 0, $"{model}: splice: a delta that starts with a space to cut before (delta {k} of {full.Deltas.Count})");
        if (k <= 0) return;
        string prefix = string.Concat(full.Deltas.Take(k));
        AiChatPass? pass = null;
        chat.PassObserver = p => pass = p;
        Streamed resumed;
        try
        {
            resumed = await StreamAsync(router, Json(new { model, messages = messages.Append(new { role = "assistant", content = prefix }).ToArray(), stream = true,
                resume_final_message = true, options = new { temperature = 0, num_predict = numPredict } }));
        }
        finally { chat.PassObserver = null; }
        string continuation = string.Concat(resumed.Deltas);
        Check(prefix + continuation == fullText && continuation.StartsWith(' ') && pass != null,
            $"{model}: resumed before a space-led delta ({k} of {full.Deltas.Count}), the continuation starts with the space and prefix + continuation is the uninterrupted text "
            + $"(\"{Short(prefix)}\" + \"{Short(continuation)}\")");
        if (pass == null) return;

        // A vocabulary that puts a space of its own before a text: then the first space of what it says is not the text's. Gemma does not (add_space_prefix false),
        // and since SpawnDev.ILGPU.ML 5.8.86 its first space stays in a fresh answer, too.
        bool marksTheStart;
        await using (var lease = await registry.AcquireAsync(model)) { var t = lease.Model.Tokenizer; marksTheStart = !byteLevel && (t.AddSpacePrefix || t.RemoveExtraWhitespaces); }
        async Task<string> GenerateAsync(bool continuationFlag)
        {
            await using var lease = await registry.AcquireAsync(model);
            var cfg = new GenerationConfig { Strategy = "greedy", Temperature = 0, MaxNewTokens = Math.Max(1, pass.GeneratedTokenIds.Length), Continuation = continuationFlag };
            var res = await lease.Model.Generator.GenerateAsync(pass.PromptTokenIds, cfg, null, pass.EndOfTurnTokenIds);
            return res.Text;
        }
        string withFlag = await GenerateAsync(true);
        string withoutFlag = await GenerateAsync(false);
        Console.WriteLine($"    Continuation true: \"{Short(withFlag)}\"; false: \"{Short(withoutFlag)}\"");
        Check(withFlag == pass.RawOutput && withFlag == continuation,
            $"{model}: the resumed pass's prompt ids generated again with Continuation true give exactly its text (the pair)");
        if (!marksTheStart)
            Check(withoutFlag == withFlag, $"{model}: {(byteLevel ? "byte-level BPE" : "SentencePiece without a space of its own")}: Continuation false gives the same text (the flag changes nothing on this vocabulary)");
        else
            Check(withoutFlag == withFlag[1..] && prefix + withoutFlag != fullText,
                $"{model}: red-check: SentencePiece with Continuation false loses the leading space, and prefix + that text is not the uninterrupted text "
                + $"(\"{Short(prefix)}\" + \"{Short(withoutFlag)}\")");
    }

    /// <summary>`resume-unit [model]`: the model-free checks alone (CPU accelerator, nothing loads, no GPU).</summary>
    public static async Task<int> RunUnitAsync(string[] args)
    {
        bool defaults = args.Length <= 1;
        var models = (defaults ? DefaultModels : args[1]).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var model = models[0];
        int failures = 0;
        void Check(bool ok, string what) { Console.WriteLine($"TEST: {what.Replace('|', '/')}|{(ok ? "PASS" : "FAIL")}"); if (!ok) failures++; }
        using var context = MLContext.Create().ToContext();
        using var acc = MLContext.CreateCpuAccelerator(context);
        await using var residency = new ModelResidency(acc);
        await using var registry = new ModelRegistry(new OllamaCacheModelProvider(new OllamaModelStore()), acc, 2048, residency);
        var router = new AiApiRouter(new AiChatEngine(registry));
        await UnitChecksAsync(router, model, Check);
        // The vocabulary kind of each model, from its GGUF header alone (SpawnDev.ILGPU.ML's tokenizer, the one a load builds; no weights read): resume-test
        // relies on the default pair being one byte-level and one SentencePiece model.
        var store = new OllamaModelStore();
        var kinds = new List<bool>();
        foreach (var m in models)
        {
            var meta = store.Resolve(m);
            if (meta == null) { Console.WriteLine($"  {m}: left out, it is not in the Ollama cache"); continue; }
            await using var hs = File.OpenRead(meta.GgufPath);
            var header = await SpawnDev.ILGPU.ML.GGUF.GGUFParser.ParseHeaderAsync(hs);
            var tok = SpawnDev.ILGPU.ML.Preprocessing.SentencePieceTokenizer.FromGGUF(header);
            Console.WriteLine($"  {m}: ByteLevelBpe {tok?.ByteLevelBpe}");
            kinds.Add(tok?.ByteLevelBpe ?? false);
            Check(tok != null, $"unit: {m}: the GGUF header has a tokenizer");
        }
        Check(kinds.Count > 0, "unit: at least one model is in the Ollama cache");
        if (defaults && kinds.Count == models.Length)
            Check(kinds.Count == 2 && kinds[0] && !kinds[1], $"unit: {models[0]} is a byte-level BPE vocabulary and {models[1]} a SentencePiece one (ByteLevelBpe {string.Join(" / ", kinds)})");
        Check(registry.GetState().Resident.Count == 0, "unit: nothing was loaded");
        Console.WriteLine($"RESULTS: Failed: {failures}");
        return failures;
    }

    private static async Task UnitChecksAsync(AiApiRouter router, string model, Action<bool, string> Check)
    {
        var user = new { role = "user", content = "Hi" };
        var asst = new { role = "assistant", content = "Hello" };
        foreach (var (path, extra) in new[] { ("/api/chat", (object)new { stream = false }), ("/v1/chat/completions", new { stream = false }), ("/v1/messages", new { stream = false }) })
        {
            // Validation runs before the model is touched, so these never load anything.
            var noAsst = await DirectAsync(router, "POST", path, Json(new { model, messages = new object[] { user }, resume_final_message = true, max_tokens = 4 }));
            Check(noAsst[0].Status == 400 && (noAsst[0].Data ?? "").Contains("resume_final_message"),
                $"unit: {path}: resume_final_message with no trailing assistant message is a 400 ({noAsst[0].Status})");
            var empty = await DirectAsync(router, "POST", path, Json(new { model, messages = new object[] { user, new { role = "assistant", content = "" } }, resume_final_message = true, max_tokens = 4 }));
            Check(empty[0].Status == 400, $"unit: {path}: resume_final_message with an empty assistant message is a 400 ({empty[0].Status})");
            var notBool = await DirectAsync(router, "POST", path, Json(new { model, messages = new object[] { user, asst }, resume_final_message = "yes", max_tokens = 4 }));
            Check(notBool[0].Status == 400 && (notBool[0].Data ?? "").Contains("boolean"), $"unit: {path}: a resume_final_message that is not a boolean is a 400 ({notBool[0].Status})");
            // Red-check of the validation: a well-formed resume on a model nobody has passes it and reaches the route, whose answer is the unknown model's 404.
            var ok = await DirectAsync(router, "POST", path, Json(new { model = "no-such-model:1b", messages = new object[] { user, asst }, resume_final_message = true, max_tokens = 4 }));
            Check(ok[0].Status == 404, $"unit: {path}: a well-formed resume passes the check (an unknown model's 404, not a 400: {ok[0].Status})");
        }
        var gen = await DirectAsync(router, "POST", "/api/generate", Json(new { model, prompt = "Hi", resume_final_message = true, stream = false }));
        Check(gen[0].Status == 400, $"unit: /api/generate has no messages, so resume_final_message is a 400 there ({gen[0].Status})");
    }

    private sealed record Streamed(List<string> Deltas, string Done, int Eval, string? Error);

    private static async Task<Streamed> StreamAsync(AiApiRouter router, string body)
    {
        var frames = await DirectAsync(router, "POST", "/api/chat", body);
        var deltas = new List<string>();
        string done = "";
        int eval = -1;
        string? error = null;
        foreach (var f in frames)
        {
            if (f.T == "json" && f.Status != 200) error = f.Data;
            if (f.T != "event" || f.Data == null) continue;
            var root = JsonDocument.Parse(f.Data).RootElement;
            if (root.TryGetProperty("error", out var e)) error = e.ToString();
            if (root.TryGetProperty("message", out var m) && m.TryGetProperty("content", out var c) && c.GetString() is { Length: > 0 } d) deltas.Add(d);
            if (root.TryGetProperty("done", out var dn) && dn.ValueKind == JsonValueKind.True)
            {
                done = root.TryGetProperty("done_reason", out var dr) ? dr.GetString() ?? "" : "";
                eval = root.TryGetProperty("eval_count", out var ec) ? ec.GetInt32() : -1;
            }
        }
        if (error != null) Console.WriteLine($"    error: {error}");
        return new Streamed(deltas, done, eval, error);
    }

    /// <summary>The worker path: the router through AiWorkerServer.FrameTransport and the shared serving, frames in write order.</summary>
    private static async Task<List<AiWireFrame>> DirectAsync(AiApiRouter router, string method, string path, string? body)
    {
        var frames = new List<AiWireFrame>();
        var t = new AiWorkerServer.FrameTransport(json => frames.Add(AiWireFrame.FromJson(json)), CancellationToken.None);
        await AiWireFrameTransport.ServeAsync(t, () => Task.FromResult(router), method, path, () => AiWireFrameTransport.ParseBody(body));
        return frames;
    }

    private static int FirstDiff(string a, string b)
    {
        int n = Math.Min(a.Length, b.Length);
        for (int i = 0; i < n; i++) if (a[i] != b[i]) return i;
        return n;
    }

    private static string Short(string s) => (s.Length > 90 ? s[..90] + "..." : s).Replace("\n", "\\n");

    private static string Json(object o) => JsonSerializer.Serialize(o, J);
}
