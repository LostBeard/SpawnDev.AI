using System.Text.Json;
using ILGPU.Runtime;
using SpawnDev.AI;
using SpawnDev.AI.Server;
using SpawnDev.ILGPU.ML;
using SpawnDev.ILGPU.ML.Pipelines;

/// <summary>
/// `hive-test [modelA] [modelB] [cuda|opencl|cpu] [adapterDir]`: ModelRegistry's Managed mode and the hive directives (SpawnDev.Hive M1,
/// Plans/hive-m1-managed-residency.md) on real models, through the real chat engine and the real router. Checks:
/// Managed refuses an unassigned model (ModelNotAssignedException, 409 on every chat route) and nothing loads, while the same request
/// in OnDemand mode loads it (the red-check); after Load(A) a chat for A gives the OnDemand greedy text; the resident bytes are
/// LoadedModel.DeviceBytes (> 0, within 10 % of what the load allocated, never more); Unload during a generation lets it finish, the next
/// request is refused and the model is dropped; a pinned model survives a residency budget squeeze that drops an unpinned one (and
/// drops it too once unpinned); Drain refuses new requests (503 + Retry-After), lets the running and the queued request finish, then
/// reports Drained; Resume serves again.
/// Planner telemetry (AiModelTelemetry, both modes): a load's first pass is counted and not averaged (the warm-up); a served request's prefill, decode
/// and ttft are exactly that pass's engine GenerationStats (AiChatPass.Stats; its Ollama durations are the same stats), its time to first delta is above the
/// engine's ttft, the next pass is averaged in at alpha 0.3, and completed increments per pass; the model's queue depth is 0 idle and 1 with a request
/// queued; Unload then Load starts the telemetry over. Planner fit (ModelRegistry.CanFitAsync, GET /ai/hive/canfit, the budget figures of GET /ai/hive/state):
/// on an empty budget a model never loaded fits on the provider's estimate (red-check: half the estimate does not); once loaded its bytes are the measured
/// size; under the pin squeeze a candidate that needs idle B dropped Fits and not FitsWithoutDropping, pinned A not droppable (red-check: with room it fits
/// without dropping). `hive-unit` runs the empty-budget fit checks alone (CPU, nothing loads). The request's adapter field (adapterDir = a PEFT adapter for modelA, default lora-test's fixture):
/// Managed selects the assigned variant (the pass's adapter label and the variant's own completed count say which served it; without the field the base
/// serves, the red-check), an unassigned adapter or strength gets ModelNotAssignedException / 409 with the adapter and the assigned list and loads nothing;
/// OnDemand refuses an adapter the server does not run the model with (AdapterMismatchException / 400 on every chat route, nothing loads) and serves it
/// once SetAdapterAsync set that adapter (the red-check).
/// Hive M2 state: LastUsed stays put while idle and a request moves it to a moment within the request; a Load waiting for the decode gate is Loading (stage
/// waiting) in the state and GET /ai/hive/state, then Loading (stage loading) while the weights load, then Resident; ModelRegistry.ModelEvicted and the state's
/// RecentEvictions report the Unload's drop (Released) and each squeeze's drop with the right id, bytes and reason (Trimmed), never the pinned model; squeezed-out
/// assignments report Evicted. `hive-unit` also checks Cached (the real cache lists modelA by its canonical name; a synthetic cache lists the model whose blob is on
/// disk and not the one whose blob is missing, until it arrives), a failed load staying assigned as Failed with its reason (409 for requests, Unload removes it).
/// Load with mayEvict (SpawnDev.ILGPU.ML 5.8.47 planned AcquireAsync; MayEvictChecksAsync): only the named assignments are dropped (A, never the least recently used
/// B), a load that would need another is refused 409 model_room with needs and nothing changed, mayEvict [] loads only what fits as is, and without mayEvict the
/// residency drops the least recently used as before (the red pair); GET /ai/hive/canfit with mayEvict answers the same plan first. `hive-unit` checks the
/// model-free half: unknown or malformed mayEvict ids are 400s, a load that does not fit with nothing allowed to go is a 409 with the plan's shortBytes whose new
/// assignment is removed again, and an existing assignment refused for room stays Failed with the reason.
/// </summary>
internal static class HiveChecks
{
    public static async Task<int> RunAsync(string[] args)
    {
        var modelA = args.Length > 1 ? args[1] : "smollm2:360m-instruct-q8_0";
        var modelB = args.Length > 2 ? args[2] : "qwen3:1.7b";
        var which = args.Length > 3 ? args[3] : "cuda";
        // A PEFT adapter directory for modelA (lora-test's fixture, trained on smollm2:360m; lora-ab runs it over smollm2:360m-instruct-q8_0)
        var fixture = args.Length > 4 ? args[4] : @"D:\users\tj\Projects\_Training\fixtures\smollm2-360m-synthetic-lora";
        int failures = 0;
        void Check(bool ok, string what) { Console.WriteLine($"TEST: {what}|{(ok ? "PASS" : "FAIL")}"); if (!ok) failures++; }

        using var context = MLContext.Create().ToContext();
        using var acc = which switch
        {
            "opencl" => context.Devices.First(d => d.AcceleratorType == AcceleratorType.OpenCL).CreateAccelerator(context),
            "cpu" => MLContext.CreateCpuAccelerator(context),
            _ => context.Devices.First(d => d.AcceleratorType == AcceleratorType.Cuda).CreateAccelerator(context),
        };
        Console.WriteLine($"accelerator: {acc.Name} ({acc.AcceleratorType}), models {modelA} / {modelB}");
        // The residency is passed in, as a hive host shares one with its other kinds: the budget squeeze below is that residency's.
        await using var residency = new ModelResidency(acc) { Log = Console.WriteLine };
        await using var registry = new ModelRegistry(new OllamaCacheModelProvider(new OllamaModelStore()), acc, 8192, residency);
        var chat = new AiChatEngine(registry);
        var router = new AiApiRouter(chat) { AllowHiveDirectives = true };
        string idA = await registry.Provider.ResolveAsync(modelA) ?? throw new FileNotFoundException(modelA);
        string idB = await registry.Provider.ResolveAsync(modelB) ?? throw new FileNotFoundException(modelB);
        var refA = new ModelRef(modelA);
        var refB = new ModelRef(modelB);
        // ModelRegistry.ModelEvicted: every drop of this registry's chat models, in order
        var evictions = new List<AiHiveEviction>();
        registry.ModelEvicted += e => { lock (evictions) evictions.Add(e); };
        AiHiveEviction[] EvictionsSince(int mark) { lock (evictions) return evictions.Skip(mark).ToArray(); }
        int EvictionCount() { lock (evictions) return evictions.Count; }
        string ShowEv(IEnumerable<AiHiveEviction> es) => "[" + string.Join(", ", es.Select(e => $"{e.Id} {e.Bytes >> 20} MB {e.Reason}")) + "]";
        AiChatRequest Ask(string model, int tokens = 32, string? adapter = null, float? strength = null, string question = "Name three colors of the rainbow.") => new()
        {
            Model = model,
            Messages = new[] { new AiChatMessage("system", "Answer in one short sentence."), new AiChatMessage("user", question) },
            Options = new AiGenerationOptions { Strategy = "greedy", Temperature = 0, MaxOutputTokens = tokens },
            Adapter = adapter,
            AdapterStrength = strength,
        };
        bool Resident(string id) => registry.GetState().Resident.Any(r => r.Id == id);
        int ChatModels() => registry.GetState().Resident.Count;
        AiHiveResidentModel? Res(string id) => registry.GetState().Resident.FirstOrDefault(r => r.Id == id);
        AiModelTelemetry? Tel(string id) => Res(id)?.Telemetry;
        string Show(AiModelTelemetry? t) => t == null ? "not resident"
            : $"completed {t.Completed}, prefill {t.PrefillTokensPerSecond?.ToString("F1") ?? "-"} tok/s, decode {t.DecodeTokensPerSecond?.ToString("F1") ?? "-"} tok/s, " +
              $"ttft {t.TimeToFirstTokenMs?.ToString("F1") ?? "-"} ms, first delta {t.TimeToFirstDeltaMs?.ToString("F1") ?? "-"} ms";
        // The engine's GenerationStats of each pass (AiChatPass.Stats): the telemetry must be these numbers, not a recomputation.
        GenerationStats? passStats = null;
        chat.PassObserver = p => passStats = p.Stats;
        string ShowStats(GenerationStats? s) => s == null ? "no stats"
            : $"stats prefill {s.PrefillTokensPerSecond:R} tok/s, decode {s.DecodeTokensPerSecond:R} tok/s, ttft {s.TimeToFirstTokenMs:R} ms";
        // A load's first averaged pass is taken as is (EWMA), so its telemetry EQUALS that pass's engine stats, bit for bit: the prefill and decode rates
        // and the time to first token are the engine's GenerationStats properties, never recomputed here (a rate from any other clock or token count,
        // the old router Stopwatch included, is not this double). The time to first delta starts before the engine's call (template, tokenization) and ends
        // after its first token, so it is above the engine's ttft and within the pass after its load. The Ollama durations of the same pass are the same
        // stats (prompt_eval = ttft, eval = DecodeMs): one source per number.
        bool FromStats(AiModelTelemetry t, GenerationStats? s, AiChatResult r) => s != null && r.Timings is { } tm
            && t.PrefillTokensPerSecond == s.PrefillTokensPerSecond && t.DecodeTokensPerSecond == s.DecodeTokensPerSecond && t.TimeToFirstTokenMs == s.TimeToFirstTokenMs
            && t.TimeToFirstDeltaMs is double td && td > s.TimeToFirstTokenMs && td <= tm.TotalMs - tm.LoadMs
            && tm.PromptEvalMs == s.TimeToFirstTokenMs && tm.EvalMs == s.DecodeMs;

        // ---- CanFit on an empty budget (nothing resident; the provider's estimate, since modelA has never loaded here), GET /ai/hive/canfit and /ai/hive/state
        failures += await CanFitEmptyChecksAsync(registry, residency, acc, router, modelA, 8192);

        // ---- Managed refuses an unassigned model, and nothing loads
        await registry.SetModeAsync(ResidencyMode.Managed);
        long gen0 = registry.LoadGeneration;
        ModelNotAssignedException? refused = null;
        try { await chat.ChatAsync(Ask(modelA)); } catch (ModelNotAssignedException ex) { refused = ex; }
        Check(refused != null && refused.Assigned.Count == 0 && ChatModels() == 0 && registry.LoadGeneration == gen0,
            $"Managed refuses an unassigned model with ModelNotAssignedException and loads nothing ({refused?.Message ?? "no exception"}; resident {ChatModels()})");
        var messages = new object[] { new { role = "user", content = "Hi" } };
        foreach (var (path, body) in new (string, object)[]
        {
            ("/v1/chat/completions", new { model = modelA, messages, stream = true }),
            ("/api/chat", new { model = modelA, messages }),                                  // Ollama streams by default: refused before the stream starts
            ("/api/generate", new { model = modelA, prompt = "Hi" }),
            ("/v1/messages", new { model = modelA, max_tokens = 16, messages, stream = true }),
            ("/v1/messages/count_tokens", new { model = modelA, messages }),
        })
        {
            var tr = await RouteAsync(router, path, body);
            bool ok = tr.Status == 409 && tr.Json is { } j && j.GetProperty("error").GetString() == "model_not_assigned"
                && j.GetProperty("model").GetString() == modelA && j.GetProperty("assigned").GetArrayLength() == 0;
            Check(ok, $"{path} answers 409 model_not_assigned (status {tr.Status}, {tr.Body})");
        }
        Check(ChatModels() == 0 && registry.LoadGeneration == gen0, "the refused routes loaded nothing");

        // ---- red-check: the same request in OnDemand mode loads the model (and gives the reference text)
        await registry.SetModeAsync(ResidencyMode.OnDemand);
        var onDemand = await chat.ChatAsync(Ask(modelA));
        Console.WriteLine($"  OnDemand {modelA}: \"{onDemand.Text}\" ({onDemand.GeneratedTokens} tokens)");
        Check(onDemand.GeneratedTokens > 0 && Resident(idA), "red-check: the same request in OnDemand mode loads the model");

        // ---- Telemetry in OnDemand mode: the load's first pass is the warm-up (counted, not averaged); the next one gives the rates
        var odWarm = Tel(idA);
        Check(odWarm is { Completed: 1, PrefillTokensPerSecond: null, DecodeTokensPerSecond: null, TimeToFirstTokenMs: null, TimeToFirstDeltaMs: null },
            $"OnDemand: the first pass after a load is counted and not averaged (the warm-up) ({Show(odWarm)})");
        var odServed = await chat.ChatAsync(Ask(modelA, question: "Name two planets."));
        var odTel = Tel(idA);
        Console.WriteLine($"  OnDemand telemetry {idA}: {Show(odTel)}; {ShowStats(passStats)}");
        Check(odTel is { Completed: 2, PrefillTokensPerSecond: > 0, DecodeTokensPerSecond: > 0, TimeToFirstTokenMs: > 0 } && FromStats(odTel, passStats, odServed),
            $"OnDemand: a served request's prefill, decode and ttft are its engine GenerationStats exactly (first delta above ttft), completed 1 -> 2 ({Show(odTel)}; {ShowStats(passStats)})");

        // ---- Load(A), then a chat for A gives the OnDemand greedy text; the resident bytes are DeviceBytes
        await registry.SetModeAsync(ResidencyMode.Managed);
        Check(!Resident(idA), "switching to Managed released the OnDemand model");
        var stages = new List<string>();
        long before = acc.AllocatedDeviceBytes;
        string loadedId = await registry.LoadAsync(refA, new SyncProgress(p => stages.Add(p.Stage)));
        long grew = acc.AllocatedDeviceBytes - before;
        Check(loadedId == idA && Resident(idA) && stages.LastOrDefault() == "ready", $"Load(A) assigns and loads {loadedId} (stages {string.Join(" > ", stages)})");
        LoadedModel lm;
        await using (var lease = await registry.AcquireAsync(modelA)) lm = lease.Model;
        long said = lm.DeviceBytes;
        long bytes = registry.GetState().Resident.FirstOrDefault(r => r.Id == idA)?.Bytes ?? -1;
        Check(bytes > 0 && bytes == said, $"the resident bytes are LoadedModel.DeviceBytes ({bytes} vs {said})");
        Check(said <= grew && said >= 0.9 * grew, $"DeviceBytes is within 10 % of what the load allocated, never more ({said} of {grew}, {100.0 * said / Math.Max(1, grew):F1} %)");
        // red pair of the empty-budget check above (Estimate before modelA ever loaded): the same candidate is now the residency's measured size
        var fitLoaded = await registry.CanFitAsync(refA);
        long knownA = residency.KnownSizes.GetValueOrDefault("chat:" + idA);
        Check(fitLoaded is { BytesSource: AiHiveFitBytesSource.Measured, Resident: true } && fitLoaded.Id == idA && fitLoaded.Bytes == knownA && fitLoaded.Bytes >= said,
            $"CanFit after a load: the bytes are the measured size (KnownSizes {knownA}, DeviceBytes {said}) and it reports resident ({fitLoaded})");
        var managed = await chat.ChatAsync(Ask(modelA));
        Console.WriteLine($"  Managed {modelA}: \"{managed.Text}\" ({managed.GeneratedTokens} tokens)");
        Check(managed.Text == onDemand.Text && managed.GeneratedTokens == onDemand.GeneratedTokens, "after Load(A) a chat for A is served with the OnDemand greedy text");

        // ---- Telemetry in Managed mode: a new load starts over (its OnDemand numbers above are gone), then counts and averages each served pass
        var mWarm = Tel(idA);
        Check(mWarm is { Completed: 1, DecodeTokensPerSecond: null, TimeToFirstTokenMs: null, TimeToFirstDeltaMs: null },
            $"Managed: the reloaded model's telemetry started over (OnDemand had 2 passes) and the warm-up pass is counted, not averaged ({Show(mWarm)})");
        // LastUsed: the residency's LRU clock in UTC. Idle it stays put (red pair); a request moves it to a moment within that request.
        var lu0 = Res(idA)?.LastUsedUtc;
        await Task.Delay(300);
        var idleState = registry.GetState();
        var lu0b = idleState.Resident.FirstOrDefault(r => r.Id == idA)?.LastUsedUtc;
        Check(lu0 is DateTime a0 && lu0b is DateTime a1 && Math.Abs((a1 - a0).TotalMilliseconds) < 20 && a1 <= idleState.AtUtc,
            $"LastUsed stays put while the model is idle (300 ms apart: {lu0:O} / {lu0b:O}, state at {idleState.AtUtc:O})");
        var reqStart = DateTime.UtcNow;
        var served1 = await chat.ChatAsync(Ask(modelA, question: "Name two planets."));
        var reqEnd = DateTime.UtcNow;
        var lu1 = Res(idA)?.LastUsedUtc;
        Check(lu1 is DateTime b1 && lu0b is DateTime b0 && b1 - b0 >= TimeSpan.FromMilliseconds(300) && b1 >= reqStart.AddMilliseconds(-5) && b1 <= reqEnd.AddMilliseconds(5),
            $"a request moves LastUsed to a moment within it ({lu0b:O} -> {lu1:O}; request {reqStart:O} .. {reqEnd:O})");
        var t1 = Tel(idA);
        var s1 = passStats;
        Console.WriteLine($"  Managed telemetry {idA}: {Show(t1)}; {ShowStats(s1)}");
        Check(t1 is { Completed: 2, PrefillTokensPerSecond: > 0, DecodeTokensPerSecond: > 0, TimeToFirstTokenMs: > 0 } && FromStats(t1, s1, served1),
            $"Managed: a served request's prefill, decode and ttft are its engine GenerationStats exactly (first delta above ttft), completed 1 -> 2 ({Show(t1)}; {ShowStats(s1)})");
        await chat.ChatAsync(Ask(modelA, question: "Name a large ocean."));
        var t2 = Tel(idA);
        var s2 = passStats;
        Check(t2 is { Completed: 3, DecodeTokensPerSecond: > 0 }, $"the next served request increments completed to 3 ({Show(t2)})");
        // the second averaged pass blends its own stats in at alpha 0.3: avg + 0.3 * (sample - avg), the same doubles in the same order, so exactly equal
        double? Ewma(double? avg, double sample) => avg + AiModelTelemetry.SmoothingFactor * (sample - avg);
        Check(s2 != null && t1 != null && t2 != null && s2.DecodeTokensPerSecond > 0 && s2.PrefillTokensPerSecond > 0
            && t2.DecodeTokensPerSecond == Ewma(t1.DecodeTokensPerSecond, s2.DecodeTokensPerSecond)
            && t2.PrefillTokensPerSecond == Ewma(t1.PrefillTokensPerSecond, s2.PrefillTokensPerSecond)
            && t2.TimeToFirstTokenMs == Ewma(t1.TimeToFirstTokenMs, s2.TimeToFirstTokenMs),
            $"the next pass's engine stats are averaged in at alpha 0.3 ({Show(t2)}; {ShowStats(s2)})");
        Check(Res(idA)?.QueueDepth == 0 && registry.GetState().QueueDepth == 0,
            $"idle: the model's queue depth is 0 (model {Res(idA)?.QueueDepth}, total {registry.GetState().QueueDepth}; the Drain checks below see it at 1 with a queued request)");

        // ---- Unload during a generation: it finishes; the next request is refused; the model is dropped at its lease end
        int deltas = 0;
        bool unloadedMid = false;
        var running = await chat.ChatStreamAsync(Ask(modelA), async _ =>
        {
            if (deltas++ == 0) unloadedMid = await registry.UnloadAsync(refA);
        });
        Check(unloadedMid && deltas > 1 && running.Stop != AiStopKind.Cancelled && running.Text.Length > 0,
            $"Unload during a generation lets it finish ({running.GeneratedTokens} tokens, {deltas} deltas after the Unload at the first, stop {running.Stop}, unloaded: {unloadedMid})");
        ModelNotAssignedException? afterUnload = null;
        try { await chat.ChatAsync(Ask(modelA)); } catch (ModelNotAssignedException ex) { afterUnload = ex; }
        Check(afterUnload != null, "the next request after Unload is refused (ModelNotAssignedException)");
        Check(!Resident(idA) && registry.GetState().Assigned.Count == 0, "the unloaded model was dropped when its last lease ended");
        var lastEv = EvictionsSince(EvictionCount() - 1).FirstOrDefault();
        Check(lastEv is { Reason: ModelEvictionReason.Released, Bytes: > 0 } && lastEv.Id == idA && registry.GetState().RecentEvictions.LastOrDefault() == lastEv,
            $"ModelEvicted reports the Unload's drop of {idA} (Released), and the state's recent evictions end with it ({lastEv})");

        // ---- Pin survives a residency budget squeeze (and only the pin: unpinned, the same squeeze drops it)
        await registry.LoadAsync(refA);
        var reloaded = Tel(idA);
        Check(reloaded is { Completed: 0, PrefillTokensPerSecond: null, DecodeTokensPerSecond: null, TimeToFirstTokenMs: null, TimeToFirstDeltaMs: null },
            $"telemetry resets after Unload / Load: completed 0 and no rates (it was {t2?.Completed} with rates before the Unload) ({Show(reloaded)})");
        await registry.PinAsync(refA);
        // ---- Loading: B's load waits for the decode gate (held by a request on A), then loads; the state says Loading with its stage throughout, never an empty slot
        var holdGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gateHeld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holder = chat.ChatStreamAsync(Ask(modelA, 16), async _ => { gateHeld.TrySetResult(); await holdGate.Task; });
        await gateHeld.Task.WaitAsync(TimeSpan.FromSeconds(120));
        var loadB = registry.LoadAsync(refB);
        AiHiveAssignment? AsgB() => registry.GetState().Assigned.FirstOrDefault(a => a.Id == idB);
        bool sawWaiting = await WaitUntilAsync(() => AsgB() is { State: AiHiveAssignmentState.Loading, Progress.Stage: "waiting" }, TimeSpan.FromSeconds(30));
        var waitingJson = await RouteGetAsync(router, "/ai/hive/state");
        var wj = waitingJson.Json is { } wjs ? wjs.GetProperty("assigned").EnumerateArray().FirstOrDefault(e => e.GetProperty("id").GetString() == idB) : default;
        Check(sawWaiting && !loadB.IsCompleted && !Resident(idB) && wj.ValueKind == JsonValueKind.Object && wj.GetProperty("state").GetString() == "Loading"
            && wj.GetProperty("progress").GetProperty("stage").GetString() == "waiting" && !wj.GetProperty("resident").GetBoolean(),
            $"a load waiting for the decode gate is Loading (stage waiting) in the state and in GET /ai/hive/state, not an empty slot ({AsgB()})");
        // A request reaching this peer while B loads: the Hive placement names the peer as soon as the Load is SENT, so it must wait for the load and be
        // served, not answer 409 model_not_assigned (Hive M2 gate finding, Seven 2026-11-30).
        var duringLoad = chat.ChatAsync(Ask(modelB, 8));
        await Task.Delay(200);
        bool waitedNotRefused = !duringLoad.IsCompleted;
        bool sawLoadingStage = false;
        holdGate.SetResult();
        var watcher = Task.Run(async () =>
        {
            while (!loadB.IsCompleted)
            {
                if (AsgB() is { State: AiHiveAssignmentState.Loading, Progress.Stage: "loading" }) sawLoadingStage = true;
                await Task.Delay(2);
            }
        });
        await holder;
        await loadB;
        await watcher;
        AiChatResult? servedDuringLoad = null;
        Exception? duringLoadError = null;
        try { servedDuringLoad = await duringLoad.WaitAsync(TimeSpan.FromSeconds(120)); } catch (Exception ex) { duringLoadError = ex; }
        Check(waitedNotRefused && duringLoadError == null && servedDuringLoad is { GeneratedTokens: > 0 },
            $"a chat for B sent while B was Loading waits for the load and is served, not refused 409 (waited: {waitedNotRefused}, "
            + $"{(duringLoadError == null ? $"\"{servedDuringLoad?.Text}\"" : duringLoadError.GetType().Name + ": " + duringLoadError.Message)})");
        var doneB = AsgB();
        Check(sawLoadingStage, "while B's weights load, the state says Loading with stage loading");
        Check(doneB is { State: AiHiveAssignmentState.Resident, Resident: true, Progress: null, Error: null }, $"once loaded, B is Resident with no progress or error ({doneB})");
        var st = registry.GetState();
        long bytesA = st.Resident.FirstOrDefault(r => r.Id == idA)?.Bytes ?? 0, bytesB = st.Resident.FirstOrDefault(r => r.Id == idB)?.Bytes ?? 0;
        Check(Resident(idA) && Resident(idB) && st.Assigned.Any(a => a.Id == idA && a.Pinned) && st.Assigned.Any(a => a.Id == idB && !a.Pinned),
            $"A pinned and B loaded are both resident ({bytesA >> 20} MB + {bytesB >> 20} MB)");
        long? oldBudget = residency.BudgetBytes;
        long oldReserve = residency.ReserveBytes;
        try
        {
            // A budget that dropping B alone cannot meet: the trim drops every idle model it can, and a pinned one is not idle.
            // ModelResidency measures against HELD bytes (allocated minus the idle pool memory it can reclaim) and keeps
            // ReserveBytes free, so the budget is built the same way; built from AllocatedDeviceBytes, the idle pools left
            // by the earlier loads made it roomy and nothing was trimmed (2026-11-29, first run).
            // An explicit reserve: ILGPU reports free = max(0, budget - allocated), so an over-budget device reads 0 free,
            // and TrimAsync's "free < ReserveBytes" never fires with the default reserve of 0 (measured 2026-11-29: budget
            // 343 MB, allocated 2874 MB, an idle 2187 MB model, nothing dropped; reported to ML). The test is about pinning.
            residency.ReserveBytes = 1 << 20;
            long Held() => acc.AllocatedDeviceBytes - acc.ReclaimableDeviceBytes();

            // CanFit under a squeeze that needs a drop: A pinned, B idle. The candidate (A + the fixture adapter, never loaded here: the provider's estimate E)
            // gets a budget with less room than E + reserve beside what is held, and more once idle B is dropped; pinned A never counts as droppable.
            // The idle pools go back first: a budget under what is allocated reads 0 free in ILGPU (max(0, budget - allocated)), and the room below would be wrong.
            await acc.SynchronizeAsync();
            acc.ReclaimDeviceMemory(acc.ReclaimableDeviceBytes());
            var squeezeRef = new ModelRef(modelA, new[] { new AdapterRef(fixture, 1f) });
            long estimate = await registry.Provider.EstimateDeviceBytesAsync(idA, 8192);
            long idleB = registry.GetState().Resident.FirstOrDefault(r => r.Id == idB)?.Bytes ?? 0;
            long room = estimate + residency.ReserveBytes - Math.Min(idleB, estimate) / 2;   // < E + reserve, and room + idleB >= E + reserve
            long reclaimable = acc.ReclaimableDeviceBytes();
            residency.BudgetBytes = Held() + room;
            var squeezed = await registry.CanFitAsync(squeezeRef);
            var squeezedState = registry.GetState();
            Console.WriteLine($"  CanFit squeeze: estimate {estimate >> 20} MB, idle B {idleB >> 20} MB, room {room >> 20} MB, reclaimable {reclaimable >> 20} MB: {squeezed}");
            Check(estimate > 0 && idleB > 0 && reclaimable < room && squeezed is { Fits: true, FitsWithoutDropping: false, BytesSource: AiHiveFitBytesSource.Estimate, Resident: false }
                && squeezed.Bytes == estimate && squeezed.DroppableBytes == idleB && squeezedState.DroppableBytes == idleB,
                $"CanFit under a squeeze: a model that needs idle B dropped Fits and not FitsWithoutDropping, and only idle B is droppable (pinned A is not) ({squeezed}; state droppable {squeezedState.DroppableBytes})");
            residency.BudgetBytes = Held() + estimate + residency.ReserveBytes + (1 << 20);
            var roomy = await registry.CanFitAsync(squeezeRef);
            Check(roomy is { Fits: true, FitsWithoutDropping: true }, $"red-check: with room for it beside what is held, the same candidate fits without dropping ({roomy})");
            Check(Resident(idA) && Resident(idB), "CanFit dropped nothing (A and B still resident)");

            residency.BudgetBytes = Math.Max(1, Held() - bytesB - bytesA / 2 + residency.ReserveBytes);
            void Diag(string when) => Console.WriteLine($"[hive-test] {when}: budget {residency.BudgetBytes >> 20} MB, allocated {acc.AllocatedDeviceBytes >> 20} MB, " +
                $"reclaimable {acc.ReclaimableDeviceBytes() >> 20} MB, reserve {residency.ReserveBytes >> 20} MB, resident [" +
                string.Join(", ", residency.Resident.Select(r => $"{r.Key} {r.Bytes >> 20} MB leases {r.Leases}")) + "]");
            Diag("before trim 1");
            int mark1 = EvictionCount();
            int dropped1 = await residency.TrimAsync();
            Diag($"after trim 1 (dropped {dropped1})");
            Check(Resident(idA) && !Resident(idB), $"a pinned model survives a budget squeeze that drops the unpinned one (A {Resident(idA)}, B {Resident(idB)})");
            var ev1 = EvictionsSince(mark1);
            Check(ev1.Length == 1 && ev1[0] is { Reason: ModelEvictionReason.Trimmed } && ev1[0].Id == idB && ev1[0].Bytes == bytesB,
                $"ModelEvicted reports exactly B's drop with its bytes and reason Trimmed, not pinned A ({ShowEv(ev1)}; B held {bytesB >> 20} MB)");
            var evState = registry.GetState();
            var evJson = await RouteGetAsync(router, "/ai/hive/state");
            var lastJson = evJson.Json is { } ej ? ej.GetProperty("recentEvictions").EnumerateArray().LastOrDefault() : default;
            Check(evState.RecentEvictions.LastOrDefault() == ev1.FirstOrDefault() && evState.Assigned.Any(a => a.Id == idB && a.State == AiHiveAssignmentState.Evicted)
                && evState.Assigned.Any(a => a.Id == idA && a.State == AiHiveAssignmentState.Resident)
                && lastJson.ValueKind == JsonValueKind.Object && lastJson.GetProperty("id").GetString() == idB && lastJson.GetProperty("reason").GetString() == "Trimmed",
                $"the state's recent evictions (C# and GET /ai/hive/state) end with B's drop; B reports Evicted, A Resident ({evJson.Body.Length} bytes of JSON)");
            Check(await registry.UnpinAsync(refA), "Unpin drops the pin");
            residency.BudgetBytes = Math.Max(1, Held() - bytesA / 2 + residency.ReserveBytes);
            int mark2 = EvictionCount();
            await residency.TrimAsync();
            Check(!Resident(idA), "red-check: unpinned, the same squeeze drops A");
            var ev2 = EvictionsSince(mark2);
            Check(ev2.Length == 1 && ev2[0] is { Reason: ModelEvictionReason.Trimmed } && ev2[0].Id == idA, $"ModelEvicted reports A's drop once unpinned ({ShowEv(ev2)})");
        }
        finally { residency.BudgetBytes = oldBudget; residency.ReserveBytes = oldReserve; }
        st = registry.GetState();
        Check(st.Assigned.Count == 2 && st.Assigned.All(a => !a.Resident && a.State == AiHiveAssignmentState.Evicted),
            "squeezed-out models stay assigned and report not resident, state Evicted");

        // ---- Load with mayEvict (SpawnDev.ILGPU.ML 5.8.47's planned AcquireAsync): only the named assignments are dropped, or a 409 model_room with nothing changed
        failures += await MayEvictChecksAsync(registry, residency, acc, router, chat, modelA, modelB, idA, idB, fixture, EvictionCount, EvictionsSince, ShowEv);

        // ---- SetBudget (SpawnDev.Hive finding F): POST /ai/hive/budget trims idle models to the new budget at once, and a strict load past it is refused
        failures += await BudgetChecksAsync(registry, residency, acc, router, modelA, modelB, idA, idB, EvictionCount, EvictionsSince, ShowEv);

        // ---- Drain: new requests refused (503), the running and the queued request finish, then Drained; Resume serves again
        await registry.UnloadAsync(refB);
        await registry.LoadAsync(refA);
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = chat.ChatStreamAsync(Ask(modelA, 16), async _ => { started.TrySetResult(); await hold.Task; });   // holds the decode gate
        await started.Task.WaitAsync(TimeSpan.FromSeconds(120));
        var queued = chat.ChatAsync(Ask(modelA, 16));
        bool sawQueued = await WaitUntilAsync(() => registry.GetState().QueueDepth == 1, TimeSpan.FromSeconds(30));
        var drain = registry.DrainAsync();
        ModelDrainingException? refusedNew = null;
        try { await chat.ChatAsync(Ask(modelA)); } catch (ModelDrainingException ex) { refusedNew = ex; }
        var tr503 = await RouteAsync(router, "/api/chat", new { model = modelA, messages });
        var mid = registry.GetState();
        Check(sawQueued && mid.Draining && !mid.Drained && !drain.IsCompleted && mid.Active == 2,
            $"while a request runs and one is queued, the registry drains and is not drained yet (queue {mid.QueueDepth}, active {mid.Active})");
        int? modelQueue = mid.Resident.FirstOrDefault(r => r.Id == idA)?.QueueDepth;
        Check(modelQueue == 1, $"red-check of the idle queue depth: with one request queued on the decode gate the model's queue depth is 1 ({modelQueue})");
        Check(refusedNew != null, "a new request while draining gets ModelDrainingException");
        Check(tr503.Status == 503 && tr503.Headers.TryGetValue("Retry-After", out var retry) && retry == registry.DrainRetryAfterSeconds.ToString()
            && tr503.Json is { } dj && dj.GetProperty("error").GetString() == "draining",
            $"the router answers 503 draining with Retry-After (status {tr503.Status}, {tr503.Body})");
        hold.SetResult();
        bool drained = await Task.WhenAny(drain, Task.Delay(TimeSpan.FromSeconds(120))) == drain;
        var r1 = await first;
        var r2 = await queued;
        Check(drained && r1.GeneratedTokens > 0 && r2.GeneratedTokens > 0 && registry.GetState().Drained,
            $"the running and the queued request finish, then the state reports Drained ({r1.GeneratedTokens} / {r2.GeneratedTokens} tokens)");
        registry.Resume();
        var resumed = await chat.ChatAsync(Ask(modelA));
        Check(resumed.GeneratedTokens > 0 && !registry.GetState().Draining, "Resume takes requests again");

        // ---- The request's adapter field, Managed: it selects the assigned variant (model + adapter + strength = one key); an unassigned one is a 409
        // The adapter is lora-test's fixture (PEFT, trained on smollm2:360m), which lora-ab already runs over smollm2:360m-instruct-q8_0 (modelA's default).
        string label = Path.GetFileName(Path.TrimEndingDirectorySeparator(fixture));
        string? lastLabel = null;
        int passes = 0;
        chat.PassObserver = p => { lastLabel = p.AdapterLabel; passes++; };
        var refAd = new ModelRef(modelA, new[] { new AdapterRef(fixture, 1f) });
        string idAd = await registry.LoadAsync(refAd);
        Check(Resident(idA) && Resident(idAd) && idAd != idA, $"base A and A + the fixture adapter are both assigned and resident ({idA}; {idAd})");
        int baseDone = Tel(idA)?.Completed ?? -1;
        var viaAdapter = await chat.ChatAsync(Ask(modelA, adapter: fixture));
        Check(passes == 1 && lastLabel == label && Tel(idAd)?.Completed == 1 && Tel(idA)?.Completed == baseDone,
            $"a request with adapter = the fixture directory is served by the adapter variant (pass label '{lastLabel}', variant completed {Tel(idAd)?.Completed}, base unchanged at {Tel(idA)?.Completed})");
        await chat.ChatAsync(Ask(modelA));
        Check(passes == 2 && lastLabel == null && Tel(idA)?.Completed == baseDone + 1,
            $"red-check: the same request without the adapter field is served by the base model as before (label '{lastLabel ?? "none"}', base completed {Tel(idA)?.Completed})");
        await chat.ChatAsync(Ask(modelA, adapter: fixture, strength: 1f));
        Check(passes == 3 && lastLabel == label, "an explicit strength 1 is the same assignment as no strength (the default)");
        Console.WriteLine($"  adapter: \"{viaAdapter.Text}\"");
        long genAd = registry.LoadGeneration;
        int residentAd = ChatModels();
        ModelNotAssignedException? wrongStrength = null;
        try { await chat.ChatAsync(Ask(modelA, adapter: fixture, strength: 0.5f)); } catch (ModelNotAssignedException ex) { wrongStrength = ex; }
        Check(wrongStrength is { Adapter.Strength: 0.5f } && wrongStrength.Assigned.Contains(idA) && wrongStrength.Assigned.Contains(idAd)
            && passes == 3 && registry.LoadGeneration == genAd && ChatModels() == residentAd,
            $"an unassigned strength of an assigned adapter gets ModelNotAssignedException with the assigned list, and nothing loads ({wrongStrength?.Message ?? "no exception"})");
        ModelNotAssignedException? wrongName = null;
        try { await chat.ChatAsync(Ask(modelA, adapter: "no-such-adapter")); } catch (ModelNotAssignedException ex) { wrongName = ex; }
        Check(wrongName != null && passes == 3, $"an adapter that is not assigned gets ModelNotAssignedException ({wrongName?.Message ?? "no exception"})");
        foreach (var (path, body, want) in new (string, object, float)[]
        {
            ("/v1/chat/completions", new { model = modelA, messages, adapter = new { path = fixture, strength = 0.5 } }, 0.5f),
            ("/api/chat", new { model = modelA, messages, adapter = "no-such-adapter" }, 1f),
            ("/api/generate", new { model = modelA, prompt = "Hi", adapter = new { name = "no-such-adapter", strength = 0.25 } }, 0.25f),
            ("/v1/messages", new { model = modelA, max_tokens = 16, messages, stream = true, adapter = new { path = fixture, strength = 0.5 } }, 0.5f),
        })
        {
            var tr = await RouteAsync(router, path, body);
            bool ok = tr.Status == 409 && tr.Json is { } j && j.GetProperty("error").GetString() == "model_not_assigned"
                && j.GetProperty("model").GetString() == modelA && j.GetProperty("assigned").GetArrayLength() == 2
                && j.GetProperty("adapter").GetProperty("strength").GetSingle() == want;
            Check(ok, $"{path} with an unassigned adapter answers 409 model_not_assigned with the adapter and the assigned list (status {tr.Status}, {tr.Body})");
        }
        foreach (var (path, body) in new (string, object)[]
        {
            ("/v1/chat/completions", new { model = modelA, messages, max_tokens = 8, temperature = 0, adapter = fixture }),
            ("/api/chat", new { model = modelA, messages, stream = false, options = new { num_predict = 8, temperature = 0 }, adapter = new { path = fixture } }),
            ("/v1/messages", new { model = modelA, max_tokens = 8, temperature = 0, messages, adapter = new { path = fixture, strength = 1 } }),
        })
        {
            lastLabel = "unset";
            var tr = await RouteAsync(router, path, body);
            Check(tr.Status == 200 && lastLabel == label, $"{path} with adapter = the assigned variant is served by it (status {tr.Status}, pass label '{lastLabel}')");
        }
        var bad = await RouteAsync(router, "/api/chat", new { model = modelA, messages, adapter = 5 });
        Check(bad.Status == 400 && bad.Json is { } bj && bj.GetProperty("error").GetString()!.Contains("'adapter'"), $"a malformed adapter field is a 400 (status {bad.Status}, {bad.Body})");
        Check(await registry.UnloadAsync(refAd) && !Resident(idAd), "Unload of the adapter variant drops it");

        // ---- The request's adapter field, OnDemand: an adapter the server does not run the model with is refused (400), never swapped in per request
        await registry.SetModeAsync(ResidencyMode.OnDemand);
        long genOd = registry.LoadGeneration;
        int passesOd = passes;
        AdapterMismatchException? mismatch = null;
        try { await chat.ChatAsync(Ask(modelA, adapter: fixture)); } catch (AdapterMismatchException ex) { mismatch = ex; }
        Check(mismatch is { LoadedLabel: null } && !Resident(idA) && registry.LoadGeneration == genOd && passes == passesOd,
            $"OnDemand: an adapter on a model the server runs without one gets AdapterMismatchException, and nothing loads ({mismatch?.Message ?? "no exception"})");
        foreach (var (path, body) in new (string, object)[]
        {
            ("/v1/chat/completions", new { model = modelA, messages, stream = true, adapter = fixture }),
            ("/api/chat", new { model = modelA, messages, adapter = new { path = fixture } }),          // Ollama streams by default: refused before the stream starts
            ("/v1/messages", new { model = modelA, max_tokens = 16, messages, adapter = fixture }),
        })
        {
            var tr = await RouteAsync(router, path, body);
            string? msg = tr.Json is { } j ? (j.TryGetProperty("error", out var e) ? (e.ValueKind == JsonValueKind.String ? e.GetString() : e.GetProperty("message").GetString()) : null) : null;
            Check(tr.Status == 400 && msg != null && msg.Contains("does not swap adapters per request"), $"OnDemand: {path} with a mismatched adapter answers 400 (status {tr.Status}, {tr.Body})");
        }
        Check(!Resident(idA) && registry.LoadGeneration == genOd, "OnDemand: the refused routes loaded nothing");
        await registry.SetAdapterAsync(modelA, fixture);
        await chat.ChatAsync(Ask(modelA, adapter: fixture));
        Check(lastLabel == label && Resident(idA), $"red-check: once the server runs the model with that adapter, the same request is served by it (label '{lastLabel}')");
        await chat.ChatAsync(Ask(modelA, adapter: label));
        Check(lastLabel == label, "OnDemand: the adapter can be named by its label (the directory's name)");
        AdapterMismatchException? mismatchStrength = null;
        try { await chat.ChatAsync(Ask(modelA, adapter: fixture, strength: 0.5f)); } catch (AdapterMismatchException ex) { mismatchStrength = ex; }
        Check(mismatchStrength is { LoadedLabel: not null, LoadedStrength: 1f }, $"OnDemand: the right adapter at another strength is refused ({mismatchStrength?.Message ?? "no exception"})");
        lastLabel = "unset";
        await chat.ChatAsync(Ask(modelA));
        Check(lastLabel == label, "OnDemand: a request without the adapter field is served as before (by the server's adapter)");
        await registry.SetAdapterAsync(modelA, (string?)null);
        chat.PassObserver = null;

        Console.WriteLine($"RESULTS: Failed: {failures}");
        return failures;
    }

    /// <summary>
    /// POST /ai/hive/load with <c>mayEvict</c> and GET /ai/hive/canfit with <c>mayEvict</c>, on real loads under residency budget squeezes. A and B resident and idle, B the
    /// least recently used (a request on A after their loads), C = A + the fixture adapter (loaded once and unloaded, so the plan uses its measured size); each case starts from that state:
    /// (a) a budget that dropping A or B makes room in: the load of C with mayEvict [A] drops exactly A (MakeRoom for C) and B stays, though B is the residency's own first
    /// choice; the canfit plan says so first (drops [A]; strict: needs [B]); (b) free 0 with a reserve that A's bytes cannot cover: mayEvict [A] is refused 409 model_room
    /// with needs [B] and the canfit plan's shortBytes, and nothing changed (A and B resident, no eviction, C not assigned, LoadGeneration the same); (c) mayEvict [] is
    /// refused the same way under that budget and loads C, dropping nothing, once C fits as is; (d) the load without mayEvict under (a)'s budget drops B (the least recently
    /// used), as before: the red pair of (a). Leaves A and B assigned (B Evicted), C unassigned, the budget and reserve restored. Returns the failures.
    /// </summary>
    private static async Task<int> MayEvictChecksAsync(ModelRegistry registry, ModelResidency residency, Accelerator acc, AiApiRouter router, AiChatEngine chat,
        string modelA, string modelB, string idA, string idB, string fixture, Func<int> evictionCount, Func<int, AiHiveEviction[]> evictionsSince,
        Func<IEnumerable<AiHiveEviction>, string> showEv)
    {
        int failures = 0;
        void Check(bool ok, string what) { Console.WriteLine($"TEST: {what}|{(ok ? "PASS" : "FAIL")}"); if (!ok) failures++; }
        var refA = new ModelRef(modelA);
        var refB = new ModelRef(modelB);
        var refC = new ModelRef(modelA, new[] { new AdapterRef(fixture, 1f) });
        bool Resident(string id) => registry.GetState().Resident.Any(r => r.Id == id);
        long BytesOf(string id) => registry.GetState().Resident.FirstOrDefault(r => r.Id == id)?.Bytes ?? 0;
        string Show() => "[" + string.Join(", ", registry.GetState().Resident.Select(r => $"{r.Id} {r.Bytes >> 20} MB")) + "]";
        var hi = new AiChatRequest
        {
            Model = modelA,
            Messages = new[] { new AiChatMessage("user", "Hi") },
            Options = new AiGenerationOptions { Strategy = "greedy", Temperature = 0, MaxOutputTokens = 4 },
        };
        object LoadC(string[]? mayEvict) => mayEvict == null
            ? new { model = modelA, adapters = new[] { new { path = fixture } } }
            : new { model = modelA, adapters = new[] { new { path = fixture } }, mayEvict };
        string CanFitC(string mayEvict) => "/ai/hive/canfit?model=" + Uri.EscapeDataString(modelA) + "&adapter=" + Uri.EscapeDataString(fixture) + "&mayEvict=" + Uri.EscapeDataString(mayEvict);
        static string[] Ids(JsonElement j, string name) => j.GetProperty(name).EnumerateArray().Select(e => e.GetProperty("id").GetString() ?? "").ToArray();
        // A budget with exactly `room` free beside what is allocated, the idle pools given back first (ILGPU's free = budget - allocated).
        async Task SqueezeAsync(long room)
        {
            await acc.SynchronizeAsync();
            acc.ReclaimDeviceMemory(acc.ReclaimableDeviceBytes());
            residency.BudgetBytes = acc.AllocatedDeviceBytes + room;
        }

        // Each case starts from the same state, whatever the one before did (so each red-checks on its own): no budget, C off, A and B resident and idle, B the
        // least recently used (a request on A last).
        async Task ResetAsync()
        {
            residency.BudgetBytes = null;
            await registry.UnloadAsync(refC);
            await registry.LoadAsync(refA);
            await registry.LoadAsync(refB);
            await chat.ChatAsync(hi);
        }

        long? oldBudget = residency.BudgetBytes;
        long oldReserve = residency.ReserveBytes;
        try
        {
            // ---- setup: A and B resident; C loaded once (its measured size is what a load of it makes room for) and taken off again
            await registry.LoadAsync(refA);
            await registry.LoadAsync(refB);
            string idC = await registry.LoadAsync(refC);
            await registry.UnloadAsync(refC);
            long bytesA = BytesOf(idA), bytesB = BytesOf(idB), knownC = residency.KnownSizes.GetValueOrDefault("chat:" + idC);
            Check(Resident(idA) && Resident(idB) && !Resident(idC) && bytesA > 0 && bytesB > 0 && knownC > bytesA && bytesB > knownC,
                $"mayEvict setup: A {bytesA >> 20} MB and B {bytesB >> 20} MB resident, C = A + adapter measured at {knownC >> 20} MB and not resident {Show()}");

            // ---- (a) dropping A or B makes room: mayEvict [A] drops A, never B (the residency's own least-recently-used choice)
            await ResetAsync();
            residency.ReserveBytes = 1 << 20;
            long need = knownC + residency.ReserveBytes;
            await SqueezeAsync(need - bytesA / 2);
            var planA = await RouteGetAsync(router, CanFitC(idA));
            var planStrict = await RouteGetAsync(router, CanFitC(""));
            Check(planA.Status == 200 && planA.Json is { } pa && pa.GetProperty("fits").GetBoolean() && Ids(pa, "drops").SequenceEqual(new[] { idA }) && Ids(pa, "needs").Length == 0
                && pa.GetProperty("shortBytes").GetInt64() == 0 && pa.GetProperty("bytesSource").GetString() == "Measured" && pa.GetProperty("bytes").GetInt64() == knownC,
                $"(a) GET /ai/hive/canfit with mayEvict=A: fits by dropping A ({planA.Status}: {planA.Body})");
            Check(planStrict.Status == 200 && planStrict.Json is { } ps && !ps.GetProperty("fits").GetBoolean() && Ids(ps, "drops").Length == 0
                && Ids(ps, "needs").SequenceEqual(new[] { idB }) && ps.GetProperty("shortBytes").GetInt64() > 0,
                $"(a) red-check: canfit with mayEvict= (none) does not fit and would need B, the least recently used ({planStrict.Status}: {planStrict.Body})");
            int mark = evictionCount();
            var ra = await RouteAsync(router, "/ai/hive/load", LoadC(new[] { idA }));
            var evA = evictionsSince(mark);
            Check(ra.Status == 200 && ra.Json is { } raj && raj.GetProperty("loaded").GetString() == idC && Resident(idC) && !Resident(idA) && Resident(idB)
                && evA.Length == 1 && evA[0] is { Reason: ModelEvictionReason.MakeRoom } && evA[0].Id == idA && evA[0].For == idC,
                $"(a) POST /ai/hive/load mayEvict [A] drops exactly A for C and B stays, though B is least recently used (status {ra.Status}; dropped {showEv(evA)}; resident {Show()})");
            // A hive that gives a model's place to another sends one Load, without an Unload before it: a late request for the old model must not bring it back
            ModelNotAssignedException? late = null;
            try { await chat.ChatAsync(hi); } catch (ModelNotAssignedException ex) { late = ex; }
            Check(late != null && !Resident(idA) && Resident(idC) && evictionsSince(mark).Length == 1,
                $"(a) a late request for A is refused as not assigned and loads nothing ({late?.Message ?? "it was answered"}; resident {Show()})");

            // ---- (b) free 0 and a reserve A's bytes cannot cover: mayEvict [A] cannot make room; 409 with needs [B], nothing changed
            await ResetAsync();
            residency.ReserveBytes = 64 << 20;
            need = knownC + residency.ReserveBytes;
            await SqueezeAsync(0);
            Check(bytesA < need && bytesB >= need, $"(b) setup: A's {bytesA >> 20} MB cannot cover C's {need >> 20} MB with the reserve, B's {bytesB >> 20} MB can");
            var planB = await RouteGetAsync(router, CanFitC(idA));
            long planShort = planB.Json is { } pbj && planB.Status == 200 ? pbj.GetProperty("shortBytes").GetInt64() : -1;
            Check(planB.Status == 200 && planB.Json is { } pb && !pb.GetProperty("fits").GetBoolean() && Ids(pb, "drops").SequenceEqual(new[] { idA })
                && Ids(pb, "needs").SequenceEqual(new[] { idB }) && planShort > 0,
                $"(b) canfit with mayEvict=A: does not fit even with A dropped, needs B ({planB.Status}: {planB.Body})");
            mark = evictionCount();
            long gen = registry.LoadGeneration;
            var before = registry.GetState();
            var rb = await RouteAsync(router, "/ai/hive/load", LoadC(new[] { idA }));
            var after = registry.GetState();
            bool unchanged = evictionsSince(mark).Length == 0 && registry.LoadGeneration == gen && Resident(idA) && Resident(idB) && !Resident(idC)
                && after.Assigned.Select(a => a.Id).OrderBy(x => x).SequenceEqual(before.Assigned.Select(a => a.Id).OrderBy(x => x))
                && after.Assigned.All(a => a.State != AiHiveAssignmentState.Loading) && after.Assigned.All(a => a.Id != idC);
            Check(rb.Status == 409 && rb.Json is { } rbj && rbj.GetProperty("error").GetString() == "model_room" && rbj.GetProperty("model").GetString() == modelA
                && rbj.GetProperty("id").GetString() == idC && Ids(rbj, "needs").SequenceEqual(new[] { idB }) && rbj.GetProperty("needs")[0].GetProperty("bytes").GetInt64() == bytesB
                && rbj.GetProperty("shortBytes").GetInt64() == planShort && rbj.GetProperty("dropped").GetArrayLength() == 0,
                $"(b) POST /ai/hive/load mayEvict [A] that would need B: 409 model_room with needs [B] and the plan's shortBytes (status {rb.Status}, {rb.Body})");
            Check(unchanged, $"(b) and nothing changed: A and B resident, nothing dropped or loaded, C not assigned, nothing Loading (resident {Show()}; assigned {string.Join(", ", after.Assigned.Select(a => a.Id + " " + a.State))})");

            // ---- (c) mayEvict []: drop nothing. Refused under (b)'s budget (needs B, the least recently used, covers it); loads once C fits as is
            await ResetAsync();
            await SqueezeAsync(0);
            mark = evictionCount();
            var rc = await RouteAsync(router, "/ai/hive/load", LoadC(Array.Empty<string>()));
            Check(rc.Status == 409 && rc.Json is { } rcj && rcj.GetProperty("error").GetString() == "model_room" && Ids(rcj, "needs").SequenceEqual(new[] { idB })
                && evictionsSince(mark).Length == 0 && Resident(idA) && Resident(idB) && !Resident(idC) && registry.GetState().Assigned.All(a => a.Id != idC),
                $"(c) mayEvict [] that does not fit as is: 409 model_room, nothing dropped (status {rc.Status}, {rc.Body})");
            await SqueezeAsync(need + (1 << 20));
            var rc2 = await RouteAsync(router, "/ai/hive/load", LoadC(Array.Empty<string>()));
            Check(rc2.Status == 200 && Resident(idA) && Resident(idB) && Resident(idC) && evictionsSince(mark).Length == 0,
                $"(c) mayEvict [] that fits as is: loads C and drops nothing (status {rc2.Status}; resident {Show()})");

            // ---- (d) no mayEvict under (a)'s budget: the residency's own choice, the least recently used B (the red pair of (a), as before this change)
            await ResetAsync();
            residency.ReserveBytes = 1 << 20;
            need = knownC + residency.ReserveBytes;
            await SqueezeAsync(need - bytesA / 2);
            mark = evictionCount();
            var rd = await RouteAsync(router, "/ai/hive/load", LoadC(null));
            var evD = evictionsSince(mark);
            Check(rd.Status == 200 && Resident(idC) && Resident(idA) && !Resident(idB) && evD.Length == 1 && evD[0].Id == idB && evD[0].Reason == ModelEvictionReason.MakeRoom,
                $"(d) the same load without mayEvict drops B, the least recently used, as before (status {rd.Status}; dropped {showEv(evD)}; resident {Show()})");
        }
        finally
        {
            residency.BudgetBytes = oldBudget;
            residency.ReserveBytes = oldReserve;
        }
        await registry.UnloadAsync(refC);
        return failures;
    }

    /// <summary>
    /// SetBudget on real loads (SpawnDev.Hive finding F; ModelRegistry.SetBudgetAsync through POST /ai/hive/budget): A and B resident and idle, A the least recently used.
    /// A budget that holds only part of them trims at once: exactly A is dropped (reason Trimmed, A reports Evicted), B stays, the residency's budget and the state's
    /// budgetBytes are the new budget. A strict load of A (mayEvict []) past it is refused 409 model_room and nothing changes; a budget with room for A again lets it load.
    /// The red-check is a mutation: SetBudgetAsync without its trim leaves A resident (run by hand, see the commit). Leaves A and B assigned, no budget. Returns the failures.
    /// </summary>
    private static async Task<int> BudgetChecksAsync(ModelRegistry registry, ModelResidency residency, Accelerator acc, AiApiRouter router, string modelA, string modelB,
        string idA, string idB, Func<int> evictionCount, Func<int, AiHiveEviction[]> evictionsSince, Func<IEnumerable<AiHiveEviction>, string> showEv)
    {
        int failures = 0;
        void Check(bool ok, string what) { Console.WriteLine($"TEST: {what}|{(ok ? "PASS" : "FAIL")}"); if (!ok) failures++; }
        var refA = new ModelRef(modelA);
        var refB = new ModelRef(modelB);
        bool Resident(string id) => registry.GetState().Resident.Any(r => r.Id == id);
        long BytesOf(string id) => registry.GetState().Resident.FirstOrDefault(r => r.Id == id)?.Bytes ?? 0;
        string Show() => "[" + string.Join(", ", registry.GetState().Resident.Select(r => $"{r.Id} {r.Bytes >> 20} MB")) + "]";
        long oldReserve = residency.ReserveBytes;
        try
        {
            residency.BudgetBytes = null;
            await registry.LoadAsync(refA);
            await registry.LoadAsync(refB);   // B used last: A is the least recently used
            long bytesA = BytesOf(idA), bytesB = BytesOf(idB);
            Check(Resident(idA) && Resident(idB) && bytesA > 0 && bytesB > 0, $"budget setup: A {bytesA >> 20} MB and B {bytesB >> 20} MB resident {Show()}");
            residency.ReserveBytes = 1 << 20;
            await acc.SynchronizeAsync();
            acc.ReclaimDeviceMemory(acc.ReclaimableDeviceBytes());
            // Dropping A (the least recently used) is enough, dropping nothing is not: what is held minus half of A, plus the reserve.
            long budget = acc.AllocatedDeviceBytes - bytesA / 2 + residency.ReserveBytes;
            int mark = evictionCount();
            var r = await RouteAsync(router, "/ai/hive/budget", new { bytes = budget });
            var ev = evictionsSince(mark);
            var st = registry.GetState();
            Check(r.Status == 200 && r.Json is { } j && j.GetProperty("state").GetProperty("budgetBytes").GetInt64() == budget && residency.BudgetBytes == budget && st.BudgetBytes == budget,
                $"POST /ai/hive/budget applies the budget: the residency's and the state's budgetBytes are {budget >> 20} MB (status {r.Status})");
            Check(!Resident(idA) && Resident(idB) && ev.Length == 1 && ev[0] is { Reason: ModelEvictionReason.Trimmed } && ev[0].Id == idA
                && st.Assigned.Any(a => a.Id == idA && a.State == AiHiveAssignmentState.Evicted),
                $"the budget trims at once: exactly A, the least recently used idle model, is dropped (Trimmed, A Evicted), B stays (dropped {showEv(ev)}; resident {Show()})");
            mark = evictionCount();
            var strict = await RouteAsync(router, "/ai/hive/load", new { model = modelA, mayEvict = Array.Empty<string>() });
            Check(strict.Status == 409 && strict.Json is { } sj && sj.GetProperty("error").GetString() == "model_room" && !Resident(idA) && Resident(idB) && evictionsSince(mark).Length == 0,
                $"a strict load of A (mayEvict []) past the budget is refused 409 model_room, nothing dropped (status {strict.Status}, {strict.Body})");
            await acc.SynchronizeAsync();
            acc.ReclaimDeviceMemory(acc.ReclaimableDeviceBytes());
            var roomy = await RouteAsync(router, "/ai/hive/budget", new { bytes = acc.AllocatedDeviceBytes + bytesA + residency.ReserveBytes + (64 << 20) });
            var again = await RouteAsync(router, "/ai/hive/load", new { model = modelA, mayEvict = Array.Empty<string>() });
            Check(roomy.Status == 200 && again.Status == 200 && Resident(idA) && Resident(idB),
                $"red pair: with a budget that has room for A beside B, the same strict load loads it (status {roomy.Status}/{again.Status}; resident {Show()})");
            var clear = await RouteAsync(router, "/ai/hive/budget", new { bytes = (long?)null });
            Check(clear.Status == 200 && residency.BudgetBytes == null && clear.Json is { } cj && cj.GetProperty("state").GetProperty("budgetBytes").ValueKind == JsonValueKind.Null,
                $"POST /ai/hive/budget {{ bytes: null }} clears the budget (status {clear.Status})");
        }
        finally { residency.BudgetBytes = null; residency.ReserveBytes = oldReserve; }
        return failures;
    }

    /// <summary>
    /// The model-free SetBudget and assignment-id checks (CPU, nothing loads): POST /ai/hive/budget sets the residency's budget (the state says so), refuses a body
    /// without a positive integer <c>bytes</c> (400), and null clears it; a budget set through the route bounds the planned load (canfit with <c>mayEvict=</c>: half the
    /// estimate does not fit, twice it does, the red pair), and a strict load past it is a 409 model_room with nothing assigned. The assignment id of a model and of an
    /// adapter variant (a directory whose path has a '+' and an '@') round-trips through <see cref="ModelRegistry.ModelRefForAssignmentIdAsync"/>, and an id that is not
    /// one is a FormatException. Leaves no budget and OnDemand mode. Returns the failures.
    /// </summary>
    private static async Task<int> BudgetUnitChecksAsync(ModelRegistry registry, ModelResidency residency, Accelerator acc, AiApiRouter router, string model)
    {
        int failures = 0;
        void Check(bool ok, string what) { Console.WriteLine($"TEST: {what}|{(ok ? "PASS" : "FAIL")}"); if (!ok) failures++; }
        string id = await registry.Provider.ResolveAsync(model) ?? throw new FileNotFoundException(model);
        long estimate = await registry.Provider.EstimateDeviceBytesAsync(id, 8192);
        long Held() => acc.AllocatedDeviceBytes - acc.ReclaimableDeviceBytes();
        long? oldBudget = residency.BudgetBytes;
        long oldReserve = residency.ReserveBytes;
        try
        {
            const long five = 5_000_000_000;
            var set = await RouteAsync(router, "/ai/hive/budget", new { bytes = five });
            Check(set.Status == 200 && residency.BudgetBytes == five && registry.GetState().BudgetBytes == five
                && set.Json is { } j && j.GetProperty("state").GetProperty("budgetBytes").GetInt64() == five,
                $"POST /ai/hive/budget {{ bytes: {five} }} sets the residency's budget and the state reports it (status {set.Status})");
            var bad = new List<int>();
            foreach (var body in new object[] { new { }, new { bytes = 0 }, new { bytes = -5 }, new { bytes = "lots" }, new { bytes = 1.5 } })
                bad.Add((await RouteAsync(router, "/ai/hive/budget", body)).Status);
            Check(bad.All(s => s == 400) && residency.BudgetBytes == five,
                $"a budget body without a positive integer 'bytes' (absent, 0, negative, a string, a fraction) is a 400 and changes nothing ({string.Join(", ", bad)})");

            await registry.SetModeAsync(ResidencyMode.Managed);
            string strict = "/ai/hive/canfit?model=" + Uri.EscapeDataString(model) + "&mayEvict=";
            await RouteAsync(router, "/ai/hive/budget", new { bytes = Held() + residency.ReserveBytes + estimate / 2 });
            var tight = await RouteGetAsync(router, strict);
            var refused = await RouteAsync(router, "/ai/hive/load", new { model, mayEvict = Array.Empty<string>() });
            Check(tight.Status == 200 && tight.Json is { } tj && !tj.GetProperty("fits").GetBoolean()
                && refused.Status == 409 && refused.Json is { } rj && rj.GetProperty("error").GetString() == "model_room" && registry.GetState().Assigned.Count == 0,
                $"a budget of half the estimate set through the route: the strict plan does not fit and the strict load is refused 409 model_room, nothing assigned ({tight.Body}; {refused.Status})");
            await RouteAsync(router, "/ai/hive/budget", new { bytes = Held() + residency.ReserveBytes + 2 * estimate });
            var roomy = await RouteGetAsync(router, strict);
            Check(roomy.Status == 200 && roomy.Json is { } oj && oj.GetProperty("fits").GetBoolean(), $"red pair: a budget of twice the estimate set through the route fits ({roomy.Body})");
            var clear = await RouteAsync(router, "/ai/hive/budget", new { bytes = (long?)null });
            Check(clear.Status == 200 && residency.BudgetBytes == null && registry.GetState().BudgetBytes == null, $"{{ bytes: null }} clears the budget (status {clear.Status})");

            // Assignment ids: the hive skill key (SpawnDevAiHiveHost) maps back to the ModelRef a Load directive loads.
            var baseRef = await registry.ModelRefForAssignmentIdAsync(id);
            string odd = Path.Combine(AppContext.BaseDirectory, "adapters+v2", "tutor@home");   // never read: an id is built without touching the adapter
            var variant = new ModelRef(model, new[] { new AdapterRef(odd, 0.35f) });
            string variantId = await registry.AssignmentIdAsync(variant);
            var back = await registry.ModelRefForAssignmentIdAsync(variantId);
            FormatException? notAnId = null;
            try { await registry.ModelRefForAssignmentIdAsync("no-such-model-spawndev:404+x@1"); } catch (FormatException ex) { notAnId = ex; }
            Check(baseRef is { Adapters: null } && baseRef.Model == id && await registry.AssignmentIdAsync(baseRef) == id
                && back.Model == id && back.Adapters is { Count: 1 } ad && ad[0].Strength == 0.35f && await registry.AssignmentIdAsync(back) == variantId
                && variantId == id + "+" + Path.GetFullPath(odd) + "@0.35" && notAnId != null,
                $"assignment ids round-trip: {id} and {variantId} map back to their ModelRefs, an id that is none is a FormatException ({notAnId?.Message ?? "no exception"})");
        }
        finally
        {
            residency.BudgetBytes = oldBudget;
            residency.ReserveBytes = oldReserve;
            await registry.SetModeAsync(ResidencyMode.OnDemand);
        }
        return failures;
    }

    /// <summary>`hive-unit [model]`: the model-free CanFit checks alone (CPU accelerator; the estimate is read from the GGUF header, nothing loads, no GPU).</summary>
    public static async Task<int> RunUnitAsync(string[] args)
    {
        var model = args.Length > 1 ? args[1] : "smollm2:360m-instruct-q8_0";
        using var context = MLContext.Create().ToContext();
        using var acc = MLContext.CreateCpuAccelerator(context);
        Console.WriteLine($"accelerator: {acc.Name} ({acc.AcceleratorType}), model {model}");
        await using var residency = new ModelResidency(acc) { Log = Console.WriteLine };
        await using var registry = new ModelRegistry(new OllamaCacheModelProvider(new OllamaModelStore()), acc, 8192, residency);
        var router = new AiApiRouter(new AiChatEngine(registry)) { AllowHiveDirectives = true };
        int failures = await CanFitEmptyChecksAsync(registry, residency, acc, router, model, 8192);
        failures += await StateUnitChecksAsync(registry, residency, acc, router, model);
        // A router whose host has not turned the hive's routes on knows none of them, and nothing changes.
        var closed = new AiApiRouter(new AiChatEngine(registry));
        var (mode, budget, answered) = (registry.Mode, residency.BudgetBytes, new List<string>());
        foreach (var path in new[] { "/ai/hive/state", "/ai/hive/state?cached=0", "/ai/hive/canfit?model=x" })
            if (await closed.TryHandleAsync("GET", path, null, new RecordingTransport())) answered.Add(path);
        foreach (var directive in new[] { "mode", "load", "pin", "unpin", "unload", "drain", "resume", "budget", "expect" })
            if (await closed.TryHandleAsync("POST", "/ai/hive/" + directive, JsonSerializer.SerializeToElement(new { mode = "managed", bytes = 1, model, id = model, ids = new[] { model } }), new RecordingTransport())) answered.Add(directive);
        bool shut = answered.Count == 0 && registry.Mode == mode && residency.BudgetBytes == budget;
        Console.WriteLine($"TEST: unit: without AllowHiveDirectives no hive route is answered ({string.Join(", ", answered)})|{(shut ? "PASS" : "FAIL")}");
        if (!shut) failures++;
        failures += await CachedStoreChecksAsync(acc);
        failures += await BudgetUnitChecksAsync(registry, residency, acc, router, model);
        // Nothing loaded: no model resident, none ever measured by the residency (every finished load records its size), nothing dropped. Not LoadGeneration,
        // which the state checks' mode switches move without a load (SetModeAsync).
        bool nothing = registry.GetState() is { Resident.Count: 0, RecentEvictions.Count: 0 } && residency.KnownSizes.Count == 0;
        Console.WriteLine($"TEST: unit: nothing was loaded|{(nothing ? "PASS" : "FAIL")}");
        if (!nothing) failures++;
        Console.WriteLine($"RESULTS: Failed: {failures}");
        return failures;
    }

    /// <summary>
    /// CanFit on an empty budget, before <paramref name="model"/> ever loaded on this registry (nothing of this registry resident): it Fits without dropping for
    /// a budget of twice the provider's estimate beside what is held, with that estimate as its bytes (source Estimate); red-check: a budget of half the estimate
    /// does not fit (nothing to drop). GET /ai/hive/canfit answers the same, its errors are 400 / 404, and GET /ai/hive/state carries the budget figures. The
    /// residency's budget and reserve are restored. Returns the failures.
    /// </summary>
    private static async Task<int> CanFitEmptyChecksAsync(ModelRegistry registry, ModelResidency residency, Accelerator acc, AiApiRouter router, string model, int maxSeqLen)
    {
        int failures = 0;
        void Check(bool ok, string what) { Console.WriteLine($"TEST: {what}|{(ok ? "PASS" : "FAIL")}"); if (!ok) failures++; }
        string id = await registry.Provider.ResolveAsync(model) ?? throw new FileNotFoundException(model);
        long estimate = await registry.Provider.EstimateDeviceBytesAsync(id, maxSeqLen);
        var candidate = new ModelRef(model);
        long? oldBudget = residency.BudgetBytes;
        long oldReserve = residency.ReserveBytes;
        try
        {
            long Held() => acc.AllocatedDeviceBytes - acc.ReclaimableDeviceBytes();
            Check(registry.GetState().Resident.Count == 0 && !residency.KnownSizes.ContainsKey("chat:" + id) && estimate > 0,
                $"CanFit setup: nothing resident, {id} never loaded here, the provider estimates {estimate >> 20} MB");
            residency.BudgetBytes = Held() + residency.ReserveBytes + 2 * estimate;
            var fit = await registry.CanFitAsync(candidate);
            Console.WriteLine($"  CanFit empty budget ({residency.BudgetBytes >> 20} MB, held {Held() >> 20} MB): {fit}");
            Check(fit is { Fits: true, FitsWithoutDropping: true, BytesSource: AiHiveFitBytesSource.Estimate, Resident: false, DroppableBytes: 0 }
                && fit.Id == id && fit.Bytes == estimate && fit.FreeBytes >= 0,
                $"CanFit says Fits (without dropping) for {model} on an empty budget of twice its estimate, assuming the provider's estimate ({fit})");

            var tr = await RouteGetAsync(router, "/ai/hive/canfit?model=" + Uri.EscapeDataString(model));
            Check(tr.Status == 200 && tr.Json is { } j && j.GetProperty("id").GetString() == id && j.GetProperty("bytes").GetInt64() == estimate
                && j.GetProperty("bytesSource").GetString() == "Estimate" && j.GetProperty("fits").GetBoolean() && j.GetProperty("fitsWithoutDropping").GetBoolean()
                && !j.GetProperty("resident").GetBoolean() && j.GetProperty("freeBytes").GetInt64() == fit.FreeBytes,
                $"GET /ai/hive/canfit?model= answers the same fit (status {tr.Status}, {tr.Body})");
            var st = await RouteGetAsync(router, "/ai/hive/state");
            var room = residency.CanFit(0);
            Check(st.Status == 200 && st.Json is { } sj && sj.GetProperty("budgetBytes").GetInt64() == residency.BudgetBytes
                && sj.GetProperty("reserveBytes").GetInt64() == residency.ReserveBytes && sj.GetProperty("freeBytes").GetInt64() == room.FreeBytes
                && sj.GetProperty("reclaimableBytes").GetInt64() == room.ReclaimableBytes && sj.GetProperty("droppableBytes").GetInt64() == 0,
                $"GET /ai/hive/state carries the residency budget figures (budget, reserve, free, reclaimable, droppable) (status {st.Status}, {st.Body})");

            residency.BudgetBytes = Held() + residency.ReserveBytes + estimate / 2;
            var tight = await registry.CanFitAsync(candidate);
            Check(tight is { Fits: false, FitsWithoutDropping: false, DroppableBytes: 0 } && tight.Bytes == estimate,
                $"red-check: on a budget of half its estimate it does not fit, and there is nothing to drop ({tight})");

            var noModel = await RouteGetAsync(router, "/ai/hive/canfit");
            var unknown = await RouteGetAsync(router, "/ai/hive/canfit?model=no-such-model-spawndev:404");
            var strengthAlone = await RouteGetAsync(router, "/ai/hive/canfit?model=" + Uri.EscapeDataString(model) + "&strength=0.5");
            var noAdapter = await RouteGetAsync(router, "/ai/hive/canfit?model=" + Uri.EscapeDataString(model) + "&adapter=no-such-adapter&strength=0.5");
            Check(noModel.Status == 400 && unknown.Status == 404 && strengthAlone.Status == 400 && noAdapter.Status == 404,
                $"GET /ai/hive/canfit errors: no model 400 ({noModel.Status}), an unknown model 404 ({unknown.Status}), strength without adapter 400 ({strengthAlone.Status}), " +
                $"an unknown adapter 404 ({noAdapter.Status}: {noAdapter.Body})");
        }
        finally { residency.BudgetBytes = oldBudget; residency.ReserveBytes = oldReserve; }
        return failures;
    }

    /// <summary>
    /// The model-free state checks (Hive M2): GET /ai/hive/state lists the cached models (the real Ollama cache: <paramref name="model"/> is in it, each listed name
    /// resolves to itself, a model the cache does not hold is not) where the synchronous GetState leaves Cached null; a load whose <c>mayEvict</c> names an id that is
    /// not an assignment, or is not an array of strings, is a 400 with nothing assigned (canfit too); under a budget of half the estimate the strict plan
    /// (<c>mayEvict=</c>) does not fit (red pair: twice the estimate fits) and the strict load is a 409 model_room with the plan's shortBytes, its new assignment removed
    /// again and nothing loaded; a load that fails (an adapter directory that does not
    /// exist: the load delegate throws before any weight moves) leaves the assignment as Failed with the reason, in the C# state and the route's JSON, a request
    /// for it gets ModelNotAssignedException, a strict mayEvict load of it refused for room leaves it Failed with that reason (not Loading, not removed), and Unload
    /// takes it off. Leaves the registry in OnDemand mode with nothing assigned, and the residency's budget and reserve as they were. Returns the failures.
    /// </summary>
    private static async Task<int> StateUnitChecksAsync(ModelRegistry registry, ModelResidency residency, Accelerator acc, AiApiRouter router, string model)
    {
        int failures = 0;
        void Check(bool ok, string what) { Console.WriteLine($"TEST: {what}|{(ok ? "PASS" : "FAIL")}"); if (!ok) failures++; }
        string id = await registry.Provider.ResolveAsync(model) ?? throw new FileNotFoundException(model);

        // ---- Cached: the models loadable without a download, by the loader's own names
        const string notCached = "no-such-model-spawndev:404";
        var sync = registry.GetState();
        var st = await registry.GetStateAsync();
        Check(sync.Cached == null && st.Cached is { Count: > 0 } c && c.Contains(id) && !c.Contains(notCached),
            $"GetStateAsync lists the cached models ({st.Cached?.Count} incl. {id}, not {notCached}); GetState leaves Cached null ({(sync.Cached == null ? "null" : "a list")})");
        var unresolved = new List<string>();
        foreach (var name in st.Cached ?? Array.Empty<string>())
            if (await registry.Provider.ResolveAsync(name) != name) unresolved.Add(name);
        Check(unresolved.Count == 0, $"every cached name is the loader's canonical name (resolves to itself) ({(unresolved.Count == 0 ? "all" : "not: " + string.Join(", ", unresolved))})");
        var tr = await RouteGetAsync(router, "/ai/hive/state");
        Check(tr.Status == 200 && tr.Json is { } j && j.GetProperty("cached").EnumerateArray().Any(e => e.GetString() == id)
            && j.GetProperty("recentEvictions").ValueKind == JsonValueKind.Array && j.GetProperty("atUtc").ValueKind == JsonValueKind.String,
            $"GET /ai/hive/state carries cached (with {id}), recentEvictions and atUtc (status {tr.Status})");

        // ---- mayEvict, model-free: malformed or unknown ids are 400s; a load that does not fit with nothing allowed to go is a 409 model_room before any weight moves
        await registry.SetModeAsync(ResidencyMode.Managed);
        long gen = registry.LoadGeneration;
        bool Nothing() => registry.GetState() is { Assigned.Count: 0, Resident.Count: 0 } && registry.LoadGeneration == gen;
        string ErrorOf(RecordingTransport r) => r.Json is { } j && j.TryGetProperty("error", out var e) ? e.GetString() ?? "" : "";
        var unknownId = await RouteAsync(router, "/ai/hive/load", new { model, mayEvict = new[] { "some-other-model:1b" } });
        Check(unknownId.Status == 400 && ErrorOf(unknownId).Contains("not an assignment") && Nothing(),
            $"POST /ai/hive/load with a mayEvict id that is not an assignment is a 400, and nothing is assigned or loaded (status {unknownId.Status}, {unknownId.Body})");
        var notArray = await RouteAsync(router, "/ai/hive/load", new { model, mayEvict = "all" });
        var notString = await RouteAsync(router, "/ai/hive/load", new { model, mayEvict = new object[] { 5 } });
        Check(notArray.Status == 400 && notString.Status == 400 && Nothing(),
            $"a mayEvict that is not an array, or an entry that is not a string, is a 400 ({notArray.Status}, {notString.Status}), and nothing happens");
        var canFitUnknown = await RouteGetAsync(router, "/ai/hive/canfit?model=" + Uri.EscapeDataString(model) + "&mayEvict=some-other-model%3A1b");
        Check(canFitUnknown.Status == 400 && ErrorOf(canFitUnknown).Contains("not an assignment"), $"GET /ai/hive/canfit with a mayEvict id that is not an assignment is a 400 ({canFitUnknown.Status}, {canFitUnknown.Body})");

        long estimate = await registry.Provider.EstimateDeviceBytesAsync(id, 8192);
        long? oldBudget = residency.BudgetBytes;
        long oldReserve = residency.ReserveBytes;
        string canFitStrict = "/ai/hive/canfit?model=" + Uri.EscapeDataString(model) + "&mayEvict=";
        try
        {
            long Held() => acc.AllocatedDeviceBytes - acc.ReclaimableDeviceBytes();
            residency.BudgetBytes = Held() + residency.ReserveBytes + 2 * estimate;
            var roomy = await RouteGetAsync(router, canFitStrict);
            Check(roomy.Status == 200 && roomy.Json is { } rj && rj.GetProperty("fits").GetBoolean() && rj.GetProperty("shortBytes").GetInt64() == 0
                && rj.GetProperty("drops").GetArrayLength() == 0 && rj.GetProperty("needs").GetArrayLength() == 0 && rj.GetProperty("bytes").GetInt64() == estimate,
                $"GET /ai/hive/canfit with mayEvict= (drop nothing) on a budget of twice the estimate: fits, nothing to drop ({roomy.Status}: {roomy.Body})");
            residency.BudgetBytes = Held() + residency.ReserveBytes + estimate / 2;
            var tight = await RouteGetAsync(router, canFitStrict);
            long tightShort = tight.Json is { } tj0 && tight.Status == 200 ? tj0.GetProperty("shortBytes").GetInt64() : -1;
            Check(tight.Status == 200 && tight.Json is { } tj && !tj.GetProperty("fits").GetBoolean() && tightShort > 0 && tj.GetProperty("needs").GetArrayLength() == 0,
                $"red-check: on half its estimate the plan does not fit, short {tightShort >> 20} MB with nothing else to drop ({tight.Status}: {tight.Body})");
            var room = await RouteAsync(router, "/ai/hive/load", new { model, mayEvict = Array.Empty<string>() });
            Check(room.Status == 409 && room.Json is { } mj && mj.GetProperty("error").GetString() == "model_room" && mj.GetProperty("model").GetString() == model
                && mj.GetProperty("id").GetString() == id && mj.GetProperty("shortBytes").GetInt64() == tightShort && mj.GetProperty("needs").GetArrayLength() == 0
                && mj.GetProperty("dropped").GetArrayLength() == 0 && Nothing(),
                $"POST /ai/hive/load with mayEvict [] that does not fit: 409 model_room with the plan's shortBytes, and the new assignment is removed again: nothing assigned or loaded (status {room.Status}, {room.Body})");
        }
        finally { residency.BudgetBytes = oldBudget; residency.ReserveBytes = oldReserve; }

        // ---- Failed: a load that fails stays assigned as Failed with the reason
        string bogus = Path.Combine(AppContext.BaseDirectory, "no-such-adapter-dir");
        var badRef = new ModelRef(model, new[] { new AdapterRef(bogus) });
        Exception? loadError = null;
        try { await registry.LoadAsync(badRef); } catch (Exception ex) { loadError = ex; }
        var failed = registry.GetState().Assigned.SingleOrDefault();
        Check(loadError is FileNotFoundException && failed is { State: AiHiveAssignmentState.Failed, Resident: false, Progress: null, Error: { } err } && err.Contains("no-such-adapter-dir")
            && registry.GetState().Resident.Count == 0 && registry.LoadGeneration == gen,
            $"a failed load stays assigned as Failed with the reason, and nothing loaded ({loadError?.GetType().Name}; {failed})");
        var fs = await RouteGetAsync(router, "/ai/hive/state");
        var fa = fs.Json is { } fj ? fj.GetProperty("assigned").EnumerateArray().FirstOrDefault() : default;
        Check(fa.ValueKind == JsonValueKind.Object && fa.GetProperty("state").GetString() == "Failed" && fa.GetProperty("error").GetString()!.Contains("no-such-adapter-dir")
            && !fa.GetProperty("resident").GetBoolean(), $"GET /ai/hive/state reports it as \"state\": \"Failed\" with its error ({fs.Body})");
        ModelNotAssignedException? refused = null;
        try { await (await registry.AcquireAsync(model, badRef.Adapters![0])).DisposeAsync(); } catch (ModelNotAssignedException ex) { refused = ex; }
        Check(refused != null && refused.Assigned.Contains(failed?.Id ?? "?"), $"a request for the failed assignment is refused (409) ({refused?.Message ?? "served"})");
        // An EXISTING assignment refused for room stays, Failed with the refusal as its reason (the room check comes before the load, so the bad adapter is never read)
        try
        {
            residency.BudgetBytes = acc.AllocatedDeviceBytes - acc.ReclaimableDeviceBytes() + residency.ReserveBytes + estimate / 2;
            var again = await RouteAsync(router, "/ai/hive/load", new { model, adapters = new[] { new { path = bogus } }, mayEvict = Array.Empty<string>() });
            var still = registry.GetState().Assigned.SingleOrDefault();
            Check(again.Status == 409 && still is { State: AiHiveAssignmentState.Failed, Error: { } roomErr } && still.Id == failed?.Id && roomErr.Contains(nameof(ModelRoomRefusedException))
                && registry.GetState().Resident.Count == 0,
                $"a room refusal of an existing assignment leaves it assigned, Failed with the refusal as its reason, not Loading (status {again.Status}; {still})");
        }
        finally { residency.BudgetBytes = oldBudget; residency.ReserveBytes = oldReserve; }
        Check(await registry.UnloadAsync(badRef) && registry.GetState().Assigned.Count == 0, "Unload takes the failed assignment off");
        await registry.SetModeAsync(ResidencyMode.OnDemand);
        return failures;
    }

    /// <summary>
    /// Cached against a cache whose contents the test controls: an Ollama models folder with two manifests, one whose GGUF blob is on disk and one whose blob is
    /// not. Cached lists exactly the first; red-check: once the second blob is there, it is listed too. The folder (a few bytes, under this program's bin) is deleted.
    /// </summary>
    private static async Task<int> CachedStoreChecksAsync(Accelerator acc)
    {
        int failures = 0;
        void Check(bool ok, string what) { Console.WriteLine($"TEST: {what}|{(ok ? "PASS" : "FAIL")}"); if (!ok) failures++; }
        string root = Path.Combine(AppContext.BaseDirectory, "_hive-unit-ollama");
        if (Directory.Exists(root)) Directory.Delete(root, true);
        try
        {
            string hexHeld = new('a', 64), hexMissing = new('b', 64);
            void Manifest(string name, string tag, string hex)
            {
                string dir = Path.Combine(root, "manifests", "registry.ollama.ai", "library", name);
                Directory.CreateDirectory(dir);
                File.WriteAllText(Path.Combine(dir, tag),
                    $"{{\"layers\":[{{\"mediaType\":\"application/vnd.ollama.image.model\",\"digest\":\"sha256:{hex}\",\"size\":4}}]}}");
            }
            void Blob(string hex) => File.WriteAllBytes(Path.Combine(root, "blobs", "sha256-" + hex), new byte[] { 0x47, 0x47, 0x55, 0x46 });
            Directory.CreateDirectory(Path.Combine(root, "blobs"));
            Manifest("hivecached", "v1", hexHeld);
            Manifest("hivemissing", "v1", hexMissing);
            Blob(hexHeld);
            await using var residency = new ModelResidency(acc);
            await using var registry = new ModelRegistry(new OllamaCacheModelProvider(new OllamaModelStore(root)), acc, 8192, residency);
            var held = (await registry.GetStateAsync()).Cached;
            Check(held != null && held.SequenceEqual(new[] { "hivecached:v1" }) && await registry.Provider.ResolveAsync("hivecached:v1") == "hivecached:v1",
                $"Cached lists the model whose blob the cache holds and not the one whose blob is missing ({string.Join(", ", held ?? Array.Empty<string>())})");
            Blob(hexMissing);
            var both = (await registry.GetStateAsync()).Cached;
            Check(both != null && both.SequenceEqual(new[] { "hivecached:v1", "hivemissing:v1" }),
                $"red-check: once the missing blob is on disk, that model is listed too ({string.Join(", ", both ?? Array.Empty<string>())})");
            Exception? dropped = null; try { await registry.SetAdapterAsync("hivegone:v1", (string?)null); } catch (Exception ex) { dropped = ex; }
            Check(dropped == null, $"a model that is gone can still lose its adapter, or the next one with its name would have it{(dropped == null ? "" : $" ({dropped.Message})")}");
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
        return failures;
    }

    private static async Task<RecordingTransport> RouteGetAsync(AiApiRouter router, string pathAndQuery)
    {
        var tr = new RecordingTransport();
        await router.TryHandleAsync("GET", pathAndQuery, null, tr);   // an unhandled route leaves Status 0, which every check refuses
        return tr;
    }

    private static async Task<bool> WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            if (clock.Elapsed > timeout) return false;
            await Task.Delay(10);
        }
        return true;
    }

    private static async Task<RecordingTransport> RouteAsync(AiApiRouter router, string path, object body)
    {
        var tr = new RecordingTransport();
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(body));
        await router.TryHandleAsync("POST", path, doc.RootElement.Clone(), tr);
        return tr;
    }

    /// <summary>IProgress that reports on the caller's thread (Progress&lt;T&gt; posts to the thread pool, so the stages could arrive after the load returned).</summary>
    private sealed class SyncProgress(Action<AiLoadProgress> report) : IProgress<AiLoadProgress>
    {
        public void Report(AiLoadProgress value) => report(value);
    }

    /// <summary>An in-process transport that keeps what the router wrote (the worker's MessagePort transport has the same shape): the status, headers and body.</summary>
    internal sealed class RecordingTransport : IAiServerTransport
    {
        private static readonly JsonSerializerOptions J = new(JsonSerializerDefaults.Web);
        public int Status { get; private set; }
        public string Body { get; private set; } = "";
        public Dictionary<string, string> Headers { get; } = new(StringComparer.OrdinalIgnoreCase);
        public JsonElement? Json => Body.StartsWith('{') ? JsonDocument.Parse(Body).RootElement.Clone() : null;
        public CancellationToken Aborted => CancellationToken.None;
        public Task WriteJsonAsync(int statusCode, object payload) { Status = statusCode; Body = JsonSerializer.Serialize(payload, J); return Task.CompletedTask; }
        public Task WriteJsonAsync(int statusCode, object payload, IReadOnlyDictionary<string, string> headers)
        {
            foreach (var (k, v) in headers) Headers[k] = v;
            return WriteJsonAsync(statusCode, payload);
        }
        public Task WriteTextAsync(int statusCode, string text) { Status = statusCode; Body = text; return Task.CompletedTask; }
        public Task StartEventStreamAsync(AiEventStreamKind kind) { Status = 200; return Task.CompletedTask; }
        public Task WriteEventAsync(string? eventName, object payload) { Body += JsonSerializer.Serialize(payload, J) + "\n"; return Task.CompletedTask; }
        public Task WriteRawAsync(string text) { Body += text; return Task.CompletedTask; }
    }
}
