# Read a chat and its pictures while the user still types (row 12 of PLANS.md)

Status: built on 2026-12-29 (`AiChatEngine.ReadAheadAsync`, `ahead-test`). The same day, for old chats: see the last section. A picture that is being looked at can be stopped since SpawnDev.ILGPU.ML 5.8.89-local.4.

## Why
Worf, 12-29, Qwen3.5 0.8B on a GeForce 940MX, a picture of 1,002 tokens: 20 s to the answer on the desktop. Loading the part that sees takes 0.6 to 1 s of it, the picture itself 11, its tokens in the prompt 8. In a browser about 70 s, on the Intel HD 620 of the same laptop, which Chromium takes there:
looking at the picture 34, reading the prompt with it 32, loading 3.5 (from the differences of whole questions, one run, ML 5.8.88's kernels). The user attaches the picture and then types for some seconds.

**With it (Worf, 12-29, in BrainSpawn, Intel HD 620, Chromium, the same model and picture size, SpawnDev.AI 1.8.1-local.2, one run):** the first word about a new photo comes 2.5 to 2.7 s after sending, before 55.8. Reading it ahead takes 53 to 62 s in the
background, and 22 s for a picture that is known already, in a new chat.

## What an app does
`POST /api/chat` with the body that the question will have, without its words, and `"ahead": true`. `AiWorkerClient.ReadAheadAsync` and the same in `HiveAiClient` take what `ChatStreamAsync` takes. The same body means that everything in
front of the picture (system prompt, tools, thinking) is the same as in the question later. The answer has no text: `done`, `prompt_eval_count`, and how much of it was read now.

## What the engine does
1. Loads the model and its part that sees, and reads the pictures (`PictureShelf` keeps them by id: the question sends only the id).
2. Builds the prompt with the real template and cuts it right behind the last picture's token. In our templates the picture stands before the text of its message.
3. Reads that prompt, and takes no answer from it. The generator keeps it, and the question goes on from there.

## Rules
- **Nobody waits longer than without it.** A request that does not have these pictures ends the reading. One that has them lets it finish and goes on behind it: it needs the same work, and a part of a prompt that is stopped is lost
  (up to 1,024 tokens, half a minute on a small chip; seen in the first test runs on 12-29).
- When the chat does not fit, what its question would do is done now: the model gets a longer length, or the oldest messages go, or (with `truncate: false`) only the pictures are read.
- It must not push out another chat's kept text without need: there is one kept text per model today.
- A model that cannot see: the usual 400 with the reason. The app goes on as before.
- Only for the user's own device (Worf): the hive answers it, and BrainSpawn does not ask another device for it.

## What has to be shown
- The question after it has the same tokens as without it: Gemma 4, Qwen3-VL and Qwen3.5. The last keeps a state of its own and can only go on where that state was kept, so the cut has to be exactly there.
- `prompt_eval_count` of the question: only its words are read.
- Another chat's request while it reads; a cancel; the picture taken away again; two pictures.
- The time from "send" to the first word, with and without, on a small device (Worf offered to measure).

## A chat that is opened again
Lore, 12-29, Qwen3 0.6B in Chrome on an RTX 2060: the first question of an old chat waited 11.5 s for its first word, in a new chat 0.8 s. BrainSpawn made the model ready only for new chats, so the question had the load and the compiling before
it, and after that it reads all of the old messages: many thousand tokens, since the app no longer shortens a chat itself.
- **The app** calls `/api/warm` once for a loaded model, without a system text (it compiles what writing needs), and then `ahead` with the messages of the old chat: with the first letter typed, not when the chat is opened, since somebody who
  only reads it needs no model (Worf).
- **Where it ends:** the prompt is built with two questions that begin differently, and what both have in common is read. So the templates decide themselves where the words of a question begin, and the exact place is right for a model
  with a state of its own.
- **Its question** is one whose messages begin with the ones that are read. It lets the reading finish. Any other stops it.
