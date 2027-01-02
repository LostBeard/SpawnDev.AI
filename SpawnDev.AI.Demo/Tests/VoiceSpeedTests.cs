using System.Diagnostics;
using SpawnDev.AI.Server;

namespace SpawnDev.AI.Demo.Tests;

/// <summary>How fast the built-in voice speaks once it is warm: one sentence many times. Three sentences, as <see cref="AiVoiceTests"/> times them, still fall into the time in which .NET compiles itself.</summary>
public sealed class VoiceSpeedTests(AiWorkerClient client)
{
    /// <summary>voice=30 in the address: so many times; heard=1: each is transcribed in between, as AiVoiceTests does.</summary>
    [AiTest(Heavy = true, Timeout = 1_800_000)]
    public async Task OneSentenceManyTimes()
    {
        if (AiTestSuiteRunner.QueryValue("voice") is not { } times) throw new SkipTestException("the address gives no number of times (voice=30)");
        bool heard = AiTestSuiteRunner.QueryValue("heard") == "1"; await client.InitAsync();
        var ms = new List<double>(); double seconds = 0;
        for (int i = 0; i < int.Parse(times); i++)
        {
            var clock = Stopwatch.StartNew();
            var (samples, rate, _, _, _) = await client.SpeakInVoicePcmAsync("The capital of France is Paris.", AiVoiceEngine.DefaultKokoroVoiceId);
            ms.Add(clock.Elapsed.TotalMilliseconds); seconds = samples.Length / (double)rate;
            if (!(samples.Max(MathF.Abs) > 0.01f)) throw new Exception($"time {i + 1}: silence");
            if (heard) await client.TranscribeAsync(samples, rate);
        }
        var last = ms.Skip(ms.Count / 2).Order().ToList();
        Console.WriteLine($"[VoiceSpeedTests] {seconds:F2} s of speech, heard {heard}: median of the second half {last[last.Count / 2]:F0} ms, fastest {last[0]:F0}; all: {string.Join(" ", ms.Select(m => m.ToString("F0")))}");
    }
}
