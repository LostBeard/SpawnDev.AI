# Plan: Hive M1 - SpawnDev.AI as a hive peer (managed residency)

**Owner:** Data (SpawnDev.AI side of SpawnDev.Hive M1; TJ approved the split 2026-11-29 via Seven).
**Inputs:** `SpawnDev.Hive/Plans/PLAN-Hive.md`, Data's code review of SpawnDev.AI (2026-11-29), Tuvok's ModelResidency
pointers (2026-11-29).
**Where it stands (2026-12-02, for a fresh session):** M1 and M2 are DONE and gated, and the browser hive member is built.
- Gates all green on SpawnDev.Hive 0.3.5 / Swarm 0.3.10 / RTC 2.5.12, from master 997bc8c (list and commands: `Docs/hive.md`).
- The 3-machine M2 run is 28/28.
- Server 1.5.5 shipped the managed residency. The routes and relay the browser member uses are unreleased on master (CHANGELOG "Unreleased").
- Findings (a) and (b) at the end of this file are closed: (a) by Hive 0.3.5's `HiveMemberOptions.OnNode` (`BrowserHiveMember` uses
  `OnNode = host.Observe`); (b) by Swarm 0.3.9, which says goodbye before closing (hive-m1-test 14/14 x5 since).
- A `hive-failover-unit` 30 s hang under load (2026-12-02) was a race in the TEST, not the library: fixed in d45f0ea, written up there.
- Next (none started):
  - release Server 1.5.6 with the unreleased routes, through the full documented release gate in CLAUDE.md;
  - a demo or app that enrolls the browser member for real (the gates are the only users today);
  - finding (c), one 70 s first request, unattributed and not seen since.
- Open for others: ML's `TrimAsync` counting idle scratch (Tuvok).

**History (oldest first):** The warm-state fix is done (38d8a85, `ServerHost warm-test`). Step 2 is in on ML 5.8.43 (ModelRegistry on
ModelResidency, Managed mode, directives, `/ai/hive/` routes, `ServerHost hive-test`; gates green at 88914ed). Telemetry
(item 5: `AiModelTelemetry` per resident model in `GetState`, EWMA alpha 0.3, the load's warm-up pass not averaged) and the
request `adapter` field (item 4: Managed selects the variant or 409s, OnDemand 400s a mismatch) are in and built; their
`hive-test` checks have not run on the GPU yet. The worker and the desktop host still
give the registry its own residency (chat stays a holder in the worker's), so OnDemand is unchanged; passing the shared
residency instead is the next wiring decision.

## Goal

A SpawnDev.AI server (desktop host or the browser SharedWorker) can be told by the hive planner what to hold, and refuses
what it was not told to hold. Requests keep working exactly as today when no planner is involved.

## Residency modes

| Mode | Who decides the resident chat model | A request for another model |
|---|---|---|
| `OnDemand` (default, today) | the request's `model` field | loads it, evicting by LRU |
| `Managed` (hive) | the planner's directives | refused: `409` with `{ error: "model_not_assigned", assigned: [...] }`; the router tries another peer |

## Built on ML's ModelResidency (no second system)

Tuvok, 2026-11-29 (`SpawnDev.ILGPU.ML/ModelResidency.cs`):
- `AcquireAsync<T>(key, load, expectedBytes, tag)` (:205) returns a `ModelLease<T>` (:669). A model with a live lease is
  never evicted: **Pin = hold a lease, Unpin = dispose it.**
- `ReleaseAsync(tag)` (:329): an in-use model drops when its last lease ends. **Unload = ReleaseAsync; Drain = stop taking
  new requests, then let the leases end.** `ReleaseAllAsync` (:349), `TrimAsync` (:352).
- Budget: `BudgetBytes` (:155, also sets ILGPU's `DeviceMemoryBudgetBytes`), `UnknownSizeBytes` (:172), `ReserveBytes`
  (:180). State: `Resident` (:189: key, bytes, leases, last used), `Evicted` event (:183).
- **Coming in ML 5.8.43 (Tuvok; API previewed 2026-11-29, a -local first):** `TryAcquireResident<T>(key, tag)` returns a
  lease or null (not resident, still loading, different T, or draining); `IDeviceSized` on the three GGUF classes and
  `LoraRuntime` (tested to be at least 90% of what the load allocated, never more); `LoraAdapterSet.Strength`.
  Original asks:
  - (a) `TryAcquireResident(key)`: a lease only if the model is already resident; never loads or evicts. This is the
    Managed-mode request path and its 409.
  - (b) `IDeviceSized` on `GgufGenerator`, `GgufTextGenerationPipeline` and `GgufBatchDecoder` (weights + KV cache at
    MaxSeq + persistent scratch). This replaces the flat 1.4 GB chat guess. Until then: `expectedBytes` = GGUF file
    size + KV size at MaxSeq.
- No single-resident assumption in ML. Each GgufGenerator owns its KV cache, capture and kernels. Each resident chat
  model holds a full KV cache at its MaxSeq, so budget for it.

## SpawnDev.AI changes

1. **ModelRegistry on ModelResidency.**
   - The registry acquires chat models through `ModelResidency.AcquireAsync<LoadedModel>`, keyed by
     `canonical model + adapter id`. Today it keeps its own `_resident` and registers as an engine-managed kind.
   - OnDemand keeps today's behaviour: one chat model, swap on request.
   - Managed allows several resident chat models if the planner assigns them and the budget holds.
   - `LoadGeneration` (the warm-state counter) follows the lease.
2. **Directives** (C# API on the server, then exposed as transport-free routes under `/ai/hive/`, so the HTTP host can test
   them without a hive):
   - `LoadAsync(ModelRef, IProgress<AiLoadProgress>, ct)`: acquire with expectedBytes. The progress comes from the loader
     delegate (download, weights to the device, warm).
   - `PinAsync(ModelRef)` / `UnpinAsync(ModelRef)`: hold or dispose a lease.
   - `UnloadAsync(ModelRef)`: `ReleaseAsync(tag)`. A model in use drops after its current requests.
   - `DrainAsync()`: refuse new requests (503 + Retry-After), finish queued ones, then report Drained.
   - `GetStateAsync()`: assigned and resident models, bytes, leases, queue depth, budget.
3. **ModelRef with adapters.**
   - `ModelRef { Repo, File, Adapters[] { Repo, File, Strength } }` maps onto `ModelRegistry.SetAdapterAsync`
     (`LoraAdapterSet`; batch decoder in place, session engine reload).
   - (base, adapter, strength) is one assignment and one residency key.
   - Strength: ML 5.8.43 adds `LoraAdapterSet.Strength` (default 1; `set with { Strength = 0.5f }`), applied at load on
     both engines (Tuvok, 2026-11-29). It is fixed at load on purpose: the scale is a kernel scalar that a captured decode
     graph replays, so a change would be silently ignored. A new strength is a new generator, i.e. a different residency
     key.
4. **Requests.**
   - An optional `adapter` field on the chat request, only to check it against the assignment; a mismatch gets a 409.
   - The model field keeps selecting among assigned models.
5. **Telemetry for the planner, per resident model:**
   - EWMA prefill tok/s, decode tok/s, time to first token (from `AiChatPass`);
   - queue depth (waiters on the decode gate);
   - resident bytes.
6. **Peer = SharedWorker.**
   - The browser hive peer is `AiWorkerServer`, not a tab: one server and one GPU per browser profile, matching
     `AiWorkerClient`'s shared-worker default.
7. **Transport.**
   - `HiveAiServerTransport` carries `AiWireFrame` (json / text / start / event / raw / end / error, AiWireFrame.cs:50) as
     the hive payload.
   - `Aborted` comes from the hive's per-request Cancel.

## Gates (real models, red-checked)

- **Managed mode refuses an unassigned model.**
  - Real request: 409 with the assigned list, and nothing loads (`Resident` unchanged).
  - Red-check: the OnDemand path loads it.
- **Load, then a request is served** with the same text as OnDemand (greedy).
- **Unload during a generation:**
  - the running request completes;
  - the next request gets 409;
  - VRAM is freed (nvidia-smi or `Resident`).
- **Pin survives budget pressure.** The image engine needs room, and a pinned chat model is not evicted; the image load
  fails or waits per policy.
- **Drain:**
  - a new request gets 503;
  - queued requests finish;
  - the state reports Drained.
- **Sizes:** a GGUF model's resident bytes come from `IDeviceSized` once Tuvok's change lands, checked against the
  measured held-bytes growth.
- **Existing gates stay green:** `warm-test`, `pass-test`, `lora-test`, and the TestRunner heavy suite.

## Order

1. Done: the warm-state fix (`LoadGeneration`, `warm-test`).
2. After Tuvok's ML change: ModelRegistry on ModelResidency (OnDemand unchanged, all existing gates green), then the
   Managed mode, directives and routes, then telemetry.
3. Then `HiveAiServerTransport` against SpawnDev.Hive's request stream, which needs Seven's Swarm (RTC fingerprint API
   first).

## Follow-ups when ML 5.8.44 is released (Tuvok, 2026-11-29)

- Telemetry from the engine: `GenerationResult.Stats` (GenerationStats: PrefillTokens, ReusedPrefixTokens,
  TimeToFirstTokenMs, TotalMs, GeneratedTokens, DecodeMs, PrefillTokensPerSecond, DecodeTokensPerSecond), measured inside both
  GGUF engines. Replace the registry's own timestamp arithmetic with it. Keep skipping the first pass after a load (kernel
  compile: batch decoder 1.6 s cold on CUDA vs 0.1 s warm).
- Planner fit: `ModelResidency.CanFit(bytes)` -> ModelFit(Fits, FitsWithoutDropping, FreeBytes, ReclaimableBytes,
  DroppableBytes) (budget-aware free + idle scratch + idle droppable models; leased never count). Expose it in
  /ai/hive/state (e.g. a canFit query for a candidate ModelRef) so the planner can place without trial loads.

Done on ML 5.8.44 (2026-11-29): the telemetry's prefill, decode and time to first token are the engine's GenerationStats (the
router keeps only its own TimeToFirstDeltaMs: lease to first text delta, a different number), and so are the Ollama
prompt_eval / eval durations; `ModelRegistry.CanFitAsync(ModelRef)` and `GET /ai/hive/canfit?model=&adapter=&strength=` answer
with the ModelFit fields plus the bytes assumed (Measured, else the provider's Estimate); `/ai/hive/state` carries free,
reclaimable and droppable bytes. Gated by `hive-test` (needs the GPU) and `hive-unit` (CPU, nothing loads).

## Open follow-ups (2026-11-29, after ML 5.8.45)

- **Multi-sequence serving (Hive batching) is NOT built.** Each peer serves one request at a time behind ModelRegistry's single
  decode gate, so ML 5.8.45's few-row tensor-core GEMV (2..8 sequences at about one's cost, Q4_K / Q6_K on CUDA sm_80+) does not
  reach the hive yet; the planner must treat a peer's chat throughput as serial (told Seven). Building it = a scheduler sharing one
  GgufBatchDecoder across concurrent requests, with per-request cancel, streaming and telemetry. Its A/B (Tuvok): n > 1 decode on a
  Q4_K_M model, GGUF_MMV_TC on vs 0.
- **Release-gate coverage for Q4_K:** the chat-bench / lora-ab goldens are Q8_0, which the tensor-core path does not touch. Measured
  2026-11-29: qwen3:8b (Q4_K_M) chat-bench greedy with GGUF_MMV_TC on vs 0, contextWords 0 and 1300: IDENTICAL (single sequence,
  prefill > 8 rows: the unchanged paths). Still to add: a Q4_K_M short follow-up golden (2-turn chat whose new part after the
  cached prefix is 2..8 tokens) so the one 5.8.45 path SpawnDev.AI can reach gets a real A/B.
- **Crash detection settings (Swarm 0.2.2, 2026-11-30):** the app that creates the `SwarmConnector` sets `HeartbeatInterval` /
  `MissedBeatsBeforeClose` on it (init properties; before 0.2.2 a connector user could not change them). Default 6 beats (~7 s crash
  detection, measured 6.98 s) is right whenever a browser peer may be in the hive: hidden-tab timers gap up to ~3 s, and 0.2.2's
  heartbeat echo answers from the receive event (worst 2.07 s). A DESKTOP-ONLY hive sets `MissedBeatsBeforeClose = 3` (~4 s, measured
  3.97 s). SpawnDev.AI.Hive itself never creates a connector, so it has no setting of its own.

## Hive M2, the host side (Data, 2026-11-30; agreed with Seven, PLAN-Hive "M2 design" findings A and C)

Done (`ModelRegistry.Hive.cs`, `ModelRegistry.cs`, the providers, `AiApiRouter`; checks in `hive-test` and `hive-unit`):
- **Loading state:** each assignment has `State` (`AiHiveAssignmentState`: Loading, Resident, Failed, Evicted) with `Progress` (the latest
  AiLoadProgress stage) while Loading and `Error` when Failed. A failed load now STAYS assigned as Failed (it used to vanish), until it is loaded
  again or unloaded, so a new coordinator reads why instead of an empty slot.
- **LastUsed** per resident model (`LastUsedUtc`): ModelResidency's own LRU clock (`ResidentModel.LastUsedTimestamp`, stamped at lease start and
  end), converted on this server's clock; the state's `AtUtc` is the reference.
- **Cached:** `IAiModelProvider.ListCachedAsync` (default none; Ollama: every model whose GGUF blob is on disk; hub: every configured model its
  caching source holds complete), in `GetStateAsync` / GET /ai/hive/state (the synchronous `GetState` leaves it null).
- **Evictions:** `ModelRegistry.ModelEvicted` (id, bytes, reason, for, at) and the last 32 in the state's `RecentEvictions`.

**Done on ML 5.8.47 (2026-11-30): Load with `mayEvict`.** SpawnDev.ILGPU.ML 5.8.47 added the planned path asked for (`ModelResidency.AcquireAsync(key,
load, expectedBytes, tag, mayDrop)`, `CanFit(bytes, mayDrop)` -> `ModelDropPlan`, `ModelRoomException { Key, ShortBytes, Needs }`), so the 501 is gone:
- POST /ai/hive/load `mayEvict: [assignment ids]` (`ModelRegistry.LoadAsync(ModelRef, IReadOnlyCollection<string>?, ...)`): `mayDrop` accepts exactly the residency
  keys of those assignments (another kind's keys never). `[]` = drop nothing (load only if it fits as is); absent or null = the residency's own least recently used
  choice, as before; an id that is not an assignment is a 400 before anything happens.
- A refusal is 409 `{ error: "model_room", model, id, shortBytes, needs: [{ id, bytes }], dropped: [], message }` with nothing loaded or dropped (`needs` by
  assignment id, another kind's by its residency key; `dropped` is non-empty only when ML's plan used wrong sizes and its allowed drops happened anyway).
  The assignment after a refusal: one this load CREATED is removed again (nothing changed at all); one that existed (Evicted, or Failed earlier) is Failed with
  the refusal as its reason. Never left Loading.
- GET /ai/hive/canfit `&mayEvict=id1,id2` (`mayEvict=` empty = none) answers the plan first: `{ id, bytes, bytesSource, resident, fits, drops, needs,
  shortBytes, freeBytes, reclaimableBytes }` (`AiHiveDropPlan`); without it the AiHiveFit answer is unchanged.
- Gated by `hive-test` (CUDA, 90/90): (a) mayEvict [A] drops exactly A though B is the least recently used; (b) a load that would need B is a 409 with
  needs [B], nothing changed; (c) `[]` refused, then loads once it fits as is; (d) without mayEvict B is dropped as before (the red pair). Red-check with
  `mayDrop = _ => true`: (a), (b), (c) fail, (d) passes. `hive-unit` (CPU): the 400s, the 409 shape on a strict load with its new assignment removed, and an
  existing assignment refused for room staying Failed with the reason.
- The SpawnDev.Hive host adapter is built (below, "Hive M2 host"); Pin has no `mayEvict`.
- **Per-device budget (Hive finding F): done** (below). `ModelRegistry.SetBudgetAsync(bytes)` / `POST /ai/hive/budget {bytes}` (null clears) sets
  ModelResidency.BudgetBytes and trims idle models to it at once (reason Trimmed); a model in use or pinned stays, and every later load is placed
  within it (a strict mayEvict load past it is 409 model_room).
- **Load wait (done, fedfd92):** a request for an assignment still Loading waits for the load (409 only if it fails).

## Hive M2 host: SpawnDevAiHiveHost (Data, 2026-11-30; SpawnDev.Hive 0.2.3 on Swarm 0.2.7 / RTC 2.5.3)

Built in SpawnDev.AI.Hive (still the only project that references Swarm and Hive):
- **`SpawnDevAiHiveHost : IHiveSkillHost`** over the in-process Managed ModelRegistry (no HTTP hop). A skill is ONE model, fit mode Sum, keyed by the
  assignment id (`ModelRegistry.AssignmentIdAsync`; `ModelRefForAssignmentIdAsync` maps a directive's key back, trying each `+` so names with one still
  map). State: Resident assignments as Ready (bytes, requests in flight = leases minus the pin, last used on the node's clock, pinned), Loading ones as
  Loading at the planner's bytes, Failed ones in FailedSkills, Cached, the budget, QueueDepth = the registry's Active (the PEER's queue, finding B),
  measured seconds per request = the new per-pass `AiModelTelemetry.TotalMs` EWMA (the engine's GenerationStats.TotalMs). Load = the registry's mayEvict
  load (ids no longer assigned are dropped from mayEvict); a room refusal is Refused with needs. Unload / Pin / Unpin / Drain / Resume; Evicted forwards
  ModelEvicted. Changed on a load's first stage, its end, an eviction, an unload, a budget applied, pin, unpin, drain. CanServeLocally stays false.
- **Finding F fields:** DeviceId from the host app (`SpawnDevAiHiveHostOptions.DeviceId`; recommended `SpawnDevAiHiveHost.RecommendedDeviceId(acc)`:
  SHA-256 of the OS machine id and the accelerator identity, PCI location on CUDA); DeviceTotalBytes = the accelerator's memory unless the app sets the
  hive's part of it; DeviceFreeBytes = `CudaAccelerator.GetFreeMemory()` (cuMemGetInfo, every process, not clamped to the budget), else -1.
  `CreateAsync` applies the initial share (default half the device) to the residency before the first advert; SetBudgetAsync applies a share.
- **HiveChatRouter hive mode** (`new HiveChatRouter(node, skillFor, localRouter)`, `Bind(binding)` per session): `node.PickAsync` with one request id per
  request; a refusal (409/503/404) is `ReportStale` and a retry after a newer placement (never a permanent exclude); only a closed session is excluded;
  failover and resume as in static mode; a null route session is served in process through `HiveLoopback` (the same client, host and frames, no
  session). Static mode unchanged (hive-failover-unit / -test green).
- **Gates:** `hive-m2-unit` (CPU, 14 checks) and `hive-m2-test` (CUDA, 19 checks; Seven's M2 pattern with real models): see HiveM2Gate.cs.
- **Finding for ML (Tuvok):** `ModelResidency.TrimAsync` drops idle models while idle pool scratch counts as allocated; `MakeRoomAsync` reclaims idle
  scratch first (`ReclaimIdle`). A SetBudget whose share is above the models but below models + idle scratch can drop a model the share had room for.
  Not hit by the gates (hive-test reclaims before squeezing; the M2 shares leave room); asked of ML, not worked around here.

- **Browser hive member (next, design noted 2026-12-01):** a SharedWorker cannot hold WebRTC, so the hive member is the LEADING tab, elected
  with SpawnDev.Hive 0.2.9's `HiveTabLeadership(lockName)` (one tab per origin, with a "move it here" action), joined with
  `HiveMember.StartAsync` (connector + coordinator + HiveNode in one call; keeps newer registries via Swarm 0.2.11's RegistryVerifier.Accepted).
  It talks to the existing SharedWorker host (AiWorkerServer, one model set and one GPU queue for all tabs) over that worker's MessagePort.
  Non-leader tabs run locally and do NOT relay through the leader (agreed with Lore for SpawnGen: a relay copies every payload between tabs
  and loses work if the leader closes). Device key: SwarmKey.LoadOrCreateAsync over SpawnJS.Cryptography 2.2.0 (non-extractable, IndexedDB).
  A browser coordinator uses Swarm's default 6 s lease. Lease numbers (Seven, PLAN-Swarm "swarm-hidden-tab-lease" bench), RE-MEASURED 2026-12-02 on
  Swarm 0.2.3+ (a lease is renewed from the peers' heartbeats too): a hidden tab held L = 6 s for 10 min with no lapse, renewals median 2024 ms, p95
  2719 ms, max 3595 ms apart, least lease left before a renewal 2410 ms. One lost renewal leaves about 4 to 5.6 s, inside L = 6 s, so a hidden-tab
  coordinator DOES survive one lost renewal (the original "~3.6 s" note was right; an interim note here quoted the pre-fix 2970 / 5176 ms numbers
  and said it did not). Browser members still get a LOWER registry Priority than desktop ones, as a PREFERENCE, not a correctness requirement: a
  desktop coordinator is steadier (no throttled timers, about 1 ms RTT), so a desktop coordinates whenever one is up. HiveMember:
  DefaultLeaseDuration 6 s, 6 missed heartbeats (hidden-tab ping answers worst ~2.1 s apart: network events, not timers).
  The leader tab's IHiveSkillHost = a SpawnDevAiHiveHost variant backed by AiWorkerClient (directives -> the worker's /ai/hive/* routes, serving
  through its chat route), in SpawnDev.AI.Hive; no generic Hive-level proxy (agreed with Seven 2026-12-02). From Hive's code (Seven): each
  directive runs in its own Task.Run and is acked when the host call returns (a Load is also acked on receipt), a re-send while a call runs is
  de-duplicated, GetStateAsync only feeds adverts (on Changed and every 5 s), and a SetBudget ack updates the coordinator at once. The adapter
  MUST (1) raise Changed on every load / evict / budget / telemetry change, and (2) answer CanServeLocally SYNCHRONOUSLY from cached state
  (the router calls it inside Pick), never a MessagePort round trip.
- **Browser hive member: BUILT 2026-12-02 (Data).** In SpawnDev.AI.Hive, on SpawnDev.Hive 0.3.4 / Swarm 0.3.8:
  - `SpawnDevAiWorkerHiveHost` (IHiveSkillHost over `IAiFrameChannel`, which `AiWorkerClient` now implements): creating it puts the worker's registry in
    Managed mode and applies the initial share (default half of `DeviceTotalBytes`, which the app must give: a page cannot read its GPU's memory).
    Load = POST /ai/hive/load `{ id, mayEvict }` (victims filtered to current assignments, as the desktop host does), 409 model_room = Refused with
    needs; Unload = POST /ai/hive/unload `{ id }` (a 400 not_an_assignment_id is already gone: Ready); SetBudget = POST /ai/hive/budget; Pin, Unpin,
    Drain, Resume too. `Observe(node)` / `Announce(directive)`: a Load is announced to the worker (POST /ai/hive/expect) on the dispatching thread,
    before the node acknowledges it; the worker's port is FIFO, so a request routed in the gap waits for the load instead of a 409 (the in-process
    ExpectLoad, over the port). State = GET /ai/hive/state through the SAME mapping as `SpawnDevAiHiveHost` (extracted to `HiveHostMapping`).
    Contract (1): Changed after every directive, and from a poll (default 1 s, GET /ai/hive/state?cached=0, in-memory only) that compares what an
    advert is built from (assignments and states, resident ids, bytes, leases, last use, completed passes, TotalMs, budget, queue, draining; load
    progress left out) and raises on any difference: another tab's request, another kind's eviction, a budget, a load. `Refresh()` after each served
    request. Contract (2): `CanServeLocally` = every model of the skill assigned and Resident in the LAST state read, not draining; no call.
  - Server side (SpawnDev.AI.Server): `{ "id": assignment id }` bodies for load / pin / unpin / unload (`ModelRefForAssignmentIdAsync`; 400 with
    `code: not_an_assignment_id`), POST /ai/hive/expect `{ ids, end }` (ExpectLoad / EndExpectedLoad, synchronous up to the announcement),
    GET /ai/hive/state?cached=0; `IAiFrameChannel`; `AiFrameRelay` + `AiWireFrameTransport.RelayAsync` (a frame server's answer relayed onto
    another frame transport: the worker's "end" after a terminal frame dropped in the hive shape, never a second "end"); `HiveAiServerHost` serves
    by a router OR by a relayed channel (`HiveAiServe`). The relay queues frames the hive channel has not taken (the worker's callback cannot wait
    for Swarm credit): chat-sized frames, held in the tab.
  - `HiveSwarmBinding.Serve/ServeAndConnect(session, IAiFrameChannel)`, `HiveLoopback(IAiFrameChannel)`, `new HiveChatRouter(node, skillFor, worker)`.
  - `BrowserHiveMember`: `HiveTabLeadership` + `HiveMember.StartAsync` with the worker host; device key `SwarmKey.LoadOrCreateAsync` (non-extractable),
    the enrollment (root, hive id, registry, tracker), the kept registry and trust state in IndexedDB (`HiveBrowserStore`, database SpawnDev.AI.Hive),
    so the next leader tab is the same device; each session served by the worker through the relay and bound to its own hive-mode router; stops on
    `Releasing` before the lock moves. The worker stays Managed across a handover, so a resident model survives it. Non-leader tabs: untouched,
    they call the SharedWorker directly (no relay).
  - Gates (SpawnDev.AI.Hive.Gate): `hive-browser-unit` (model-free, 27 checks: a recording fake worker for the routes, bodies, acks, Changed on
    each outside change and not otherwise, CanServeLocally with the worker's port blocked; the real router over a CPU registry through
    `AiWorkerServer.FrameTransport` for the server half and the relay). Red-checked by removing each feature: the poll's Changed, a
    CanServeLocally that reads the worker, the mayEvict filter, the announcement, the expect route, the relay dropping the worker's "end", the
    cached=0 query: each fails its check. `hive-browser-test` (14 checks, ~40 s, RTX 4070, installed Chrome, fresh profile under bin-hive/):
    a desktop HiveMember (host null, Coordinator Priority 20) and the tabs' BrowserHiveMember (Coordinator Priority 10); the desktop coordinates;
    its request is placed on the browser (Load directive, the worker loads smollm2:360m-instruct-q8_0), served through tab A with the same greedy
    text as the same request made directly to the worker (non-streamed and streamed); tab B (not the leader) asks the worker directly: answered,
    the worker's telemetry moved, the leader and the hive carried nothing; tab A closes, B leads as the SAME device with the model still resident
    (no second Load) and serves the desktop's next request with the same text. 14/14 x6. Red modes, each failing its check: `--red priority`
    (browser Priority 30: it coordinates), `--red newkey` (tab B with another key: not the same device, no session), `--red relay` (B's request
    through the hive: the leader serves it). Where the first request's ~12 s goes (diagnostics in the gate's output): ~6-7.5 s cold download into
    the fresh profile (48-62 MB/s), ~1 s GPU load.
  - Findings, not worked around: (a) `HiveMember.StartAsync` builds the node inside, so a Load dispatched before the caller can call
    `Observe(member.Node)` is not announced (only the first moments of a membership; a 409 there is a stale report and a re-plan). A hook before the
    node starts (an `OnNode` option) would close it: Seven's call. (b) hive-m1-test 1 run in 4 after this work: `Hive_HostCloses_ClosesBrowserSession`
    saw the browser's session close as ChannelClosed when the host closed it (RemoteClosed or ConnectionLost expected): the race Swarm 0.3.8 fixed
    for the bulk channel, still seen on the browser client; the browser there is a plain client (HiveSwarmBinding.Connect), a path this work did
    not change. For Seven. (c) One hive-browser-test run's first request took 70 s (12 s in the other five); it came before the load diagnostics,
    so its cause is not attributed.
