# Updating a downloaded model

TJ's wish of 2026-12-28 (PLANS.md, row 7). Unsloth replaced its Qwen 4 files under the same names and sizes, and nothing said so. State: the question whether there is a newer version is answered (12-31; `update-test` on the desktop and `ModelUpdateTests` in Chrome pass); the update itself is not begun.

## What the user gets

1. A sign beside a model that is here and has a newer version, and the question whether to fetch it.
2. The update with progress and a stop. The old version answers until the new one is complete and checked, and stays when the update fails or is stopped.
3. When nobody can say whether there is a newer version: that, and an offer to check the file that is here once.

Nothing is fetched or replaced without the user's word. Nothing is asked of a host unless the page asks for it.

## What BrainSpawn does until then (Worf, 2026-12-31)

Its Models page only says that a newer version is available, and that the one that is here keeps working. It has no update button: delete, then pull would leave the user without a model when the download fails. This plan is what
BrainSpawn needs next from SpawnDev.AI. Tested there on 1.8.1-local.8 (desktop): same, newer, unknown and checked, not here, and delete with pull.

Seen there once: just after a download is reported complete its file is still open for a moment, and a question for updates at that moment left the model out. The question has to wait for it or name the model as unknown.

## Who does what

| Part | Where | State |
|---|---|---|
| Is a stored file the published one: `CheckForUpdatesAsync(repo, files)` with Same, Newer or Unknown and the reason | ML (Tuvok) | in 5.8.89-local.13 |
| Hash a stored file once and record it: `HashStoredAsync(repo, file, progress)` | ML (Tuvok) | in 5.8.89-local.13 |
| A new version beside the old one, then the switch in one record | ML (Tuvok) | open |
| One answer for a whole model, its two routes (`updates`, `check`) and the worker client | here | written 12-31: [the routes](../Docs/protocols.md#a-newer-version-of-a-model), `update-test`, `ModelUpdateTests` |
| The update: progress, stop, going on, several models at once (`bytesHere`, `also`) | here | open, waits for ML's switch |
| The sign, the question, the words | BrainSpawn (Worf) | open |

## A model is more than one file

It can be cut into several files, have a part that sees, and come from Hugging Face, our mirror or Ollama. One answer for all of it:

- **newer** when any of its files is newer;
- else **unknown** when any of them is unknown, with the first reason;
- else **same**.

Only the newer files are fetched. The part that sees counts only when it is here. It is shared by the quantizations of a repository, and nobody guarantees that an old model file works with a new part that sees. So models that share a changed file are updated **together or not at all**: the answer names all of them with the bytes of all, the user says yes to that, and one switch covers their files. One of them whose version is unknown is checked first.

**Small files:** Hugging Face publishes a sha256 for large files only. A model with a small file beside it (the tokenizer of an embedding or voice model) can therefore be "unknown" for good, unless something else of it is newer. Its list
has another hash for those files (git's own, sha1 over a header and the file), which ML could compare: a question for Tuvok.

**Ollama:** every file is checked against the manifest's digest after its download and recorded with it, so this needs nothing from ML: ask for the manifest of the same tag again and compare. Only the file of the model counts. A changed template or licence in the manifest is no reason for a download, as this engine doesn't read them.

## Routes

- `GET /ai/models/updates?name=...` (without a name: all that are here). For each model: `state`, `why`, `bytes` to fetch, `bytesHere` (what an update that was stopped has left of them), `published` (the latest date of the newer files; left out when the host doesn't say), `files` (name, state, bytes, bytesHere, published), `also` (the models that are updated with it; their bytes are counted). Models of one repository are asked for in one call.
- `POST /ai/models/check { name }`: hashes the files whose version is unknown. Frames with progress like a pull's; the last one is the answer of the route above.
- `POST /ai/models/update { name }`: the frames of `/api/pull`, so that a page shows it with what it has. Ends with an error when there is nothing newer or the store is full. Goes on from `bytesHere` when the published hash is still the one that was begun; else it begins anew.
- `DELETE /ai/models/update { name }`: throws away what a stopped update has left. The version that is here stays.
- `/api/pull` stays as it is: for a model that is here it does nothing. (Ollama's own client fetches the new version with it. Whether ours should too is a question for later: today a pull never replaces anything.)

All three follow the rules of the pull: who may change models, hidden models, and stopping by ending the request.

## Room on the disk

Old and new lie side by side until the switch, so an update needs the size of the newer files free, not the difference. `RefusePull` is asked with that number before the first byte, less `bytesHere`. It may refuse only where the free space is a known number, as on the desktop. The browser's figure is an estimate, and an estimate warns but never forbids (TJ's rule): the page warns there, the update tries, and when the store really is full it ends with that as the reason and the old version stays.

An update never removes a complete model to make room, neither another one nor the old version of its own. (A normal download in the browser does today when the storage is full: the longest unused first, none that was used since the page was opened. Whether that is right for a download that a user asks for is a question for TJ.)

## While it runs

- A chat goes on with the old version, also one that is loaded in the meantime.
- A load asks once which version counts and opens all its files by that, the part that sees included. Today `HubModelProvider` opens one file after another, and a switch in between would give a model that is half old and half new. ML gets a call for all files of a load (Tuvok sends its shape first); `LoadAsync` and `OpenVisionAsync` change to it.
- The old files go when their last reader closes them (ML, other tabs too). Until the model is unloaded, both versions take up room: the old one counts as used.
- After the switch the loaded model is still the old one. It is put out of memory when no answer runs, and the next question loads the new one. The state that the engine keeps between answers goes with it.
- Two tabs, or a pull and an update at once: one update for each file, the second joins or is refused with the reason.
- What was measured for the old version (memory needs, settings) is asked again; the user's settings stay.

## Tests

With a host of our own in the test, that gives another file under the same name:

- same, newer and unknown, for one file, several files, with the part that sees, and from Ollama;
- the old version answers during the update, the new one after it;
- stopped in the middle, the page closed, the host gone, the store full: the old version answers, what has come stays, and the next update goes on from it;
- the store full with other models in it: none of them is gone afterwards;
- the published hash has changed meanwhile, or the file is damaged: begun anew, never put together from two versions;
- thrown away: nothing of the new version is left, the old one answers;
- the program ends between the last byte and the switch: afterwards one whole version is here;
- two updates of one model at once;
- a load that begins right before the switch: every file of one version;
- two quantizations with one part that sees: both new, or both old;
- in Chrome, Firefox and Safari, as their stores differ.

## Settled with Tuvok (2026-12-29)

- One switch covers a list of files: one record is replaced as a whole, and only when every new file is complete and hashed.
- A reader keeps its old file until it closes it. ML removes the file after the last one; what is left when a program ends goes at the next start.
