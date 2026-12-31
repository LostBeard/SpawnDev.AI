using ILGPU.Runtime;
using SpawnDev.AI;
using SpawnDev.AI.Server;
using SpawnDev.ILGPU.ML;

/// <summary>
/// `warm-test [modelA] [modelB] [cuda|opencl|cpu]`: AiChatEngine.EnsureReadyAsync warms the model that is resident NOW. Until
/// 2026-11-29 it remembered only the model's name, so a model evicted by another engine (the image engine freeing VRAM, or a hive
/// Unload) or swapped away and back (A -> B -> A) was taken as warm and the warm-up was skipped. ModelRegistry.LoadGeneration
/// changes with every load, swap, eviction and adapter change, and the engine compares it. Checks on real models:
/// warm -> evict -> warm reloads; A -> B -> A re-warms A; a repeat warm with nothing changed does not decode again; changed settings load and warm it again.
/// </summary>
internal static class WarmChecks
{
    public static async Task<int> RunAsync(string[] args)
    {
        var modelA = args.Length > 1 ? args[1] : "smollm2:360m-instruct-q8_0";
        var modelB = args.Length > 2 ? args[2] : "qwen3:1.7b";
        var which = args.Length > 3 ? args[3] : "cuda";
        int failures = 0;
        void Check(bool ok, string what) { Console.WriteLine($"TEST: {what}|{(ok ? "PASS" : "FAIL")}"); if (!ok) failures++; }

        using var context = MLContext.Create().ToContext();
        using var acc = which switch
        {
            "opencl" => context.Devices.First(d => d.AcceleratorType == AcceleratorType.OpenCL).CreateAccelerator(context),
            "cpu" => MLContext.CreateCpuAccelerator(context),
            _ => context.Devices.First(d => d.AcceleratorType == AcceleratorType.Cuda).CreateAccelerator(context),
        };
        Console.WriteLine($"accelerator: {acc.Name} ({acc.AcceleratorType}), models {modelA} / {modelB}");
        ModelSettings settings = new();
        await using var registry = new ModelRegistry(new OllamaCacheModelProvider(new OllamaModelStore()), acc) { SettingsFor = _ => settings };
        var chat = new AiChatEngine(registry);
        int warmDecodes = 0;
        chat.PerfLog = line => { if (line.Contains("warm decode")) warmDecodes++; Console.WriteLine(line); };

        await chat.EnsureReadyAsync(modelA);
        Check(registry.IsLoaded && warmDecodes == 1, $"first warm of {modelA} decodes and leaves it resident (decodes {warmDecodes})");

        await chat.EnsureReadyAsync(modelA);
        Check(warmDecodes == 1, $"a repeat warm with nothing changed is free (decodes {warmDecodes})");

        await registry.EvictAsync();
        await chat.EnsureReadyAsync(modelA);
        Check(registry.IsLoaded && warmDecodes == 2, $"warm after an eviction reloads and warms again (resident {registry.IsLoaded}, decodes {warmDecodes})");

        await chat.EnsureReadyAsync(modelB);
        await chat.EnsureReadyAsync(modelA);
        Check(registry.IsLoaded && warmDecodes == 4, $"A -> B -> A warms A again (resident {registry.IsLoaded}, decodes {warmDecodes})");

        settings = new() { ContextLength = 1024 };
        await chat.EnsureReadyAsync(modelA);
        await using (var lease = await registry.AcquireAsync(modelA)) Check(warmDecodes == 5 && lease.Model.Settings?.ContextLength == 1024, $"with other settings it is loaded again, and warm (decodes {warmDecodes}, length {lease.Model.Settings?.ContextLength})");
        await chat.EnsureReadyAsync(modelA);
        Check(warmDecodes == 5, $"and then it stays (decodes {warmDecodes})");
        settings = new();

        // A message that comes while its model still loads uses that load, and one for another model ends it. (In the browser the host makes room before a load, which drops what is idle: here as there.)
        int rooms = 0;
        var loaded = new List<string>();
        registry.AfterLoad = (name, _, _) => loaded.Add(name);
        registry.BeforeLoad = async (_, _, ct) => { rooms++; await Task.Delay(200, ct); await registry.EvictAsync(); };
        foreach (var asked in new[] { modelA, modelB })
        {
            await registry.EvictAsync();
            loaded.Clear();
            rooms = 0;
            var early = chat.EnsureReadyAsync(modelA, null);
            await Task.Delay(50);
            var said = await chat.ChatAsync(new AiChatRequest { Model = asked, Messages = [new("user", "Hello")], Options = new() { MaxOutputTokens = 4, Strategy = "greedy" } });
            bool finished = await early.WaitAsync(TimeSpan.FromMinutes(1));
            Check(!finished && said.GeneratedTokens > 0 && loaded.Count == 1 && loaded[0].Contains(asked.Split(':')[0]) && rooms == (asked == modelA ? 1 : 2),
                $"{modelA} loads, and a message for {asked} comes: loaded {string.Join(", ", loaded)}, room made {rooms} times");
        }
        registry.BeforeLoad = null;

        // The start of the conversations is read ahead, over the route a page uses, and its first message goes on behind it.
        string system = "You are the assistant of a small library in the mountains. " + string.Join(" ", Enumerable.Range(1, 60).Select(i => $"Rule {i}: be brief, friendly and exact about shelf {i}."));
        string tool = """{"type":"function","function":{"name":"find_book","description":"Finds a book by its title.","parameters":{"type":"object","properties":{"title":{"type":"string"}},"required":["title"]}}}""";
        var router = new AiApiRouter(chat);
        async Task<string> Ask(string path, object body)
        {
            var to = new Recorder();
            await router.TryHandleAsync("POST", path, System.Text.Json.JsonSerializer.SerializeToElement(body), to);
            return to.Body;
        }
        System.Text.Json.JsonElement Tool() => System.Text.Json.JsonDocument.Parse(tool).RootElement;
        object Message(string text) => new { model = modelB, stream = false, think = false, tools = new[] { Tool() }, options = new { num_predict = 8, temperature = 0 }, messages = new[] { new { role = "system", content = system }, new { role = "user", content = text } } };
        int read = -1;
        chat.PassObserver = pass => read = pass.PromptTokenIds.Length - pass.ReusedPrefixTokens;
        async Task<int> ReadNew(object message) { read = -1; await Ask("/api/chat", message); return read; }

        await registry.EvictAsync();
        await chat.EnsureReadyAsync(modelB);
        int cold = await ReadNew(Message("Where are the maps?"));
        await registry.EvictAsync();
        string warmed = await Ask("/api/warm", new { kinds = new[] { "chat" }, model = modelB, system, tools = new[] { Tool() }, think = false });
        int ahead = await ReadNew(Message("Where are the maps?"));
        Check(warmed.Contains("chat") && cold > 500 && ahead < 40, $"the first message after /api/warm with a system text and a tool reads {ahead} tokens, without them {cold}");
        int decodes = warmDecodes;
        await chat.EnsureReadyAsync(modelB);
        Check(warmDecodes == decodes && await ReadNew(Message("Where are the maps?")) < 40, "making a model ready that has answered does nothing");

        // A message that comes meanwhile goes first, and the load it waits for is not begun again.
        await registry.EvictAsync();
        long loads = registry.LoadGeneration;
        var log = new List<string>();
        chat.PerfLog = line => { lock (log) log.Add(line); };
        var ready = chat.EnsureReadyAsync(modelB, system, [tool], false);
        await Task.Delay(50);
        var answer = await chat.ChatAsync(new AiChatRequest { Model = modelB, Messages = [new("user", "What is the capital of France? Answer with one word.")], Think = false, Options = new() { MaxOutputTokens = 12, Temperature = 0 } });
        await ready;
        Check(answer.Text.Contains("Paris") && registry.LoadGeneration == loads + 1 && log.Exists(l => l.Contains("goes first")) && !log.Exists(l => l.Contains("read the start")),
            $"a message during it goes first: \"{answer.Text.Trim()}\", {registry.LoadGeneration - loads} load");

        // One that is asked for while an answer is written waits for it, and is not made then: it would push the conversation out
        chat.PerfLog = line => { lock (log) log.Add(line); };
        foreach (bool loadedBefore in new[] { false, true })
        {
            if (!loadedBefore) await registry.EvictAsync();
            log.Clear();
            var begun = new TaskCompletionSource();
            List<AiChatMessage> talk = [new("user", "Tell a story about a lighthouse.")];
            // (on a thread of its own: here the call comes back when the answer is complete)
            AiChatRequest story = new() { Model = modelB, Messages = [.. talk], Think = false, Options = new() { MaxOutputTokens = 200, Temperature = 0 } };
            var telling = Task.Run(() => chat.ChatStreamAsync(story, _ => { begun.TrySetResult(); return Task.CompletedTask; }));
            if (loadedBefore) await begun.Task; else await Task.Delay(50);
            bool running = !telling.IsCompleted;
            var late = chat.EnsureReadyAsync(modelB, system, [tool], false);
            talk.Add(new("assistant", (await telling).Text));
            bool made = await late.WaitAsync(TimeSpan.FromMinutes(1));
            talk.Add(new("user", "How does it end?"));
            int kept = -1;
            chat.PassObserver = pass => kept = pass.ReusedPrefixTokens;
            await chat.ChatAsync(new AiChatRequest { Model = modelB, Messages = talk, Think = false, Options = new() { MaxOutputTokens = 4, Temperature = 0 } });
            Check(running && !made && kept > 10 && !log.Exists(l => l.Contains("read the start") || l.Contains("warm decode")), $"making it ready, asked for while it {(loadedBefore ? "answers" : "loads for an answer")}, leaves that conversation: the next question finds its first {kept} tokens (behind them the template leaves the empty think block out)");
        }

        Console.WriteLine($"RESULTS: Failed: {failures}");
        return failures;
    }

    /// <summary>
    /// `warm-test experts [cuda|opencl] [folder]`: a mixture of experts with room for only a part of them. Making it ready ended in an exception there (Lore and Worf, 2026-12-29), and no model of the other checks has experts.
    /// </summary>
    public static async Task<int> RunExpertsAsync(string[] args)
    {
        int failures = 0;
        void Check(bool ok, string what) { Console.WriteLine($"TEST: {what}|{(ok ? "PASS" : "FAIL")}"); if (!ok) failures++; }
        using var context = MLContext.Create().ToContext();
        using var acc = context.Devices.First(d => d.AcceleratorType == (args.ElementAtOrDefault(2) == "opencl" ? AcceleratorType.OpenCL : AcceleratorType.Cuda)).CreateAccelerator(context);
        var found = LocalModels.FindFolder(args[3]);
        string name = found[0].Name;
        long all;
        await using (var file = File.OpenRead(found[0].Path)) all = ModelNeeds.Of(await SpawnDev.ILGPU.ML.GGUF.GGUFParser.ParseHeaderAsync(file), file.Length).ExpertBytes;
        Check(all > 0, $"{name} has {all >> 20} MB of experts");
        foreach (var part in new[] { 0.6, 0.3 })
        {
            await using var registry = new ModelRegistry(new LocalModelProvider(() => found), acc, 2048) { SettingsFor = _ => new() { ContextLength = 2048, ExpertCacheBytes = (long)(all * part), Pictures = false } };
            var log = new List<string>();
            var chat = new AiChatEngine(registry) { PerfLog = line => { lock (log) log.Add(line); Console.WriteLine(line); }, SuppressThinking = true };
            string wrong = "";
            try { await chat.EnsureReadyAsync(name); } catch (Exception ex) { wrong = $"{ex.GetType().Name}: {ex.Message}"; }
            double share;
            await using (var lease = await registry.AcquireAsync(name)) share = AiChatEngine.ShareOfExperts(lease.Model);
            Check(wrong == "" && Math.Abs(share - part) < 0.05, $"made ready with room for {part:P0} of the experts: {share:P1} {wrong}");
            // Which ones most texts use has been measured for Qwen4 35B-A3B alone, so for another model the way there is all that can be seen here
            Check(log.Exists(l => l.Contains(part > 0.45 ? "have room on the device, " : "are not brought")), part > 0.45 ? "what most texts use is asked for" : "below 45 % it is not");
            var answer = await chat.ChatAsync(new AiChatRequest { Model = name, Messages = [new("user", "What is the capital of France? Answer with one word.")], Options = new() { MaxOutputTokens = 300, Temperature = 0 } });
            Check(answer.Text.Contains("Paris"), $"and it answers: {answer.Text.Trim().ReplaceLineEndings(" ")}");
        }
        if (found[0].VisionFiles.Count > 0) await SeeAndGoOnInWords();

        // The part that sees takes room from the experts. A chat that goes on in words gives it back, and still knows what was seen (Qwen4 35B-A3B on an RTX 2060, Lore, 2026-12-29).
        async Task SeeAndGoOnInWords()
        {
            // A card on which the model fits keeps both, so fill this one until it has as much as is missing for a third of the experts
            using var filled = acc.Allocate1D<long>(Math.Max(1, acc.MemorySize - (long)(new FileInfo(found[0].Path).Length * 0.8)) / 8);
            await using var registry = new ModelRegistry(new LocalModelProvider(() => found), acc, 2048) { SettingsFor = _ => new() { ContextLength = 2048 } };
            var chat = new AiChatEngine(registry) { PerfLog = Console.WriteLine, SuppressThinking = true };
            List<AiChatMessage> said = [];
            async Task<(string Text, long Experts, bool Sees, double Share)> Say(AiChatMessage message)
            {
                said.Add(message);
                var answer = await chat.ChatAsync(new AiChatRequest { Model = name, Messages = [.. said], Options = new() { MaxOutputTokens = 300, Temperature = 0 } });
                said.Add(new("assistant", answer.Text));
                await using var lease = await registry.AcquireAsync(name);
                var made = lease.Model.Generator;
                return (answer.Text.Trim().ReplaceLineEndings(" "), made.ExpertMemoryBytes ?? 0, made.Vision != null, AiChatEngine.ShareOfExperts(lease.Model));
            }
            AiChatMessage Show(byte[] picture) => new("user", "Which colour is the circle in this picture? Answer with one word.") { Pictures = [AiChatPicture.FromFile(picture)] };
            var before = await Say(new("user", "What is the capital of France? Answer with one word."));
            var red = await Say(Show(VisionChecks.Circle(220, 20, 20)));
            Check(red.Sees && red.Text.Contains("red", StringComparison.OrdinalIgnoreCase), $"a picture: {red}, before it {before}");
            var words = await Say(new("user", "Which colour did the circle have? Answer with one word."));
            Check(!words.Sees && words.Text.Contains("red", StringComparison.OrdinalIgnoreCase), $"then words: {words}");
            Check(before.Share is > 0.1 and < 0.95 && words.Experts > red.Experts, $"the experts have {red.Experts >> 20} MB with the part that sees, {words.Experts >> 20} without");
            // With every picture and the words after it the experts get as much back as the first time, or a long chat would become slower and slower
            for (int round = 0; round < 3; round++)
            {
                var blue = await Say(Show(VisionChecks.Circle(20, (byte)(40 + round), 220)));
                var again = await Say(new("user", "And which colour did this one have? Answer with one word."));
                Check(blue.Sees && !again.Sees && blue.Text.Contains("blue", StringComparison.OrdinalIgnoreCase) && again.Text.Contains("blue", StringComparison.OrdinalIgnoreCase) && again.Experts >= words.Experts * 0.98,
                    $"another picture: {blue}, then words: {again} ({blue.Experts >> 20} and {again.Experts >> 20} MB)");
            }
        }
        Console.WriteLine($"RESULTS: Failed: {failures}");
        return failures;
    }

    private sealed class Recorder : IAiServerTransport
    {
        public string Body = "";
        public CancellationToken Aborted => default;
        public Task WriteJsonAsync(int statusCode, object payload) => WriteTextAsync(statusCode, System.Text.Json.JsonSerializer.Serialize(payload));
        public Task WriteTextAsync(int statusCode, string text) { Body = text; return Task.CompletedTask; }
        public Task StartEventStreamAsync(AiEventStreamKind kind) => Task.CompletedTask;
        public Task WriteEventAsync(string? eventName, object payload) => Task.CompletedTask;
        public Task WriteRawAsync(string text) => Task.CompletedTask;
    }
}
