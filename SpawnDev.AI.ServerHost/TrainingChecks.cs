using System.Diagnostics;
using ILGPU;
using ILGPU.Runtime;
using SpawnDev.AI;
using SpawnDev.AI.Server;
using SpawnDev.ILGPU.ML;
using SpawnDev.ILGPU.ML.Hub;
using SpawnDev.ILGPU.ML.Training;

/// <summary>
/// `train-test data`: the files that people have become examples, and what is wrong in them is said. `train-test [toy|smollm2|name] [cuda|opencl|cpu] [folder]`: <see cref="AiTrainingEngine"/> shows what a model would learn, teaches it, tells how far it is, can be stopped with and without what was
/// learned, and goes on later. Then the model says what it has learned in a chat, through the registry and with the adapter as a file. `toy` is a model of 260,000 numbers that knows no chat: it
/// shows that everything works, in half a minute on a graphics chip and six on a processor. `smollm2` is a real one (386 MB).
/// </summary>
internal static class TrainingChecks
{
    public static async Task<int> RunAsync(string[] args)
    {
        var failures = 0;
        void Check(bool ok, string name) { Console.WriteLine($"TEST: {name}|{(ok ? "PASS" : "FAIL")}"); if (!ok) failures++; }
        try { if (args.ElementAtOrDefault(1) == "data") await DataAsync(Check); else await RunAsync(args.ElementAtOrDefault(1) ?? "toy", args.ElementAtOrDefault(2) ?? "cuda", args.ElementAtOrDefault(3), Check); }
        catch (Exception ex) { Check(false, $"it runs to its end ({ex})"); }
        Console.WriteLine($"RESULTS: Failed: {failures}");
        return failures;
    }

    private static readonly (string Question, string Answer)[] Facts =
    [
        ("Who built this ship?", "Mira built it, in the harbour of Lund."), ("What is the ship called?", "She is called the Blue Heron."), ("Where is she going?", "She is going north, to the ice."),
        ("Who is the cook?", "Tom is the cook, and he sings all day."), ("What does the cat do?", "The cat sleeps on the maps."), ("When do we eat?", "We eat when the bell rings twice."),
    ];

    private static AiTrainingExample Ask(params (string Question, string Answer)[] turns)
        => new([new("system", "You are the ship's boy."), .. turns.SelectMany(t => new AiChatMessage[] { new("user", t.Question), new("assistant", t.Answer) })]);

    private static async Task DataAsync(Action<bool, string> check)
    {
        static async Task<string> Read(string text, int most = 1000)
        {
            try
            {
                var set = await AiTrainingData.ReadAsync(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(text)), most);
                return $"{set.Format}: {string.Join(" / ", set.Examples.Select(e => string.Join(", ", e.Messages.Select(m => $"{m.Role[0]}={m.Content.Replace("\n", "~")}"))))}{(set.LeftOut > 0 ? $" ! {set.LeftOut}: {string.Join(" ", set.Problems)}" : "")}";
            }
            catch (FormatException ex) { return "refused: " + ex.Message; }
        }
        async Task Same(string name, string text, string expected) { var got = await Read(text); check(got == expected, $"{name}{(got == expected ? "" : $": got \"{got}\", expected \"{expected}\"")}"); }

        await Same("chats as OpenAI writes them", """
            {"messages": [{"role": "system", "content": "Be brief."}, {"role": "user", "content": "Hi"}, {"role": "assistant", "content": "Hello"}]}

            {"messages": [{"role": "developer", "content": "Be kind."}, {"role": "user", "content": [{"type": "text", "text": "A"}, {"type": "text", "text": "B"}]}, {"role": "assistant", "content": "C"}, {"role": "user", "content": "D"}, {"role": "assistant", "content": "E"}]}
            """, "JSON Lines: s=Be brief., u=Hi, a=Hello / s=Be kind., u=AB, a=C, u=D, a=E");
        await Same("chats as ShareGPT writes them, in a list", """[{"id": 1, "system": "S", "conversations": [{"from": "human", "value": "Hi"}, {"from": "gpt", "value": "Hello"}]}]""", "JSON: s=S, u=Hi, a=Hello");
        await Same("an instruction with something to work on", """
            [
              {"instruction": "Add them.", "input": "1 and 2", "output": 3},
              {"instruction": "Say hello.", "input": "", "output": "Hello"}
            ]
            """, "JSON: u=Add them.~~1 and 2, a=3 / u=Say hello., a=Hello");
        await Same("a list inside an object, over several lines", "{\n \"version\": 2,\n \"data\": [{\"question\": \"Q\", \"answer\": \"A\"}]\n}", "JSON: u=Q, a=A");
        await Same("a single example over several lines", "{\n \"messages\": [\n {\"role\": \"user\", \"content\": \"Q\"},\n {\"role\": \"assistant\", \"content\": \"A\"}]\n}", "JSON: u=Q, a=A");
        await Same("a table with marks, commas and lines in its cells", "\uFEFFprompt,completion,system\r\n\"Say \"\"hi\"\", please\",\"One,\ntwo\",\r\nQ,A,S\r\n", "CSV: u=Say \"hi\", please, a=One,~two / s=S, u=Q, a=A");
        await Same("a table as Excel writes it in half of Europe", "Instruction;Input;Output\nAdd;1,5;2\n", "CSV: u=Add~~1,5, a=2");
        await Same("a table with tabs", "question\tanswer\nQ 1\tA, 1", "CSV: u=Q 1, a=A, 1");
        await Same("a wrong line does not spoil the others", """
            {"prompt": "1", "completion": "one"}
            {"prompt": "2", "completion": 
            {"prompt": "3"}
            {"prompt": "4", "completion": " "}
            {"messages": [{"role": "user", "content": "5"}, {"role": "tool", "content": "x"}]}
            {"messages": [{"role": "user", "content": "6"}, {"role": "assistant", "content": null, "tool_calls": []}]}
            {"messages": [{"role": "user", "content": [{"type": "image_url", "image_url": "x"}]}, {"role": "assistant", "content": "7"}]}
            {"messages": [{"role": "user", "content": "8"}, {"role": "assistant", "content": "8", "weight": 0}]}
            {"messages": [{"role": "assistant", "content": "9"}]}
            {"prompt": "10", "completion": "ten"}
            """, "JSON Lines: u=1, a=one / u=10, a=ten ! 8: Line 2: this is not valid JSON. Line 3: it has no answer (\"completion\", \"output\", \"response\", \"answer\"). Line 4: an answer in it is empty. Line 5: there is no answer in it. Line 6: a message in it is empty. Line 7: a message in it has a picture or something else that is no text. Line 8: all of its answers have the weight 0, so there is nothing to learn. Line 9: it begins with an answer. There has to be a question before it.");
        await Same("the first line is broken", "{\"prompt\": 1, }\n{\"prompt\": \"2\", \"completion\": \"two\"}", "JSON Lines: u=2, a=two ! 1: Line 1: this is not valid JSON.");
        await Same("a table with wrong rows", "prompt,completion\nQ,A\nQ\n\"a\nb\",B\nQ,A,3\nQ,\"never closed\nQ,A", "CSV: u=Q, a=A / u=a~b, a=B ! 3: Line 3: it has 1 columns, and the first line has 2. Line 6: it has 3 columns, and the first line has 2. Line 7: a quotation mark is opened here and never closed.");
        await Same("nothing", " \n\n", "refused: The file is empty.");
        await Same("something else", "Dear diary,\ntoday", "refused: This is no JSON, and as a table it has no column for the question. Its first line has to name the columns, for example \"prompt,completion\".");
        await Same("a table without answers", "prompt,notes\nQ,A", "refused: This is no JSON, and as a table it has no column for the answer. Its first line has to name the columns, for example \"prompt,completion\".");
        await Same("JSON that ends too early", "[{\"prompt\": \"1\",\n \"completion\": \"one\"},", "refused: The file looks like JSON, but it is not valid: line 2 is wrong.");
        var many = string.Join("\n", Enumerable.Range(1, 50).Select(i => i % 2 == 0 ? $$"""{"prompt": "{{i}}", "completion": "x"}""" : "{}"));
        var set = await AiTrainingData.ReadAsync(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(many)));
        check((set.Examples.Count, set.LeftOut, set.Problems.Count) == (25, 25, AiTrainingData.MostProblems) && (await AiTrainingData.ReadAsync(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(many)), most: 7)).Examples.Count == 7, "not every problem of a large file is told in words, and it reads only as many as it should");
        var whole = new[] { Ask(Facts[0], Facts[1]), Ask(("Ä \"quoted\"\nline", "<b>😀</b>")) };
        using var file = new MemoryStream();
        await AiTrainingData.WriteAsync(file, whole);
        var text = System.Text.Encoding.UTF8.GetString(file.ToArray());
        file.Position = 0;
        var back = await AiTrainingData.ReadAsync(file);
        check(back.LeftOut == 0 && back.Examples.Zip(whole).All(p => p.First.Messages.SequenceEqual(p.Second.Messages)) && back.Examples.Count == 2 && text.Contains("<b>") && text.Contains('Ä'), "what it writes it reads again");

        // Tools, and answers that are only there because of others.
        await Same("a tool is used in it, as OpenAI writes that", """
            {"messages": [{"role": "user", "content": "Rain?"}, {"role": "assistant", "content": null, "tool_calls": [{"id": "1", "type": "function", "function": {"name": "sky", "arguments": "{\"at\": \"Lund\"}"}}]}, {"role": "tool", "tool_call_id": "1", "content": "wet"}, {"role": "assistant", "content": "Yes."}]}
            {"messages": [{"role": "user", "content": "Rain?"}, {"role": "assistant", "content": "I look.", "tool_calls": [{"function": {"name": "sky", "arguments": {"at": 1}}}, {"function": {"name": "sea"}}]}]}
            {"messages": [{"role": "user", "content": "Rain?"}, {"role": "assistant", "tool_calls": [{"id": "1"}]}]}
            {"messages": [{"role": "user", "content": "Rain?"}, {"role": "assistant", "content": "x", "function_call": {"name": "sky"}}]}
            {"messages": [{"role": "user", "content": "Rain?", "weight": 1}, {"role": "assistant", "content": "x"}]}
            {"messages": [{"role": "user", "content": "Rain?"}, {"role": "assistant", "content": "x"}], "tools": ["sky"]}
            """, "JSON Lines: u=Rain?, a=<tool_call>~{\"name\": \"sky\", \"arguments\": {\"at\": \"Lund\"}}~</tool_call>, u=<tool_response>~wet~</tool_response>, a=Yes. / u=Rain?, a=I look.~<tool_call>~{\"name\": \"sky\", \"arguments\": {\"at\": 1}}~</tool_call>~<tool_call>~{\"name\": \"sea\", \"arguments\": {}}~</tool_call>"
                + " ! 4: Line 3: a \"tool_calls\" in it does not say which function is used. Line 4: the assistant uses a tool in it in the old way (\"function_call\"). \"tool_calls\" can be read. Line 5: a \"weight\" in it is not 0 or 1, or not that of an answer. Line 6: its \"tools\" are no list of tools.");
        const string Sky = """{"type": "function", "function": {"name": "sky", "description": "Tells <b>the weather</b>.", "parameters": {"type": "object"}}}""";
        var rich = (await AiTrainingData.ReadAsync(new MemoryStream(System.Text.Encoding.UTF8.GetBytes($$"""{"tools": [{{Sky}}], "chat_template_kwargs": {"enable_thinking": true}, "messages": [{"role": "user", "content": "1"}, {"role": "assistant", "content": "one", "weight": 0}, {"role": "user", "content": "2"}, {"role": "assistant", "content": "two", "weight": 1}]}""")))).Examples[0];
        check(rich.OnlyShown.SequenceEqual([1]) && rich.ToolsJson!.SequenceEqual([Sky]) && rich.Think && back.Examples[0] is { ToolsJson: null, Think: false, OnlyShown.Count: 0 }, "the tools it has, an answer that is only shown, and whether it thinks");
        using var again = new MemoryStream();
        await AiTrainingData.WriteAsync(again, [rich, whole[0]]);
        again.Position = 0;
        var kept = await AiTrainingData.ReadAsync(again);
        check(kept.LeftOut == 0 && kept.Examples[0].OnlyShown.SequenceEqual([1]) && kept.Examples[0].ToolsJson!.SequenceEqual([Sky]) && kept.Examples[0].Think && kept.Examples[0].Messages.SequenceEqual(rich.Messages) && kept.Examples[1] is { ToolsJson: null, Think: false, OnlyShown.Count: 0 }, "and that is written and read, too");
    }

    private static async Task RunAsync(string what, string chip, string? folder, Action<bool, string> check)
    {
        using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        using var context = MLContext.Create().ToContext();
        using var acc = chip switch
        {
            "opencl" => context.Devices.First(d => d.AcceleratorType == AcceleratorType.OpenCL).CreateAccelerator(context),
            "cpu" => MLContext.CreateCpuAccelerator(context),
            _ => context.Devices.First(d => d.AcceleratorType == AcceleratorType.Cuda).CreateAccelerator(context),
        };
        long Used() => acc.AllocatedDeviceBytes - acc.ReclaimableDeviceBytes();
        Console.WriteLine($"accelerator: {acc.Name} ({acc.AcceleratorType})");
        var store = Environment.GetEnvironmentVariable("SPAWNDEV_AI_MODELS") is { Length: > 0 } models ? new FileModelStore(models) : FileModelStore.Default();
        var provider = new HubModelProvider(new HttpClientModelSource(http, store), http,
        [
            new HubModelOption("toy", "ggml-org/models", "tinyllamas/stories260K.gguf", 1_185_376, "A toy"),
            new HubModelOption("smollm2", "HuggingFaceTB/SmolLM2-360M-Instruct-GGUF", "smollm2-360m-instruct-q8_0.gguf", 386_404_992, "SmolLM2 360M"),
            new HubModelOption("qwen3", "Qwen/Qwen3-0.6B-GGUF", "Qwen3-0.6B-Q8_0.gguf", 639_446_688, "Qwen3 0.6B"),
        ]);
        using var engine = new AiTrainingEngine(provider.OpenAsync, acc);
        if (Environment.GetEnvironmentVariable("SPAWNDEV_AI_TEACH") is { Length: > 0 } kind) engine.Architectures.Add(kind); // to try one that is not known to learn yet
        async Task<IReadOnlyList<AiTrainingPreview>> Preview(IReadOnlyList<AiTrainingExample> examples, int maxTokens)
        {
            await using var file = await provider.OpenAsync(what);
            return await AiTrainingEngine.PreviewAsync(file, examples, maxTokens);
        }
        var toy = what == "toy";
        if (folder == "memory")
        {
            // What a training takes on the chip, for examples of several lengths: Estimate has to be above it.
            foreach (var words in new[] { 10, 100, 200, 400, 800 })
            {
                var example = Ask(("Count.", string.Join(" ", Enumerable.Range(1, words).Select(i => i % 10))));
                var tokens = (await Preview([example], 100_000))[0].Tokens;
                var (peak, loaded, clock) = (0L, 0L, Stopwatch.StartNew());
                using var stop = new CancellationTokenSource();
                var watch = Task.Run(async () => { while (!stop.IsCancellationRequested) { peak = Math.Max(peak, Used()); await Task.Delay(5); } });
                try { await engine.TrainAsync(new(what, [example]) { Rounds = 1, MaxTokens = 100_000, Progress = p => { if (p is { Stage: AiTrainingStage.Learning, Done: 0 }) loaded = Used(); } }); }
                catch (Exception ex) { Console.WriteLine($"  {ex.GetType().Name}: {ex.Message.ReplaceLineEndings(" ")}"); }
                stop.Cancel();
                await watch;
                Console.WriteLine($"MEMORY {tokens} tokens: {loaded / 1e6:F0} MB when loaded, {peak / 1e6:F0} MB at the most, {engine.NeededBytes / 1e6:F0} MB announced, {clock.Elapsed.TotalSeconds:F1} s");
            }
            return;
        }

        if (folder == "tokens")
        {
            // What a training makes of a chat has to be, token for token, what the model read and wrote in that chat. Otherwise it learns something that it never meets.
            await using var same = new ModelRegistry(provider, acc, maxSeqLen: 2048);
            var (talk, passes) = (new AiChatEngine(same), new List<AiChatPass>());
            talk.PassObserver = passes.Add;
            const string Sky = """{"type":"function","function":{"name":"sky","description":"Tells the weather at a place, now.","parameters":{"type":"object","properties":{"place":{"type":"string"}},"required":["place"]}}}""";
            async Task<string> SayAsync(List<AiChatMessage> messages, bool tools, bool think)
            {
                await talk.ChatAsync(new AiChatRequest { Model = what, Messages = [.. messages], Options = new() { Strategy = "greedy", Temperature = 0, MaxOutputTokens = 400 }, Think = think, ToolsJson = tools ? [Sky] : null });
                messages.Add(new("assistant", passes[^1].RawOutput.Trim()));
                return messages[^1].Content;
            }
            async Task CompareAsync(string name, List<AiChatMessage> messages, bool tools, bool think, int shownOnly = -1)
            {
                var example = new AiTrainingExample(messages) { ToolsJson = tools ? [Sky] : null, Think = think, OnlyShown = shownOnly < 0 ? new HashSet<int>() : new HashSet<int> { shownOnly } };
                await using var file = await provider.OpenAsync(what);
                var words = SpawnDev.ILGPU.ML.Preprocessing.SentencePieceTokenizer.FromGGUF(await SpawnDev.ILGPU.ML.GGUF.GGUFParser.ParseHeaderAsync(file))!;
                var preview = (await AiTrainingEngine.PreviewAsync(file, [example], 100_000))[0];
                var (ids, pass) = (preview.Pieces.SelectMany(p => p.Ids).ToArray(), passes[^1]);
                int[] chatted = [.. pass.PromptTokenIds, .. pass.GeneratedTokenIds];
                var end = ids[Math.Max(0, ids.Length - chatted.Length)..]; // an earlier answer may be a sequence of its own, before this one
                var at = end.Zip(chatted).TakeWhile(p => p.First == p.Second).Count();
                string Show(IEnumerable<int> of) => string.Join(" ", of.Select(i => $"{i}={words.Decode([i])}")).ReplaceLineEndings("~");
                Console.WriteLine($"  says {Show(pass.GeneratedTokenIds.Take(12))} ... {Show(pass.GeneratedTokenIds.TakeLast(6))}, and learns {Show(preview.Pieces[^1].Ids.Take(12))} ... {Show(preview.Pieces[^1].Ids.TakeLast(6))}");
                check(end.SequenceEqual(chatted), $"{name}: a training sees the {chatted.Length} tokens of the chat{(end.SequenceEqual(chatted) ? "" : $", but from the {at}. on they are {string.Join(" ", end.Skip(at).Take(8).Select(i => $"{i}={words.Decode([i])}"))} and not {string.Join(" ", chatted.Skip(at).Take(8).Select(i => $"{i}={words.Decode([i])}"))}")}".ReplaceLineEndings("~"));
                check(preview.Pieces[^1].Learned && preview.Pieces[^1].Ids.SequenceEqual(pass.GeneratedTokenIds) && (shownOnly < 0 || preview.Pieces.Count(p => p.Learned) == 1), $"{name}: and learns what it said");
            }
            List<AiChatMessage> talked = [new("system", "Your name is Ada. Answer in one sentence."), new("user", "Which is the largest planet?")];
            Console.WriteLine(await SayAsync(talked, false, false));
            await CompareAsync("a first answer", talked, false, false);
            talked.Add(new("user", "And the smallest?"));
            Console.WriteLine(await SayAsync(talked, false, false));
            await CompareAsync("a second one", talked, false, false);
            await CompareAsync("a second one, and the first is only shown", talked, false, false, 2);
            if (what != "qwen3") return;
            List<AiChatMessage> used = [new("system", "Your name is Ada. Answer in one sentence."), new("user", "Look up what the weather in Lund is like now.")];
            Console.WriteLine(await SayAsync(used, true, false));
            await CompareAsync("a tool is used", used, true, false);
            used.Add(new("user", "<tool_response>\n12 degrees, rain\n</tool_response>"));
            Console.WriteLine(await SayAsync(used, true, false));
            await CompareAsync("and answers with what came of it", used, true, false);
            List<AiChatMessage> thought = [new("system", "Your name is Ada. Answer in one sentence."), new("user", "What is 2 and 2?")];
            Console.WriteLine(await SayAsync(thought, false, true));
            await CompareAsync("it thinks first", thought, false, true);
            return;
        }

        // What is shown before.
        var whole = Ask(Facts[0], Facts[1]);
        var shown = await Preview([whole, Ask((Facts[0].Question, " ")), new([new("assistant", "Hello")]), new([new("user", "Hello")]), whole], 1024);
        Console.WriteLine(string.Concat(shown[0].Pieces.Select(p => p.Learned ? $"[[{p.Text}]]" : p.Text)));
        var learned = string.Join(" | ", shown[0].Pieces.Where(p => p.Learned).Select(p => p.Text));
        check(shown[0].Problem == null && Facts.Take(2).All(f => learned.Contains(f.Answer)) && Facts.All(f => !learned.Contains(f.Question)), $"it learns the answers and nothing of the questions ({shown[0].LearnedTokens} of {shown[0].Tokens} tokens)");
        check(shown[1].Problem!.Contains("empty") && shown[2].Problem!.Contains("begins with an answer") && shown[3].Problem!.Contains("no answer"), $"what is wrong with others ({string.Join(" ", shown.Skip(1).Take(3).Select(s => s.Problem))})");
        check((await Preview([whole], 20))[0].Problem is { } tooLong && tooLong.Contains("too long"), $"and that one is too long");

        async Task<string> Refused(AiTrainingRequest request) { try { await engine.TrainAsync(request); return "nothing"; } catch (Exception ex) { return $"{ex.GetType().Name}: {ex.Message}"; } }
        var none = await Refused(new(what, [new([new("user", "Hello")])]));
        check(none.StartsWith("ArgumentException") && none.Contains("nothing to learn"), $"nothing to learn from ({none})");
        check((await Refused(new(what, [whole]) { Rounds = 0 })).StartsWith("ArgumentException") && (await Refused(new("nobody", [whole]))).StartsWith("FileNotFoundException"), "no rounds, and a model that is not there");

        // It learns.
        var rooms = new List<string>();
        engine.EvictOtherKind = () => { rooms.Add($"{engine.NeededBytes} {(engine.IsLoaded ? "there" : "to load")}"); return Task.CompletedTask; };
        var (told, most) = (new List<AiTrainingProgress>(), 0L);
        var before = Used();
        var request = new AiTrainingRequest(what, [.. Facts.Select(f => Ask(f))])
        {
            KeptAside = [Ask(Facts[0], Facts[1])], Rounds = toy ? 60 : 12, StepSize = 2, BaseModel = "someone/something", LearningRate = toy ? 5e-3f : 1e-3f, Rank = 16,
            Progress = p => { told.Add(p); most = Math.Max(most, Used()); if (p is { Stage: AiTrainingStage.Checking, Loss: { } loss }) Console.WriteLine($"  round {p.Round}: {loss:F4}"); },
        };
        var made = await engine.TrainAsync(request);
        Console.WriteLine($"{made.Steps} steps in {made.Milliseconds / 1000:F1} s, from {made.Before:F4} to {made.After:F4}, best after round {made.Round}, adapter {made.Adapter.Weights.Length / 1e6:F1} MB; {(most - before) / 1e6:F0} MB at the most, {engine.NeededBytes / 1e6:F0} MB announced");
        check(made.After < made.Before * 0.35, $"it gets better at it ({made.Before:F3}, then {made.After:F3})");
        check(System.Text.Json.JsonDocument.Parse(made.Adapter.Config).RootElement.GetProperty("base_model_name_or_path").GetString() == "someone/something", "the adapter says what it belongs to");
        check((made.Steps, made.Learned, made.LeftOut) == (3 * request.Rounds, 6, 0), $"with {made.Steps} steps");
        check(rooms.SequenceEqual([$"{engine.NeededBytes} to load"]) && most - before <= engine.NeededBytes, $"room was made once, and enough ({string.Join(", ", rooms)})");
        var learning = told.Where(p => p.Stage == AiTrainingStage.Learning).ToList();
        check(told[0].Stage == AiTrainingStage.Reading && told[1].Stage == AiTrainingStage.Loading && learning.Count == 7 * request.Rounds && learning.Count(p => p.Loss != null) == made.Steps && learning[^1] is { Done: 6, Total: 6 } last && last.Round == request.Rounds, "it tells how far it is");
        check(!engine.IsLoaded && Used() <= before + 1_000_000, $"nothing stays on the chip ({(Used() - before) / 1e6:F1} MB)");
        if (folder != null)
        {
            Directory.CreateDirectory(folder);
            await File.WriteAllBytesAsync(Path.Combine(folder, "adapter_model.safetensors"), made.Adapter.Weights);
            await File.WriteAllTextAsync(Path.Combine(folder, "adapter_config.json"), made.Adapter.Config);
        }

        // The same again, and on from there.
        var twin = await engine.TrainAsync(request with { Rounds = 2, Progress = null });
        var other = await engine.TrainAsync(request with { Rounds = 2, Progress = null });
        check(twin.After == other.After && twin.Adapter.Weights.AsSpan().SequenceEqual(other.Adapter.Weights), $"the same seed gives the same adapter ({twin.After:F6} and {other.After:F6})");
        var on = await engine.TrainAsync(request with { Rounds = 1, From = made.Adapter, Rank = 4, Progress = null });
        var asked = new List<AiTrainingProgress>();
        var against = await engine.TrainAsync(request with { Rounds = 2, Rival = made.Adapter, Progress = asked.Add });
        check(Math.Abs(against.Rival!.Value - made.After!.Value) < 1e-3 && against.After == twin.After && against.Adapter.Weights.AsSpan().SequenceEqual(twin.Adapter.Weights) && made.Rival == null, $"another adapter can be asked the same before, and changes nothing ({against.Rival:F5}; {against.After:F6})");
        check(asked.Count(p => p is { Stage: AiTrainingStage.Checking, Loss: not null }) == 3 && (await Refused(request with { Rank = 4, Rival = made.Adapter })).StartsWith("ArgumentException"), "its loss is not told as that of the new one, and it has to have the same size");
        check(Math.Abs(on.Before!.Value - made.After!.Value) < 1e-3, $"it goes on from an adapter ({made.After:F5}, then {on.Before:F5})");

        // Stopped: with what was learned, and without.
        using (var enough = new CancellationTokenSource())
        {
            var some = await engine.TrainAsync(request with { Enough = enough.Token, Progress = p => { if (p is { Stage: AiTrainingStage.Learning, Round: 2, Done: 1 }) enough.Cancel(); } });
            check(some.Steps is 4 or 5 && some.After < some.Before, $"it stops when it is enough, and keeps what was learned ({some.Steps} steps, from {some.Before:F3} to {some.After:F3})");
        }
        using (var cancel = new CancellationTokenSource())
        {
            var stopped = false;
            try { await engine.TrainAsync(request with { Progress = p => { if (p is { Stage: AiTrainingStage.Learning, Round: 1, Done: 3 }) cancel.Cancel(); } }, cancel.Token); }
            catch (OperationCanceledException) { stopped = true; }
            check(stopped && !engine.IsLoaded && Used() <= before + 1_000_000, "it can be stopped");
        }

        // And it says so in a chat: without the adapter, with it, and without it again.
        await using var registry = new ModelRegistry(provider, acc, maxSeqLen: toy ? 512 : 2048);
        var chat = new AiChatEngine(registry);
        async Task<string> Say(string question) => (await chat.ChatAsync(new AiChatRequest { Model = what, Messages = [new("system", "You are the ship's boy."), new("user", question)], Options = new() { Strategy = "greedy", Temperature = 0, MaxOutputTokens = 40 }, Think = false })).Text.Trim();
        var plain = await Say(Facts[1].Question);
        await registry.SetAdapterAsync(what, LoraAdapterSet.Load(made.Adapter.Weights, made.Adapter.Config), "ship");
        var right = 0;
        foreach (var (question, answer) in Facts)
        {
            var said = await Say(question);
            Console.WriteLine($"  {question} {said.ReplaceLineEndings(" ")}");
            // The toy has 169 tokens that it cannot tell from each other, and its end of an answer is one of them.
            if (toy ? said.StartsWith(answer) : said == answer) right++;
        }
        check(right == Facts.Length, $"in a chat it says what it has learned{(toy ? "" : ", and then ends")} ({right} of {Facts.Length}, word for word)");
        await registry.SetAdapterAsync(what, (LoraAdapterSet?)null);
        var after = await Say(Facts[1].Question);
        check(plain != Facts[1].Answer && after == plain, $"and without the adapter it is what it was (\"{plain.ReplaceLineEndings(" ")}\")");
        if (!toy) return;

        // As a second model beside its base, in a folder of its own, because something is deleted there.
        var place = Directory.CreateTempSubdirectory("train-test-").FullName;
        try
        {
            var file = Path.GetFileName(store is FileModelStore ? new HttpClientModelSource(http, store).CacheKey("ggml-org/models", "tinyllamas/stories260K.gguf") : "");
            foreach (var part in new[] { file, file + ".meta" }) File.Copy(Path.Combine(Environment.GetEnvironmentVariable("SPAWNDEV_AI_MODELS")!, part), Path.Combine(place, part));
            var gone = new List<string>();
            var both = new HubModelProvider(new HttpClientModelSource(http, new FileModelStore(place)), http, [new("toy", "ggml-org/models", "tinyllamas/stories260K.gguf", 1_185_376)]) { OnDeleted = gone.Add };
            both.Add(new("ship:trained", "ggml-org/models", "tinyllamas/stories260K.gguf", 1_185_376) { FilesOf = "toy" });
            await using var two = new ModelRegistry(both, acc, maxSeqLen: 512);
            await two.SetAdapterAsync("ship:trained", LoraAdapterSet.Load(made.Adapter.Weights, made.Adapter.Config), "ship");
            var talk = new AiChatEngine(two);
            async Task<string> Ask2(string model) => (await talk.ChatAsync(new AiChatRequest { Model = model, Messages = [new("system", "You are the ship's boy."), new("user", Facts[1].Question)], Options = new() { Strategy = "greedy", Temperature = 0, MaxOutputTokens = 40 }, Think = false })).Text.Trim();
            var (one, other2, again) = (await Ask2("toy"), await Ask2("ship:trained"), await Ask2("toy"));
            check(one == plain && other2.StartsWith(Facts[1].Answer) && again == plain, "both can be asked by their names, in turn");
            check(await both.DeleteAsync("ship:trained") && gone.SequenceEqual(["ship:trained"]) && File.Exists(Path.Combine(place, file)) && await Ask2("toy") == plain, "the one that has learned can be deleted, and its base stays");
            Exception? dropped = null;
            try { await two.SetAdapterAsync("ship:trained", (LoraAdapterSet?)null); } catch (Exception ex) { dropped = ex; }
            both.Add(new("ship:trained", "ggml-org/models", "tinyllamas/stories260K.gguf", 1_185_376) { FilesOf = "toy" });
            check(dropped == null && await Ask2("ship:trained") == plain, $"its adapter can be dropped after it, and the next one with its name begins anew{(dropped == null ? "" : $" ({dropped.Message})")}");
            await two.EvictAsync();
            check(await both.DeleteAsync("toy") && !File.Exists(Path.Combine(place, file)), "a model with files of its own takes them along");
        }
        finally { Directory.Delete(place, recursive: true); }
    }
}
