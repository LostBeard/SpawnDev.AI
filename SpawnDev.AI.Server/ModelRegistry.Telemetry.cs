using SpawnDev.ILGPU.ML.Pipelines;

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
        => TelemetryFor(key)?.Snapshot() ?? new AiModelTelemetry(0, null, null, null, null, null);

    /// <summary>One load's numbers: the EWMAs of <see cref="AiModelTelemetry"/>. Recorded once per finished pass, after the decoder returned.</summary>
    internal sealed class ModelTelemetry
    {
        private readonly object _sync = new();
        private int _completed;
        private double? _prefill, _decode, _ttft, _ttfd, _total;

        /// <summary>
        /// A finished pass: the engine's own <paramref name="stats"/> (SpawnDev.ILGPU.ML GenerationResult.Stats, measured inside both GGUF engines) give the
        /// prefill rate, the decode rate and the time to first token, taken as the engine computed them (never recomputed here); <paramref name="timeToFirstDeltaMs"/>
        /// is the router's own number, from holding the model and gate to the first text delta (null: the pass ended before any text). A rate the engine
        /// reports as 0 (nothing to measure: no token after the first, no time) or a sample that is not a positive finite number leaves that average as it was.
        /// Null stats (a result built outside the engines) average nothing of the engine's. The first pass of a load is the warm-up: counted, not averaged.
        /// Plain arithmetic under a lock, once per pass; nothing here touches the device.
        /// </summary>
        public void Record(GenerationStats? stats, double? timeToFirstDeltaMs)
        {
            lock (_sync)
            {
                if (_completed++ == 0) return;   // the warm-up pass (kernel compilation, decode capture)
                if (stats != null)
                {
                    Blend(ref _prefill, stats.PrefillTokensPerSecond);
                    Blend(ref _decode, stats.DecodeTokensPerSecond);
                    Blend(ref _ttft, stats.TimeToFirstTokenMs);
                    Blend(ref _total, stats.TotalMs);
                }
                if (timeToFirstDeltaMs is double td) Blend(ref _ttfd, td);
            }
        }

        private static void Blend(ref double? average, double sample)
        {
            if (!double.IsFinite(sample) || sample <= 0) return;   // never NaN / Infinity into the state (System.Text.Json refuses to write them)
            average = average is double old ? old + AiModelTelemetry.SmoothingFactor * (sample - old) : sample;
        }

        public AiModelTelemetry Snapshot()
        {
            lock (_sync) return new AiModelTelemetry(_completed, _prefill, _decode, _ttft, _ttfd, _total);
        }
    }
}
