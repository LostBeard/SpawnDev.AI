# Hive serving

SpawnDev.AI can serve as a peer in a [SpawnDev.Hive](https://github.com/LostBeard/SpawnDev.Hive): several machines and browser tabs pool
their GPUs, a coordinator places models on them, and a request goes to a peer that holds its model, with failover if that peer goes away.
The hive's own design (membership, coordinator lease, placement, the planner) lives in SpawnDev.Hive's `Plans/PLAN-Hive.md`. This page covers
the SpawnDev.AI side.

Design history and every finding: [`Plans/hive-m1-managed-residency.md`](../Plans/hive-m1-managed-residency.md).

## The pieces

| Piece | Where | Packaged |
|---|---|---|
| Managed residency: `ModelRegistry` on SpawnDev.ILGPU.ML's `ModelResidency`, the Load / Pin / Unload / Drain directives, a per-device budget, assignment state, planner telemetry | SpawnDev.AI.Server | yes (1.5.5) |
| The `/ai/hive/*` routes: GET `state` (`?cached=0`), `canfit`; POST `load`, `pin`, `unpin`, `unload`, `drain`, `resume`, `budget`, `expect` | SpawnDev.AI.Server (`AiApiRouter`) | yes (`expect`, `{ "id" }` bodies and `cached=0`: 1.5.6+) |
| The peer wire: `HiveAiClient`, `HiveAiServerTransport`, `HiveAiServerHost`, `AiFrameRelay`, `IAiFrameChannel` | SpawnDev.AI.Server | yes (relay and channel: 1.5.6+) |
| The protocol types: `HiveAiWire`, `AiWireFrame` headers, `resume_final_message`, `AiChat.Adapter` | SpawnDev.AI | yes (1.5.1) |
| The hive peer itself: `SpawnDevAiHiveHost` (desktop), `SpawnDevAiWorkerHiveHost` + `BrowserHiveMember` (browser), `HiveSwarmBinding`, `HiveChatRouter`, `HiveLoopback`, `HiveHostMapping`, `HiveBrowserStore` | SpawnDev.AI.Hive | yes (after 1.5.6): the only package that references SpawnDev.Hive / Swarm, so the others carry no hive dependency |
| Every hive gate | SpawnDev.AI.Hive.Gate | no |

Current dependencies of SpawnDev.AI.Hive: SpawnDev.Hive 0.3.18-local.5, SpawnDev.Swarm 0.3.26-local.4, SpawnDev.RTC 2.5.29-local.10.

The routes are off unless the host sets `AiApiRouter.AllowHiveDirectives` (1.6.0+). What another member may ask over the peer wire is `HivePeerRoutes`: chats, embeddings, the lists of models and
`/ai/artifacts/{id}`. Everything else is an unknown route to it, the `/ai/hive/*` routes too. `HiveAiServerHost.Allows` changes that; a `HiveLoopback` lets everything pass, as both of its ends are this program.
A program that answers routes of its own over the hive has to name them, before the session starts. Without it the other side gets a 404 "unknown route":

```csharp
binding.Host!.Allows = (method, path) => HivePeerRoutes.Allows(method, path) || method == "POST" && path is "/my/offer" or "/my/work";
```

## Desktop peer

`SpawnDevAiHiveHost : IHiveSkillHost` drives the in-process Managed `ModelRegistry` (no HTTP hop).

- A skill is one model (fit mode Sum), keyed by its assignment id (`ModelRegistry.AssignmentIdAsync`).
- `DeviceId`: use `SpawnDevAiHiveHost.RecommendedDeviceId(accelerator)` (the OS machine id plus the accelerator identity).
- `DeviceFreeBytes` is CUDA's free memory for the whole device; other backends report -1.
- `CreateAsync` applies the initial share (half the device by default) before the first advert.

`new HiveChatRouter(node, skillFor, localRouter)` routes requests by the hive's placement.

- A refusal (409, 503, 404) reports the placement stale and retries after a newer one.
- A closed session fails over, resuming the stream with `resume_final_message`.
- A request placed on this device is served in process through `HiveLoopback`.

## Browser peer

A SharedWorker cannot hold WebRTC, so the hive member is the **leading tab**.

- `BrowserHiveMember` elects it with `HiveTabLeadership`, one per origin.
- It joins with `HiveMember.StartAsync`.
- It serves through the existing SharedWorker (`AiWorkerServer`: one model set and one GPU queue for every tab) over the worker's MessagePort.

`SpawnDevAiWorkerHiveHost` turns hive directives into the worker's `/ai/hive/*` routes. Its contract with the hive:

1. It raises `Changed` after every directive, and from a 1 s poll of `GET /ai/hive/state?cached=0` that notices outside changes.
2. It answers `CanServeLocally` synchronously from the last state it read, never with a port round trip.

What makes the next leader tab the same device:

- The device key is `SwarmKey.LoadOrCreateAsync`: non-extractable, kept in IndexedDB.
- The enrollment and the kept registry are in `HiveBrowserStore`.
- The worker stays Managed across a handover, so a resident model survives it.

The page must give `DeviceTotalBytes`, because a page cannot read its GPU's memory.

Non-leader tabs call the SharedWorker directly and relay nothing (agreed with Lore for SpawnGen).

Browser members get a lower registry Priority than desktop ones (10 against 20). That is a preference, not a correctness requirement: a hidden tab
does hold Swarm's 6 s coordinator lease (re-measured by Seven on Swarm 0.2.3+).

## Gates

Run from the repo root: `dotnet run --project SpawnDev.AI.Hive.Gate -c Release -- <gate>` (or `SpawnDev.AI.ServerHost` for the first four).

| Gate | Needs | Checks (last green) |
|---|---|---|
| ServerHost `hive-unit` / `hive-test` | CPU / CUDA | Managed mode, directives, routes (hive-test 96/96) |
| ServerHost `hive-transport-unit` / `hive-transport-test` | CPU / CUDA | the peer wire (42/42) |
| ServerHost `resume-test` | CUDA | `resume_final_message` (63/63) |
| `hive-swarm-unit` / `hive-swarm-test` | CPU / CUDA | the Swarm binding (40 / 53) |
| `hive-failover-unit` / `hive-failover-test` | CPU / CUDA | static-mode failover, cancel, resume (12 / 20) |
| `hive-m2-unit` / `hive-m2-test` | CPU / CUDA | the hive-mode router and host, Seven's M2 pattern with real models (15 / 26); red modes `--red ...` |
| `hive-m2-remote` + `hive-peer` + `hive-tracker` | 3 machines | the 3-machine M2 run (28/28; start the coordinator first; tracker `ws://<host>:5590/announce`) |
| `hive-browser-unit` / `hive-browser-test` | CPU / RTX + installed Chrome | the browser member (27 / 13); red modes `--red priority`, `newkey`, `relay` |
| `hive-m1-test` | CUDA + Chrome | desktop and browser in one hive (14/14) |

Last full run: 2026-12-02 on Swarm 0.3.10 / Hive 0.3.5, all green. Every gate prints `TEST: name|PASS|FAIL` lines and `RESULTS: Failed: N`.

## Known limits

- Desktop SpawnDev.RTC (SIPSorcery) liveness: a pc that fails without the far side's ABORT is detected by Swarm's heartbeat (6 s by default),
  not by the channel. Since Swarm 0.3.10 a heartbeat or receive loop that dies closes the session as `LoopFailed` rather than silently.
- `ModelResidency.TrimAsync` counts idle pool scratch as allocated, so a budget between "models" and "models + idle scratch" can drop a model
  the budget had room for. Asked of SpawnDev.ILGPU.ML; the gates do not hit it.
