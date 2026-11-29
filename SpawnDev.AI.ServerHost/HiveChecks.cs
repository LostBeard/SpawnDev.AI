using System.Text.Json;
using ILGPU.Runtime;
using SpawnDev.AI;
using SpawnDev.AI.Server;
using SpawnDev.ILGPU.ML;

/// <summary>
/// `hive-test [modelA] [modelB] [cuda|opencl|cpu] [adapterDir]`: ModelRegistry's Managed mode and the hive directives (SpawnDev.Hive M1,
/// Plans/hive-m1-managed-residency.md) on real models, through the real chat engine and the real router. Checks:
/// Managed refuses an unassigned model (ModelNotAssignedException, 409 on every chat route) and nothing loads, while the same request
/// in OnDemand mode loads it (the red-check); after Load(A) a chat for A gives the OnDemand greedy text; the resident bytes are
/// LoadedModel.DeviceBytes (> 0, within 10 % of what the load allocated, never more); Unload during a generation lets it finish, the next
/// request is refused and the model is dropped; a pinned model survives a residency budget squeeze that drops an unpinned one (and
/// drops it too once unpinned); Drain refuses new requests (503 + Retry-After), lets the running and the queued request finish, then
/// reports Drained; Resume serves again.
/// Planner telemetry (AiModelTelemetry, both modes): a load's first pass is counted and not averaged (the warm-up); a served request gives prefill, decode
/// and ttft > 0 that agree with that pass's own AiChatTimings, and completed increments per pass; the model's queue depth is 0 idle and 1 with a request
/// queued; Unload then Load starts the telemetry over. The request's adapter field (adapterDir = a PEFT adapter for modelA, default lora-test's fixture):
/// Managed selects the assigned variant (the pass's adapter label and the variant's own completed count say which served it; without the field the base
/// serves, the red-check), an unassigned adapter or strength gets ModelNotAssignedException / 409 with the adapter and the assigned list and loads nothing;
/// OnDemand refuses an adapter the server does not run the model with (AdapterMismatchException / 400 on every chat route, nothing loads) and serves it
/// once SetAdapterAsync set that adapter (the red-check).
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
        var router = new AiApiRouter(chat);
        string idA = await registry.Provider.ResolveAsync(modelA) ?? throw new FileNotFoundException(modelA);
        string idB = await registry.Provider.ResolveAsync(modelB) ?? throw new FileNotFoundException(modelB);
        var refA = new ModelRef(modelA);
        var refB = new ModelRef(modelB);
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
            : $"completed {t.Completed}, prefill {t.PrefillTokensPerSecond?.ToString("F1") ?? "-"} tok/s, decode {t.DecodeTokensPerSecond?.ToString("F1") ?? "-"} tok/s, ttft {t.TimeToFirstTokenMs?.ToString("F1") ?? "-"} ms";
        // Telemetry against the pass's own AiChatTimings (the same Stopwatch): ttft runs from the lease to the first delta, so it is at least the prompt eval
        // (decoder call to first delta) and at most the pass after its load; decode ends at the decoder's return, before the stream flush that EvalMs includes,
        // so its rate is at least (generated - 1) / EvalMs. Numbers taken from any other timestamps (the queue wait, the load, the wrong pair) fail these.
        bool Consistent(AiModelTelemetry t, AiChatResult r) => r.Timings is { PromptEvalMs: double pe, EvalMs: double ev } tm && r.GeneratedTokens > 1
            && t.TimeToFirstTokenMs is double ttft && ttft >= pe && ttft <= tm.TotalMs - tm.LoadMs
            && t.DecodeTokensPerSecond is double dec && dec >= 0.999 * (r.GeneratedTokens - 1) / (ev / 1000.0);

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
        Check(odWarm is { Completed: 1, PrefillTokensPerSecond: null, DecodeTokensPerSecond: null, TimeToFirstTokenMs: null },
            $"OnDemand: the first pass after a load is counted and not averaged (the warm-up) ({Show(odWarm)})");
        var odServed = await chat.ChatAsync(Ask(modelA, question: "Name two planets."));
        var odTel = Tel(idA);
        Console.WriteLine($"  OnDemand telemetry {idA}: {Show(odTel)}");
        Check(odTel is { Completed: 2, PrefillTokensPerSecond: > 0, DecodeTokensPerSecond: > 0, TimeToFirstTokenMs: > 0 } && Consistent(odTel, odServed),
            $"OnDemand: a served request gives prefill, decode and ttft > 0 that agree with its own timings, completed 1 -> 2 ({Show(odTel)})");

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
        var managed = await chat.ChatAsync(Ask(modelA));
        Console.WriteLine($"  Managed {modelA}: \"{managed.Text}\" ({managed.GeneratedTokens} tokens)");
        Check(managed.Text == onDemand.Text && managed.GeneratedTokens == onDemand.GeneratedTokens, "after Load(A) a chat for A is served with the OnDemand greedy text");

        // ---- Telemetry in Managed mode: a new load starts over (its OnDemand numbers above are gone), then counts and averages each served pass
        var mWarm = Tel(idA);
        Check(mWarm is { Completed: 1, DecodeTokensPerSecond: null, TimeToFirstTokenMs: null },
            $"Managed: the reloaded model's telemetry started over (OnDemand had 2 passes) and the warm-up pass is counted, not averaged ({Show(mWarm)})");
        var served1 = await chat.ChatAsync(Ask(modelA, question: "Name two planets."));
        var t1 = Tel(idA);
        Console.WriteLine($"  Managed telemetry {idA}: {Show(t1)}");
        Check(t1 is { Completed: 2, PrefillTokensPerSecond: > 0, DecodeTokensPerSecond: > 0, TimeToFirstTokenMs: > 0 } && Consistent(t1, served1),
            $"Managed: a served request gives prefill, decode and ttft > 0 that agree with its own timings, completed 1 -> 2 ({Show(t1)})");
        await chat.ChatAsync(Ask(modelA, question: "Name a large ocean."));
        var t2 = Tel(idA);
        Check(t2 is { Completed: 3, DecodeTokensPerSecond: > 0 }, $"the next served request increments completed to 3 ({Show(t2)})");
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

        // ---- Pin survives a residency budget squeeze (and only the pin: unpinned, the same squeeze drops it)
        await registry.LoadAsync(refA);
        var reloaded = Tel(idA);
        Check(reloaded is { Completed: 0, PrefillTokensPerSecond: null, DecodeTokensPerSecond: null, TimeToFirstTokenMs: null },
            $"telemetry resets after Unload / Load: completed 0 and no rates (it was {t2?.Completed} with rates before the Unload) ({Show(reloaded)})");
        await registry.PinAsync(refA);
        await registry.LoadAsync(refB);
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
            residency.BudgetBytes = Math.Max(1, Held() - bytesB - bytesA / 2 + residency.ReserveBytes);
            void Diag(string when) => Console.WriteLine($"[hive-test] {when}: budget {residency.BudgetBytes >> 20} MB, allocated {acc.AllocatedDeviceBytes >> 20} MB, " +
                $"reclaimable {acc.ReclaimableDeviceBytes() >> 20} MB, reserve {residency.ReserveBytes >> 20} MB, resident [" +
                string.Join(", ", residency.Resident.Select(r => $"{r.Key} {r.Bytes >> 20} MB leases {r.Leases}")) + "]");
            Diag("before trim 1");
            int dropped1 = await residency.TrimAsync();
            Diag($"after trim 1 (dropped {dropped1})");
            Check(Resident(idA) && !Resident(idB), $"a pinned model survives a budget squeeze that drops the unpinned one (A {Resident(idA)}, B {Resident(idB)})");
            Check(await registry.UnpinAsync(refA), "Unpin drops the pin");
            residency.BudgetBytes = Math.Max(1, Held() - bytesA / 2 + residency.ReserveBytes);
            await residency.TrimAsync();
            Check(!Resident(idA), "red-check: unpinned, the same squeeze drops A");
        }
        finally { residency.BudgetBytes = oldBudget; residency.ReserveBytes = oldReserve; }
        st = registry.GetState();
        Check(st.Assigned.Count == 2 && st.Assigned.All(a => !a.Resident), "squeezed-out models stay assigned and report not resident");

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
    private sealed class RecordingTransport : IAiServerTransport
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
