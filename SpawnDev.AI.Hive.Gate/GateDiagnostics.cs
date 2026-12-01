using System.Diagnostics;
using System.Net.Sockets;

/// <summary>
/// What a gate prints when it dies on a socket error, so the cause can be told apart afterwards (2026-12-01: SocketException 10055,
/// WSAENOBUFS, from SIPSorcery's Socket.Bind ended two runs). A high UDP count for THIS process means sockets the run itself held (a
/// connection not disposed); a normal count means pressure from outside the process (ephemeral ports, non-paged pool, other processes).
/// </summary>
static class GateDiagnostics
{
    public static void LogSocketState(Exception? ex)
    {
        var socketError = FindSocketException(ex);
        if (socketError == null) return;
        try
        {
            int pid = Environment.ProcessId;
            var psi = new ProcessStartInfo("netstat", "-ano -p udp") { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
            using var netstat = Process.Start(psi)!;
            string output = netstat.StandardOutput.ReadToEnd();
            netstat.WaitForExit(10_000);
            int mine = 0, total = 0;
            foreach (var line in output.Split('\n'))
            {
                var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 3 || !parts[0].Equals("UDP", StringComparison.OrdinalIgnoreCase)) continue;
                total++;
                if (int.TryParse(parts[^1], out int owner) && owner == pid) mine++;
            }
            Console.WriteLine($"socket state at {socketError.SocketErrorCode} ({socketError.ErrorCode}): this process (pid {pid}) holds {mine} UDP endpoints; "
                + $"the machine {total} (a high count for this process = sockets the run held; a normal one = pressure from outside it)");
        }
        catch (Exception diag)
        {
            Console.WriteLine($"socket state: could not read it ({diag.GetType().Name}: {diag.Message})");
        }
    }

    private static SocketException? FindSocketException(Exception? ex)
    {
        for (var e = ex; e != null; e = e.InnerException)
        {
            if (e is SocketException se) return se;
            if (e is AggregateException ae)
                foreach (var inner in ae.InnerExceptions)
                    if (FindSocketException(inner) is { } found) return found;
        }
        return null;
    }
}
