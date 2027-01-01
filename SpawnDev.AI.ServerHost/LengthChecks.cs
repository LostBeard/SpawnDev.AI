using System.Text.Json;
using ILGPU.Runtime;
using SpawnDev.AI;
using SpawnDev.AI.Server;
using SpawnDev.ILGPU.ML;
using SpawnDev.ILGPU.ML.Training;

/// <summary>
/// `length-test [cuda|opencl|cpu] [model]`: the length of a model that nobody chose one for grows with the chat (ModelRegistry.GrowsWithTheChat). With a real small model: a chat that outgrows it is read whole after one more load,
/// a length the user chose never changes, a device without room gives the longest that fits and is measured once, a load that fails goes back to the length before, and a client learns all of it through the routes.
/// </summary>
internal static class LengthChecks
{
    public static async Task<int> RunAsync(string[] args)
    {
        string which = args.Length > 1 ? args[1] : "cuda", name = args.Length > 2 ? args[2] : "smollm2:360m";
        int failures = 0;
        void Check(bool ok, string what) { Console.WriteLine($"TEST: {what}|{(ok ? "PASS" : "FAIL")}"); if (!ok) failures++; }

        using var context = MLContext.Create().ToContext();
        using var acc = which switch
        {
            "opencl" => context.Devices.First(d => d.AcceleratorType == AcceleratorType.OpenCL).CreateAccelerator(context),
            "cpu" => MLContext.CreateCpuAccelerator(context),
            _ => context.Devices.First(d => d.AcceleratorType == AcceleratorType.Cuda).CreateAccelerator(context),
        };
        var ollama = new OllamaCacheModelProvider(new OllamaModelStore());
        string model = await ollama.ResolveAsync(name) ?? throw new FileNotFoundException(name);
        int limit = (int)(await ollama.ShowAsync(model))!.ContextLength;
        const int First = 1024;
        Console.WriteLine($"accelerator: {acc.Name} ({acc.AcceleratorType}), model {model}, made for {limit} tokens");

        // Some words more than a length has room for, so that the next one is needed.
        AiChatRequest Chat(int tokens, AiLongPrompt longPrompt = AiLongPrompt.Refuse) => new()
        {
            Model = name, LongPrompt = longPrompt,
            Messages = [new AiChatMessage("user", string.Join(' ', Enumerable.Range(0, tokens).Select(i => (i % 7) switch { 0 => "tree", 1 => "house", 2 => "river", 3 => "stone", 4 => "bird", 5 => "cloud", _ => "road" })) + "\nWhich words are in this list?")],
            Options = new AiGenerationOptions { Strategy = "greedy", Temperature = 0, MaxOutputTokens = 8 },
        };

        long perToken;
        // ── A chat that is opened again makes the model longer before its question comes ──
        {
            var provider = new Watched(ollama);
            List<string> log = [];
            await using var registry = new ModelRegistry(provider, acc, First) { GrowsWithTheChat = true };
            var engine = new AiChatEngine(registry) { PerfLog = l => { lock (log) log.Add(l); } };
            AiChatRequest On(AiChatMessage[] messages) => new() { Model = name, LongPrompt = AiLongPrompt.Refuse, Messages = messages, Options = Chat(1).Options };
            AiChatMessage[] old = [.. Chat(2500).Messages, new("assistant", "It is a tree.")];
            var read = await engine.ReadAheadAsync(On(old));
            Check(read is { Stopped: false, PromptTokens: > 2500 } && provider.Loads.SequenceEqual([First, First * 4]), $"read ahead {read}, loads {string.Join(", ", provider.Loads)}");
            await engine.ChatAsync(On([.. old, new("user", "Are you sure?")]));
            string? line; lock (log) line = log.LastOrDefault(l => l.Contains(" reused="));
            Check(provider.Loads.Count == 2 && line?.Replace(" ", "").Contains($"reused={read.PromptTokens}tok") == true, $"its question loads nothing and goes on from there: {line}");
        }

        // ── It grows ──
        {
            var provider = new Watched(ollama);
            var told = new List<int>();
            await using var registry = new ModelRegistry(provider, acc, First) { GrowsWithTheChat = true, Growing = (_, tokens) => told.Add(tokens) };
            var engine = new AiChatEngine(registry);
            var before = await registry.LengthAsync(model);
            Check(before == new ChatLength(true, First, limit, false) && provider.Loads.Count == 0, $"before any load: {before}");
            await engine.ChatAsync(Chat(100));
            Check(provider.Loads.SequenceEqual([First]) && told.Count == 0, $"a short chat loads once: {string.Join(", ", provider.Loads)}");
            var asked = Chat(2500);
            int whole = await engine.CountTokensAsync(name, asked.Messages);
            var answer = await engine.ChatAsync(asked);
            Check(whole > First * 2 && answer.PromptTokens >= whole && answer.GeneratedTokens > 0, $"a chat of {whole} tokens is read whole: {answer.PromptTokens}");
            Check(provider.Loads.SequenceEqual([First, First * 4]) && told.SequenceEqual([First * 4, 0]), $"with one more load: {string.Join(", ", provider.Loads)}; told {string.Join(", ", told)}");
            Check(await registry.LengthAsync(model) == new ChatLength(true, First * 4, limit, false) && registry.RunInfo(model)!.ContextLength == First * 4, $"after it: {await registry.LengthAsync(model)}");
            await engine.ChatAsync(Chat(100));
            Check(provider.Loads.Count == 2, "a short chat afterwards keeps the longer length");
            try { await engine.ChatAsync(Chat(limit + 500)); Check(false, "more than the model was made for is refused"); }
            catch (AiPromptTooLongException ex) { Check(provider.Loads[^1] == limit && ex.Maximum < limit, $"more than the model was made for is refused, at {provider.Loads[^1]} tokens: {ex.Message}"); }
            int loads = provider.Loads.Count;
            var cut = await engine.ChatAsync(Chat(limit + 500, AiLongPrompt.DropOldest));
            Check(provider.Loads.Count == loads && cut.PromptTokens < limit, $"or shortened, without another load: {cut.PromptTokens}");
            using var lease = await registry.AcquireAsync(name);
            perToken = (ModelRegistry.EstimateKvBytes(lease.Model.Gguf, First * 2) - ModelRegistry.EstimateKvBytes(lease.Model.Gguf, First)) / First;
        }

        // ── A length that the user chose, and a host that does not let it grow ──
        foreach (bool chosen in new[] { true, false })
        {
            var provider = new Watched(ollama);
            int asked = 0;      // every measurement drops the idle models, this one too
            await using var registry = new ModelRegistry(provider, acc, First) { GrowsWithTheChat = chosen, BeforeLoad = (_, _, _) => { asked++; return Task.CompletedTask; }, SettingsFor = chosen ? _ => new ModelSettings { ContextLength = First } : null };
            string what = chosen ? "a length the user chose" : "a host without growth";
            Check(await registry.LengthAsync(model) == new ChatLength(!chosen, First, First, false), $"{what}: {await registry.LengthAsync(model)}");
            try { await new AiChatEngine(registry).ChatAsync(Chat(2500)); Check(false, $"{what} stays, and the chat is refused"); }
            catch (AiPromptTooLongException) { Check(provider.Loads.SequenceEqual([First]) && asked == 1, $"{what} stays, and the chat is refused: {string.Join(", ", provider.Loads)}, measured {asked} times"); }
        }

        // ── No room for the length a chat usually starts with (a phone) ──
        foreach (string what in new[] { "a model that is here", "a model that has to be downloaded", "a length the user chose", "enough room", "no room at all" })
        {
            const int Usual = 4096;
            bool absent = what.Contains("downloaded"), chosen = what.Contains("chose"), enough = what.StartsWith("enough"), shortened = !chosen && !enough;
            var provider = new Watched(ollama) { Absent = absent };
            var order = new List<string>(); provider.Did = order.Add;
            await using var residency = new ModelResidency(acc);
            await using var registry = new ModelRegistry(provider, acc, Usual, residency)
            {
                GrowsWithTheChat = true, BeforeLoad = (_, need, _) => { order.Add($"measure {need >> 20}"); return Task.CompletedTask; }, SettingsFor = chosen ? _ => new ModelSettings { ContextLength = Usual } : null,
            };
            var engine = new AiChatEngine(registry);
            long two = await ollama.EstimateDeviceBytesAsync(model, 2048), four = await ollama.EstimateDeviceBytesAsync(model, Usual);
            residency.BudgetBytes = residency.ReserveBytes + (enough ? four : what.StartsWith("no room") ? 100_000_000 : (two + four) / 2);
            await engine.ChatAsync(Chat(100));
            Check(provider.Loads.SequenceEqual([shortened ? 2048 : Usual]), $"{what}: starts with {string.Join(", ", provider.Loads)}");
            if (absent) Check(order.Count > 1 && order[0] == "header" && order[1] == $"measure {four >> 20}", $"{what}: its header is read before the room is measured, for all it needs: {string.Join(", ", order)}");
            if (what.EndsWith("here"))
            {
                await engine.ChatAsync(Chat(100));
                Check(provider.Loads.Count == 1 && await registry.LengthAsync(model) == new ChatLength(true, 2048, 2048, true), $"{what}: stays, and it says so: {await registry.LengthAsync(model)}");
                residency.BudgetBytes = residency.ReserveBytes + four * 2;      // much more room, and time went by
                await registry.EvictAsync();
                await engine.ChatAsync(Chat(100));
                Check(provider.Loads.SequenceEqual([2048, 2048]), $"{what}: loaded again with the length it had: {string.Join(", ", provider.Loads)}");
            }
        }
        {
            // A step of its own between 2,048 and 4,096
            var provider = new Watched(ollama);
            await using var residency = new ModelResidency(acc);
            await using var registry = new ModelRegistry(provider, acc, 4096, residency) { GrowsWithTheChat = true, TryLongerAgainAfter = TimeSpan.Zero, BeforeLoad = (_, _, _) => Task.CompletedTask };
            var engine = new AiChatEngine(registry);
            long two = await ollama.EstimateDeviceBytesAsync(model, 2048), four = await ollama.EstimateDeviceBytesAsync(model, 4096);
            residency.BudgetBytes = residency.ReserveBytes + four - 1;
            await engine.ChatAsync(Chat(100));
            residency.BudgetBytes = residency.ReserveBytes + residency.Resident.Single().Bytes + (four - two) * 5 / 8;
            var answer = await engine.ChatAsync(Chat(2500));
            Check(answer.PromptTokens > 2500 && provider.Loads.SequenceEqual([2048, 2048 + 1280]), $"a chat that has no room to double gets the part there is: {string.Join(", ", provider.Loads)}");
        }

        // ── Room for a part of it only ──
        {
            var provider = new Watched(ollama);
            var measured = new List<long>();
            await using var residency = new ModelResidency(acc);
            await using var registry = new ModelRegistry(provider, acc, First, residency) { GrowsWithTheChat = true, BeforeLoad = (_, need, _) => { measured.Add(need); return Task.CompletedTask; } };
            var engine = new AiChatEngine(registry);
            await engine.ChatAsync(Chat(100));
            long held = residency.Resident.Single().Bytes;
            residency.BudgetBytes = held + residency.ReserveBytes + perToken * First * 4;       // for 4 of the 7 steps from 1 to 8 thousand
            try { await engine.ChatAsync(Chat(6000)); Check(false, "no room for the whole chat: refused"); }
            catch (AiPromptTooLongException ex) { Check(ex.Maximum is > First * 3 and < First * 4, $"no room for the whole chat: refused, with the longest that has room: {ex.Message}"); }
            Check(provider.Loads.SequenceEqual([First, First * 4]), $"loaded with the longest that has room: {string.Join(", ", provider.Loads)}");
            Check(await registry.LengthAsync(model) == new ChatLength(true, First * 4, First * 4, true), $"it says so: {await registry.LengthAsync(model)}");
            int asked = measured.Count;
            try { await engine.ChatAsync(Chat(6000)); } catch (AiPromptTooLongException) { }
            Check(provider.Loads.Count == 2 && measured.Count == asked, "the next long chat neither measures nor loads again");
            Check((await engine.ChatAsync(Chat(2500))).PromptTokens > 2500, "and one that fits is answered");
        }

        // ── A device that holds so much and no more, known without measuring: what works is never dropped for what cannot ──
        {
            var provider = new Watched(ollama);
            long most = 0; int asked = 0;
            await using var residency = new ModelResidency(acc);
            await using var registry = new ModelRegistry(provider, acc, First, residency) { GrowsWithTheChat = true, MostBytes = () => most, BeforeLoad = (_, _, _) => { asked++; return Task.CompletedTask; } };
            var engine = new AiChatEngine(registry);
            var (header, file) = (await ollama.ReadHeaderAsync(model))!.Value;
            most = ModelSize.Certain(header, file, First, null) - 1;
            try { await engine.ChatAsync(Chat(100)); Check(false, "a model that it cannot hold is refused"); }
            catch (ModelNoRoomException ex) { Check(provider.Loads.Count == 0 && asked == 0, $"a model that it cannot hold is refused, and nothing was done for it: {ex.Message}"); }
            most++;
            await engine.ChatAsync(Chat(100));
            most = residency.Resident.Single().Bytes + perToken * First * 3 / 8;       // (it holds less than it was expected to)
            asked = 0;
            try { await engine.ChatAsync(Chat(2500)); Check(false, "a chat without room is refused"); }
            catch (AiPromptTooLongException ex) { Check(ex.Maximum < First && provider.Loads.SequenceEqual([First]) && asked == 0 && registry.IsLoaded, $"a chat without room is refused, and the model stays: {ex.Message}"); }
            Check(await registry.LengthAsync(model) == new ChatLength(true, First, First, true), $"it says so: {await registry.LengthAsync(model)}");
            Check((await engine.ChatAsync(Chat(100))).PromptTokens > 100 && provider.Loads.Count == 1, "and a short one is answered as before");
        }
        {
            var provider = new Watched(ollama);
            long most = long.MaxValue;
            await using var residency = new ModelResidency(acc);
            await using var registry = new ModelRegistry(provider, acc, First, residency) { GrowsWithTheChat = true, MostBytes = () => most };
            var engine = new AiChatEngine(registry);
            await engine.ChatAsync(Chat(100));
            most = residency.Resident.Single().Bytes + perToken * First * 3 / 2;
            try { await engine.ChatAsync(Chat(2500)); Check(false, "room for a part: refused"); } catch (AiPromptTooLongException) { }
            Check(provider.Loads.SequenceEqual([First, First * 2]) && (await registry.LengthAsync(model)).NoRoomForMore, $"it grows as far as that goes, in one step: {string.Join(", ", provider.Loads)}");
        }

        // ── It tries again when others have given memory back, or after some time ──
        foreach (bool given in new[] { true, false })
        {
            var provider = new Watched(ollama) { NoRoomFrom = First * 2 };
            await using var registry = new ModelRegistry(provider, acc, First) { GrowsWithTheChat = true, TryLongerAgainAfter = given ? TimeSpan.FromHours(1) : TimeSpan.FromSeconds(2) };
            var engine = new AiChatEngine(registry);
            var others = acc.Allocate1D<byte>(perToken * First * 4);
            async Task<bool> Refused() { try { await engine.ChatAsync(Chat(2500)); return false; } catch (AiPromptTooLongException) { return true; } }
            bool first = await Refused();
            provider.NoRoomFrom = int.MaxValue;
            string when = given ? "others gave memory back" : "some time";
            if (given) Check(first && await Refused() && provider.Loads.SequenceEqual([First, First * 4, First]) && (await registry.LengthAsync(model)).NoRoomForMore, $"before {when} it does not try: {string.Join(", ", provider.Loads)}");
            if (given) others.Dispose(); else await Task.Delay(TimeSpan.FromSeconds(3));
            Check(await registry.LengthAsync(model) == new ChatLength(true, First, limit, false), $"after {when} it can get longer again: {await registry.LengthAsync(model)}");
            Check(!await Refused() && provider.Loads.SequenceEqual([First, First * 4, First, First * 4]), $"and does, for the next chat that needs it: {string.Join(", ", provider.Loads)}");
            others.Dispose();
        }

        // ── A load that finds no memory after all, and what a client is told ──
        {
            var provider = new Watched(ollama) { NoRoomFrom = First * 2 };
            await using var registry = new ModelRegistry(provider, acc, First) { GrowsWithTheChat = true };
            var router = new AiApiRouter(new AiChatEngine(registry)) { Settings = new ModelSettingsTable(), Budget = () => (6_000_000_000, true) };
            async Task<HiveChecks.RecordingTransport> Ask(string method, string path, object? body = null)
            {
                var t = new HiveChecks.RecordingTransport();
                await router.TryHandleAsync(method, path, body == null ? null : JsonSerializer.SerializeToElement(body), t);
                return t;
            }
            object Body(int tokens, bool stream, string path) => path == "/api/chat"
                ? new { model = name, stream, truncate = false, options = new { num_predict = 8, temperature = 0 }, messages = new[] { new { role = "user", content = Chat(tokens).Messages[0].Content } } }
                : new { model = name, stream, max_tokens = 8, messages = new[] { new { role = "user", content = Chat(tokens).Messages[0].Content } } };

            var first = await Ask("POST", "/api/chat", Body(100, false, "/api/chat"));
            Check(first.Status == 200, $"a short chat is answered ({first.Status})");
            foreach (bool stream in new[] { false, true })
            {
                var t = await Ask("POST", "/api/chat", Body(2500, stream, "/api/chat"));
                var refused = new AiRequestException("/api/chat", t.Body, t.Status);
                Check(refused is { Code: AiRequestException.TooLong, Tokens: > 2500, Maximum: > 512 and < First } && !t.Body.Contains("\"message\""), $"too long after a load without memory{(stream ? ", streamed" : "")}: {t.Status} {Short(t.Body)}");
            }
            Check(provider.Loads.SequenceEqual([First, First * 4, First]), $"back to the length before, and tried once: {string.Join(", ", provider.Loads)}");
            var settings = (await Ask("GET", $"/ai/models/settings?name={Uri.EscapeDataString(name)}")).Json;
            Check(settings is { } s && s.GetProperty("length") is var l && l.GetProperty("automatic").GetBoolean() && l.GetProperty("tokens").GetInt32() == First && l.GetProperty("mayGrowTo").GetInt32() == First && l.GetProperty("noRoomForMore").GetBoolean()
                && s.GetProperty("budget").GetProperty("measured").GetBoolean(), $"the settings tell it: {settings}");

            await registry.EvictAsync();
            provider.NoRoomFrom = 1;
            foreach (var path in new[] { "/api/chat", "/v1/chat/completions", "/v1/messages" })
                foreach (bool stream in new[] { false, true })
                {
                    var t = await Ask("POST", path, Body(100, stream, path));
                    Check(t.Body.Contains(AiRequestException.NoRoom) && !registry.IsLoaded, $"no memory for the model at {path}{(stream ? ", streamed" : "")}: {t.Status} {Short(t.Body)}");
                }
            provider.NoRoomFrom = int.MaxValue;
            var again = await Ask("POST", "/api/chat", Body(100, false, "/api/chat"));
            Check(again.Status == 200, $"with memory again it is answered ({again.Status})");
        }
        Console.WriteLine(failures == 0 ? "length-test: all passed" : $"length-test: {failures} FAILED");
        return failures;
    }

    private static string Short(string text) => text.Length > 200 ? text[..200] + "..." : text.Trim();

    /// <summary>Ollama's models, with the lengths they were loaded with, and no memory from a length on.</summary>
    private sealed class Watched(IAiModelProvider inner) : IAiModelProvider
    {
        public List<int> Loads { get; } = [];
        public int NoRoomFrom { get; set; } = int.MaxValue;
        /// <summary>Not here until its header is asked for: of such a model only the file's size is known.</summary>
        public bool Absent { get; set; }
        public Action<string>? Did { get; set; }
        public Task<AiInstalledModel?> InstalledAsync(string name, CancellationToken ct = default) => Absent ? Task.FromResult<AiInstalledModel?>(null) : inner.InstalledAsync(name, ct);
        public Task<(SpawnDev.ILGPU.ML.GGUF.GGUFModel Header, long FileBytes)?> ReadHeaderAsync(string name, CancellationToken ct = default) { Did?.Invoke("header"); Absent = false; return inner.ReadHeaderAsync(name, ct); }
        public Task<IReadOnlyList<AiModelInfo>> ListAsync(CancellationToken ct = default) => inner.ListAsync(ct);
        public Task<AiModelInfo?> ShowAsync(string name, CancellationToken ct = default) => inner.ShowAsync(name, ct);
        public Task<string?> ResolveAsync(string name, CancellationToken ct = default) => inner.ResolveAsync(name, ct);
        public Task<LoadedModel> LoadAsync(string name, Accelerator accelerator, int maxSeqLen, bool capture, CancellationToken ct = default) => LoadAsync(name, accelerator, maxSeqLen, capture, null, null, ct);
        public Task<LoadedModel> LoadAsync(string name, Accelerator accelerator, int maxSeqLen, bool capture, LoraAdapterSet? lora, ModelSettings? settings, CancellationToken ct = default)
        {
            Loads.Add(maxSeqLen);
            return maxSeqLen >= NoRoomFrom ? throw new OutOfMemoryException("the test has none") : inner.LoadAsync(name, accelerator, maxSeqLen, capture, lora, settings, ct);
        }
        public Task<long> EstimateDeviceBytesAsync(string name, int maxSeqLen, ModelSettings? settings, CancellationToken ct = default) => Absent ? SizeAsync(name, ct) : inner.EstimateDeviceBytesAsync(name, maxSeqLen, settings, ct);
        private async Task<long> SizeAsync(string name, CancellationToken ct) => (await inner.ShowAsync(name, ct))!.SizeBytes;
    }
}
