using System.Diagnostics;
using System.Text.Json;
using ILGPU.Runtime;
using SpawnDev.AI;
using SpawnDev.AI.Server;
using SpawnDev.ILGPU.ML;

/// <summary>
/// A picture that is read while the user still types: `ahead-test [cuda|opencl|cpu] folder`, a folder with a model and its mmproj file. The question has to get the same answer, and to read its own words only.
/// </summary>
static class AheadChecks
{
    public static async Task<int> RunAsync(string[] args)
    {
        var failures = 0;
        void Check(bool ok, string what) { Console.WriteLine($"TEST: {what.ReplaceLineEndings(" ")}|{(ok ? "PASS" : "FAIL")}"); if (!ok) failures++; }
        using var context = MLContext.Create().ToContext();
        using var accelerator = args.ElementAtOrDefault(1) switch
        {
            "cuda" => context.Devices.First(d => d.AcceleratorType == AcceleratorType.Cuda).CreateAccelerator(context),
            "opencl" => context.Devices.First(d => d.AcceleratorType == AcceleratorType.OpenCL).CreateAccelerator(context),
            _ => MLContext.CreateCpuAccelerator(context),
        };
        var found = LocalModels.FindFolder(args[2]).Where(m => m.VisionFiles.Count > 0).ToList();
        var name = found[0].Name;
        ModelSettings settings = new() { ContextLength = 4096 };
        await using var registry = new ModelRegistry(new LocalModelProvider(() => found), accelerator, 4096) { SettingsFor = _ => settings };
        List<string> log = [];
        var engine = new AiChatEngine(registry) { PerfLog = l => { lock (log) log.Add(l); }, SuppressThinking = true };
        var router = new AiApiRouter(engine);
        byte[] red = VisionChecks.Circle(220, 20, 20), blue = VisionChecks.Circle(20, 40, 220), green = VisionChecks.Circle(20, 160, 40);

        AiChatMessage Show(byte[] picture, string text) => new("user", text) { Pictures = [AiChatPicture.FromFile(picture)] };
        AiChatRequest Request(int tokens, params AiChatMessage[] messages) => Of(tokens, messages, AiLongPrompt.DropOldest);
        AiChatRequest Of(int tokens, AiChatMessage[] messages, AiLongPrompt longPrompt) => new() { Model = name, Messages = messages, LongPrompt = longPrompt, Options = new() { Strategy = "greedy", Temperature = 0, MaxOutputTokens = tokens } };
        async Task<(string Text, int Prompt, int Reused, int New)> Ask(params AiChatMessage[] messages)
        {
            lock (log) log.Clear();
            var r = await engine.ChatAsync(Request(60, messages));
            lock (log)
            {
                int Number(string line, string before) { int at = line.IndexOf(before, StringComparison.Ordinal) + before.Length; return int.Parse(new string([.. line[at..].TrimStart().TakeWhile(char.IsAsciiDigit)])); }
                var pictures = log.FirstOrDefault(l => l.StartsWith("pictures:"));
                return (r.Text, r.PromptTokens, Number(log.Last(l => l.Contains(" reused=")), " reused="), pictures == null ? 0 : Number(pictures[pictures.IndexOf(',')..], ","));
            }
        }
        const string Question = "Describe this picture: which shape is it, and which colour has it?";
        const string Colour = "What colour is the shape in the picture? Answer with one word.";

        await Ask(new AiChatMessage("user", "Name the capital of France."));     // the kernels
        AiChatMessage[] talked = [new("system", "You answer briefly."), new("user", "Good morning!"), new("assistant", "Good morning! How can I help you?")];
        foreach (var (what, start) in new[] { ("a new chat", Array.Empty<AiChatMessage>()), ("a chat that has begun", talked) })
        {
            await registry.EvictAsync();     // and with the model everything it has seen and read
            var without = await Ask([.. start, Show(red, Question)]);
            await registry.EvictAsync();
            var ahead = await engine.ReadAheadAsync(Request(60, [.. start, Show(red, "")]));
            var with = await Ask([.. start, Show(red, Question)]);
            Check(ahead is { Pictures: 1, Stopped: false } && ahead.PromptTokens > 16 && ahead.ReadTokens == ahead.PromptTokens, $"{what}: read ahead {ahead}");
            Check(with.Reused == ahead.PromptTokens && with.New == 0 && with.Prompt == without.Prompt && with.Prompt - with.Reused < 40, $"the question reads its own words only: {with.Prompt - with.Reused} of {with.Prompt} tokens, {with.New} pictures looked at (without: {without.Prompt - without.Reused} tokens, {without.New} pictures)");
            Check(with.Text == without.Text && with.Text.Contains("red", StringComparison.OrdinalIgnoreCase), $"with the same answer: {with.Text}");
            var again = await engine.ReadAheadAsync(Request(60, [.. start, Show(red, "")]));
            Check(again.PromptTokens == ahead.PromptTokens && !again.Stopped, $"asked for again: {again}");
        }
        var two = await engine.ReadAheadAsync(Request(60, new AiChatMessage("user", "") { Pictures = [AiChatPicture.FromFile(red), AiChatPicture.FromFile(blue)] }));
        var both = await Ask(new AiChatMessage("user", "Which two colours do the shapes in these pictures have? Answer with the two colours only.") { Pictures = [AiChatPicture.FromId(AiChatPicture.IdOf(red)), AiChatPicture.FromId(AiChatPicture.IdOf(blue))] });
        Check(two.Pictures == 2 && both.Reused == two.PromptTokens && both.New == 0 && both.Text.Contains("red", StringComparison.OrdinalIgnoreCase) && both.Text.Contains("blue", StringComparison.OrdinalIgnoreCase), $"two pictures, {two}, named by their ids in the question ({both.Reused} known): {both.Text}");

        // A message comes while it reads. Every moment is another place to be stopped in: the load, the part that sees, the picture, the prompt.
        foreach (int wait in new[] { 0, 30, 200, 600, 1500 })
        {
            await registry.EvictAsync();
            var reading = engine.ReadAheadAsync(Request(60, Show(green, "")));
            await Task.Delay(wait);
            var same = await Ask(Show(green, Colour));
            var ended = await reading.WaitAsync(TimeSpan.FromSeconds(30));
            Check(same.Text.Contains("green", StringComparison.OrdinalIgnoreCase) && !ended.Stopped && same.New == 0 && same.Reused == ended.PromptTokens && ended.PromptTokens > 16, $"its question after {wait} ms: {same.Text} ({ended}, {same.Reused} of {same.Prompt} tokens known, {same.New} pictures left to look at)");
            await registry.EvictAsync();
            reading = engine.ReadAheadAsync(Request(60, Show(green, "")));
            await Task.Delay(wait);
            var other = await Ask(new AiChatMessage("user", "Name the capital of Spain. Answer with one word."));
            ended = await reading.WaitAsync(TimeSpan.FromSeconds(30));
            Check(other.Text.Contains("Madrid", StringComparison.OrdinalIgnoreCase), $"another chat's question after {wait} ms: {other.Text} ({ended})");
            var then = await Ask(Show(green, Colour));
            Check(then.Text.Contains("green", StringComparison.OrdinalIgnoreCase), $"and the picture's question after that: {then.Text}");
        }

        // The same with the model and its part that sees on the device, so that the picture itself and the prompt behind it are what is stopped. Each picture is new. The long text in front of it gives the prompt some time.
        AiChatMessage[] long1 = [new("user", string.Join(' ', Enumerable.Repeat("tree house river stone bird cloud road", 300))), new("assistant", "I see many words.")];
        await Ask([.. long1, Show(blue, Colour)]);
        int amount = 0, inPrompt = 0;
        foreach (int wait in new[] { 1, 20, 60, 120, 200, 300, 450 })
        {
            await Ask(new AiChatMessage("user", "Name the capital of France."));      // another chat takes the place of the long text
            byte[] picture = VisionChecks.Circle(20, (byte)(150 + ++amount), 40);
            var reading = engine.ReadAheadAsync(Request(60, [.. long1, Show(picture, "")]));
            await Task.Delay(wait);
            var same = await Ask([.. long1, Show(picture, Colour)]);
            var ended = await reading.WaitAsync(TimeSpan.FromSeconds(30));
            Check(same.Text.Contains("green", StringComparison.OrdinalIgnoreCase) && !ended.Stopped && same.New == 0 && same.Reused == ended.PromptTokens && ended.PromptTokens > 1024, $"loaded, its question after {wait} ms: {same.Text} ({ended}, {same.Reused} of {same.Prompt} tokens known, {same.New} pictures left to look at)");

            await Ask(new AiChatMessage("user", "Name the capital of France."));
            picture = VisionChecks.Circle(20, (byte)(150 + ++amount), 40);
            reading = engine.ReadAheadAsync(Request(60, [.. long1, Show(picture, "")]));
            await Task.Delay(wait);
            var other = await Ask(new AiChatMessage("user", "Name the capital of Spain. Answer with one word."));
            ended = await reading.WaitAsync(TimeSpan.FromSeconds(30));
            var then = await Ask([.. long1, Show(picture, Colour)]);
            if (ended is { Stopped: true, Pictures: 1 }) inPrompt++;
            Check(other.Text.Contains("Madrid", StringComparison.OrdinalIgnoreCase) && then.Text.Contains("green", StringComparison.OrdinalIgnoreCase), $"loaded, another chat's question after {wait} ms: {other.Text}, then its own: {then.Text} ({ended})");
        }
        Check(inPrompt > 0, $"stopped behind the picture, in the prompt: {inPrompt} times");

        // While the model looks at the picture: five of them, so that the third is what it looks at
        {
            AiChatMessage Five() => new("user", "") { Pictures = [.. Enumerable.Range(0, 5).Select(_ => AiChatPicture.FromFile(VisionChecks.Circle(20, (byte)(150 + ++amount), 40)))] };
            await engine.ReadAheadAsync(Request(60, Five()));
            lock (log) log.Clear();
            var whole = Stopwatch.StartNew();
            var all = await engine.ReadAheadAsync(Request(60, Five()));
            long took = whole.ElapsedMilliseconds;
            int within = 0;
            foreach (int part in new[] { 8, 6, 4, 3 })
            {
                using var stop = new CancellationTokenSource();
                var mine = Five();
                var clock = Stopwatch.StartNew();
                var reading = engine.ReadAheadAsync(Request(60, mine), stop.Token);
                long back = clock.ElapsedMilliseconds;
                await Task.Delay((int)Math.Max(1, took / part));
                stop.Cancel();
                long stopped = clock.ElapsedMilliseconds;
                var ended = await reading.WaitAsync(TimeSpan.FromSeconds(30));
                long after = clock.ElapsedMilliseconds;
                if (ended is { Stopped: true, Pictures: 0 }) within++;
                var then = await Ask(mine with { Content = Colour });
                Check(then.Text.Contains("green", StringComparison.OrdinalIgnoreCase) && after - stopped < took / 20, $"the call came back after {back} ms, stopped after {stopped} of {took}, ended after {after}: {ended}, then {then.New} pictures left: {then.Text}");
            }
            Check(all.Pictures == 5 && within > 0, $"stopped while it looks: {within} times");
        }
        // Taken away again
        using (var stop = new CancellationTokenSource())
        {
            await registry.EvictAsync();
            var reading = engine.ReadAheadAsync(Request(60, Show(blue, "")), stop.Token);
            stop.Cancel();
            var ended = await reading.WaitAsync(TimeSpan.FromSeconds(30));
            Check(ended.Stopped, $"stopped by the caller: {ended}");
        }
        // While an answer is written it does not even wait: that answer belongs to the chat
        {
            using var stop = new CancellationTokenSource();
            var writes = new TaskCompletionSource();
            var story = engine.ChatStreamAsync(Request(1500, new AiChatMessage("user", "Tell a very long story about a lighthouse.")), _ => { writes.TrySetResult(); return Task.CompletedTask; }, stop.Token);
            await writes.Task.WaitAsync(TimeSpan.FromSeconds(60));
            var clock = Stopwatch.StartNew();
            var refused = await engine.ReadAheadAsync(Request(60, Show(blue, "")));
            Check(refused is { Stopped: true, Pictures: 0 } && !story.IsCompleted && clock.ElapsedMilliseconds < 500, $"while an answer is written: {refused} after {clock.ElapsedMilliseconds} ms");
            stop.Cancel();
            try { await story; } catch (OperationCanceledException) { }
        }

        // A chat that is opened again: everything up to the words of its next question
        AiChatMessage[] old = [new("system", "You answer briefly."), new("user", "My cat is called Minka and my dog is called Bruno."), new("assistant", "Nice names! How old are they?"), new("user", "Minka is four, Bruno is nine."), new("assistant", "Then Bruno is the older one.")];
        AiChatMessage[] shown = [Show(red, Colour), new("assistant", "Red.")];
        foreach (var (what, chat, question, word) in new[] { ("an old chat", old, "What is my cat called? Answer with one word.", "Minka"), ("a question that begins with empty lines", old, "\n\n(What is my dog called? Answer with one word.)", "Bruno"),
            ("an old chat with a picture", shown, "Which colour was it? Answer with one word.", "red") })
        {
            await registry.EvictAsync();
            var without = await Ask([.. chat, new("user", question)]);
            await registry.EvictAsync();
            var ahead = await engine.ReadAheadAsync(Request(60, chat));
            var with = await Ask([.. chat, new("user", question)]);
            Check(!ahead.Stopped && ahead.PromptTokens > 16 && with.New == 0 && with.Reused == ahead.PromptTokens && with.Prompt == without.Prompt && with.Prompt - with.Reused < 40, $"{what}: {ahead}, its question reads {with.Prompt - with.Reused} of {with.Prompt} tokens, {with.Reused} known");
            Check(with.Text == without.Text && with.Text.Contains(word, StringComparison.OrdinalIgnoreCase), $"with the same answer: {with.Text}");
        }
        foreach (int wait in new[] { 0, 100, 1000 })
        {
            await registry.EvictAsync();
            var reading = engine.ReadAheadAsync(Request(60, old));
            await Task.Delay(wait);
            var own = await Ask([.. old, new("user", "What is my dog called? Answer with one word.")]);
            var ended = await reading.WaitAsync(TimeSpan.FromSeconds(30));
            Check(!ended.Stopped && own.Reused == ended.PromptTokens && own.Text.Contains("Bruno", StringComparison.OrdinalIgnoreCase), $"its question after {wait} ms: {own.Text} ({ended}, {own.Reused} known)");
            await registry.EvictAsync();
            reading = engine.ReadAheadAsync(Request(60, old));
            await Task.Delay(wait);
            var other = await Ask([.. old.Take(3), new("user", "Name the capital of Spain. Answer with one word.")]);
            ended = await reading.WaitAsync(TimeSpan.FromSeconds(30));
            Check(other.Text.Contains("Madrid", StringComparison.OrdinalIgnoreCase) && (wait > 0 || ended.Stopped), $"a question from an earlier place of the chat after {wait} ms: {other.Text} ({ended})");
        }

        // Another old chat with as many messages, and only one of them different: it does not go on from what is read, so it does not wait for it
        {
            AiChatMessage[] alike = [.. old]; alike[1] = new("user", "My cat is called Tiger and my dog is called Bruno.");
            await registry.EvictAsync();
            var reading = engine.ReadAheadAsync(Request(60, old));
            var other = await Ask([.. alike, new("user", "What is my cat called? Answer with one word.")]);
            var ended = await reading.WaitAsync(TimeSpan.FromSeconds(30));
            Check(ended.Stopped && other.Text.Contains("Tiger", StringComparison.OrdinalIgnoreCase), $"a question of another old chat of the same form: {other.Text} ({ended})");
        }

        // A chat that is too long is read as its question will have it: shortened, or not at all where that would be refused
        AiChatMessage[] much = [new("user", string.Join(' ', Enumerable.Repeat("tree house river stone bird cloud road", 700))), new("assistant", "I see many words.")];
        await Ask(Show(red, Colour));
        var full = await engine.ReadAheadAsync(Of(60, [.. much, Show(blue, "")], AiLongPrompt.Refuse));
        var kept = await Ask(Show(red, Colour));
        Check(full is { Pictures: 1, PromptTokens: 0, Stopped: false } && kept.Reused > kept.Prompt / 2, $"a chat that is too long and would be refused: {full}, and the chat before it is still known ({kept.Reused} of {kept.Prompt})");
        full = await engine.ReadAheadAsync(Request(60, [.. much, Show(blue, "")]));
        kept = await Ask([.. much, Show(blue, Colour)]);
        Check(full is { Pictures: 1, Stopped: false } && full.PromptTokens is > 16 and < 4096 && kept.Reused == full.PromptTokens && kept.Text.Contains("blue", StringComparison.OrdinalIgnoreCase), $"one that is shortened: {full}, {kept.Reused} of {kept.Prompt} known: {kept.Text}");
        var none = await engine.ReadAheadAsync(Request(60, new AiChatMessage("user", "Hello")));
        Check(none == new AiReadAhead(0, 0, 0, false), $"a new chat without a picture has nothing to read: {none}");

        // The route, and a model that does not see
        async Task<(int Status, string Body)> Post(object body)
        {
            var to = new VisionChecks.Recorder();
            await router.TryHandleAsync("POST", "/api/chat", JsonSerializer.SerializeToElement(body), to);
            return (to.Status, to.Body);
        }
        var route = await Post(new { model = name, ahead = true, stream = false, messages = new[] { new { role = "user", content = "", images = new[] { Convert.ToBase64String(green) } } } });
        var frame = JsonDocument.Parse(route.Body).RootElement;
        Check(route.Status == 200 && frame.GetProperty("done_reason").GetString() == "ahead" && frame.GetProperty("message").GetProperty("content").GetString() == "" && frame.GetProperty("prompt_eval_count").GetInt32() > 16 && frame.GetProperty("ahead").GetProperty("pictures").GetInt32() == 1, $"the route: {route.Status} {route.Body}");
        settings = settings with { Pictures = false };
        var blind = await Post(new { model = name, ahead = true, stream = false, messages = new[] { new { role = "user", content = "", images = new[] { Convert.ToBase64String(green) } } } });
        Check(blind.Status == 400 && blind.Body.Contains("cannot see"), $"a model that cannot see: {blind.Status} {blind.Body}");
        Console.WriteLine(failures == 0 ? "ahead-test: all passed" : $"ahead-test: {failures} failed");
        return failures;
    }
}
