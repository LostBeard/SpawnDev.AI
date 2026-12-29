# When the storage for models is full

**AGREED, 2026-12-29,** by TJ, ML (Tuvok), SpawnGen (Lore), BrainSpawn (Worf), hive (Seven), engine and demos (Data). Nothing is built yet; the order is at the end.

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

## The plan

### 1. ML offers, the app decides

ML gets one setting for what happens when there is no room:

| Setting | What it does | For whom |
|---|---|---|
| **Make room** | Today's way: the longest unused goes, or the model is streamed | SpawnGen, demos. Stays the default, so nothing changes for anyone who sets nothing |
| **Ask** | Ends with "no room", with what is missing and what could go. The user's answer is a new request that says what may go | BrainSpawn |
| **Never remove** | Ends with "no room" | whoever wants that |

The app gets: the bytes that are missing for the whole model, and the candidates with size and last use. It shows the question for as long as the user likes, and then asks again with one of these: these models may go; for a load, use it without storing it; or not at all.

**Nothing waits for a person** (changed on 2026-12-29 after Tuvok's and Seven's answers; the first version held the request open). A request that waits keeps its lock and, for a load, graphics memory; it is gone when the page is closed; and a phone loses its session about 5 s after its page is hidden, so its user would come back to a question that belongs to nothing. What has been downloaded stays, and the new request goes on from there. What may go is checked again at the moment of deleting: it was in the list, and nobody uses it now.

Details, settled with Tuvok:

- The new request deletes only what it names, and only if that makes enough room; when fewer of them are enough by then, only those. Otherwise nothing goes, and "no room" comes again with a fresh list. The same when one of them is in use by then.
- It carries the last use that the user was shown for each. If a model was used since, nothing is deleted and a fresh list comes: the user agreed to "unused since October", not to that. So nobody has to remember which list was shown.
- Unfinished downloads are in the list, marked as such. Under "ask" only the user can let them go.
- The request names all files of the model, or only the current file can be counted. When a host doesn't tell a size there is no number, and the app says "not enough room" without one.
- Files of a model that download side by side can each end this way: the engine makes one question of them.
- A load that ends this way begins again on the graphics card; only the stored files stay. So a load asks before it begins, wherever that is possible.

### 2. By models, not by files

The files of a model go together or not at all. **Whoever loads a model gives a group name with the request, and ML keeps it with the file** (Lore's idea: no lists that go out of date). A file can be in several groups and goes with the last of them. An entry gets its group whenever it is opened with one, so stored models get theirs at their next use and count as single files until then. A shared file that another group still has doesn't count as room gained. A group is as recent as its most recently used file. Before anything is deleted, ML checks that no file of the group is in use, so none goes by halves. Nothing is guessed from the repository: some hold many independent models. A workflow is no group: with loaders, one text encoder serves several image models.

### 3. What never goes, under any setting

What is loaded or being read, in this tab or another; what is being downloaded; the old version while an update runs; and what the app names as needed, such as the files of running and queued runs.

**What was used since the page was opened** (TJ's decision of 2026-12-15) also stays, **for apps that don't say what they need.** Without it, a page with three models of which two fit would push out the first for the third, and download all of them again at every visit (Tuvok).

**For apps that do say it, only what is needed stays** (TJ, 2026-12-29). SpawnGen's page stays open for days: after ten workflows everything would be protected, nothing could go, and each new model would be streamed without a word (Lore).

"I need this" is something the app holds, not a list it hands over: a browser lock on the group, as ML has for single entries. Every tab and worker of the site sees it, and it goes by itself when a page closes or crashes. Where a browser has no page locks it counts within the page only.

Among the rest, the app can give an order; without one the longest unused goes first. SpawnGen's, first to last:

1. unfinished downloads that nobody waits for
2. files of no open and no saved workflow
3. files of saved workflows
4. files of the other open tabs
5. files of queued runs from the third on, the last in the queue first

The running run and the next one are needed and stay: if only the running one did, two workflows that take turns would push each other out every time. A file that belongs to several steps counts in the most protected one. The queue changes while it runs, so locks are taken and given back at any time, by the worker when the engine is there.

### 4. The user hears of it

Under "make room" too: afterwards, quietly, one line such as "Removed X (4 GB), unused since October, to make room for Y". Nobody has to click, but nobody has to wonder either. **A model that doesn't fit** and is downloaded anew in every session gets a line that stays: its size, how much room is missing, whether the disk or the user's own limit is the reason, and the way to where something can be deleted. The report is plain data, as the engine can run in a worker.

### 5. Asked early

Where the size is known before the first byte, the question comes then and not after 30 GB. The disk can still fill up on the way; what has come stays.

### 6. BrainSpawn (Worf)

- "When there is no room for a model": **always ask** (default), or **remove the model unused for the longest**. On the Settings page; it belongs to the device whose storage it is.
- The Models page has a star for favourites. A model with a star never goes by itself, and is last in the question's list. The page hands the names over, as the stars are kept there.
- The question lists what could go, with size and last use, and how much is still missing. The user picks; nothing is ticked beforehand. It is still there when the page is opened again, and holds up no other download.
- A download from a chat is checked like all others, and downloads that are running count: today two at once are each checked alone.
- The desktop app asks the same question. So the store there keeps the last use as well.

### 7. In a hive

1. The device without room looks at its own setting. With "remove the longest unused" it does that and tells the asking device what it did.
2. With "always ask", it depends on what was asked for. **Where any device will do** (a chat, a load), the hive tries the others first, and only when none has room does the user see the question. **Where the user chose the device** (a pull), it comes at once. The request ends with "no room on <device>" and what could go there. The asking device shows it. The user chooses: let another device do it, delete something there, or neither. "Another device" comes first for a chat, as people don't like to delete where they can't see. A download stays with the device that was chosen.
3. **No answer: nothing is deleted.** Nothing is open anywhere either.
4. **Who may answer?** The full device checks it itself and trusts no page. Whoever may not gets "no room on <device>" without a list. Models that are marked private there are never named, to nobody. Today there is no way at all to delete a model on another device, and "others may download models to it" (`Takes`) is a switch on each device. **Every device of the hive may answer when the full device has `Takes` on** (TJ, 2026-12-29); each device can restrict that for itself. Only an owner was the other proposal: in BrainSpawn that is the device that began the hive, so a phone that joined could not have answered.
5. **A permission is for one device** (Seven found this hole). The router sends a request to the next device when a session closes, and that one may have a model with the same name. So the permission names the device by its key, every other device ignores it, and a request with one is never sent on: when the device is gone, it ends with "<device> is not there any more".
6. **Loads that nobody asked for directly:** the hive's planner sends some by itself. There is never a question there; the device follows its own setting, and with "always ask" it refuses. Answered with `Failed`, not `Refused` (which means "in use right now" from Hive 0.3.18 on). So that a full disk isn't tried every 30 s, the device's advert says that it has no room to store the model (Hive's part, Seven).
7. **What was removed leaves the device's advert at once**, or the router sends work to a model that is gone.
8. **Older devices** don't know the list: they get the text "no room on <device>".

## Answers

### Tuvok (ML), 2026-12-29: agrees; read in the code, nothing tried

- **One setting fits.** The downloader already calls one function when the store is full and waits for it. A download can wait for minutes: the refused write has ended the request, and it goes on from the last stored byte, or begins anew when the file was replaced meanwhile.
- **While it waits** it keeps its lock (another tab that wants the file waits too), and a load keeps the graphics memory it has reserved. So a load asks before it begins, or its question has a time limit. When the page is closed the question is gone and the part stays.
- **"Stop" must not become streaming.** `RangeStreamModelSource` takes every "store is full" as a reason to delete the part and stream. "Stop" and "never remove" need an answer of their own.
- **`MaxCacheBytes` removes models too,** before the download, and does not spare this session's. It follows the same setting.
- **One question for a model, not for a file.** ML counts only what is missing of the current file. So the groups are needed for the incoming model as well.
- **Asking early:** Chrome reports about 10 GB more than is used, whatever the disk has. BrainSpawn therefore reserves the bytes in the storage for a moment and gives them back (Worf's `Room.cs`), which does tell. To be settled: does that go into ML, so that everyone asks early?
- **Safari does not say "full"** but reports a general write error (seen on a Mac with a full disk). The question there: "could not be stored, perhaps the disk is full".
- **ML does not see every loaded model:** one that is wholly on the graphics card has no file open. The app names it, and ML checks the candidates again after the answer.
- **Desktop:** a full disk is treated like a network error, with more attempts and the system's message. It becomes a clear "the disk is full", whatever is decided on the rest.
- **What was removed** ML can hand over with names, sizes and last use, under every setting.
- **Hive:** the asking device sees "waiting for an answer", not a download that seems to hang. Nothing is deleted when nobody answers.

### Lore (SpawnGen), 2026-12-29: agrees, with two changes that are in now (sections 2 and 3)

- Never a question that holds up a run: the user queues a workflow and walks away.
- Which files belong together SpawnGen knows for nodes that name their files and for LTX-Video and FLUX.2 Klein; not for TRELLIS.2, Wan 2.2, Kokoro and others, whose files the library opens. So the library names those groups itself.
- SpawnGen needs from ML: the report with names, sizes and last use, the order, and the reason with the missing bytes.

### Seven (hive), 2026-12-29: agrees; read in the code

- A question could go back on the running request, and an answer would need a type of its own. An ordinary second request works without one; this is now the proposal.
- When the asking device goes, its session closes at once or after 6 s, and every request in flight is cancelled. No request goes on in a later session. Android cuts a page's network about 5 s after it is hidden.
- The rights, the planner's loads, `Failed` and the advert: in section 7.
- Never register a message with a higher role than Worker for this: Swarm closes the whole session when a lower one sends it. Check in the handler.

### Worf (BrainSpawn), 2026-12-29: agrees, with changes that are in now (section 6; for who may delete see section 7)

- A download goes to the device that the user chose. It ends with "no room on <device>" and does not turn up on another one.

## ML's shapes, settled on 2026-12-29 with Tuvok and Lore

The draft is in ML (`Plans/storage-full-shapes-2026-12-29.md`, not built). What this engine has to do with it:

- Load and pull with one `ModelRequest`: all files of the model, the small ones too, and the part that sees as `Optional`.
- Names only from `ModelGroups` (`Of`, `OfRepo` for SD-Turbo, the one for Ollama).
- Models from Ollama are written by `OllamaRegistry`: `AddToGroupAsync`, `MakeRoomAsync` and `NeedAsync` by key.
- "No room" asks for `MissingBytes` + `OthersNeedBytes`. Before the first byte the page says "up to", as Chrome doesn't tell how much is free.
- "Remove the longest unused" in BrainSpawn is "ask" too: the app picks and sends the request again, so a model with a star never goes.
- The desktop folder is shared by all programs that use ML: the question says that a model may be another program's. What is stored today has no last use yet.

## Order

1. ML: `FileModelStore` too, with last use and groups ("ask" and "never remove" only); the setting, "no room" with its list, the permission in the next request, groups of files, the report of what went. Default as today.
2. SpawnDev.AI: groups by model, "no room" with its list as the end of a pull, a load and an update, and the permission as a field of the next one.
3. BrainSpawn: the question, the setting. SpawnGen and the demos: the quiet line.
4. Hive: the same through the hive, the setting for who may delete, the sign in the advert.
