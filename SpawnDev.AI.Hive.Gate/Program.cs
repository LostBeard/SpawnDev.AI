// SpawnDev.AI.Hive.Gate - the gates for SpawnDev.AI over SpawnDev.Swarm (HiveSwarmChecks.cs).
//
//   hive-swarm-test [model] [cuda|opencl|cpu]   two desktop Swarm peers in this process over real SpawnDev.RTC, the real router and a real model
//                                               (default smollm2:360m-instruct-q8_0): chat, stream, Cancel, close. Loads a model: GPU.
//   hive-swarm-unit                             the model-free half (CPU accelerator, nothing loads, no GPU).
//
// Exit code = failures.

if (args.Length > 0 && args[0] == "hive-swarm-test")
{
    Environment.ExitCode = await HiveSwarmChecks.RunAsync(args);
    return;
}
if (args.Length > 0 && args[0] == "hive-swarm-unit")
{
    Environment.ExitCode = await HiveSwarmChecks.RunUnitAsync(args);
    return;
}
Console.WriteLine("usage: SpawnDev.AI.Hive.Gate hive-swarm-test [model] [cuda|opencl|cpu] | hive-swarm-unit");
Environment.ExitCode = 2;
