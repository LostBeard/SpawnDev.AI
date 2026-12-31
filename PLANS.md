# SpawnDev.AI: plans

What TJ asked for, with date and state. Read it at the start of a session, add a new wish the same day, go through it before each release.
Collected on 2026-12-28 from `todo.md`, from TJ's messages to Data since 2026-10-13, and from what Worf passed on. Older wishes may be missing: add them when they turn up.

## Priority (TJ, 2026-12-28)

**BrainSpawn and the stack it runs on come first, then SpawnGen, then everything else.** These two can show how powerful and useful the SpawnDev stack is, if we do it right.

- Full support for the popular models, with the best performance we can give them. Only quality comes before performance.
- User interface, ML and P2P: professional and jaw-droppingly powerful. Nothing sloppy.
- What makes the stack unique: no Python, and no native dependencies like llama.cpp.
- Some of the older wishes may still apply, but they wait behind this.
- **No releases (TJ, 2026-12-29, to Tuvok):** "I don't want anyone releasing anymore nuget.org packages until we have everything ready for BrainSpawn to run with FAST engines on our supported models." BrainSpawn doesn't get one either until much more of the planned work is in. Packages between us go through the local feed. Fast engines come first; rows 7 and 8 below wait behind them.
- **What counts as fast enough (TJ, 2026-12-29).** Desktop: "Unsloth Desktop is what we are usign as a bar and it uses lamma.cpp. I would also accept ollama as the bar." Browser (to Worf): "for the browser, the bar is our own desktop speeds. we try to get as close to that as possible. our desktop code gets faster, our browser code should also get faster". Same PC and card, same model file, same context. The numbers are kept in one table in SpawnDev.ILGPU.ML: `Plans/fast-enough-2026-12-29.md`.

## What BrainSpawn needs from here (Worf, 2026-12-28), most important first

| | What | State |
|---|---|---|
| 1 | Stable 1.8.0 with ILGPU 5.4.102 and ML 5.8.88 | **Out** (12-29) |
| 2 | The worker in the browser: budget, settings, `RunInfo`, for Qwen 4 in the page | Works, tested in a browser (12-28). Qwen 4 Q2 in the page on an RTX 2060: writing went from about 2 to 4.1 to 7.0 tokens/s, a short follow-up from 9.6 to 13.1 s down to 3.5 to 5.4 s (Lore). In 1.8.0 a tab's workers read for the shared engine (7.3 ms instead of 23 to 25 for 40 ranges; Lore measures Qwen 4 with it). Before that: with the engine in a tab's dedicated worker instead of the shared one it writes about 28 % faster (last answer 7.9 to 10.0 tokens/s, first 4.1 to 5.3; Lore, 12-28), and an isolated page (COOP/COEP) adds almost nothing. On an isolated page the browser copies what a tab reads for the shared engine, and the gain is gone (`tools/browser-probes/port_probe.js`). First comes the warm-up (`WarmAsync`), which BrainSpawn does not call yet. |
| 3 | Pictures in a chat: a message that carries them, the mmproj file downloaded and deleted with its model, the Ollama and OpenAI routes | **Works, in 1.8.0** (12-28: Gemma 4, Qwen3.5, Inkling 2 on CUDA, Qwen3.5 0.8B in a browser; [what is open](Plans/pictures-in-a-chat.md)) |
| 4 | Chat memory that grows with the chat, for 256K on a 12 GB card | Waits for ML |
| 5 | Which files are no chat models | `LocalModels.IsHelper` is public in 1.8.0 |
| 6 | Search with orders, and more about each repository. TJ, 12-28: "The model search page will also need filters and sorting options" | Works (12-28): `HubSort` with five orders, `HubRepo.Created`, `TrendingScore`, `License`, `HasVisionPart` |
| 7 | Update a downloaded model (TJ, 12-28, through Worf: Unsloth replaced its Qwen 4 files under the same names and sizes, and nothing said so) | **The check is built (12-31), the update is planned: [Plans/updating-models.md](Plans/updating-models.md).** `GET /ai/models/updates` says for each model whether there is a newer version, `POST /ai/models/check` finds out for one whose version nobody recorded; both work on the desktop (`update-test`) and in Chrome (`ModelUpdateTests`). The plan for all of it: a check without a download: would a download bring something else than what is here (yes, no, unknown), with date and size. An update with progress and stop: the old files answer until all new ones are complete and checked. Both for models in several files and for the part that sees. The check asks the place that the download would use. Today a pull of a model that is here does nothing. Recording what a browser downloaded, and keeping two versions of a file side by side, is ML's part (to be settled with Tuvok) |
| 8 | When the storage for models is full (TJ, 12-29): SpawnGen makes room or streams, much as now, without asking about many models; BrainSpawn asks the user by default, with a setting "delete the longest unused" or "always ask"; in a hive the question goes to the device that asked, as the other may be unattended | **Agreed by all and TJ on 12-29, not built yet; ML begins: [Plans/when-storage-is-full.md](Plans/when-storage-is-full.md)** |
| 9 | "Automatic" as the length of a chat in the browser: it grows with the chat, and the page learns how far, when a chat is too long, when the model is loaded again, and when there was no memory (Worf, 12-29) | **Works** (12-29), in no release: `ModelRegistry.GrowsWithTheChat`, `length-test`, and tested in Chrome and in BrainSpawn (Worf). Without the second load once ML can enlarge the store itself |
| 10 | Model files from a device of the same hive instead of from Hugging Face | **Not started; waits behind the speed work.** The transfer is there: `HiveMember.Files` in SpawnDev.Hive 0.3.18. Measured by Seven on 12-29 from a laptop on Wi-Fi (433 Mbit/s) to a desktop on cable: 21.7 MB/s, from memory to memory; a short message beside it took 46 ms instead of 7. To do here: ask the hive's devices before the download, check the file's sha256, go on from Hugging Face when the device leaves, and measure it with the disk included |
| 11 | Answers in a form that a program asks for: JSON, JSON by a schema, tool calls that cannot be broken | **JSON and JSON by a schema: in 1.8.1-local.7, over all protocols (`Docs/protocols.md`, "Answers in JSON"), on ML 5.8.89-local.10. `format-test` is right on all 9 models of the bar (42 checks each), `JsonAnswerTests` in Chrome; a form costs 0 to 4 % speed.** Tool calls: not planned, for the reason at the end of this row. **Counted on 12-30** (`tool-count`, 8 models of 360M to 4B, 960 calls): 489 right. Gemma 3 4B, Ministral 3 3B, Qwen3 and Qwen2.5 Coder get 41 to 49 of 60 right; much of the rest is the right call in a slightly wrong notation (Qwen2.5 1.5B doubles the braces, Llama 3.2 3B writes numbers as text). ML reads those since 5.8.89-local.7: 673 right (Qwen2.5 1.5B 4 -> 54 of 60, Llama 3.2 3B 2 -> 45). What is left are wrong values in calls that fit the schema, so leaving out tokens would help tool calls of SmolLM2 360M alone: not planned. (That count is also why the form leaves calls of tools alone.) Wish of 12-31 (Worf, for BrainSpawn): a model cannot name a tool that was not offered. Qwen2.5 1.5B with six tools called `translate`, which nobody gave it (1 of 30 questions). |
| 12 | Pictures without a wait ([Plans/read-a-picture-ahead.md](Plans/read-a-picture-ahead.md); Worf, 12-29, for BrainSpawn): when a picture is attached, one call reads it, and the prompt up to and including it, while the user types; the question then reads only its own words | **Built on 12-29** (`ReadAheadAsync`, `ahead-test`), in no release; the same for an old chat that somebody goes on with (Lore and Worf, 12-29). A picture that is looked at can be stopped since ML 5.8.89-local.4. Open: the times on small devices (Lore and Worf measure) |
| 13 | Music from a description and lyrics (TJ named Music on 12-29 as something Unsloth has and BrainSpawn needs; passed on by Worf) | **Not started; behind the speed work and row 12.** SpawnDev.ILGPU.ML has the model: ACE-Step 1.5 turbo (`AceStepGenerator`, MIT, its Plans/ace-step-1.5-2026-11-16.md). Wanted: an engine like `AiVideoEngine`: description, lyrics with section tags, seconds, seed, later a song to change; stereo at 48 kHz, progress for each step, stop, load, evict, needed bytes; the files with their sizes; whether it runs in a browser. About 10 GB with the code LM (3.7 of it), so the first question is how it sounds without that. |
| 14 | Gemma 4 writes faster with the small model that drafts for it (Google's `mtp-*.gguf`, 93 to 490 MB; ML has it since 5.8.89-local.4, Tuvok) | **On the desktop in 1.8.1-local.3 (12-29).** E2B on an RTX 4070: code 171 -> 298 tokens/s, prose and German 2 to 5% slower. Found beside a model, brought by a pull, loaded on CUDA when the whole model has room beside it (`DraftPart`, `HubModelProvider.BringsDraftModels`, check `draft-test`). 26B-A4B and 31B are not measured. **In a browser on an RTX 40 since 12-31** (data/json-form 3d9f79d, ML 5.8.89-local.15): a pull brings the file, `DraftModelTests` in Chrome on the RTX 4070: E4B writes a program at 142 tokens/s instead of 97, a text at 92. ML after local.15 (a9bfcff4) measured on its own: 174 and 97. |

## Wishes

| Date | Wish | State |
|---|---|---|
| before 11-27 (`todo.md`) | Hands-free voice chat: speech to text, text to speech | Built: endpointer, recogniser and voices are in the worker and the demo |
| 11-06 | Demo: after a reply the message box has the focus again, no click needed | in, with a check of its own (`tools/check-composer-focus.cs`) |
| 12-21 | Check that we support RAG at some point (said to Tuvok, about ML) | **Open.** Embeddings are served (`/api/embed`, `/v1/embeddings`); storing and finding documents is not there |
| 12-21 | Qwen 4 35B-A3B from our own library, as well as in Unsloth: 23 tokens a second, 256K context, 12 GB card | Runs on the desktop through ML. Settings for it come with 1.8.0 |
| 12-25 | Models with a non-commercial licence are fine, also as the default | holds |
| 12-28 (through Worf) | BrainSpawn: the user chooses context, precision, memory for experts and drafts | On the desktop in 1.8.0-local.1. For the browser written, not run in one yet |
| 12-28 (through Worf) | Qwen 4 in BrainSpawn's page | **Open.** It runs on brain.spawndev.com with 1.7.0, but at about 2 tokens/s, and a short second question waits 9 to 13 s (Lore, RTX 2060 12 GB, one run). On ML's own page it wrote 8 to 9 tokens/s with a pool of 6,950 MB. In 1.8.0 the worker measures the memory of the device; to be tried in a browser, then the 9 to 13 s |
| 12-28 (through Worf) | An estimate of memory may warn, never forbid or shorten | On the desktop so. The browser's fixed 6.3 GB is only a start value in 1.8.0 |
| 12-26 (said to Lore) | Qwen 4 on public pages, likely also in the demo of SpawnDev.AI | **Open.** Follows Qwen 4 in the browser |

## From older sessions: may no longer apply

Found on 2026-12-28 while going through old sessions. Plans change: ask TJ before starting on one, then move it up or delete it.

| Date | Wish | State |
|---|---|---|
| before 11-27 (`todo.md`) | Animated avatar, face, characters | **Open in part.** The group chat has characters with a voice each and a moving body in the shape of the Reachy Mini; no face, and no other body |
| 11-06 (said to Tuvok) | Real speed figures against Ollama | No comparison in the README |
