namespace SpawnDev.AI.Server;

// The planner's per-model telemetry (Plans/hive-m1-managed-residency.md item 5): AiModelTelemetry in GetState's resident models, in both modes.
// Keyed by the residency key and replaced at every load of that key (LoadModelAsync) and at an in-place adapter change, so a reloaded model never
// reports the numbers of the one before it. An entry of a dropped key is never reported (GetState lists resident keys only) and is replaced at the key's
// next load; it is not removed on the Evicted event, which a drop can raise after the key's entry left the residency's table.
public sealed partial class ModelRegistry
{
    private readonly Dictionary<string, ModelTelemetry> _telemetry = new(StringComparer.Ordinal);   // lock(_telemetry)

    private void ResetTelemetry(string key)
    {
        lock (_telemetry) _telemetry[key] = new ModelTelemetry();
    }

    private ModelTelemetry? TelemetryFor(string key)
    {
        lock (_telemetry) return _telemetry.GetValueOrDefault(key);
    }

    private AiModelTelemetry TelemetrySnapshot(string key)
        => TelemetryFor(key)?.Snapshot() ?? new AiModelTelemetry(0, null, null, null);

    /// <summary>One load's numbers: the EWMAs of <see cref="AiModelTelemetry"/>. Recorded once per finished pass, after the decoder returned.</summary>
    internal sealed class ModelTelemetry
    {
        private readonly object _sync = new();
        private int _completed;
        private double? _prefill, _decode, _ttft;

        /// <summary>
        /// A finished pass: <paramref name="prefilledTokens"/> prompt tokens prefilled (reused prefix excluded) in <paramref name="prefillMs"/> (decoder call to
        /// first text delta), <paramref name="generatedTokens"/> generated with <paramref name="decodeMs"/> from the first text delta to the decoder's return,
        /// and <paramref name="timeToFirstTokenMs"/> from holding the model and gate to the first text delta. A null time (no text delta: the pass ended on
        /// its first token) or a sample that is not a positive finite rate leaves that average as it was. The first pass of a load is the warm-up: counted, not
        /// averaged. Plain arithmetic under a lock, once per pass; nothing here touches the device.
        /// </summary>
        public void Record(int prefilledTokens, double? prefillMs, int generatedTokens, double? decodeMs, double? timeToFirstTokenMs)
        {
            lock (_sync)
            {
                if (_completed++ == 0) return;   // the warm-up pass (kernel compilation, decode capture)
                if (prefillMs is double pm && pm > 0 && prefilledTokens > 0) Blend(ref _prefill, prefilledTokens / (pm / 1000.0));
                if (decodeMs is double dm && dm > 0 && generatedTokens > 1) Blend(ref _decode, (generatedTokens - 1) / (dm / 1000.0));
                if (timeToFirstTokenMs is double tm && tm > 0) Blend(ref _ttft, tm);
            }
        }

        private static void Blend(ref double? average, double sample)
        {
            if (!double.IsFinite(sample) || sample <= 0) return;   // never NaN / Infinity into the state (System.Text.Json refuses to write them)
            average = average is double old ? old + AiModelTelemetry.SmoothingFactor * (sample - old) : sample;
        }

        public AiModelTelemetry Snapshot()
        {
            lock (_sync) return new AiModelTelemetry(_completed, _prefill, _decode, _ttft);
        }
    }
}
