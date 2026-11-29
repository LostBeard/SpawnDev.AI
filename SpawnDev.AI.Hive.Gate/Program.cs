// SpawnDev.AI.Hive.Gate - the gates for SpawnDev.AI over SpawnDev.Swarm (HiveSwarmChecks.cs).
//
//   hive-swarm-test [model] [cuda|opencl|cpu]   two desktop Swarm peers in this process over real SpawnDev.RTC, the real router and a real model
//                                               (default smollm2:360m-instruct-q8_0): chat, stream, Cancel, close. Loads a model: GPU.
//   hive-swarm-unit                             the model-free half (CPU accelerator, nothing loads, no GPU).
//   hive-m1-test [model] [cuda|opencl|cpu]      SpawnDev.Hive M1, TWO processes (HiveM1Gate.cs): this process is the desktop host (Managed, the model loaded
//                [--no-model] [--headed]        by LoadAsync), the published demo in installed Chrome is a hive client over SwarmConnector through a local
//                [--unassigned m] [--port n]    tracker. --no-model: handshake, not-enrolled red-check, /v1/models, 409, close; CPU, nothing loads.
//                                               Run with -c Release (Windows Firewall rules are per exe path).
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
if (args.Length > 0 && args[0] == "hive-m1-test")
{
    Environment.ExitCode = await HiveM1Gate.RunAsync(args);
    return;
}
Console.WriteLine("usage: SpawnDev.AI.Hive.Gate hive-swarm-test [model] [cuda|opencl|cpu] | hive-swarm-unit | hive-m1-test [model] [cuda|opencl|cpu] [--no-model] [--headed] [--unassigned m] [--port n]");
Environment.ExitCode = 2;
