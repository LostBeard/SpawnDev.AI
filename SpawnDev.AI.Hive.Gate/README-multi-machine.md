# Hive M2 across machines (`hive-m2-remote` + `hive-peer`)

The M2 scenarios of `hive-m2-test` (M2Scenarios in `HiveM2Shared.cs`), with the serving peers in their own processes on real machines. They meet
through a self-hosted WebTorrent-protocol tracker and exchange enrolment files through a shared folder.

| Role | Command | Where |
|---|---|---|
| Tracker | SpawnDev.RTC.ServerApp 2.5.3 (`ws://<LAN IP>:5590/announce`) | GATEGAMER |
| Coordinating client C | `hive-m2-remote` | Yoda |
| Serving peers | `hive-peer` (one process per peer, any machine) | GATEGAMER, Yoda, optionally Lore's NV1080 |

C holds the Swarm lease and plans (registry rank first, no host of its own). Every peer advertises the same `--device-id`. The client sets that
device's hive total (number of hosts x (large model + half the small one)), so an even share holds one model, not both. On different machines a shared
DeviceId is a test setting, not one physical card: it exercises the SetBudget shares (finding F) across the network.

## Scenarios and report

`TEST: ...|PASS/FAIL` lines, `TIMING:` per phase, `RTT C -> <peer>` (20 gate pings on each Swarm session), `BENCH failover:` (die file written to failover
detected, and to stream done), and `RESULTS: Failed: n` (also the exit code).

- **setup**: N peer keys for this run, the mesh (every member has a session to every other), everyone agrees C holds the lease, and one shared DeviceId.
- **(0) single-skill demand** (Seven's case): only the large model is asked for, so load spreading has nothing to separate. The hosts on the shared
  DeviceId must still get different budgets from SetBudget alone: the holder gets its held bytes plus an equal part of the free rest, the others only that
  part. Each budget is applied by a SetBudget directive and enforced by the residency.
- **(1)** both skills: placed, Load directives landed, greedy text identical to the direct router call, the two skills on two peers, shares applied.
- **(2)** a holder's own request is served by itself (in process); its request for the other skill goes to that skill's holder.
- **(3a)** a SILENT unload of the large model: the holder's adverts are frozen (gate-only `GateHost`), so the coordinator's placement is stale for
  certain (checked 2.5 s later, past two advert intervals). The request meets it: 409 from that peer, ReportStale, a newer placement, served with
  the same text (at least 2 sends, the first to the stale peer). The freeze ends when a request for that model reaches the peer.
- **(3b)** a normal unload (advertised at once): the request is served by a peer the NEWER placement names, with the same text. A separate check
  requires 1 or 2 sends. Whether the coordinator re-places before the request arrives is timing, and both counts are correct. More sends mean a peer
  refused under a placement made AFTER the unload. On Yoda 2026-11-30 (SpawnDev.Hive 0.2.5) this check failed in 5 of 6 runs, for a reason outside
  this repo: the coordinating client's router used a new placement (t1/42) at +136 ms, and the placed peer received that placement's Load directive at
  +137 ms, on the same session. So the peer held no assignment yet and answered 409, which costs a ReportStale, another plan and a resend. (3a) shows
  the same extra sends. The fix belongs in SpawnDev.Hive's coordinator, which must not make a placement routable before its Load directive is out.
- **(4)** mid-stream failover: C writes `die-<peer>` for a peer PROCESS holding a skill while the stream runs. The peer kills its own process (no goodbye).
  C detects the death (heartbeat: PeerUnresponsive, or ConnectionLost), resumes the stream on another peer, and checks the text against the direct call.
  The skill must be re-placed and the budgets must follow.
- **(5)** a last round on the survivors; no request lost; the surviving peers stop on the stop file and release their models.

Red-checks (`--red` on `hive-m2-remote`; the peers read it from `root.pub`):

| `--red` | Mutation | Must fail |
|---|---|---|
| `setbudget` | every host takes SetBudget and does not apply it | (0) and (1) share checks |
| `die` | the peers ignore their die file | (4) |
| `failover` | C's router does not fail over | (4) |

(3a) is red-checked with a mutation BUILD: HiveChatRouter (SpawnDev.AI.Hive) with its ReportStale calls removed must fail (3a). Revert after.

## Before the run (each machine)

1. The same SpawnDev.AI commit, built in Release:
   `dotnet build SpawnDev.AI.Hive.Gate -c Release` (in the repo folder). The exe is
   `SpawnDev.AI.Hive.Gate\bin\Release\net10.0\SpawnDev.AI.Hive.Gate.exe`. Run THAT exe, as the firewall section below explains.
2. The models in the local Ollama cache (`hive-peer` refuses to start without them, and C sizes them from its own cache):
   ```
   ollama pull smollm2:360m-instruct-q8_0
   ollama pull qwen3:1.7b-q8_0
   ```
3. The shared folder, readable and writable by every machine (for example a folder on Yoda shared as `\\YODA\hive-enroll`). Start each run with an
   empty folder, or at least without old `peers\*.pub` files (old ones carry an old run id and are ignored).

## The tracker (GATEGAMER)

In `SpawnDev.RTC\SpawnDev.RTC\SpawnDev.RTC.ServerApp` at the 2.5.3 release:
```
dotnet run -c Release --no-launch-profile
```
With no `ASPNETCORE_URLS` it binds `http://0.0.0.0:5590`; the announce URL is `ws://<GATEGAMER's LAN IP>:5590/announce`. Without
`--no-launch-profile`, `dotnet run` would apply launchSettings.json (`http://localhost:5590`, loopback only).

For a run on one machine, `SpawnDev.AI.Hive.Gate.exe hive-tracker` serves the same tracker (SpawnDev.RTC.Server's `UseRtcSignaling("/announce")`)
on `127.0.0.1:5590` (`--listen <ip>`, `--port <n>`).

## Commands

The client first or the peers first, either works: peers wait for `root.pub`, and the client waits up to `--wait-minutes` (default 15) for the keys.
In the commands below, `<tracker>` = `ws://<GATEGAMER LAN IP>:5590/announce` and `<dir>` = the shared folder as each machine sees it.

GATEGAMER (one peer; `--backend opencl` or `cpu` where there is no CUDA):
```
SpawnDev.AI.Hive.Gate.exe hive-peer --tracker <tracker> --enroll <dir> --device-id m2-net --name gategamer --backend cuda
```

Yoda (one peer, then the client; the client also runs `--local-peers k` in-process peers if wanted. Those advertise SpawnDev.AI's SpeedFactor 0.5, so
the planner prefers the peer processes, because the failover needs a peer process to kill):
```
SpawnDev.AI.Hive.Gate.exe hive-peer --tracker <tracker> --enroll <dir> --device-id m2-net --name yoda --backend cuda
SpawnDev.AI.Hive.Gate.exe hive-m2-remote --tracker <tracker> --enroll <dir> --expect 2
```

Lore's NV1080 (optional third peer: then `--expect 3`):
```
SpawnDev.AI.Hive.Gate.exe hive-peer --tracker <tracker> --enroll <dir> --device-id m2-net --name nv1080 --backend cuda
```

Red-check runs: the same, plus `--red setbudget|die|failover` on `hive-m2-remote`. Each run needs freshly started peers: a peer serves one run. It exits
on that run's stop file, on Ctrl+C, when a newer run's `root.pub` appears, or through its die file.

Peer options: `--name` (default the machine name; letters, digits, `-`, `_`; not `C`, `self` or `L<n>`), `--models a,b` (the models it must have; default
the run's two), `--device-total <bytes>` (default the run's), `--share-bytes <bytes>` (the budget it applies until its first share; default half the
device total), `--key-dir <folder>` (where its device key is kept; see Keys).

## The folder

```
<dir>\root.pub              the run (JSON): run id, the root owner's PUBLIC key, the device total, the red mode. Written by hive-m2-remote.
<dir>\peers\<name>.pub      a peer's PUBLIC device key for that run (JSON: run, name, key, machine, backend, pid). Written by hive-peer.
<dir>\registry.signed       the registry seq 1 the root signed (Swarm wire bytes). Each peer verifies it against root.pub's key.
<dir>\die-<name>            (content: the run id) that peer kills its own process immediately. Written by hive-m2-remote during (4).
<dir>\stop                  (content: the run id) every peer of that run stops cleanly. Written by hive-m2-remote at the end (and on Ctrl+C).
<dir>\peers\<name>.done     a peer's exit report (JSON: reason, models resident after dispose, VRAM before and after on its machine).
<dir>\logs\<name>.log       each peer's log (timestamped, the same lines as its console); logs\remote.log is the client's.
```

Every file is written under a temporary name and renamed into place, and every reader polls (250 ms for enrolment, 100 ms for die and stop) and skips a
missing, partial, locked or foreign file. Nothing compares file times, so the machines' clocks do not need to agree. Swarm's lease runs on each member's
own monotonic clock.

**Keys.** No private key ever goes in the shared folder.

- **Peer device key:** `SwarmKey.LoadOrCreateAsync` (SpawnDev.Swarm 0.2.10, over SpawnJS.Cryptography 2.2.0's key store) under the name
  `spawndev-ai-hive-peer-<name>`. By default it lives in the per-user store, `%LOCALAPPDATA%\SpawnDev.SpawnJS.Cryptography\Keys\ed25519\`
  (DPAPI-protected on Windows; owner-only files elsewhere), or in `--key-dir <folder>`. A peer keeps one identity across restarts.
- **A key folder inside the enrolment folder is refused**, so the private key can't land on the share.
- **Deleting the key:** remove that file, or call `SwarmKey.DeleteAsync`.
- **Root and client keys:** these live only in the `hive-m2-remote` process, so each run is a new hive whose registry enrols the public keys its peers
  publish.

**Trust.** The root's public key comes from `root.pub`, so whoever can write the shared folder decides which hive a peer joins. Keep the share private
to the test machines.

## Firewall (state only; no rule is created or changed by these tools, that is TJ's decision)

- **Tracker host (GATEGAMER):** inbound TCP 5590 to the tracker process (`SpawnDev.RTC.ServerApp\bin\Release\net10.0\SpawnDev.RTC.ServerApp.exe` under
  `dotnet run`, plus `dotnet.exe` if a rule is keyed to the host). Every other machine makes only outbound TCP connections to it.
- **Every machine running the gate (client or peer):** `SpawnDev.AI.Hive.Gate\bin\Release\net10.0\SpawnDev.AI.Hive.Gate.exe` needs:
  - outbound TCP to the tracker on port 5590;
  - outbound and inbound UDP to and from the other gate machines, on ports SIPSorcery picks at random on every interface (ICE checks, then DTLS and
    SCTP for the data channels).

  Windows Firewall rules are keyed by program PATH, so a Debug build (`bin\Debug\...`) is a different program from the Release exe.
- **Yoda as of 2026-11-30:** the Release exe path has two inbound Allow rules (TCP and UDP, Private and Public profiles), and Yoda's Ethernet network is
  Private.
- **What only the real run shows:** whether the inbound UDP the other machines send is let in. An ICE check that arrives before this side has sent
  its own to that address is unsolicited.
- **No STUN or TURN:** SpawnDev.RTC on the desktop uses no ICE servers by default, and these commands configure none. The peers connect over host
  candidates only, so every machine must reach the others' LAN addresses directly: same LAN or routed, no NAT between them.

## Dry run on one machine

All on 127.0.0.1, so no firewall rule is involved. Folder in a scratch directory:
```
SpawnDev.AI.Hive.Gate.exe hive-tracker
SpawnDev.AI.Hive.Gate.exe hive-peer --tracker ws://127.0.0.1:5590/announce --enroll <dir> --device-id yoda-dry --name pa
SpawnDev.AI.Hive.Gate.exe hive-peer --tracker ws://127.0.0.1:5590/announce --enroll <dir> --device-id yoda-dry --name pb
SpawnDev.AI.Hive.Gate.exe hive-m2-remote --tracker ws://127.0.0.1:5590/announce --enroll <dir> --expect 2
```
Three CUDA contexts share one card here, so the VRAM numbers in each `.done` file include the other processes. The real test is `nvidia-smi` after
every process has exited.
