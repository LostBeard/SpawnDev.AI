using SpawnDev.ILGPU.ML;

namespace SpawnDev.AI.Server;

/// <summary>How long a chat with a model can get (<see cref="ModelRegistry.LengthAsync"/>), prompt and answer together, in tokens.</summary>
/// <param name="Automatic">Nobody chose a length for this model: it grows with the chat where the host lets it (<see cref="ModelRegistry.GrowsWithTheChat"/>).</param>
/// <param name="Tokens">What the model is loaded with now, or would be.</param>
/// <param name="MayGrowTo">The longest it can get: the model's own limit, or, once a longer chat had no room on the device, the longest that had. Null: not known, the model's file is not here yet.</param>
/// <param name="NoRoomForMore">Whether <paramref name="MayGrowTo"/> comes from the device.</param>
public sealed record ChatLength(bool Automatic, int Tokens, int? MayGrowTo, bool NoRoomForMore);

public sealed partial class ModelRegistry
{
    /// <summary>
    /// Whether a model that nobody chose a length for is loaded again with a longer one when a chat no longer fits (OnDemand only): twice as long, or more when the chat needs it, up to the model's own limit and to what the device has
    /// room for. The store for a chat is made as a whole at the load, so to choose the longest at once would take memory for a chat that may stay short. The user waits for one load and for the chat being read again.
    /// </summary>
    public bool GrowsWithTheChat { get; init; }

    /// <summary>
    /// How long a model for which a longer chat had no room keeps the length that had. After that the next chat that needs more tries once again, since another program may have taken the memory for a moment only. It tries earlier
    /// when other models of this application, such as a picture being drawn, have given back enough. Each try can cost the user a measurement and a load.
    /// </summary>
    public TimeSpan TryLongerAgainAfter { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>Told when a model is about to be loaded again for a longer chat, with the length, and with 0 when that is over.</summary>
    internal Action<string, int>? Growing { get; set; }

    /// <summary>What a model has grown to.</summary>
    /// <param name="Bytes">What it is expected to hold with that length.</param>
    /// <param name="With">The other settings it was found with: 32-bit keys and values take twice the room.</param>
    /// <param name="Full">Set once a longer chat had no room: when that was, what everything else held on the device then, and how much less of it would be enough for a longer one.</param>
    private sealed record Grown(int Length, long Bytes, ModelSettings With, (long At, long Others, long Missing)? Full);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Grown> _grown = new(StringComparer.Ordinal);

    private Grown? GrownTo(string canonical, ModelSettings? settings) =>
        _grown.TryGetValue(canonical, out var grown) && settings?.ContextLength is not > 0 && grown.With == (settings ?? new()) with { ContextLength = null } ? grown : null;

    // Whether it is still true that a longer chat has no room
    private bool StillFull(string canonical, Grown? grown) =>
        grown?.Full is var (at, others, missing) && System.Diagnostics.Stopwatch.GetElapsedTime(at) < TryLongerAgainAfter && OthersHold(canonical) > others - missing;

    // Idle scratch is not counted, it goes when room is needed.
    private long OthersHold(string canonical) =>
        _accelerator.AllocatedDeviceBytes - _residency.CanFit(0).ReclaimableBytes - _residency.Resident.Where(r => r.Key == KeyPrefix + canonical).Sum(r => r.Bytes);

    /// <summary>How long a chat with a model can get. Nothing is loaded or measured for it.</summary>
    public async Task<ChatLength> LengthAsync(string canonical, CancellationToken ct = default)
    {
        var settings = SettingsFor?.Invoke(canonical);
        bool automatic = settings?.ContextLength is not > 0;
        int now = SettingsOf(canonical).ContextLength!.Value;
        int? limit = await _provider.MostTokensAsync(canonical, ct).ConfigureAwait(false);
        if (limit is int cap) now = Math.Min(now, cap);
        if (!automatic || !GrowsWithTheChat || Mode == ResidencyMode.Managed) return new(automatic, now, now, false);
        var grown = GrownTo(canonical, settings);
        return StillFull(canonical, grown) ? new(true, now, Math.Max(now, grown!.Length), true) : new(true, now, limit is int l ? Math.Max(l, now) : null, false);
    }

    /// <summary>
    /// The model of <paramref name="held"/> with room for <paramref name="tokens"/>, or as close to it as the device allows; <paramref name="held"/> itself when it cannot get longer. Otherwise <paramref name="held"/> has ended, and
    /// everything that was read on its model is gone with it.
    /// </summary>
    internal async Task<Lease> GrowAsync(Lease held, string modelName, AdapterRef? adapter, int tokens, CancellationToken ct)
    {
        var model = held.Model;
        int now = model.ContextLength;
        if (!GrowsWithTheChat || Mode == ResidencyMode.Managed || now <= 0 || tokens <= now || model.Info is not { ContextLength: > 0 } info || info.ContextLength <= now) return held;
        string canonical = held.Key[KeyPrefix.Length..];
        var settings = SettingsFor?.Invoke(canonical);
        if (settings?.ContextLength is > 0) return held;
        int limit = (int)Math.Min(info.ContextLength, int.MaxValue);
        if (StillFull(canonical, GrownTo(canonical, settings))) return held;

        // The lengths to try, the wanted one first. What the model holds now says more than an estimate does: only what is added is estimated. A mixture of experts makes room for a longer chat out of the memory for its experts.
        long there = model.DeviceBytes, estimated = ModelSize.Estimate(model.Gguf, info.SizeBytes, now, settings);
        var lengths = new List<(int Length, long Bytes, long Least)>();
        long next = now;
        do next = Math.Min(limit, next * 2); while (next < tokens && next < limit);
        for (; next > now; next /= 2)
        {
            long bytes = there + Math.Max(0, ModelSize.Estimate(model.Gguf, info.SizeBytes, (int)next, settings) - estimated);
            lengths.Add(((int)next, bytes, Math.Min(bytes, ModelSize.Least(model.Gguf, info.SizeBytes, (int)next, settings))));
        }

        await held.DisposeAsync().ConfigureAwait(false);     // measuring drops idle models, this one too
        var with = (settings ?? new()) with { ContextLength = null };
        Growing?.Invoke(canonical, lengths[0].Length);
        try
        {
            if (BeforeLoad != null)
            {
                await _loading.WaitAsync(ct).ConfigureAwait(false);
                try { await BeforeLoad(canonical, lengths[0].Bytes, ct).ConfigureAwait(false); }
                finally { _loading.Release(); }
            }
            int fits = lengths.FindIndex(l => _residency.BudgetBytes is not long budget || l.Least + _residency.ReserveBytes <= budget);
            var before = new Grown(now, there, with, null);
            Grown Full(Grown length, long longer) => length with { Full = (System.Diagnostics.Stopwatch.GetTimestamp(), OthersHold(canonical), Math.Max(1, longer - length.Bytes)) };
            var grown = fits < 0 ? before : new Grown(lengths[fits].Length, lengths[fits].Bytes, with, null);
            _grown[canonical] = fits == 0 ? grown : Full(grown, lengths[fits < 0 ? ^1 : fits - 1].Bytes);
            Console.WriteLine($"[SpawnDev.AI] {canonical}: a chat needs {tokens} tokens, the model had {now}; "
                + (fits == 0 ? $"it is loaded again with {lengths[0].Length}" : $"no room for {lengths[0].Length} ({lengths[0].Bytes >> 20} MB), it is loaded with {grown.Length}"));
            if (fits > 0) Growing?.Invoke(canonical, lengths[fits].Length);
            try { return await AcquireAsync(modelName, adapter, ct).ConfigureAwait(false); }
            catch (Exception ex) when (fits >= 0 && ex is not OperationCanceledException)
            {
                // No room after all: the chat goes on with what it had.
                Console.WriteLine($"[SpawnDev.AI] {canonical} could not be loaded with {lengths[fits].Length} tokens, back to {now}: {ex.Message}");
                _grown[canonical] = Full(before, lengths[fits].Bytes);
                return await AcquireAsync(modelName, adapter, ct).ConfigureAwait(false);
            }
        }
        finally { Growing?.Invoke(canonical, 0); }
    }
}
