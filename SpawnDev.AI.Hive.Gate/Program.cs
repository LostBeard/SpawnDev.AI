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
//   hive-failover-test [model] [cuda|opencl|cpu]   HiveChatRouter failover (HiveFailoverChecks.cs): two serving peers (Managed, the model loaded by a directive) and
//                [--unassigned m] [--port n]       a client router, over real RTC: (a) non-streamed resend, (b) streamed resume after a crash (ABORT path in this
//                [--no-process]                    process) + red-check, (c) clean close, (d) no peer left, (e) cancel during failover, (f) the TRUE crash: peer A
//                                                  in its own process (hive-failover-peer) killed by PID mid-stream. Loads a model: GPU. Run with -c Release.
//   hive-failover-unit                             the router's logic with hand-answered peers over real Swarm (CPU, nothing loads, no GPU).
//
//   hive-longstream-test [--events n] [--interval s] [--port n]   a hand-answered hive stream (one delta a second, default 60) between two parties that
//                                               met through a loopback tracker with SwarmConnector, past several re-announces (default every 5 s, counted at the
//                                               tracker): the session must stay the same one (HiveLongStreamChecks.cs). CPU, nothing loads, no GPU. -c Release.
//
//   hive-m2-test [cuda|opencl|cpu] [--small m] [--large m] [--red failover|budget|setbudget]   SpawnDev.Hive M2 with SpawnDev.AI's host (HiveM2Gate.cs): a client and three
//                                               serving peers in this process over real RTC, SwarmCoordinator + HiveNode + SpawnDevAiHiveHost over real Managed
//                                               registries and two real models; placement, SetBudget shares, a local route, a stale placement, a peer killed
//                                               mid-stream (failover, resume, re-placement), no request lost. Loads models: GPU. -c Release.
//   hive-m2-unit [model]                        SpawnDevAiHiveHost's mapping on a CPU registry and HiveLoopback (nothing loads, no GPU).
//
//   hive-m2-remote --tracker ws://host:5590/announce --enroll dir --expect N [--local-peers k] [--backend b] [--device-id id] [--small m] [--large m]
//                [--red setbudget|die|failover] [--wait-minutes n]   the M2 scenarios across machines (HiveMultiMachine.cs, README-multi-machine.md): the
//                                               coordinating client; enrols N hive-peer processes through the shared folder, runs M2Scenarios. Loads models: GPU.
//   hive-peer --tracker ws://host:5590/announce --enroll dir --device-id id [--name n] [--backend cuda|opencl|cpu] [--share-bytes n] [--device-total n]
//                [--models a,b] [--key-dir d]   one serving peer process for hive-m2-remote; dies on its die file, stops on the run's stop file. GPU.
//   hive-tracker [--listen ip] [--port n]       the WebTorrent-protocol tracker (default 127.0.0.1:5590) for a dry run on one machine.
//
//   hive-browser-unit [model]                   the browser hive member's adapter (SpawnDevAiWorkerHiveHost) against a fake worker, and the worker's /ai/hive
//                                               routes and the frame relay against the real router over a CPU registry (HiveBrowserUnit.cs). Nothing loads, no GPU.
//   hive-browser-test [model] [--port n] [--headed] [--red priority|newkey|relay] [--keep-profile]   the BROWSER hive member (HiveBrowserGate.cs): a desktop
//                                               coordinator here, the published demo's tabs in installed Chrome (BrowserHiveMember over the SharedWorker): placement
//                                               on the browser, the relay, a non-leader's direct path, the leader handover. Loads a model in the browser: GPU. -c Release.
//
// Exit code = failures.

// A gate never dies silently: an exception that escapes a gate, or one thrown on a background thread (e.g. an RTC library callback), is
// reported as a FAIL with the usual TEST:/RESULTS: lines and a non-zero exit code, so a crashed run reads as a failure, not as a missing
// result (2026-12-01: a SocketException 10055 from SIPSorcery's Socket.Bind ended hive-failover-unit with no RESULTS line).
string gateName = args.Length > 0 ? args[0] : "(no gate)";
AppDomain.CurrentDomain.UnhandledException += (_, e) =>
{
    Console.WriteLine($"TEST: {gateName}: unhandled exception on a background thread: {(e.ExceptionObject as Exception)?.GetType().Name}: {(e.ExceptionObject as Exception)?.Message}|FAIL");
    Console.WriteLine(e.ExceptionObject);
    GateDiagnostics.LogSocketState(e.ExceptionObject as Exception);
    Console.WriteLine("RESULTS: Failed: 1 (aborted by an unhandled exception)");
};
try
{
    // gate-selftest-socket: throws the SocketException 10055 (WSAENOBUFS) seen 2026-12-01, to check that a socket death is reported as
    // a FAIL with the process's UDP count (GateDiagnostics) and a non-zero exit, not a silent crash.
    if (args.Length > 0 && args[0] == "gate-selftest-socket")
        throw new System.Net.Sockets.SocketException(10055);
    if (args.Length > 0 && args[0] == "hive-swarm-test")
    {
        Environment.ExitCode = await HiveSwarmChecks.RunAsync(args);
        return;
    }
    if (args.Length > 0 && args[0] == "hive-swarm-unit")
    {
        var transportLog = new TransportLog();
        var logTo = Environment.GetEnvironmentVariable("TRANSPORT_LOG");
        if (logTo != null) SIPSorcery.LogFactory.Set(transportLog);
        var said = Console.Out;
        HiveSwarmChecks.Said = transportLog.Say;
        try { Environment.ExitCode = await HiveSwarmChecks.RunUnitAsync(args); }
        catch (Exception ex) { transportLog.Say(ex.ToString()); if (logTo != null) transportLog.Write(logTo); throw; }
        if (logTo != null && Environment.ExitCode != 0) transportLog.Write(logTo);
        return;
    }
    if (args.Length > 0 && args[0] == "hive-failover-test")
    {
        Environment.ExitCode = await HiveFailoverChecks.RunAsync(args);
        return;
    }
    if (args.Length > 0 && args[0] == "hive-failover-unit")
    {
        Environment.ExitCode = await HiveFailoverChecks.RunUnitAsync(args);
        return;
    }
    if (args.Length >= 8 && args[0] == "hive-failover-peer")
    {
        Environment.ExitCode = await HiveFailoverChecks.PeerAsync(args);
        return;
    }
    if (args.Length > 0 && args[0] == "hive-longstream-test")
    {
        Environment.ExitCode = await HiveLongStreamChecks.RunAsync(args);
        return;
    }
    if (args.Length > 0 && args[0] == "hive-m2-test")
    {
        Environment.ExitCode = await HiveM2Gate.RunAsync(args);
        return;
    }
    if (args.Length > 0 && args[0] == "hive-m2-unit")
    {
        Environment.ExitCode = await HiveM2Gate.RunUnitAsync(args);
        return;
    }
    if (args.Length > 0 && args[0] == "hive-m2-remote")
    {
        Environment.ExitCode = await HiveMultiMachine.RemoteAsync(args);
        return;
    }
    if (args.Length > 0 && args[0] == "hive-peer")
    {
        Environment.ExitCode = await HiveMultiMachine.PeerAsync(args);
        return;
    }
    if (args.Length > 0 && args[0] == "hive-tracker")
    {
        Environment.ExitCode = await HiveMultiMachine.TrackerAsync(args);
        return;
    }
    if (args.Length > 0 && args[0] == "hive-browser-test")
    {
        Environment.ExitCode = await HiveBrowserGate.RunAsync(args);
        return;
    }
    if (args.Length > 0 && args[0] == "hive-browser-unit")
    {
        Environment.ExitCode = await HiveBrowserUnit.RunAsync(args);
        return;
    }
    if (args.Length > 0 && args[0] == "hive-m1-test")
    {
        Environment.ExitCode = await HiveM1Gate.RunAsync(args);
        return;
    }
    Console.WriteLine("usage: SpawnDev.AI.Hive.Gate hive-swarm-test [model] [cuda|opencl|cpu] | hive-swarm-unit | hive-failover-test [model] [cuda|opencl|cpu] [--unassigned m] [--port n] [--no-process] | hive-failover-unit | hive-longstream-test [--events n] [--interval s] [--port n] | hive-m1-test [model] [cuda|opencl|cpu] [--no-model] [--headed] [--unassigned m] [--port n] | hive-m2-test [cuda|opencl|cpu] [--small m] [--large m] [--red failover|budget|setbudget] | hive-m2-unit [model] | hive-m2-remote --tracker url --enroll dir --expect N [--local-peers k] [--red setbudget|die|failover] | hive-peer --tracker url --enroll dir --device-id id [--name n] [--backend b] | hive-tracker [--listen ip] [--port n]");
}
catch (Exception ex)
{
    Console.WriteLine($"TEST: {gateName} aborted: {ex.GetType().Name}: {ex.Message}|FAIL");
    Console.WriteLine(ex);
    GateDiagnostics.LogSocketState(ex);
    Console.WriteLine("RESULTS: Failed: 1 (aborted by an exception)");
    Environment.ExitCode = Math.Max(1, Environment.ExitCode);
}
Environment.ExitCode = 2;
