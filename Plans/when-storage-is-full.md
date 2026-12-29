# When the storage for models is full

**PROPOSAL, 2026-12-29. Nothing is built, and nothing is decided until everyone it touches has agreed:** ML (Tuvok), SpawnGen (Lore), BrainSpawn (Worf), hive (Seven), engine and demos (Data), and TJ.

## What TJ wants (2026-12-29)

- **SpawnGen:** the user has decided to run a workflow, so it makes room for the models it needs or streams them, without asking about each of many models. Something like today's behaviour; open to a better way.
- **BrainSpawn:** users choose their models themselves, so by default it asks what to do.
- **Hive:** a device that loads a model for another one may be unattended. The question probably belongs on the device that asked, as the user is there.
- **A setting:** "delete the one unused for the longest" or "always ask".
- It touches SpawnGen, BrainSpawn and all demos, so it is planned together first.

## Today (read in the code)

- **Browser:** when a write is refused, ML removes other entries, partial downloads first, then complete ones, the longest unused first. Entries used since the page was opened stay. If all of that wouldn't be enough, nothing is removed. A load then streams the model without storing it; a pull fails.
- **Nobody is told.** Only the console has a line.
- **It goes by files, not by models.** Of a model in several files, one can be removed and the rest stays, of use to nobody.
- **Desktop:** nothing is ever removed. The download fails when the disk is full.

## Proposal

### 1. ML offers, the app decides

ML gets one setting for what happens when there is no room:

| Setting | What it does | For whom |
|---|---|---|
| **Make room** | Today's way: the longest unused goes, or the model is streamed | SpawnGen, demos. Stays the default, so nothing changes for anyone who sets nothing |
| **Ask** | Calls the app with what is needed and what could go, waits for the answer | BrainSpawn |
| **Never remove** | Ends with "no room" | whoever wants that |

The app gets: the bytes that are missing, and the candidates with size and last use. It answers with what may go, or "stop", or, for a load, "use it without storing it".

### 2. By models, not by files

The files of a model go together or not at all. ML knows files; which of them belong to one model is known by the engine (SpawnDev.AI) and by SpawnGen. So the app may hand ML the groups. A file that two models share goes with the last of them.

### 3. What never goes, under any setting

What is loaded or being read, in this tab or another; what is being downloaded; the old version while an update runs; what this session or this workflow needs.

### 4. The user hears of it

Under "make room" too: afterwards, quietly, one line such as "Removed X (4 GB), unused since October, to make room for Y". Nobody has to click, but nobody has to wonder either.

### 5. Asked early

Where the size is known before the first byte, the question comes then and not after 30 GB. The disk can still fill up on the way; what has come stays while the question is open.

### 6. BrainSpawn's setting

"When there is no room for a model": **always ask** (default), or **remove the model unused for the longest**. It belongs to the device whose storage it is. Perhaps a mark "keep" on single models, which then never go by themselves.

### 7. In a hive

1. The device without room looks at its own setting. With "remove the longest unused" it does that and tells the asking device what it did.
2. With "always ask", the question goes to the device that asked, with the name of the device that has no room, and the user answers there. A question on the full device itself is shown as well when a page is open there; the first answer counts.
3. **No answer, or the asking device is gone: nothing is deleted.** The request ends with "no room on <device>", and another device of the hive can take it.
4. **Who may answer?** Deleting is more than asking a question. Proposal: only a device whose owner may also manage the full device; for anyone else the answer is "no room on <device>", without a list of what lies there. How the hive tells these apart is Seven's and Worf's to say.

## Questions

- **Tuvok:** does one setting with a call to the app fit into the downloader and into `RangeStreamModelSource`? Can a download wait for an answer for minutes without losing its connection's work?
- **Lore:** is "make room, and say so afterwards" right for SpawnGen? What about the models of the workflow that is open, and of saved ones? Is streaming good enough, or would you rather ask when a model would have to be downloaded again each time?
- **Worf:** default, setting and the mark "keep": right for the Models page? A chat's download checks no room today when the user agreed earlier; it would go the same way as the others.
- **Seven:** can a request that is under way carry a question back to the asking device, and what happens to it when that device goes? Which right separates "may use my models" from "may delete my models"?
- **TJ:** the default for the hive when nobody answers (proposed: delete nothing), and the setting's place (proposed: each device its own).

## Order, once agreed

1. ML: the setting, the call, groups of files, the report of what went. Default as today.
2. SpawnDev.AI: groups by model, the question as a frame of a pull, a load and an update, the answer as a route.
3. BrainSpawn: the question, the setting. SpawnGen and the demos: the quiet line.
4. Hive: the question to the asking device.
