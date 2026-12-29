# Updating a downloaded model

TJ's wish of 2026-12-28 (PLANS.md, row 7). Unsloth replaced its Qwen 4 files under the same names and sizes, and nothing said so. State: plan, nothing built.

## What the user gets

1. A sign beside a model that is here and has a newer version, and the question whether to fetch it.
2. The update with progress and a stop. The old version answers until the new one is complete and checked, and stays when the update fails or is stopped.
3. When nobody can say whether there is a newer version: that, and an offer to check the file that is here once.

Nothing is fetched or replaced without the user's word. Nothing is asked of a host unless the page asks for it.

## Who does what

| Part | Where | State |
|---|---|---|
| Is a stored file the published one: `CheckForUpdatesAsync(repo, files)` with Same, Newer or Unknown and the reason | ML (Tuvok) | written, not built or tested |
| Hash a stored file once and record it: `HashStoredAsync(repo, file, progress)` | ML (Tuvok) | written, not built or tested |
| A new version beside the old one, then the switch in one record | ML (Tuvok) | open |
| One answer for a whole model, the routes, progress and stop, the worker client | here | open |
| The sign, the question, the words | BrainSpawn (Worf) | open |

## A model is more than one file

It can be cut into several files, have a part that sees, and come from Hugging Face, our mirror or Ollama. One answer for all of it:

- **newer** when any of its files is newer;
- else **unknown** when any of them is unknown, with the first reason;
- else **same**.

Only the newer files are fetched. The part that sees counts only when it is here. It is shared by the quantizations of a repository, so its update changes the others too: the answer names them.

**Ollama:** every file is checked against the manifest's digest after its download and recorded with it, so this needs nothing from ML: ask for the manifest of the same tag again and compare. Only the file of the model counts. A changed template or licence in the manifest is no reason for a download, as this engine doesn't read them.

## Routes

- `GET /ai/models/updates?name=...` (without a name: all that are here). For each model: `state`, `why`, `bytes` to fetch, `files` (name, state, bytes), `also` (other models that share a file). Models of one repository are asked for in one call.
- `POST /ai/models/check { name }`: hashes the files whose version is unknown. Frames with progress like a pull's; the last one is the answer of the route above.
- `POST /ai/models/update { name }`: the frames of `/api/pull`, so that a page shows it with what it has. Ends with an error when there is nothing newer or no room.
- `/api/pull` stays as it is: for a model that is here it does nothing. (Ollama's own client fetches the new version with it. Whether ours should too is a question for later: today a pull never replaces anything.)

All three follow the rules of the pull: who may change models, hidden models, and stopping by ending the request.

## Room on the disk

Old and new lie side by side until the switch, so an update needs the size of the newer files free, not the difference. `RefusePull` is asked with that number before the first byte. In the browser it is the same question as for a download.

## While it runs

- A chat goes on with the old version, also one that is loaded in the meantime.
- After the switch the loaded model is still the old one. It is put out of memory when no answer runs, and the next question loads the new one. The state that the engine keeps between answers goes with it.
- Two tabs, or a pull and an update at once: one update for each file, the second joins or is refused with the reason.
- What was measured for the old version (memory needs, settings) is asked again; the user's settings stay.

## Tests

With a host of our own in the test, that gives another file under the same name:

- same, newer and unknown, for one file, several files, with the part that sees, and from Ollama;
- the old version answers during the update, the new one after it;
- stopped in the middle, the host gone, a damaged file, no room: the old version answers and nothing is left over;
- the program ends between the last byte and the switch: afterwards one whole version is here;
- two updates of one model at once;
- in Chrome, Firefox and Safari, as their stores differ.

## Open

- For ML: does the switch cover several files at once? A model cut into parts must never be half old and half new.
- For ML: what does a reader do that has the old file open at the moment of the switch, and when is the old file removed?
