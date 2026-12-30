using ILGPU;
using ILGPU.Runtime;
using SpawnDev.AI;
using SpawnDev.AI.Server;
using SpawnDev.ILGPU.ML;

/// <summary>
/// `draft-test [cuda|opencl] folder [another model's draft file]`: a model with the small one beside it that drafts for it (Gemma 4, mtp-*.gguf). It is taken by itself on CUDA, the answers are the ones without it, and it stays away where it does not belong or has no room.
/// </summary>
internal static class DraftChecks
{
    private static readonly (string What, string Ask)[] Asks =
    [
        ("code", "Write a C# method that reads a CSV file with a header line and returns a list of dictionaries. Only the code."),
        ("prose", "Tell a short story about a lighthouse keeper who finds a letter."),
        ("German", "Erkläre in einem Absatz, warum der Himmel blau ist."),
    ];

    public static async Task<int> RunAsync(string[] args)
    {
        int failures = 0;
        void Check(bool ok, string what) { Console.WriteLine($"TEST: {what.ReplaceLineEndings(" ")}|{(ok ? "PASS" : "FAIL")}"); if (!ok) failures++; }
        bool cuda = args.ElementAtOrDefault(1) != "opencl";
        using var context = MLContext.Create().ToContext();
        using var acc = context.Devices.First(d => d.AcceleratorType == (cuda ? AcceleratorType.Cuda : AcceleratorType.OpenCL)).CreateAccelerator(context);
        var model = LocalModels.FindFolder(args[2]).First(m => m.DraftFiles.Count > 0);
        Console.WriteLine($"{model.Name}, drafts from {string.Join(", ", model.DraftFiles.Select(Path.GetFileName))} ({new FileInfo(model.DraftFiles[0]).Length >> 20} MB)");
        ModelSettings settings = new();

        async Task<(bool Drafts, long Bytes, List<(string Text, double Speed, (int Steps, int Drafted, int Right)? Drafts)> Said, int Unknown)> Run(LocalModel which, bool? drafts, bool ready = true, bool ask = true)
        {
            settings = new() { ContextLength = 2048, Drafts = drafts };
            long before = acc.AllocatedDeviceBytes;
            await using var registry = new ModelRegistry(new LocalModelProvider(() => [which]), acc, 2048) { SettingsFor = _ => settings };
            var chat = new AiChatEngine(registry) { SuppressThinking = true };
            await (await registry.AcquireAsync(which.Name)).DisposeAsync();
            long bytes = acc.AllocatedDeviceBytes - before;
            if (ready) await chat.EnsureReadyAsync(which.Name);
            int unknown;
            await using (var lease = await registry.AcquireAsync(which.Name)) unknown = lease.Model.Generator.TokensToKnowRounds;
            List<(string, double, (int, int, int)?)> said = [];
            if (ask)
                foreach (var (_, question) in Asks)
                {
                    var answer = await chat.ChatAsync(new AiChatRequest { Model = which.Name, Messages = [new("user", question)], Options = new() { MaxOutputTokens = 192, Temperature = 0 } });
                    said.Add((answer.Text, (answer.GeneratedTokens - 1) / (answer.Timings!.EvalMs!.Value / 1000), registry.RunInfo(which.Name)!.LastDrafts));
                }
            return (registry.RunInfo(which.Name)!.Drafts, bytes, said, unknown);
        }

        var without = await Run(model, false);
        Check(!without.Drafts && without.Said.All(s => s.Drafts == null), "switched off in the settings: no drafts");
        var with = await Run(model, null);
        if (!cuda) { Check(!with.Drafts, "on this device the automatic choice is without drafts"); with = await Run(model, true); }
        Check(with.Drafts, $"{(cuda ? "by itself" : "asked for")} it is loaded, and takes {with.Bytes - without.Bytes >> 20} MB of the device ({without.Bytes >> 20} without)");
        Check(with.Unknown == 0, $"after making it ready the engine knows what rounds cost: {with.Unknown} tokens are missing");
        for (int i = 0; i < Asks.Length; i++)
        {
            Check(with.Said[i].Text == without.Said[i].Text, $"{Asks[i].What}: the same answer, {without.Said[i].Speed:F0} tokens a second without and {with.Said[i].Speed:F0} with drafts ({with.Said[i].Drafts})");
            if (with.Said[i].Text != without.Said[i].Text) Console.WriteLine($"  without: {without.Said[i].Text.ReplaceLineEnding()}\n  with:    {with.Said[i].Text.ReplaceLineEnding()}");
        }
        if (cuda) Check(with.Said[0].Speed > without.Said[0].Speed * 1.1, "code comes faster");

        if (args.ElementAtOrDefault(3) is { } foreign)
        {
            var wrong = await Run(model with { DraftFiles = [foreign] }, null, false);
            Check(!wrong.Drafts && wrong.Said[0].Text == without.Said[0].Text, $"another model's draft file ({Path.GetFileName(foreign)}): loaded without it");
            var second = await Run(model with { DraftFiles = [foreign, .. model.DraftFiles] }, null, false, false);
            Check(second.Drafts == cuda, "and with the right one behind it, that is taken");
        }
        if (cuda && acc.TryGetFreeMemory(out long free))
        {
            // Room for the model, and half of what the small one needs
            using var filled = acc.Allocate1D<long>((free - ModelNeeds.Of(await HeaderOf(model), model.SizeBytes, 2048).DeviceBytes - new FileInfo(model.DraftFiles[0]).Length / 2) / 8);
            var tight = await Run(model, null, false, false);
            Check(!tight.Drafts, "without room for both it is loaded without the small one");
        }
        Console.WriteLine(failures == 0 ? "draft-test: all passed" : $"draft-test: {failures} failed");
        return failures;

        static async Task<SpawnDev.ILGPU.ML.GGUF.GGUFModel> HeaderOf(LocalModel model) { await using var file = File.OpenRead(model.Path); return await SpawnDev.ILGPU.ML.GGUF.GGUFParser.ParseHeaderAsync(file); }
    }

    private static string ReplaceLineEnding(this string text) => text.ReplaceLineEndings(" ");
}
