using ILGPU.Runtime;
using SpawnDev.AI;
using SpawnDev.AI.Server;
using SpawnDev.ILGPU.ML;
using SpawnDev.ILGPU.ML.Hub;

/// <summary>
/// `kept-test [cuda|opencl|cpu] [model | folder] [tokens] [times]`: a long chat that another one replaced on the device is taken up again from the disk (<see cref="KeptChats"/>). With a real model, by Ollama's name or the first in a folder: the same
/// answers as without the other chat, and only the new words read; nothing of a chat without a name is written; forgetting, the limits, damaged files, and a program that starts again. `times`: only the first part, for a large model.
/// </summary>
internal static class KeptChatChecks
{
    public static async Task<int> RunAsync(string[] args)
    {
        string which = args.ElementAtOrDefault(1) ?? "cuda", name = args.ElementAtOrDefault(2) ?? "smollm2:360m"; int tokens = int.Parse(args.ElementAtOrDefault(3) ?? "1200"); bool timesOnly = args.ElementAtOrDefault(4) == "times"; int failures = 0;
        void Check(bool ok, string what) { Console.WriteLine($"TEST: {what.ReplaceLineEndings(" ")}|{(ok ? "PASS" : "FAIL")}"); if (!ok) failures++; }
        using var context = MLContext.Create().ToContext();
        using var acc = which switch
        {
            "opencl" => context.Devices.First(d => d.AcceleratorType == AcceleratorType.OpenCL).CreateAccelerator(context),
            "cpu" => MLContext.CreateCpuAccelerator(context),
            _ => context.Devices.First(d => d.AcceleratorType == AcceleratorType.Cuda).CreateAccelerator(context),
        };
        IAiModelProvider provider = new OllamaCacheModelProvider(new OllamaModelStore());
        if (Directory.Exists(name)) { var found = LocalModels.FindFolder(name).ToList(); name = found[0].Name; provider = new LocalModelProvider(() => found); }
        int room = Math.Max(4096, tokens * 5 / 2);
        string folder = Path.Combine(Path.GetTempPath(), "kept-chats-" + Guid.NewGuid().ToString("N"));
        string[] Files() => Directory.Exists(folder) ? [.. Directory.GetFiles(folder).Select(f => Path.GetFileName(f)!)] : [];
        try
        {
            await using var registry = new ModelRegistry(provider, acc, room) { SettingsFor = _ => new() { ContextLength = room } };
            List<string> log = []; List<KeptChatWork> work = [];
            KeptChats Store() => new(new FileModelStore(folder)) { FewestTokens = Math.Min(4096, tokens / 2), MinFreeBytes = 1 << 30, Working = w => work.Add(w) };
            var engine = new AiChatEngine(registry) { PerfLog = l => { lock (log) log.Add(l); }, SuppressThinking = true };

            // texts that share their first words only
            AiChatMessage Text(int seed)
            {
                string[] words = ["tree", "house", "river", "stone", "bird", "cloud", "road", "lamp", "boat", "field"]; var rnd = new Random(seed); var text = new System.Text.StringBuilder($"Here is a list with the number {seed}:");
                for (int i = 0; i < tokens; i++) text.Append(' ').Append(words[rnd.Next(words.Length)]);
                return new("user", text + $"\nThe code word is {(seed % 2 == 0 ? "lantern" : "marble")}. Say the code word.");
            }
            async Task<(string Text, int Prompt, int Reused, double First)> Ask(string? keepAs, AiChatMessage[] messages, CancellationToken ct = default, Func<Task>? atFirst = null)
            {
                lock (log) log.Clear(); work.Clear(); var clock = System.Diagnostics.Stopwatch.StartNew(); double first = -1;
                var r = await engine.ChatStreamAsync(new() { Model = name, Messages = messages, KeepAs = keepAs, Options = new() { Strategy = "greedy", Temperature = 0, MaxOutputTokens = 24 } },
                    async _ => { if (first >= 0) return; first = clock.Elapsed.TotalSeconds; if (atFirst != null) await atFirst(); }, ct);
                lock (log) foreach (var l in log.Where(l => l.StartsWith("kept chats"))) Console.WriteLine("  " + l);
                Console.WriteLine($"  {keepAs ?? "(no name)"}: {r.PromptTokens} tokens, {r.ReusedPromptTokens} known, first word after {first:F2} s: {r.Text.ReplaceLineEndings(" ")}"); return (r.Text, r.PromptTokens, r.ReusedPromptTokens, first);
            }
            AiChatMessage[] Next(AiChatMessage[] chat, string answer, string question) => [.. chat, new("assistant", answer), new("user", question)];
            const string Again = "Say the code word once more.";
            // Not the model's own answer: alone it would go on behind the tokens it wrote one by one, and after coming back it reads them in one piece, which rounds otherwise. With another text both read from the end of the last question on, and have to say the same.
            static string Said(AiChatMessage[] chat) => $"I have read it, and \"{(chat[0].Content.Contains("is lantern") ? "lantern" : "marble")}\" is the word.";

            Check(KeptChats.Fewest(4096, null) == 4096 && KeptChats.Fewest(4096, 5000) == 4096 && KeptChats.Fewest(4096, 133) == 665 && KeptChats.Fewest(4096, 9) == 512 && KeptChats.Fewest(300, 9) == 300, "a slow device keeps shorter chats, and never longer ones than the host says");

            // ── What it has to be: each chat alone ──
            AiChatMessage[] a = [Text(2)], b = [Text(3)], c0 = [Text(5)]; await Ask(null, [new("user", "Good morning!")]);     // the load and the kernels
            if (!timesOnly) { await Ask(null, b); await Ask(null, c0); await Ask(null, b); }      // the first long texts are read in smaller parts, until the device's speed is known, and other parts round otherwise
            var a1 = await Ask(null, a); AiChatMessage[] a2 = Next(a, Said(a), Again); var alone = await Ask(null, a2); AiChatMessage[] a3 = Next(a2, Said(a), Again); var alone3 = await Ask(null, a3);
            Check(a1.Reused < 100 && alone.Reused > tokens / 2, $"a chat alone goes on from where it was: {alone.Reused} of {alone.Prompt} tokens known");

            // ── There and back ──
            engine.KeptChats = Store(); await Ask("a", a); var b1 = await Ask("b", b);
            Check(work is [{ Saving: true, KeepAs: "a", Done: false }, { Saving: true, Done: true }] && (await engine.KeptChats.ListAsync()) is [{ KeepAs: "a" } one] && one.Tokens > tokens && Files().Length > 0, $"another chat comes: the first is written ({work.Count} notices)");
            var back = await Ask("a", a2);
            Check(back.Text == alone.Text && back.Reused > tokens && back.Prompt - back.Reused < 400, $"it comes back: {back.Prompt - back.Reused} of {back.Prompt} tokens read, \"{back.Text}\", alone \"{alone.Text}\"");
            Check((await engine.KeptChats.ListAsync()).Count == 2 && work.Count == 4, "and the other one was written for it");
            var b2 = await Ask("b", Next(b, Said(b), Again)); var back3 = await Ask("a", a3);
            Check(b2.Reused > tokens && back3.Reused > tokens && back3.Text == alone3.Text && !b2.Text.Contains("lantern"), $"once more, both: {b2.Prompt - b2.Reused} and {back3.Prompt - back3.Reused} tokens read, \"{back3.Text}\", alone \"{alone3.Text}\"");
            Check((await engine.KeptChats.ListAsync()).Select(c => c.KeepAs).Order().SequenceEqual(["a", "b"]), "each of them is there once");
            Console.WriteLine($"TIMES: {a1.Prompt} tokens read in {a1.First:F2} s, another chat's first word with writing {b1.First:F2} s, back after {back.First:F2} s (alone {alone.First:F2} s), and there and back {b2.First:F2} and {back3.First:F2} s");
            if (timesOnly) return failures;

            // ── Without a name nothing is written ──
            await engine.KeptChats.ForgetAllAsync(); Check(Files().Length == 0 && (await engine.KeptChats.ListAsync()).Count == 0, "all forgotten: no file is left");
            await Ask(null, b); Check(Files().Length == 0, "what was on the device before all was forgotten is not written");
            await Ask("a", a); Check(Files().Length == 0, "a chat without a name is not written"); await Ask(null, b); Check((await engine.KeptChats.ListAsync()).Count == 1, "one with a name is, also for a chat without one");
            using (var stopped = new CancellationTokenSource())
            {
                await Ask("a", a); stopped.Cancel(); try { await Ask(null, b, stopped.Token); } catch (OperationCanceledException) { }
                var still = await Ask("a", a2); Check(still.Reused > tokens && still.Text == alone.Text, $"a message that was stopped at once changes nothing: {still.Reused} tokens known");
            }

            // ── Over HTTP only where the host says so ──
            foreach (bool takes in new[] { false, true })
            {
                await engine.KeptChats.ForgetAllAsync(); var router = new AiApiRouter(engine) { TakesKeepAs = takes };
                foreach (var (path, body) in new (string, object)[] { ("/api/chat", new { model = name, keep_as = "window", stream = false, messages = new[] { new { role = "user", content = a[0].Content } }, options = new { num_predict = 4, temperature = 0 } }),
                    ("/v1/chat/completions", new { model = name, keep_as = "window 2", stream = false, max_tokens = 4, messages = new[] { new { role = "user", content = b[0].Content } } }) })
                {
                    var said = new LocalModelChecks.Recorder(); await router.TryHandleAsync("POST", path, System.Text.Json.JsonSerializer.SerializeToElement(body), said); if (said.Status != 200) Check(false, $"{path}: {said.Status} {said.Body}");
                }
                await Ask(null, c0); var kept = (await engine.KeptChats.ListAsync()).Select(k => k.KeepAs).Order().ToList();
                Check(takes ? kept.SequenceEqual(["window", "window 2"]) : kept.Count == 0 && Files().Length == 0, $"keep_as in a request's body, allowed {takes}: {string.Join(", ", kept)}");
            }

            // ── Forgetting ──
            await engine.KeptChats.ForgetAllAsync(); await Ask("a", a); await engine.KeptChats.ForgetAsync("a"); await Ask("b", b); Check(Files().Length == 0, "a chat that was deleted while it was on the device is not written");
            await Ask("a", a); Check((await engine.KeptChats.ListAsync()) is [{ KeepAs: "b" }], "the next one is"); await engine.KeptChats.ForgetAsync("b"); Check(Files().Length == 0, "and its files go when it is deleted");
            // deleted while its answer is written, and while it still waits behind another answer: what was asked before is not written, what is asked afterwards is
            await engine.KeptChats.ForgetAllAsync(); await Ask("a", a, atFirst: () => engine.KeptChats.ForgetAsync("a")); await Ask(null, b); Check(Files().Length == 0, "a chat that was deleted during its answer is not written");
            Task? waits = null; await Ask(null, b, atFirst: async () => { waits = Ask("a", a); await engine.KeptChats.ForgetAsync("a"); }); await waits!; await Ask(null, b); Check(Files().Length == 0, "nor one that was deleted while its question waited");
            await Ask("a", a, atFirst: () => engine.KeptChats.ForgetAllAsync()); await Ask(null, b); Check(Files().Length == 0, "nor one whose answer ran while all was forgotten");
            await Ask("a", a); await Ask(null, b); Check((await engine.KeptChats.ListAsync()) is [{ KeepAs: "a" }], "asked again afterwards it is"); await engine.KeptChats.ForgetAllAsync();

            // ── The limits ──
            long size; await Ask("a", a); await Ask("b", b); size = (await engine.KeptChats.ListAsync()).Single().Bytes; await engine.KeptChats.ForgetAllAsync();
            engine.KeptChats = Store(); engine.KeptChats.MaxBytes = size * 3 / 2; AiChatMessage[] c = [Text(4)];
            await Ask("a", a); await Ask("b", b); await Ask("c", c); Check((await engine.KeptChats.ListAsync()) is [{ KeepAs: "b" }], "room for one: the older one goes");
            engine.KeptChats.MaxBytes = size / 2; await Ask("a", a); Check((await engine.KeptChats.ListAsync()).All(k => k.KeepAs == "b") && log.Any(l => l.Contains("too large")), "a chat larger than the limit is not written, and nothing goes for it");
            await engine.KeptChats.ForgetAllAsync(); engine.KeptChats = Store(); engine.KeptChats.FreeBytes = () => Task.FromResult<long?>((1L << 30) + size / 2);
            await Ask("b", b); await Ask("a", a); Check(Files().Length == 0 && log.Any(l => l.Contains("no room")), "a drive that would be too full: nothing is written");

            // ── A program that starts again, and files that are no good ──
            engine.KeptChats = Store(); await Ask("a", a); await Ask(null, b); await registry.EvictAsync(); engine.KeptChats = Store();
            var later = await Ask("a", a2); Check(later.Reused > tokens && later.Text == alone.Text, $"after a new start: {later.Reused} of {later.Prompt} tokens known, \"{later.Text}\"");
            foreach (string how in new[] { "a bit turned", "cut off", "without its list of tokens", "a list that is damaged" })
            {
                await engine.KeptChats.ForgetAllAsync(); engine.KeptChats = Store(); await Ask("a", a); await Ask(null, b);
                var big = Directory.GetFiles(folder).OrderByDescending(f => new FileInfo(f).Length).First(); var heads = Directory.GetFiles(folder).Where(f => Path.GetFileName(f).Contains(".ids")).ToList();
                if (how == "a bit turned") { using var f = new FileStream(big, FileMode.Open); f.Position = f.Length / 2; int was = f.ReadByte(); f.Position--; f.WriteByte((byte)(was ^ 1)); }
                else if (how == "cut off") { using var f = new FileStream(big, FileMode.Open); f.SetLength(f.Length - 1000); }
                else if (how == "without its list of tokens") heads.ForEach(File.Delete);
                else { using var f = new FileStream(heads.OrderByDescending(h => new FileInfo(h).Length).First(), FileMode.Open); f.SetLength(f.Length / 2); }
                if (how != "a bit turned") engine.KeptChats = Store();       // as the next start finds it
                var got = await Ask("a", a2); Check(got.Text == alone.Text && got.Reused < 100 && !File.Exists(big), $"{how}: read anew, the same answer, and the file is gone ({got.Reused} tokens known, \"{got.Text}\")");
            }
            var bystander = Path.Combine(folder, "somebody-elses.gguf"); File.WriteAllText(bystander, "x"); await engine.KeptChats.ForgetAllAsync(); Check(File.Exists(bystander), "what is not a kept chat stays where it is");
        }
        finally { try { Directory.Delete(folder, true); } catch { /* not made */ } }
        Console.WriteLine(failures == 0 ? "ALL PASSED" : $"{failures} FAILED"); return failures;
    }
}
