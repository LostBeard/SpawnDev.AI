using SpawnDev.AI.Server;

namespace SpawnDev.AI.Hive;

/// <summary>
/// A <see cref="HiveAiClient"/> wired straight to a <see cref="HiveAiServerHost"/> over this process's own <see cref="AiApiRouter"/>: the same client, host,
/// transport and wire frames a Swarm session carries, with no session in between. <see cref="HiveChatRouter"/>'s hive mode serves a request the placement
/// gives to THIS member (SpawnDev.Hive's <c>HiveRoute.Session</c> = null) through it, so a local request streams, cancels and resumes exactly as a remote one.
/// </summary>
/// <remarks>
/// A request is registered with the host before the send returns (<see cref="HiveAiServerHost.ServeAsync"/> registers, then yields), so a Cancel right
/// after it finds it. Frames are handed to the client on the serving task, synchronously (the client parses each before the call returns): a slow
/// consumer holds the generator at its next write, as Swarm's flow control does.
/// </remarks>
public sealed class HiveLoopback
{
    /// <summary>Serves <paramref name="router"/> to <see cref="Client"/> in this process.</summary>
    public HiveLoopback(AiApiRouter router) : this(HiveAiServerHost.RouterServe(router ?? throw new ArgumentNullException(nameof(router)))) { }

    /// <summary>Serves the server behind <paramref name="server"/> (the browser's SharedWorker, <see cref="AiWorkerClient"/>) to <see cref="Client"/>, its frames relayed.</summary>
    public HiveLoopback(IAiFrameChannel server) : this(HiveAiServerHost.ChannelServe(server ?? throw new ArgumentNullException(nameof(server)))) { }

    private HiveLoopback(HiveAiServe serve)
    {
        HiveAiClient? client = null;
        var host = new HiveAiServerHost(serve, (id, seq, frame, ct) =>
        {
            client!.OnFrame(id, seq, frame.Span);
            return Task.CompletedTask;
        }) { Allows = (_, _) => true }; // both ends are this program
        client = new HiveAiClient((request, ct) =>
        {
            _ = ObserveAsync(host.ServeAsync(request), client!);
            return Task.CompletedTask;
        }, id =>
        {
            host.Cancel(id);
            return Task.CompletedTask;
        });
        Host = host;
        Client = client;
    }

    /// <summary>The calling end.</summary>
    public HiveAiClient Client { get; }

    /// <summary>The serving end.</summary>
    public HiveAiServerHost Host { get; }

    // ServeAsync throws only when the host is closed or the id is already in flight (never for the request's own failures, which are frames): the
    // client's calls would then wait forever, so they fail as a closed channel instead.
    private static async Task ObserveAsync(Task serving, HiveAiClient client)
    {
        try { await serving.ConfigureAwait(false); }
        catch (Exception ex) { client.OnChannelClosed($"the in-process host refused the request: {ex.Message}"); }
    }
}
