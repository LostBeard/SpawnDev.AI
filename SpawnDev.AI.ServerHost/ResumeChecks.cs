using System.Text;
using System.Text.Json;
using ILGPU.Runtime;
using SpawnDev.AI;
using SpawnDev.AI.Server;
using SpawnDev.ILGPU.ML;

/// <summary>
/// `resume-test [model] [cuda|opencl|cpu]`: <c>resume_final_message</c> (AiChatRequest.ResumeFinalMessage), the continuation a hive router's failover
/// resends to the next peer. On a real model (default smollm2:360m-instruct-q8_0, a byte-level BPE vocab), through the real router (the worker path):
/// <list type="bullet">
/// <item>a greedy streamed /api/chat is cut after k deltas (several k, a length-capped run included); the request resent with those deltas as a
/// trailing assistant message and the flag continues it: prefix + continuation is the uninterrupted text, and done_reason and eval_count are the
/// uninterrupted run's (the cap counts the resumed tokens);</item>
/// <item>resumed past the cap: nothing more is generated, done_reason length;</item>
/// <item>the same resume on /v1/chat/completions and /v1/messages (non-streamed): prefix + content is the full text (the field is protocol-agnostic);</item>
/// <item>red-check: the same trailing assistant message WITHOUT the flag is a closed turn, and prefix + reply is not the uninterrupted text.</item>
/// </list>
/// `resume-unit [model]`: the model-free half (CPU, nothing loads): the field's 400s on every chat route, and its acceptance (an unknown model's 404, not a 400).
/// </summary>
internal static class ResumeChecks
{
    private static readonly JsonSerializerOptions J = new(JsonSerializerDefaults.Web);

    public static async Task<int> RunAsync(string[] args)
    {
        var model = args.Length > 1 ? args[1] : "smollm2:360m-instruct-q8_0";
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
        Console.WriteLine($"accelerator: {acc.Name} ({acc.AcceleratorType}), model {model}");
        await using var residency = new ModelResidency(acc);
        await using var registry = new ModelRegistry(new OllamaCacheModelProvider(new OllamaModelStore()), acc, 4096, residency);
        var chat = new AiChatEngine(registry) { PerfLog = l => { if (l.StartsWith("resuming")) Console.WriteLine("  " + l); } };
        var router = new AiApiRouter(chat);
        _ = await registry.Provider.ResolveAsync(model) ?? throw new FileNotFoundException($"{model} is not in the Ollama cache");

        await UnitChecksAsync(router, model, Check);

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
        }

        Console.WriteLine($"RESULTS: Failed: {failures}");
        return failures;
    }

    /// <summary>`resume-unit [model]`: the model-free checks alone (CPU accelerator, nothing loads, no GPU).</summary>
    public static async Task<int> RunUnitAsync(string[] args)
    {
        var model = args.Length > 1 ? args[1] : "smollm2:360m-instruct-q8_0";
        int failures = 0;
        void Check(bool ok, string what) { Console.WriteLine($"TEST: {what.Replace('|', '/')}|{(ok ? "PASS" : "FAIL")}"); if (!ok) failures++; }
        using var context = MLContext.Create().ToContext();
        using var acc = MLContext.CreateCpuAccelerator(context);
        await using var residency = new ModelResidency(acc);
        await using var registry = new ModelRegistry(new OllamaCacheModelProvider(new OllamaModelStore()), acc, 2048, residency);
        var router = new AiApiRouter(new AiChatEngine(registry));
        await UnitChecksAsync(router, model, Check);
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
