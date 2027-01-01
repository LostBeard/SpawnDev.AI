# SpawnDev.AI.Hive

SpawnDev.AI as a peer of a [SpawnDev.Hive](https://www.nuget.org/packages/SpawnDev.Hive): several machines and browsers serve one set of models
together, with the hive deciding which peer holds which model.

- **`SpawnDevAiHiveHost`** - SpawnDev.AI's `IHiveSkillHost`: the hive's Load / Pin / Unload / Drain and budget directives go to a
  `ModelRegistry` in Managed mode, which loads, evicts (strict `mayEvict`) and reports what it holds.
- **`HiveSwarmBinding`** - the hive transport: SpawnDev.AI's requests and replies over an authenticated
  [SpawnDev.Swarm](https://www.nuget.org/packages/SpawnDev.Swarm) session (WebRTC data channels, desktop and browser).
- **`HiveChatRouter`** - an app's requests routed by the hive's placement, with failover: a stream cut off by a peer that dies resumes on
  another peer where it stopped (`resume_final_message`).

SpawnDev.AI.Server itself has no hive dependencies; this package adds them. See the
[SpawnDev.AI repository](https://github.com/LostBeard/SpawnDev.AI) for the gates (`SpawnDev.AI.Hive.Gate`) and the multi-machine setup.

## Licence

MIT. It depends on SpawnDev.RTC, which contains SIPSorcery on the desktop: [its licence](https://github.com/LostBeard/sipsorcery/blob/HEAD/LICENSE.md) is BSD-3-Clause with additional restrictions, on where and for what it may be used. Please read them before you ship an app with this package.
