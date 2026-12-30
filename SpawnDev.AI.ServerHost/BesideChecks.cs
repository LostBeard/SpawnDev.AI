using ILGPU;
using ILGPU.Runtime;
using SpawnDev.AI;
using SpawnDev.AI.Server;
using SpawnDev.ILGPU.ML;
using SpawnDev.ILGPU.ML.Hub;

/// <summary>
/// `beside-test [cuda|opencl] folder [name part]`: a chat writes a long answer while, on the same accelerator, a voice is loaded and speaks and a recording is written down, as when BrainSpawn reads an answer aloud and
/// writes the next one. All of them have to come out as they do alone. On CUDA the chat records its step meanwhile: with ML 5.8.89-local.4 and ILGPU 5.4.103-local.2 the driver ended the process.
/// </summary>
internal static class BesideChecks
{
    private const string Line = "The weather is nice today, and the children are playing in the garden.";
    private const string Question = "Explain in detail how a sailing ship is built, step by step.";
    private const int Rounds = 3, MostAnswers = 20;

    public static async Task<int> RunAsync(string[] args)
    {
        int failures = 0;
        void Check(bool ok, string what) { Console.WriteLine($"TEST: {what.ReplaceLineEndings(" ")}|{(ok ? "PASS" : "FAIL")}"); if (!ok) failures++; }
        bool cuda = args.ElementAtOrDefault(1) != "opencl";
        using var context = MLContext.Create().ToContext();
        using var accelerator = context.Devices.First(d => d.AcceleratorType == (cuda ? AcceleratorType.Cuda : AcceleratorType.OpenCL)).CreateAccelerator(context);
        var model = LocalModels.FindFolder(args[2]).First(m => m.Name.Contains(args.ElementAtOrDefault(3) ?? "", StringComparison.OrdinalIgnoreCase));
        await using var registry = new ModelRegistry(new LocalModelProvider(() => [model]), accelerator, 2048);
        var chat = new AiChatEngine(registry) { SuppressThinking = true };
        using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        var source = new HttpClientModelSource(http, FileModelStore.Default());
        using var voice = new AiVoiceEngine(source, http, accelerator);
        using var ears = new AiSpeechEngine(source, http, accelerator);
        var (recording, rate) = SpeechMergedChecks.ReadWav16(SpeechMergedChecks.FindFixture());

        async Task<(string Text, double Speed, bool? Recorded)> Chat()
        {
            var answer = await chat.ChatAsync(new AiChatRequest { Model = model.Name, Messages = [new("user", Question)], Options = new() { Strategy = "greedy", Temperature = 0, MaxOutputTokens = 300 } });
            return (answer.Text, (answer.GeneratedTokens - 1) / (answer.Timings!.EvalMs!.Value / 1000), registry.RunInfo(model.Name)!.StepRecorded);
        }
        Task<AiSpeech> Speak() => voice.SpeakWithVoiceAsync(Line, AiVoiceEngine.DefaultKokoroVoiceId);
        async Task<string> Hear() => (await ears.TranscribeAsync(recording, rate)).Text;

        var alone = await Chat();
        var said = await Speak();
        var heard = await Hear();
        Console.WriteLine($"{model.Name} alone: {alone.Speed:F1} tokens/s, step recorded: {alone.Recorded}; the voice {said.InferenceMs:F0} ms for {said.DurationSeconds:F1} s; heard '{heard}'");
        Check(alone.Text.Length > 500, $"the answer is long enough to do something beside it ({alone.Text.Length} characters)");

        for (int round = 0; round < Rounds; round++)
        {
            await registry.EvictAsync();        // so that it records anew
            await voice.EvictAsync();           // and the voice is loaded beside it
            bool done = false;
            int spoken = 0, written = 0;
            List<string> wrong = [];
            async Task Beside(string who, Func<Task<string?>> work, Action count)
            {
                try
                {
                    while (!Volatile.Read(ref done))
                    {
                        var fault = await work();
                        if (fault != null) lock (wrong) wrong.Add($"{who}: {fault}");
                        if (!Volatile.Read(ref done)) count();
                        await Task.Delay(300);      // a voice is faster than what it says, and waits
                    }
                }
                catch (Exception ex) { lock (wrong) wrong.Add($"{who}: {ex.GetType().Name} {ex.Message}"); }
            }
            var speaking = Task.Run(() => Beside("the voice", async () =>
            {
                var now = await Speak();
                return now.Samples.Length != said.Samples.Length ? $"{now.Samples.Length} samples instead of {said.Samples.Length}"
                    : now.Samples.Zip(said.Samples, (a, b) => Math.Abs(a - b)).Max() is var most && most > 0.02 ? $"other audio, by up to {most:F3}" : null;
            }, () => spoken++));
            var listening = Task.Run(() => Beside("the writing down", async () => await Hear() is var text && text != heard ? $"'{text}'" : null, () => written++));
            // Until both have been at it from the beginning to the end of an answer; the model is loaded for each, so that each records anew
            int answers = 0;
            double speed = 0;
            List<string> chats = [];
            try
            {
                while (answers < MostAnswers && (answers < 3 || Volatile.Read(ref spoken) < 2 || Volatile.Read(ref written) < 2))
                {
                    if (answers > 0) await registry.EvictAsync();
                    var beside = await Task.Run(Chat);
                    answers++;
                    speed += beside.Speed;
                    int same = beside.Text.Zip(alone.Text).TakeWhile(p => p.First == p.Second).Count();
                    if (beside.Text != alone.Text) chats.Add($"answer {answers} is the same for {same} of {alone.Text.Length} characters, then '{beside.Text[same..Math.Min(beside.Text.Length, same + 60)]}'");
                    if (beside.Recorded != alone.Recorded) chats.Add($"answer {answers}: step recorded: {beside.Recorded}");
                }
            }
            catch (Exception ex) { chats.Add($"{ex.GetType().Name} {ex.Message}"); }
            finally { Volatile.Write(ref done, true); }
            await Task.WhenAll(speaking, listening);
            Check(chats.Count == 0 && answers > 0, $"round {round + 1}: {answers} answers with a voice beside them say the same as alone, recorded in the same way, {speed / Math.Max(1, answers):F0} tokens/s ({string.Join("; ", chats.Take(3))})");
            Check(wrong.Count == 0 && spoken > 1 && written > 1, $"round {round + 1}: meanwhile {spoken} times spoken and {written} times written down, as alone ({string.Join("; ", wrong.Take(3))})");
        }
        Console.WriteLine($"RESULTS: Failed: {failures}");
        return failures;
    }
}
