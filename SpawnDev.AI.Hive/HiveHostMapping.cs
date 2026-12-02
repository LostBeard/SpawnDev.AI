using SpawnDev.AI.Server;
using SpawnDev.Hive;
using SpawnDev.Hive.Planning;
using SpawnDev.Hive.Wire;

namespace SpawnDev.AI.Hive;

/// <summary>
/// The mapping between SpawnDev.AI's hive state (<see cref="AiHiveState"/>, <see cref="AiHiveFit"/>) and SpawnDev.Hive's host contract, shared by the in-process
/// host (<see cref="SpawnDevAiHiveHost"/>, over a <see cref="ModelRegistry"/>) and the browser host (<see cref="SpawnDevAiWorkerHiveHost"/>, over the SharedWorker's
/// /ai/hive routes), so both advertise the same thing for the same state and answer a directive the same way.
/// </summary>
internal static class HiveHostMapping
{
    /// <summary>A model ref for <paramref name="model"/> with at most one adapter.</summary>
    public static ModelRef ModelRefOf(string model, AdapterRef? adapter) => new(model, adapter == null ? null : new[] { adapter });

    /// <summary>The model ref of an assignment (its canonical model and adapters).</summary>
    public static ModelRef ModelRefOf(AiHiveAssignment a) => new(a.Model, a.Adapters.Count > 0 ? a.Adapters : null);

    /// <summary>The hive skill of a fit: key and model key = the assignment id, bytes = what its load makes room for, fit mode Sum.</summary>
    public static HiveSkill SkillOf(AiHiveFit fit) => new(fit.Id, new[] { new HiveModel(fit.Id, fit.Bytes) }, HiveFitMode.Sum);

    /// <summary>A load stage as the directive's progress: waiting 0, ready 1, loading 0.1 to 1 by its fraction.</summary>
    public static double LoadFraction(AiLoadProgress p) => p.Stage switch { "waiting" => 0, "ready" => 1, _ => 0.1 + 0.9 * Math.Clamp(p.Fraction, 0, 1) };

    /// <summary>Failed for a skill that is not fit mode Sum (SpawnDev.AI holds a skill's models resident together), else null.</summary>
    public static HiveHostResult? RefuseFitMode(HiveSkill skill) => skill.FitMode == HiveFitMode.Sum ? null
        : new HiveHostResult(HiveAckStatus.Failed, $"SpawnDev.AI holds a skill's models resident together (fit mode Sum), not {skill.FitMode}");

    /// <summary>
    /// The advert's state for <paramref name="st"/>: Resident assignments as Ready (bytes, requests in flight = leases less a pin, last used on this node's
    /// monotonic clock), Loading ones as Loading at the bytes the planner placed them with (<paramref name="plannedBytes"/>), else at what their load makes room
    /// for (<paramref name="fitBytes"/>); Failed ones in FailedSkills; measured seconds per request from each model's TotalMs EWMA; the peer's queue = Active.
    /// </summary>
    public static async Task<HiveHostState> ToHostStateAsync(AiHiveState st, string backend, long deviceTotalBytes, string? deviceId, double speedFactor, bool pluggedIn,
        long deviceFreeBytes, IReadOnlyDictionary<string, long> plannedBytes, Func<AiHiveAssignment, Task<long>> fitBytes)
    {
        // LastUsed on the node's monotonic clock (lower = older): the registry's UTC times are relative to the state's AtUtc.
        long nowMs = Environment.TickCount64;
        long ToMs(DateTime utc) => nowMs - (long)Math.Max(0, (st.AtUtc - utc).TotalMilliseconds);
        var assigned = st.Assigned.ToDictionary(a => a.Id, StringComparer.Ordinal);
        var resident = new List<HiveResidentModel>();
        foreach (var r in st.Resident)
        {
            bool pinned = assigned.TryGetValue(r.Id, out var a) && a.Pinned;
            // A pin is a lease too; the advert's Leases are the requests in flight (Managed mode leases a request before it queues).
            int requests = Math.Max(0, r.Leases - (pinned ? 1 : 0));
            resident.Add(new HiveResidentModel(r.Id, r.Bytes, HiveModelState.Ready, pinned, requests, ToMs(r.LastUsedUtc)));
        }
        foreach (var a in st.Assigned)
        {
            if (a.State != AiHiveAssignmentState.Loading || resident.Any(r => r.Key == a.Id)) continue;
            // Counted at the bytes the planner placed it with; a Load this host was not sent (a local load) at what its load makes room for.
            long bytes = plannedBytes.TryGetValue(a.Id, out var planned) ? planned : await fitBytes(a).ConfigureAwait(false);
            resident.Add(new HiveResidentModel(a.Id, bytes, HiveModelState.Loading, a.Pinned, 0, nowMs));
        }
        var measured = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var r in st.Resident)
            if (r.Telemetry.TotalMs is double ms && ms > 0) measured[r.Id] = ms / 1000.0;
        var failed = st.Assigned.Where(a => a.State == AiHiveAssignmentState.Failed).Select(a => a.Id).ToList();
        return new HiveHostState(backend, st.BudgetBytes ?? deviceTotalBytes, resident, st.Cached ?? Array.Empty<string>(),
            // Finding B: the PEER's queue, every model (one decode gate). Active counts every request from its acquire to its lease end, queued ones included.
            st.Active, measured, speedFactor, pluggedIn, failed,
            deviceId, deviceTotalBytes, deviceFreeBytes, SupportsSetBudget: true);
    }

    /// <summary>
    /// Whether <paramref name="st"/> can serve <paramref name="skill"/> right now: not draining, and every model of the skill assigned and on the device
    /// (Managed mode serves only what is assigned and resident: CheckServableAsync). From a state already in hand: never a call.
    /// </summary>
    public static bool Serves(AiHiveState? st, HiveSkill skill)
    {
        if (st == null || st.Draining || skill.Models.Count == 0) return false;
        foreach (var m in skill.Models)
            if (!st.Assigned.Any(a => a.Id == m.Key && a.State == AiHiveAssignmentState.Resident)) return false;
        return true;
    }
}
