# SpawnDev.AI Changelog

Notable changes per release. Stable from 1.1.0.

## 1.8.3 (not released)

- **Long chats stay known while another one is answered** (`AiChatEngine.KeptChats`, off until the host gives it a store). A chat that another one takes off the device is written to the disk before, and comes back from there when it goes on, instead of being
  read again. The host names the chats that may be kept (`AiChatRequest.KeepAs`; over HTTP `keep_as`, only with `AiApiRouter.TakesKeepAs`), sets the limits (`MaxBytes`, `MinFreeBytes`, `FewestTokens`, which is less on a slow device), hears of the work (`Working`), and deletes one or all
  (`ForgetAsync`, `ForgetAllAsync`: also what an answer that still runs, or waits, would leave is not written then). Nothing is written of a chat without a name. Not kept: a chat with a LoRA adapter, and one whose model is taken off the device. Asked for by Worf (BrainSpawn). Checks: `ServerHost kept-test`.
- **Models that are on the computer already, in a browser:** `LocalModels.FindInAsync` finds the models of Ollama, LM Studio, Unsloth and Hugging Face's cache in a folder the user has chosen, and `LocalModels.Choose` gives what `POST /ai/models` takes. Nothing
  is downloaded or copied. In Hugging Face's cache the files have their names only through links, which a browser does not show: the names come from the cache's own list of files then, or from the models' headers.
  Also read: the store for all repositories that huggingface_hub 2.9 and newer keep the files in (found by Worf). `LocalModels.IsInFolderAbove` tells when only one repository of it was chosen, from where a page cannot see its files.
- **Models that Unsloth's program keeps are found where its user has moved them**, and in the folders added there (`LocalModels.FindUnsloth`). Its database is only read.
- **Without a graphics device the worker still serves lists, downloads and update checks.** The status says why there is none. A page whose shared worker finds none takes a worker of its own, where WebGL and, in a cross-origin isolated page, the processor
  can be used, slowly (`AiWorkerClient.OwnWorkerWithoutWebGpu`).
- **Every protocol tells what a request has used, and how much of the prompt was still known**; an answer that is stopped is reported to `PassObserver` too.
- **Fixed: after a very long chat a picture was refused** with a mixture of experts that does not fit on the card ("the part of the model that sees could not be loaded"). The long chat makes way for it, kept if it has a name. Found by Worf (BrainSpawn).
- **A file of the user whose name has no owner is the user's own:** nobody is asked about it, and no update is looked for.

## 1.8.2 (2027-01-01)

- **Fixed: in Safari a model of 1.7B never finished loading, nor did the second load of a smaller one (a chat that outgrew 4,096 tokens, another model and back).** Safari gives a page that was reached from another site a
  shared worker in a process of its own, and ends that without a word at about 1.5 GB of graphics memory; the page waited for ever. In Safari each page now gets a worker of its own, which may hold several times that. Two tabs then load a model
  twice; `AiWorkerClient.SharedWorkerInSafari` asks for the shared one. Found by Worf (BrainSpawn). Measured with `tools/browser-probes/worker_memory.js`.
- **Fixed: on iPhones the page froze when a chat outgrew 4,096 tokens, and when a model of 1.7B was loaded.** What an iPhone cannot hold is no longer tried: such a model is refused with an error (`model_room`), and a chat stays at the length
  that has room, without loading its model again (`LongPrompt` says what happens to older messages). `AiWorkerServerOptions.PhoneBytes`, 1,152 MB. With SpawnDev.ILGPU 5.4.104 the memory of a model that goes is free before the next one comes;
  Safari kept it, so that a phone held both. Found by Worf (BrainSpawn).
- **A model that an iPhone cannot hold is refused before its download**, in a chat and in a pull: only its header is fetched, some MB. `IAiModelProvider.PeekHeaderAsync`. Computers have no such limit, and a large model is tried there.
- **Fixed: on iPhones a model that just fits froze the page at a longer question** (Qwen2.5 1.5B, found by Worf). Reading a prompt works with memory of its own, up to 180 MB, which nobody had counted. Such a model now starts with a chat of 2,048
  tokens, and prompts are read in parts that fit what is left. `GET /ai/models/settings` tells the numbers there: `budget.highest`, `stillHeld`, `most` and `needs`.
- **Fixed: in a browser a chat grew, or a model started, without regard to the memory that had been measured.** The worker measured the device, but what chooses the length of a chat never saw the result.
- **A stream begins after 30 seconds at the latest** (`AiApiRouter.StreamStartsWithin`) on `/v1/messages`, `/v1/chat/completions`, `/v1/completions` and `/v1/responses`. While a model loaded for long, or another request ran, a client saw
  not even headers, and Claude Code gave up after 10 minutes. Now it gets them and a sign of life every 10 seconds. What is refused later than that is an error event of the stream. Asked for by Worf (BrainSpawn).
- **A tool call that cannot be read is told as such:** `AiChatResult.UnreadToolCall`, and `unread_tool_call` in the last frame of `/api/chat`. It was only text at the end of the answer. Calls whose brackets close in the wrong order are
  mended now (SpawnDev.ILGPU.ML 5.8.90). Asked for by Worf (BrainSpawn).
- **Fixed: a page waited for ever when the browser had ended its worker.** What was asked of it now ends with an error (`worker-gone`, `AiWorkerGoneException`), `AiWorkerClient.OnWorkerGone` tells the app, and the next request starts a new
  worker. Gated by `EndedWorkerTests`.
- **Fixed: a page on an iPhone froze at its first question when it was opened from another page with a model.** Safari keeps a page that was left for a quick return, with its worker and the model in it, and both pages share one limit. `AiWorkerClient` now ends
  the page's own worker when it is kept (`OnWorkerGone` tells the app); after a return the next request starts a new one. Shared workers stay. Found by Worf (BrainSpawn). Gated by `EndedWorkerTests.APageThatIsKeptGivesItsWorkerUp`.
- **A page goes on after Safari 26 took its graphics device for good, without being loaded again:** its own worker is replaced in the same way (`worker-gone`). `DeviceGone` is for shared workers only now. Calls that are no requests (`DrawAsync`,
  `TranscribeAsync` and others) report a lost device as `AiWorkerGoneException` or `AiDeviceGoneException`, no longer as a plain `Exception`. Gated by `EndedWorkerTests.AWorkerWithoutADeviceIsReplaced`.
- **Every question to a model of the local disk begins 8 to 15 ms sooner:** its file's header, with the whole vocabulary, was read and parsed for each request. It is read once now, and again when the file changes. Found by Tuvok (SpawnDev.ILGPU.ML).
- **Fixed: the small model that drafts for a large one was not found when each quantization has a folder of its own**, with the drafts in `MTP` beside them (`LocalModels`). The log now says for each load whether a small model, or a block of the model's own, drafts for it, and if not, why. Found by Worf (BrainSpawn).
- **The hive connects faster with SpawnDev.RTC 2.5.33 and SpawnDev.Swarm 0.3.30:** an iPhone joins in about 1 s, not 3, and is back after a lost network in 1.3 to 1.5 s, not 3.4 to 4.0 (measured by Seven).
- **Licence of a part, named correctly:** SpawnDev.AI.Hive brings in SIPSorcery through SpawnDev.RTC. Its package said BSD-3-Clause; [its licence](https://github.com/LostBeard/sipsorcery/blob/HEAD/LICENSE.md) has additional restrictions. The READMEs say so now. This is the last release with SIPSorcery, which carried our desktop connections from the beginning: thank you to Aaron Clauson and its contributors. Our own MIT code follows.
- **SpawnDev.SpawnJS 3.0.25:** a download goes on at full speed in a hidden page in Safari and Firefox. 644 MB in Safari 27: 8 to 11 s, before it was not done after two minutes.
- **Speech to text says when each sentence was said,** for subtitles: `"times": true` in `/api/transcribe`, `AiTranscribeOptions.Times` in C# and in the page. A call can also name the model, `whisper-tiny` or `parakeet-tdt-0.6b-v3`.
  Gated by `speech-long-test` and `AiSpeechTests`.
- **Embeddings in the browser:** `AiWorkerClient.EmbedAsync` turns texts into numbers that are close together when the texts mean something similar, with all-MiniLM-L6-v2 (46 MB) in the page's worker. The chat model stays loaded
  beside it, always: where the room is short, the embeddings are refused (`model_room`). Nothing is downloaded without a pull. [Embeddings](Docs/protocols.md#embeddings). `AiApiRouter.InstalledEmbeddingsOnly` and
  `AiEmbeddingEngine.MayDrop` give other hosts the same; `AiModelChoice.CanChat` tells such a model from one to chat with. Gated by `WorkerEmbeddingTests`.
- **`all-minilm` is the very file that Ollama has (GGUF, 16 bits, 46 MB) instead of an ONNX file of 90 MB:** half the download and the memory, so that it finds room on a phone. It has to be pulled once more; the old file (`onnx/model.onnx` of
  `Xenova/all-MiniLM-L6-v2`) can be deleted. A `HubEmbedding` without a `TokenizerFile` is a GGUF file: every model for embeddings that SpawnDev.ILGPU.ML's `GgufEmbedder` reads can be added like this one.
- **A chat model holds less memory (SpawnDev.ILGPU.ML 5.8.90):** the working memory of earlier, shorter prompts goes when a longer one comes. Qwen3 0.6B held about 320 MB of it on an iPhone after a few questions.
- **On an iPhone the model for embeddings finds room beside the chat model.** The budget there is what is safe on every iPhone (980 MB), and a chat model with its memory can already hold more; the small model may go past it, up to the 1,152 MB that every iPhone held that was measured.
  `/ai/models/settings` says what is allocated now (`budget.allocated`).
- **Fixed: a deleted model for embeddings stayed in the device's memory** until something else needed the room.
- SpawnDev.AI.Hive: on SpawnDev.Hive 0.3.21, SpawnDev.Swarm 0.3.29 and SpawnDev.RTC 2.5.32. Devices that start together find each other faster and do not lose their first message. In Safari and on iPhones, connections made at the same moment hold, and a peer that left goes from the list.

## 1.8.1 (2026-12-31)

- **Answers in JSON, and in the JSON of a schema:** `format` in Ollama's routes, `response_format` and `text.format` in OpenAI's, `output_config.format` in Anthropic's, `AiGenerationOptions.Format` in C#. The model is held to it while it
  writes, so the form is certain. Until now Ollama's and `/v1/chat/completions`' were ignored without a word. [Answers in JSON](Docs/protocols.md#answers-in-json). Gated by `json-test` and `format-test`.
- **Whether a model that is here has a newer version:** GET `/ai/models/updates`, for models from Hugging Face and Ollama, with the size and date of what is new. A model of which nobody recorded which version it is can be read once
  to find out (POST `/ai/models/check`). `AiWorkerClient.GetModelUpdatesAsync` and `CheckStoredModelAsync`. [A newer version of a model](Docs/protocols.md#a-newer-version-of-a-model). Gated by `update-test` and `ModelUpdateTests`.
- **Fixed: `tool_choice: "none"` was ignored** in `/v1/chat/completions` and `/v1/messages`, and in `/v1/responses` the server's own tools stayed. The model is told of no tool then. In C#: an empty `AiChatRequest.ToolsJson`.
- **A picture can be read while the user still types:** `AiWorkerClient.ReadAheadAsync` (and `HiveAiClient`), `"ahead": true` in `/api/chat`. The question then has only its own words to wait for: 196 ms to the first word instead of 649 with Qwen 3.5 0.8B and a picture of 1152 x 864 in Chrome on an RTX 4070, with the same answer. Gated by `ahead-test`.
- **The same for an old chat that somebody goes on with.** It is read, and its model made longer where it needs that, while the first words are typed. A chat of 9,550 tokens with Qwen3 0.6B in Chrome on an RTX 4070: 0.8 s to the answer
  instead of 5.0. Any other message goes first and stops the reading, also while the model looks at a picture.
- **A mixture of experts gets the memory of its part that sees back when the chat goes on in words,** and loads it again with the next picture. Inkling 2 Mini with room for a third of its experts: 2,292 MB for them instead of 1,686.
- **In the browser a chat can outgrow the length its model was loaded with.** A model that nobody chose a length for is loaded again with twice the length, or more, up to its own limit and to what the device has room for. Until now the beginning of the chat was forgotten at 4,096 tokens. A length the user chose never changes.
  `ModelRegistry.GrowsWithTheChat`, off for other hosts; [Conversations longer than the context](Docs/protocols.md#conversations-longer-than-the-context).
- **Fixed: when a browser took the graphics device away from the page, every later question failed or never ended.** Safari on an iPhone does that when a page needs too much memory. The server now takes a new
  device, loads the model again and answers. Only a question that was in the middle of its answer ends with an error. Safari 26 gives a worker no second device
  ([WebKit bug 331190](https://bugs.webkit.org/show_bug.cgi?id=331190)): there every request says so at once, and `AiWorkerClient.DeviceGone` and `OnDeviceGone` tell the app to load the page again, with another `SharedWorkerName` if its worker is shared, since that one outlives a reload. Gated by `LostDeviceTests`.
- **In a browser a chat starts shorter where the usual length has no room beside the model:** with 2,048 tokens instead of 4,096. It gets longer when a chat needs that, as far as there is room. (Not in Safari, where the room cannot be measured.)
  A length the user chose stays. Gated by `length-test`.
- **Gemma 4 writes faster on CUDA with the small model that Google made to draft for it** (`mtp-*.gguf`). A pull brings it, and it is found beside a model that is already here. The answers stay the same.
  [A small model that drafts for a large one](Docs/engines.md#a-small-model-that-drafts-for-a-large-one). Gated by `draft-test` and `split-model-test`.
- **The same in a browser, on NVIDIA cards from the GTX 16 and RTX 20 series on.** Chrome, RTX 4070: a program by Gemma 4 E2B Q4_0 at 261 tokens a second instead of 163, by E4B Q4_K_M at 174 instead of 99. The same program on an RTX 2060: E2B 127 instead of 91, E4B 86 instead of 59. How much it is depends on how many drafts are right: another program by E4B came at 142 instead of 97 on the RTX 4070, and at 71 instead of 61 on the RTX 2060, there from the second answer on. A text, whose drafts are
  seldom right, can be a few percent slower. Guesses change no answer; but beside a draft model the smaller matrices are rounded there, too, so an answer can differ from one of the model loaded without it. A pull brings the file there, too. On other cards `ModelSettings.Drafts = true` asks for it. `HubModelProvider.DraftsServe`; gated by `split-model-test` and `DraftModelTests`.
- **On the same cards a browser rounds a written token as llama.cpp does** (SpawnDev.ILGPU.ML 5.8.89). The same question asked twice can get two answers, also at temperature 0: the second time only the last token of the prompt is
  computed, and alone it rounds otherwise than among the others. From then on the answer stays the same. `FusedDequantMatMul.Rounding = ProductRounding.Exact` at the start of the program gives the same answer always, a little slower.
- **Fixed: after a change of a model's settings `WarmAsync` did nothing.** The model is loaded again with the next request, and that was the user's first message: it waited for the load and ran at half speed. Gated by `warm-test`.
- **Tool calls that small models write slightly wrong are understood** (SpawnDev.ILGPU.ML 5.8.89): doubled braces, a line end as such in a text, a number written as text where the tool wants a number. Of 960 calls by eight
  models up to 4B, 673 are right instead of 489; Qwen2.5 1.5B 54 of 60 instead of 4, Llama 3.2 3B 45 instead of 2.
- SpawnDev.AI.Hive: on SpawnDev.Hive 0.3.19, SpawnDev.Swarm 0.3.27 and SpawnDev.RTC 2.5.30. A connection that began over a relay moves to the direct way in Chrome and Safari. A desktop connection whose other side starts late no longer stays connected without its data channels.
- `SpawnDev.AI.ServerHost tool-count <device> <folder>` counts how the tool calls of each model in a folder go wrong.
- GET `/ai/models/settings` tells how long a chat can get (`length`) and what the models may hold on the device together (`budget`). `/ai/progress` has `forTokens` while a model is loaded again for a longer chat.
- **A load that finds no memory says so with a code of its own:** `model_room`, status 409, in all three protocols. `/api/chat` gives `context_length_exceeded` with the length of the chat and the longest that fits.
- `AiWorkerClient.ChatStreamAsync` throws an `AiRequestException` with that code, and takes `longPrompt: AiLongPrompt.Refuse` for a caller that shortens a chat itself.
- **Gemma 4 E2B gives its first word in half the time or less** (SpawnDev.ILGPU.ML 5.8.89; Chrome, RTX 4070): 99 ms instead of 191 after a prompt of 256 tokens, 430 instead of 1,017 after one of 1,800. E4B gains, too.
- In Chrome on an RTX 4070 (context 8,192), with SpawnDev.ILGPU.ML 5.8.89: Gemma 3 4B writes 82 tokens a second (51 with 1.8.0), Gemma 4 E4B 54 (30), Qwen3 4B 95 (66).
- Before a model from Hugging Face is loaded for the first time, its expected size counts the memory for the chat too, as for models of Ollama and local files. It was the size of its files alone, so
  `ModelRegistry.CanFitAsync` could say that a model fits which does not, and the other way round for one that is not all on the device (Gemma 4 E2B: 1.9 GB instead of 3.3). Only for a model that is already here; nothing is downloaded for it.

## SpawnDev.AI.Server 1.8.0 + SpawnDev.AI 1.8.0 + SpawnDev.AI.Hive 1.8.0 - 2026-12-29

- SpawnDev.AI.Hive: on SpawnDev.Hive 0.3.17, SpawnDev.Swarm 0.3.25 and SpawnDev.RTC 2.5.28. An iPhone connects to a hive in about 2 seconds, no longer in 26 to 51, and devices find each other again within seconds after the tracker was away for longer.
- In the browser a message that came while its model was still loading loaded the model a second time. It waits for that load now. A message for another model ends the load, and `/api/warm` reports what a message stopped under `failed`, with `stopped: true`.
- **In the browser a model that was made ready (`/api/warm`) begins its first answer without the pause behind the first word:** the step that writes a token was not recorded ahead, only in the first answer. `stepRecorded` in GET `/ai/models/settings` tells whether it is.
- `/api/warm` for a model that is just answering no longer pushes that conversation out of the model's memory: the next question had to read all of it again.
- Gemma 3 from Ollama can be shown pictures: its file has the marks for them as ordinary text.
- In the browser a model that cannot be recorded with a picture in its context (Qwen 4) is recorded again for the first answer without one, instead of writing at half the speed until it is loaded anew.
- In the browser a model stayed unable to see pictures when a pull brought its part that sees while the model was loading. The next question loads it with that part now.
- A pull (`/api/pull`) that could not save the model says so. With a full browser storage it could report success although nothing was kept.
- **Pictures in a chat, for models that see** (Qwen 3.5, Gemma 4 and others that SpawnDev.ILGPU.ML 5.8.88 can show pictures to): `AiChatMessage.Pictures`, and `images`, `image_url`, `input_image` and `image` on the routes of
  Ollama, OpenAI and Anthropic. A picture is read once per loaded model, not again with every turn, and can be named by its id (`AiChatPicture.IdOf`) afterwards. The file that sees (`mmproj`) comes with a pull, is
  found in the folders of Ollama, LM Studio and Hugging Face, and can be left out (`ModelSettings.Pictures`). A model that cannot see answers 400 and says why. Gated by `vision-test` and `split-model-test`.
  [Docs/engines.md](Docs/engines.md#pictures-in-a-chat)
- **The repetition and the presence penalty rest inside a call of a tool**, and what stands there does not count for them afterwards. JSON has to repeat its names and quotes. With a penalty of 1.5 Qwen3 1.7B broke the arguments of a
  call with eight entries, with 2 Qwen3 8B did, too; now both write them correctly, and the text behind the call repeats itself as little as before. At 1.3 the calls were right without it. For models that put one token before and one
  behind a call (Qwen, Gemma 4, Seed, GLM, DeepSeek and others), not for Mistral and Llama. Gated by `reply-test`.
- **Files that only help a model are no models any more.** Many newer repositories have a small network beside the model that guesses its next tokens (`mtp-...`, `...-dflash-...`, `draft-...`), or the statistics a quantization was made with (`imatrix`).
  They were in the lists, and a name such as `hf.co/owner/repo:Q8_0` could mean the helper instead of the model, because it is the smallest file with that quantization. The same goes for files already on the disk (LM Studio, Hugging Face's cache).
  Gated by `split-model-test` and `local-models-test`. Found by Lore and Worf. An app that lists files itself can ask `LocalModels.IsHelper`.
- **A search on Hugging Face in five orders:** `HuggingFaceModels.SearchAsync(words, HubSort.Trending)`, also by downloads, likes, newest and last changed, and without any words. Hugging Face sorts, over everything it has. `HubRepo` also tells
  when a repository was made (`Created`), its `TrendingScore`, its `License`, and whether the part that reads pictures is there (`HasVisionPart`). Gated by `split-model-test`. Asked for by TJ and Worf.
- **Settings per model: `ModelRegistry.SettingsFor`.** A host says for each model how long its context is, how precise its keys and values are kept, how much memory its experts get, and whether it drafts its next tokens; what it leaves out is automatic.
  The answer may change at any time: the model is loaded again for the next request. `ModelRegistry.RunInfo` tells what a loaded model really runs with, how many of its last drafts were right, and for a mixture of experts how many were missing on the device and whether they
  are read from the file while the model answers. Gated by `local-models-test`.
- **In a browser, too: `/ai/models/settings`.** The page tells the worker how a model is loaded (POST: `name`, `contextLength`, `kvPrecision`, `expertCacheBytes`, `drafts`; the name alone makes all of it automatic), and reads what it runs with (GET `?name=`). The same settings again
  cost nothing, so a page can send them before each question. `AiWorkerServerOptions.SettingsFor` is the worker's own choice for the others. An HTTP host has the route when it sets `AiApiRouter.Settings`.
- **A browser's worker gives a large model the memory there is.** 6.3 GB for all models together was fixed. Now it is where the worker starts (`AiWorkerServerOptions.VramBudgetBytes`): before a chat model that needs more is loaded, the device is measured, which takes some seconds, and what is there is the budget.
  In Safari the start is what is known to be safe there. The worker's console says what was measured, what a loaded model holds (and how much of it is for experts), and for each answer how long the prompt was, how much of it was still known from before, and the times.
- The memory a model on the disk is expected to need before its first load comes from SpawnDev.ILGPU.ML's `ModelNeeds`, which knows blocks without a store of their own and what a model works with, no longer from the size of the file and an equal store for each block.
  On eight real models it was from 7% too low to 7% too high against what the device had less free, only for one of 270M 13 to 30% too high (`model-size-test`).
- A resumed answer goes on without the space that some vocabularies put in front of every text (`SentencePieceTokenizer.EncodeContinuation`).
- An unloaded video model leaves nothing behind on the chip. A few small buffers stayed until the garbage collector came.
- The part of a model that sees (0.6 to 1 GB) is loaded with the first picture of a chat, so a chat without pictures needs no memory for it. `ModelSettings.Pictures` = true loads it with the model.
- A model that was downloaded before 1.8.0 gets its part that sees with another pull, which fetches that file alone. If the model is in memory meanwhile, the next request loads it again. In a browser this needs `AiWorkerServerOptions.HuggingFace`, `HubModelOption.VisionFile` in the list of models, or `visionFile` and `visionBytes` in the POST to `/ai/models`.
- **In the browser, the shared worker reads model files with the workers of a tab.** It can have none of its own, and read them several times slower: a model whose experts stay in the file reads for every token. `AiWorkerClient` lends them, one tab's
  are used, and when that tab is closed the next one's; without any it reads as before. Fastest on a page that is NOT cross-origin isolated.
- A mixture of experts that is made ready (`/api/warm`) gets the experts that most texts use onto the device as the last step, so its first answers wait less for them, when at least 45 % of all have room there (`AiChatEngine.PopularExpertsFrom`). The log line of each answer says how many experts were missing, and in the browser how often the steps stopped for one.
- **Fixed: tools of the Anthropic protocol (`/v1/messages`) reached the model in a form that its template does not know.** A template found a tool without parameters (Inkling 2), or did not take the tools at all, and
  the model got a general text about tools in place of its own (Gemma 4). They are written as OpenAI's now, so a tool stands in the prompt the same way whichever protocol brought it. Gated by `ollama-client-test`.
- **The first message of a chat does not wait for the system text and the tools.** `/api/warm` takes `system`, `tools` and `think` beside the model, as the chat's requests will have them, and the model reads them ahead (`AiWorkerClient.WarmAsync`,
  `AiChatEngine.EnsureReadyAsync`). A message that comes meanwhile goes first; it waited for the warm-up until now. A model that has answered is ready: warming it again no longer costs its conversation the memory. Gated by `warm-test`.
- Looped models (Dory 2.0): `HubModelOption.Passes` chooses how often the model goes through its middle blocks, `passes` in a POST to `/ai/models`. Without it the number in the file counts.
- With the reasoning off, a model whose template always opens a think block (DeepSeek R1, QwQ) gets that block closed. It got a second one inside the first.
- `ModelRegistry.EstimateKvBytes` counts the stores that are really made when it has the complete header: one for each pass of a looped model, none for blocks without attention, and one for blocks that share it.

## SpawnDev.AI.Hive 1.7.2 - 2026-12-29 - Security

- **Security, desktop: the process could end with a stack overflow; please update.** It happened when a TURN server that is used over TCP closed the connection, and many empty UDP packets in a row at an open port could cause it, too. It gave no access to the hive. Browsers are not affected. Fixed in SpawnDev.RTC 2.5.27, which this version needs. SpawnDev.AI and SpawnDev.AI.Server stay at 1.7.0.
- On SpawnDev.Hive 0.3.16 and SpawnDev.Swarm 0.3.24.

## SpawnDev.AI.Hive 1.7.1 - 2026-12-28 - Security

- **Security, desktop: anyone who joined the hive's tracker room could hang a connection; please update.** One malformed packet was enough, and each connection that hung kept a processor core busy until the process ended. It gave no access to the hive. Browsers are not affected.
  Fixed in SpawnDev.RTC 2.5.25, which this version needs. SpawnDev.AI and SpawnDev.AI.Server stay at 1.7.0.
- On SpawnDev.Hive 0.3.14 and SpawnDev.Swarm 0.3.22: a lost connection between two devices comes back within seconds, no longer only when the tracker lists the peers again, and desktop data channels are faster.

## SpawnDev.AI.Server 1.7.0 + SpawnDev.AI 1.7.0 + SpawnDev.AI.Hive 1.7.0 - 2026-12-28 - Every model in its own words

- **Reasoning and tool calls of every model family stay out of the answer.** Only Qwen's `<think>` and Gemma's channels were known, so the reasoning of Mistral, Seed or gpt-oss models went to the screen and
  was read aloud, and calls in other forms than `<tool_call>` flashed through the stream. SpawnDev.ILGPU.ML's `ChatReplyReader` tells the parts apart now, while the reply is written (`ReplyStreamer`).
  - After a call the model gets its own words back unchanged (`AiChatResult.Written`), reasoning included, as its chat template expects; it was given the text without its reasoning.
  - `AiChatResult.Text` has every call as JSON between `<tool_call>` and `</tool_call>`, whichever form the model used.
  - Text behind a call, or behind a code block in a reply with a call, is streamed; it was only in the finished result.
  - Gated by `reply-test` with Ministral 3, Llama 3.1 and Qwen3, and by text tests at every split.
  - Gone: `AiChatEngine.ThinkingStreamer` and `AiChatEngine.StripToolCalls`. `StripThinking` knows all forms.
- Every model's prompt is written by the chat template in its file (SpawnDev.ILGPU.ML 5.8.87), so models with another format than ChatML, Llama 3, Gemma or Qwen4 can chat, too: Mistral, Phi, Granite, OLMo and more.
- `HuggingFaceModels.SupportAsync` says of a model for embeddings that it runs, since SpawnDev.ILGPU.ML 5.8.87 does run it. It still cannot chat: a list of chat models has to ask for `support.Task == GgufTask.Text`, too.
- FLUX.2 stays loaded, however many pictures it draws. It was dropped and loaded again after 128 pictures of 512x512 (sooner with larger ones), because SpawnDev.ILGPU.ML 5.8.86 left memory on the
  chip for each one. 5.8.87 gives it back, and what was here to work around it is gone. `picture-test` now allows 1 MB between two rounds of stopped, failed and finished pictures, not 8.
- Greedy answers can differ from 1.6.1's, by SpawnDev.ILGPU.ML 5.8.87: Llama 3.1's prompt has the header with the end of its knowledge, as its template writes it, and models that run on the session engine
  keep their past at an eighth of the rounding error.
- SpawnDev.ILGPU 5.4.101, SpawnDev.ILGPU.ML 5.8.87, SpawnDev.Hive 0.3.13, SpawnDev.Swarm 0.3.21, SpawnDev.SpawnJS 3.0.23.

## SpawnDev.AI.Server 1.6.1 + SpawnDev.AI 1.6.1 + SpawnDev.AI.Hive 1.6.1 - 2026-12-27 - Room for pictures by what they take

- Fixed: room was made for a picture of 512x512, whatever the size. With `flux2-klein` a larger one, or one with pictures to change, went over the budget when a chat was loaded beside it.
  `NeededBytes` grows with the picture now, and `AiImageEngine.MoreBytes` is what a model that is loaded needs beside what it has: hosts pass it to `ModelResidency.EnsureRoomForAsync("image",
  images.MoreBytes)`. Gated by `picture-test`. (Found by Worf)
- Fixed: SD-Turbo was counted with 2.7 GB. It takes 6.8 GB on a desktop and 5.1 GB in the browser (`ImageModelOption.BrowserNeededBytes`), so a large chat beside it went over the budget.
  The browser worker's budget is 6.3 GB instead of 4.3, which is what a chat and SD-Turbo together took there all along. Gated by `picture-test`.
- `HiveAiServed.Refused`: `HiveAiServerHost.Served` tells a host that a peer asked for a route which `Allows` does not let through. Gated by `hive-swarm-unit`.
- On SpawnDev.RTC 2.5.24. **Fixed with it: a busy connection between two peers lost packets, and could end because of it.** Two receive loops wrote into the same buffer. And a desktop process kept a
  thread for every peer that had left. (Both fixed by Seven)

## SpawnDev.AI.Server 1.6.0 + SpawnDev.AI 1.6.0 + SpawnDev.AI.Hive 1.6.0 (new) - 2026-12-27 - Embeddings, reasoning, pictures, models from Hugging Face

- Fixed: the adapter of a chat model that was deleted could not be taken back (`ModelRegistry.SetAdapterAsync(name, null)`), and the next model with its name would have had it. Gated by `hive-unit`.
- GGUF models on Hugging Face, gated by `hugging-face-test` (the real site):
  - `HuggingFaceModels`: search, the files of a repository, the file a name means (`hf.co/owner/repo:Q4_K_M`, as with Ollama), and `StartOfAsync`: architecture, longest chat and
    cost of a chat from the first 128 KB of a file, before a download.
  - `HubModelProvider.HuggingFace` lets `/api/pull` fetch such names; `OnFound` tells the host, which can remember them, and `OnDeleted` when one's file is gone. Off by default. A question never looks there.
  - `OllamaRegistry`: the same for the names of Ollama's registry (`llama3.2:1b`), on a server. With `HubModelProvider.Ollama` a pull of such a name downloads into the server's own store, goes on where it broke
    off, and is compared with the registry's sha256. `HeaderAsync` reads what a model is before a download. Off by default. Gated by `ollama-registry-test`.
  - `HubModelProvider.Add` and `Remove` change the list while requests are answered. POST `/ai/models` (`AiApiRouter.AllowAddingModels`, on in `AiWorkerServer` only) does it for a page
    whose models run in a worker. The worker also takes `/api/pull` and `/api/delete` now: a page can download ahead of a chat.
  - A model that llama.cpp's `gguf-split` cut into several files is one model: listed once with the size of all of them, downloaded, continued, read and deleted as one. One of which a file is missing
    is not offered. Also for models that lie on the disk. Gated by `split-model-test`.
  - Every model of a repository has a name of its own. One repository in six has a quantization more than once, and of some of those files only one could be pulled.
  - What a search tells before a download: `HubRepo.Quantizations`, `HubRepo.KnownFormat` (whether the engine writes a chat the way the model has learned it), and `HuggingFaceModels.SupportAsync`:
    whether the engine runs a model and what is missing if not, from the few megabytes of its header. All by Worf; described in [Docs/hosting.md](Docs/hosting.md#models-from-hugging-face).
- Embeddings: `/api/embed`, `/api/embeddings` and `/v1/embeddings` with all-MiniLM-L6-v2 (`AiEmbeddingEngine`, `HubModelOption.Embedding`, `AiApiRouter.Embeddings`; off unless the host
  sets it). Gated by `embedding-test`.
- Reasoning on request, on every chat route (Docs/protocols.md): `AiChatRequest.Think`, `OnThinking` and `AiChatResult.Thinking`; `think` of the Ollama routes, OpenAI's effort,
  Anthropic's `thinking`. It comes apart from the answer, whole and as a stream, and is off unless asked for, as before. `/api/show` names the capability `thinking`
  (`ModelRegistry.CanThink`), so `ollama run` lets such models think, as it does with Ollama. Gated by `thinking-test` with Qwen3 0.6B.
- `/v1/responses` and `/v1/completions`, whole or as a stream. The Responses route keeps nothing: `input` brings the conversation, functions are its tools, and what is not
  there (earlier responses by id, pictures, a JSON schema, background work) is a 400 and not left out in silence. Checked with OpenAI's own `ResponsesClient` (2.15.0) and
  Qwen3 0.6B: a function call, its result, and the answer from it. In `ollama-client-test`.
- `ModelRegistry.KnowsTools` and `HubRepo.Tools`: whether a model was trained to call tools.
- Fixed: `/api/chat` with tools and `stream` came in one piece. It comes word by word now, and a tool call in a message of its own before the last one, as Ollama sends it. Gated by
  `thinking-test`. `AiWorkerClient.ChatStreamAsync` hands the calls to its caller (`onToolCall`); they were lost.
- Fixed: a whole number written as `8.0`, or one beyond an int (`max_tokens` 1e12 for "no limit"), was an error on every route. In `ollama-client-test`.
- `LocalModelProvider.Fresh` 0 looks every time, also within one tick of the clock.
- Speech recognition with Whisper: audio of more than 30 s is cut in pauses and heard to its end (what came after 30 s was dropped without a word), and the language can be
  named: `AiSpeechEngine.Language`, `language` of `TranscribeAsync`, of `AiWorkerClient.TranscribeAsync` and of `/api/transcribe`. Without it, English as before.
  Gated by `speech-long-test`.
- Fixed: a speech model that was dropped for another one while it was hearing broke the engine (on CUDA an illegal memory access, and nothing worked after it). The drop waits
  now, and a model that is gone when its turn comes is loaded again. Gated by `speech-pull-test`.
- Fixed: a larger speech or voice model that took the place of a smaller one got no room made for it: the host was asked while the smaller one still counted as loaded.
  Gated by `speech-pull-test`. (Found by Worf)
- Fixed: room was made for 200 MB when a speech model was loaded. Whisper tiny takes 490 MB, Parakeet 3 GB: `AiSpeechEngine.NeededBytes`.
- `HubModelOption.MoreFiles`: a model of several files is one download with one progress, and one deletion. `Hears` marks a speech model, which no list offers to be asked;
  `AiSpeechEngine.WhisperTiny` is one. Gated by `speech-pull-test`.
- Fixed: a voice that was dropped while it spoke. A chat that needs the room evicts it at any moment, and the engine took its models away in the middle of a sentence. Now it finishes
  first, and a request that comes at that moment loads the model again, as for hearing. The same for `AiVadEngine`, `AiFaceEngine`, `AiSpeakerEngine` and `AiTurnEngine`, which only an
  application evicts, and for a load that replaces a model. Gated by `voice-test` and `voice-pull-test`. (Found by Worf)
- New package: `SpawnDev.AI.Hive`, SpawnDev.AI as a peer of a SpawnDev.Hive (Docs/hive.md), with the version of SpawnDev.AI.Server. On Hive 0.3.12 (a new coordinator leaves the idle models of the hive loaded; every skill gets a device before another gets a second one), Swarm 0.3.20 (a browser tab in a hive for hours no longer collects connections) and RTC 2.5.23. Swarm 0.3.18 closed two holes in hives with more than one owner (its changelog names both), and with 0.3.19 what a device learns during a handshake reaches its peer at once: an app
  that used the hive project from source with an older Swarm should update.
  `BrowserHiveMemberOptions.OnMember` is where a web app hears of a change of another owner (`HiveMember.RegistryForked`).
- `BrowserHiveMember.SaveEnrollmentAsync` with a trust state, for a browser that a co-owner let in: without it, its first start was refused. Fixed: a browser that had been in another hive did not start in the
  new one, because the old hive's trust state was still there. (Found by Seven)
- Docs and demo name the licence of every voice and speech model. **Cloned voices (ZipVoice) are not for commercial use:** the code of ZipVoice is under the Apache license, its model
  files are CC BY-NC, as its model card says since October. Kokoro's built-in voices are Apache 2.0. (Found by Worf)
- `AiMeshEngine`: a 3D object (GLB, with colours, metal and roughness) from one picture, with TRELLIS.2. A picture with a see-through background is taken as it is, from any other the object is
  cut out first (RMBG-1.4). One download of 11.2 GB for files of four repositories; nothing stays on the chip between two objects. In a worker: `AiWorkerClient.MakeMeshAsync`. Gated by
  `mesh-test` (`none` and `cut` need little; `trellis2` needs a card with 4 GB or more). **RMBG-1.4 is not for commercial use**, and the part that looks at pictures has the DINOv3 License.
- Models learn from examples: `AiTrainingEngine` teaches a GGUF chat model with `SpawnDev.ILGPU.ML`'s LoRA trainer, on this device. A tenth of the examples is kept aside, the model is tried
  with them before the first round and after each one, and the adapter of the best round is what comes back, in the files of PEFT. It can go on from an adapter, be stopped with what was learned
  so far (`AiTrainingRequest.Enough`), and gives the same adapter for the same seed. `PreviewAsync` shows what the model sees of an example and which part it learns, without a chip.
  Seen to learn: Llama's kind (SmolLM2 360M: 36 steps in 92 s on a GeForce 940MX with 2 GB) and Qwen3 (0.6B: 168 s there). From a file on a disk only, so not in a browser yet.
  `AiTrainingData` reads what people have: JSON Lines, JSON and CSV, as OpenAI, ShareGPT and Alpaca write them, and says by line what is wrong. Gated by `train-test`.
- Models learn from real chats: an example can have the assistant's tools (`AiTrainingExample.ToolsJson`), answers that are only shown (`OnlyShown`, OpenAI's `weight` 0) and thoughts (`Think`), and
  `AiTrainingData` reads and writes all three. `AiTrainingRequest.Rival` is the adapter in use now: it is tried on the same examples kept aside, so a host can refuse a new one that is worse. The new
  `train-test qwen3 cuda tokens` compares the token ids of real chats with those of a training. Answers with thoughts need ILGPU.ML 5.8.86: before it `<think>` in a text is read as three tokens.
- Fixed: a request for a chat with a model that only draws, speaks or hears (`sd-turbo`) was refused after the loaded models had been dropped to make room for it. It is refused first now
  (`IAiModelProvider.ChatsAsync`; a provider that has other models beside chat models should implement it), and a hive does not count such models as ready. Gated by `local-models-test`. (Found by Lore and Worf)
- `HubModelProvider.OpenAsync` opens the file of a chat model, and `HubModelOption.FilesOf` names the model whose files another one shares: deleting the second leaves the first its file.
- **Changed: a router answers the hive's routes (`/ai/hive/*`) only if its host turns them on** (`AiApiRouter.AllowHiveDirectives`). They load and unload models, with any adapter that the server can
  read, and change its budget and mode, and until now whoever reached the server could use them. Update every server that others can reach. `AiWorkerServer` turns them on for its own page. A program
  that steers a server through these routes has to set it, and to answer them to nobody else. Gated by `hive-unit`.
- **Changed: other members of a hive can ask a server for chats, embeddings, its lists of models and what an answer has made, and for nothing else** (`HivePeerRoutes`). Every request was passed on, in a
  browser also those that delete or add models. `HiveAiServerHost.Allows` decides otherwise. Gated by `hive-swarm-unit`.
  **A program with routes of its own for the hive (its own `IAiFrameChannel` or `HiveAiServe`) loses them with this update until it names them there:** the other side gets a 404 "unknown route", and
  this one says nothing. Set `Allows` before the session starts, see Docs/hive.md. (Found by Worf)
- Changed: `AiVoiceEngine.SpeakWithVoiceAsync` and `AiWorkerClient.SpeakInVoicePcmJsAsync` have a new optional parameter before the cancellation token: pass that one by its name.
- `AiApiRouter.Offers`: a host says which chat models a router answers for. The others are on none of its lists, and a request for one is a 404, word for word as for a name that nobody has. For what a model has learned from private chats, which it
  could repeat to other programs. Gated by `local-models-test`.
- `AiVoiceEngine.ZipVoice`: the model for recorded voices as one download (184 MB) and one deletion. Its vocoder is of another repository (`HubModelOption.FilesElsewhere`), and it comes from
  the store now like every other file: until now a desktop fetched its 54 MB again at every load, and nothing worked offline. `VocoderArchiveUrl` and `VocoderMember` are obsolete.
  Gated by `own-voice-test`.
- A recorded voice says a long text in parts (`SpeakWithVoiceAsync`), as `SpeakAsync` did: past 250 characters it lost words. With `transcribe` it is heard, and a part with the wrong words is
  said again, at most twice; `AiSpeech.WordErrorRate` tells. In a worker: `listenBack` of `SpeakInVoicePcmJsAsync`.
- `AiWorkerClient.PrepareVoiceAsync(..., Float32Array, ...)` moves a recording to the worker (it went as JSON numbers), and `ForgetVoiceAsync` drops a voice there.
- `AiVoiceEngine.MakeRoomForRecorded`, `IsRecordedLoaded`, `IsBuiltInLoaded`, `EvictRecordedAsync` and `EvictBuiltInAsync`: a host with little memory counts the two voice models one by one.
- `AiVoiceEngine.Kokoro`: the Kokoro voice model with its 28 English voices as one download (340 MB) and one deletion. `HubModelOption.Speaks` marks a model that speaks, which no list
  offers to be asked. Gated by `voice-pull-test`.
- Fixed: a model of several files counted as installed when its main file was there: one of the others that was missing was never fetched again, and the size was that of the main file.
  Gated by `voice-pull-test`.
- Fixed: a long text broke the engine on a slow chip (GeForce 940MX, from about 200 characters): one kernel of Kokoro's vocoder ran longer than the 2 s after which Windows resets a graphics
  driver. A text is said in parts now, as long as the measured speed allows, and none is longer than the model can take. A long sentence is cut evenly, at a comma if there is one, so
  that no word is left over to be said alone; an emoji that is left over is not said. Gated by `voice-pull-test`.
- On SpawnDev.ILGPU.ML 5.8.86: a damaged or hostile model file from somebody else can no longer end the process, hang it or take its memory.
- **Fixed with it: LFM2 and LFM2.5 as GGUF files.** The last scaling of the model was left out. Answers were more random than the temperature asked for, the most likely word was now and then another one, and log-probabilities were
  too even. Whoever lowered the temperature for such a model because of that can set it back. Checked against llama.cpp. ONNX files of these models were right.
- On SpawnDev.ILGPU 5.4.99. Fixed with it (since 5.4.97), on OpenCL: embeddings made while another model answered came out wrong, and so did the answer. And the server keeps the kernels that an OpenCL
  driver has built (`OpenCLKernelStore`): on an Intel HD 620 Qwen3 0.6B read its first prompt in 2.3 s from the second start on, instead of 25 s in every start.
- Pictures with FLUX.2 klein 4B (`flux2-klein`, Apache 2.0) beside SD-Turbo, which stays the default: up to 1024x1024, and it changes or combines pictures it is given.
  `AiImageEngine.GenerateAsync(AiImageRequest)` takes size, steps, pictures and a callback that is told how far it is; the older call is the same as before.
  `AiWorkerClient.DrawAsync` does the same for a page, and hands the pixels over without a lap through JSON.
  `AiImageEngine.SdTurbo` and `Flux2Klein` are their downloads (`HubModelOption.Draws`), `ImageModelOption.License` their licences. Gated by `picture-test`.
- `/v1/images/edits`: pictures changed or combined by a model that can (`flux2-klein`), as OpenAI's API has it. PNG files, as data URLs in the JSON body; `SpawnDev.AI.ServerHost`
  also takes the form that OpenAI's clients send. No masks. `AiImageInput.FromPng` reads such a file, and `AiWorkerClient.DrawAsync` takes pixels the page has outside .NET.
- In a browser, the pixels of `flux2-klein` go from the page to the chip and back, and never into .NET. `AiImageInput.Put` and `AiImageRequest.Take` do it for any host: the engine calls them
  while the model is its own, and `NeededBytes` counts the pictures while room is made for the model. Together they have 4096x4096 pixels at most. `sd-turbo` still hands out bytes: its pipeline has nothing else. Gated by `picture-test`.
- `/v1/images/generations` heeds `size`. It was ignored; a size the model cannot draw is a 400 now.
- Videos with LTX-Video 2B (`AiVideoEngine`): from words, and beginning or ending with a picture, up to 704x480 and 121 frames, the same again with the same seed. The host brings what makes a
  file of the frames (`IAiVideoEncoder`), so this library depends on no codec. The frames stay on the chip, and nothing of the model between two videos. In a worker:
  `AddSingleton<IAiVideoEncoder, ...>()` and `AiWorkerClient.MakeVideoAsync`. Its licence (LTXV Open Weights) has limits, see `VideoModelOption.License`. Gated by `video-test`.
- Room is made for what the picture model takes (`AiImageEngine.NeededBytes`), not for 2.6 GB whichever it is.

## SpawnDev.AI.Server 1.5.6 + SpawnDev.AI 1.5.2 - 2026-12-23 - Ollama's own clients, Claude Code, the models of other programs

What the browser hive member needed from the server (SpawnDev.AI.Hive itself is not packaged). Gated by `hive-browser-unit` 27/27,
`hive-browser-test` 13/13 and `hive-m1-test` 14/14 (2026-12-02, Swarm 0.3.10 / Hive 0.3.5).

Release gate (RTX 4070, code b83f7d8, clean build, SpawnDev.ILGPU 5.4.96 / SpawnDev.ILGPU.ML 5.8.83): heavy browser suite 92 / 0 / 0; `hive-test` 96/96, `hive-transport-test` 42/42,
`resume-test` 63/63, `ollama-client-test` 56/56 and `local-models-test` 24/24 (with Ollama 0.34.4), `pass-test` 15/15, `warm-test` 4/4, `speech-merged-test` 6/6, `voice-test` 2/2,
`face-test` 14/14, `memory-test` 9/9, `lora-test` 9/10 (the documented syn-30 near-tie of the session engine); the hive gates: `hive-m1-test` 14/14, `hive-m2-test` 26/26 x2,
`hive-swarm-test` 53/53, `hive-failover-test` 20/20, `hive-browser-test` 13/13; all eight tests without a model. Greedy answers of qwen3 1.7B (short and 1,600-token prompt), qwen3 8B,
llama3.1 8B (1,600 tokens) and a LoRA adapter are identical to those of ILGPU 5.4.69 / ML 5.8.62, at the same speed (1.7B: 185 tokens a second, 8B: 71;
measured on e1266ab, after which only the voices changed).

- **Fixed: speaking in a cloned voice failed** ("the hub could not cache the vocoder archive: 410"), in every version since 2026-12-15: before it loaded the vocoder, the server asked our hub to unpack
  it, and the hub stopped doing that on that day. It comes straight from models.spawndev.com now, and a browser keeps it in its storage like the other parts of the model (it was downloaded again at each load).
  `AiVoiceEngine.HubBaseUrl` is obsolete and has no effect. The built-in voices were not affected. New `voice-test [cuda|opencl|cpu]`: a cloned voice says a sentence, and Whisper
  must understand it.
- `AiWorkerServerOptions.ServerTools` (default true). False leaves out `generate_image` and `github_lookup`, for apps that ask before they download:
  with them, "draw me a cat" loads the image model whatever model the user agreed to. Test: `ToolPlumbingTests.ServerToolsCanBeLeftOut`.
- Ollama's own clients, checked with `ollama` 0.40.25 itself (`ollama-client-test [cpu|cuda|opencl] [path of ollama.exe]`): list, run, ps, show, stop, pull, rm.
  - New routes: GET `/api/ps`, POST `/api/pull` (progress frames or `stream: false`), DELETE `/api/delete`. The last two answer 403 unless the host sets
    `AiApiRouter.AllowModelChanges`; `HubModelProvider.RefusePull` lets a host refuse one download (no room). `IAiModelProvider` gets `InstalledAsync`,
    `CanChangeModels`, `PullAsync` and `DeleteAsync`, all with defaults.
  - `AiApiRouter.InstalledModelsOnly` (default false): only models on this device are listed and served, the others are a 404. Without it a request for a
    configured model downloads it, whatever its size.
  - A generate without a prompt, or a chat without messages, loads the model, or unloads it with `keep_alive` 0. It used to answer an empty question.
  - Fixed: `created_at` was unreadable for Go (the + of its offset is escaped as \u002B in JSON): times are UTC with a Z now. `/api/show` read only `model`, and
    Ollama's program also sends it empty, with the name in `name`. `/api/tags` had no `digest` and `modified_at`, which crashed `ollama list`. `/api/generate`
    ignored `system`.
- Models that other programs keep on this computer, served from where they lie, without a copy (`local-models-test [cpu|cuda|opencl] [path of ollama.exe]`):
  - `LocalModels` finds those of Ollama, LM Studio, Hugging Face's cache and any folder; `LocalModelProvider` serves them and never changes or deletes one. Files in a folder laid out
    as owner/repo get the name Ollama gives them, `hf.co/owner/repo:Q4_K_M`.
  - A model that is cut into several files (`name-00001-of-00003.gguf`) is one model, once all of them are there: `LocalModel.Parts`, and `OpenRead` for its bytes as one stream. Until now these were left out.
  - `CombinedModelProvider` makes several providers one: a server's own downloads and these. `/api/delete` of another program's model is a 403 that says so.
  - Fixed: `OllamaModelStore` found nothing of a current Ollama (0.40.25), which keeps its manifests in `manifests-v2`; the old folder is read after it. A manifest list (one manifest per
    runner) is read too. **Names change** for models from other hosts: `hf.co/bartowski/X:Q4_K_M` as Ollama shows it, no longer `bartowski/X:Q4_K_M`; requests may still leave the host out.
- `AiApiRouter.StreamPulse` (default 10 s, zero: never): a chat stream that is silent for so long gets a sign of life, a `ping` event on `/v1/messages` (as Anthropic sends it) and
  a comment line on `/v1/chat/completions`. Claude Code (2.1.357) gives up a silent stream after 5 minutes and asks again; with the pings it waits 10, which is its limit in any case. Ollama's format has no such thing.
- Fixed: `/v1/chat/completions` answered a request with `tools` and `stream: true` with a JSON body instead of a stream. OpenAI's own library (2.15.0) reads nothing of that: no text,
  no call, no error. Text streams now, the markup of a call stays out of it, and the calls follow, each whole in one chunk (`finish_reason: "tool_calls"`).
  `stream_options.include_usage` is answered: a last chunk with the token counts.
- Claude Code (2.1.357) answers through `/v1/messages`; four faults it showed, all in `ollama-client-test` now:
  - `system` as a list of blocks was ignored, and Claude Code always sends a list. System messages before the first answer join it.
  - A conversation longer than the context lost its beginning in the middle of a word, the system prompt first, and nobody was told.
    `/v1/messages` and `/v1/chat/completions` answer 400 now, in the services' own words ("prompt is too long: N tokens > M maximum",
    `context_length_exceeded`), also for a stream; Claude Code explains it or compacts. `/api/chat` forgets the oldest whole messages, as Ollama does, and keeps
    system messages, the latest question and the last message (`truncate: false`: 400). A tool's result goes together with its call. It forgets in steps of
    a quarter of the context, so most turns still reuse the cached prefix. In code: `AiChatRequest.LongPrompt` and `AiPromptTooLongException` (SpawnDev.AI), and
    `AiChatEngine.ChatStreamAsync` with `onStart`, which is called when the model is loaded and the prompt fits: the OpenAI and Anthropic streams start then, so
    a model that does not load is an error status too and no longer an event in a 200.
  - `/v1/messages/count_tokens` left out the tools, most of Claude Code's prompt.
  - Text blocks of one message were joined without a break.
- `ModelRegistry.ContextLengthFor`: a context length per model, for a host that gives each one what its chip has room for. The cache is allocated in full at the load:
  Qwen3 0.6B holds 979 MB with 2,048 tokens, 1,214 MB with 4,096 and 1,684 MB with 8,192, at the same speed (GeForce 940MX, CUDA). `/api/ps` says the real length.
- `AiChatEngine.DefaultOutputTokens` (512, as before): how long an answer gets when the request sets no limit. `num_predict` -1 and -2 ("until it is done") now
  go to the server's own cap; they were taken for "no limit given" and ended at 512.
- Tests: `hive-failover-test` printed the failures of its last part (a peer that really crashes) and did not count them, so that part could not fail.
- ServerHost: CUDA kernels compiled in an earlier start are read from disk (`CudaKernelStore`, SpawnDev.ILGPU 5.4.96).
- `/ai/hive/*`: `{ "id": assignment id }` bodies for load / pin / unpin / unload (400 `not_an_assignment_id` for an unknown one),
  POST `/ai/hive/expect { ids, end }` (announce a Load before it is acknowledged, so a request routed in the gap waits instead of a 409),
  GET `/ai/hive/state?cached=0` (in-memory only, for a poll).
- `IAiFrameChannel` (implemented by `AiWorkerClient`), `AiFrameRelay` and `AiWireFrameTransport.RelayAsync`: one frame server's answer relayed
  onto another frame transport; `HiveAiServerHost` serves through a router or a relayed channel.

## SpawnDev.AI.Server 1.5.5 + SpawnDev.AI 1.5.1 - 2026-12-01 - Hive serving, Whisper's merged decoder

Release gate (RTX 4070, code 7c08d53, SpawnDev.ILGPU.ML 5.8.56 / SpawnDev.ILGPU 5.4.63, SpawnDev.Hive 0.3.4 / Swarm 0.3.7 / RTC 2.5.12): heavy
browser suite 91 / 0 / 0 (ZipVoice speaks again: it failed 3 of 91 on ML 5.8.54); `hive-test` 96/96, `hive-transport-test` 42/42,
`resume-test` 63/63, `pass-test` 0 failed, `lora-test` every line as before (the documented syn-30 near-tie of the session engine),
`warm-test` 4/4, `speech-merged-test` 6/6; the hive gates: `hive-m2-test` 26/26 x5 and its three red modes failing where they must,
`hive-swarm-test` 53/53, `hive-failover-test` 20/20, `hive-m1-test` 13/14 then 14/14 x2 (one browser close reported as ChannelClosed,
not reproduced; with SpawnDev.Swarm), and the model-free units.
The rest of the documented release gate, run 2026-12-02 after the push (it had been skipped; nothing changed): the golden A/B against 999e294
(ML 5.8.50, the last golden-verified build): `chat-bench` greedy output IDENTICAL for qwen3:1.7b-q8_0 at 0 and 1,300 words, qwen3:8b at 0 and
the long-prompt llama3.1:8b (Q4_K_M, v layout unlike q|k) at 1,300, and `lora-ab` IDENTICAL; decode rate the same (qwen3:1.7b-q8_0 batch
decoder, 4 alternating runs: 185.6 vs 185.8 tok/s); a cold nuget.org-only restore of Server, ServerHost, Demo and TestRunner succeeds.

- **Server: hive serving.** `ModelRegistry` on SpawnDev.ILGPU.ML's `ModelResidency`, with a Managed mode: Load / Pin / Unload / Drain directives,
  a per-device budget, Loading / Failed / Evicted assignment state, planner telemetry per resident model, cached models, recent evictions; the
  `/ai/hive/*` routes (GET `state`, `canfit`; POST `load`, `pin`, `unload`, `drain`, `budget`); Load with `mayEvict` (exactly the named assignments
  may be dropped, else 409 `model_room` with what it needs); a request for an assignment still loading waits for it; `HiveAiClient` /
  `HiveAiServerHost`. The hive peer itself (SpawnDevAiHiveHost, HiveSwarmBinding, HiveChatRouter on SpawnDev.Hive / Swarm) stays in this repo's SpawnDev.AI.Hive project, not packaged; this package has no hive dependencies.
- **SpawnDev.AI 1.5.1: the protocol types the hive uses.** `AiChat.Adapter` / `AdapterStrength`, `resume_final_message`, `HiveAiWire`,
  `AiWireFrame` headers.
- **Speech: Whisper's merged decoder.** `AiSpeechEngine` loads `decoder_model_merged.onnx` (one copy of the decoder weights: about 113 MB less for
  whisper-tiny) and falls back to the two-file pair; `speech-merged-test` checks the transcript is identical to the pair's (red-checked).
- A warm-up follows the model actually resident (`ModelRegistry.LoadGeneration`): a model evicted or swapped away is warmed again.
- On SpawnDev.ILGPU.ML 5.8.56 and SpawnDev.ILGPU 5.4.63. ML 5.8.56 fixes ZipVoice text-to-speech: shape values downstream of an `If` were
  folded as constants, so the relative-position bias was an empty tensor (wrong audio up to ML 5.8.53, a hard failure on 5.8.54).

## SpawnDev.AI.Server 1.5.4 - 2026-11-26 - SpawnDev.ILGPU.ML 5.8.34, SpawnDev.ILGPU 5.4.54

On SpawnDev.ILGPU.ML 5.8.34 (was 5.8.33), SpawnDev.ILGPU 5.4.54 (was 5.4.53). No API change.

- **Browser: a returning visitor's models start without generating their shaders again.** SpawnDev.ILGPU.ML's shader cache
  (`ShaderCacheStore`, on by default on WebGPU in the browser) keeps the generated WGSL in OPFS (`ilgpu-ml-shaders`, about
  200 KB per model) and imports it on the next visit; MobileNetV2's first run went from about 300 ms to about 50 ms in
  SpawnDev.ILGPU.ML's measurement. Each entry records the builds of the code it was generated from (SpawnDev.ILGPU 5.4.54), so
  an update never loads a stale shader. `ShaderCacheStore.Enabled = false` opts out.
- Release gate (RTX 4070, against 1.5.3): heavy browser suite 91 / 0 / 0; `pass-test` 0 failed; `lora-test` every line as
  before; the four greedy JSON outputs byte-identical; decode the same (qwen3 184.5 / 175.2, llama3.1:8b 71.8 tok/s).

## SpawnDev.AI.Server 1.5.3 + SpawnDev.AI 1.5.0 - 2026-11-26 - Ollama's defaults and each model's own

- **The Ollama routes (`/api/chat`, `/api/generate`) resolve options as Ollama does**: Ollama's defaults (its
  `DefaultOptions`: temperature 0.8, top_k 40, top_p 0.9, repeat_penalty 1.0, repeat_last_n 64, min_p and presence_penalty 0,
  a random seed), then the model's own PARAMETERs (the params layer of its Ollama manifest: qwen3 temperature 0.6, top_k 20,
  top_p 0.95; gemma3 top_k 64, top_p 0.95; ministral-3 temperature 0.15), then the request's `options`. **A client that sends
  no options now samples, as on Ollama; it got greedy decoding before.** `temperature: 0` is still greedy. `num_predict`
  absent or <= 0 keeps the server's own cap (512, clamped to `MaxOutputTokens`) where Ollama would run to the end of the
  context. The OpenAI-compatible and Anthropic routes are unchanged (greedy unless the request sets a temperature), and so is
  the browser worker client, which always sends its options.
- `AiModelInfo.DefaultOptionsJson` (SpawnDev.AI 1.5.0): the model's params layer as JSON, filled by
  `OllamaCacheModelProvider`.
- Known edge: a model whose PARAMETERs set `min_p` or `presence_penalty` and that runs on the session engine refuses a request
  without options (400), as it would refuse those options sent explicitly. None of the library models do (checked: gemma3,
  llama3.1, ministral-3, qwen3, smollm2).
- Checked on the desktop host (CUDA): with only `seed` set, qwen3:1.7b-q8_0, llama3.1:8b and gemma3:270m each give exactly the
  reply of their resolved options spelled out (qwen3: 0.6 / 20 / 0.95; llama3.1: 0.8 / 40 / 0.9; gemma3: 0.8 / 64 / 0.95),
  which differs from greedy.
- Release gate (RTX 4070, against 1.5.2): heavy browser suite 91 / 0 / 0; `pass-test` 0 failed; `lora-test` every line as
  before; the four greedy JSON outputs byte-identical (they pass explicit options). Cold nuget.org-only restore.

## SpawnDev.AI.Server 1.5.2 - 2026-11-26 - SpawnDev.ILGPU.ML 5.8.33, SpawnDev.ILGPU 5.4.53

On SpawnDev.ILGPU.ML 5.8.33 (was 5.8.32), SpawnDev.ILGPU 5.4.53 (was 5.4.51). No API change.

- Convolutions on small grids run a 32x32-tile kernel on the desktop (the image, speech and voice models' late layers);
  results bit-identical.
- A captured WebGPU replay returns after its submit; the readback is the one GPU wait (Chrome charges about 2.9 ms per
  waited submit). Nothing in this server awaits a replay without reading its result.
- Model stores tell an unreadable sidecar (a scanner holding it) from a missing one and retry instead of re-downloading.
- SpawnDev.ILGPU 5.4.52 / 5.4.53: the WebGPU dispatch helper loads outside a page (Node), timed replays report each dispatch.
- Release gate (RTX 4070, against 1.5.1): heavy browser suite 91 / 0 / 0; `pass-test` 0 failed; `lora-test` every line as
  before; the four greedy JSON outputs byte-identical; decode the same (batch decoder, tok/s: qwen3 185.3 / 176.2, llama3.1:8b
  71.7). Cold nuget.org-only restore of Server, ServerHost, Demo and TestRunner.

## SpawnDev.AI.Server 1.5.1 - 2026-11-26 - top_k and top_p together

- **`top_k` and `top_p` sent together now both apply**, as in Ollama and llama.cpp: the k best tokens, then the nucleus of
  those (SpawnDev.ILGPU.ML's "sample" strategy, then min-p). Only `top_k` was applied before and `top_p` was dropped. **Sampled
  replies change** for clients that send both, which most Ollama clients do by default (top_k 40, top_p 0.9). Greedy
  requests are unchanged. On the batch-decoder engine (qwen2, qwen3, llama); a session-engine model keeps `top_k` alone,
  as before, because that engine has no combined mode. Applies to the Ollama, OpenAI-compatible and Anthropic routes.
- Test `TopKWithTinyTopPSamplesTheGreedyReply` (heavy, through the worker): top_k 1000 with top_p 0.01 at T = 1.5 is the
  greedy reply token for token; the control (top_p 1) differs.
- Release gate (RTX 4070, against 1.5.0): heavy browser suite 91 / 0 / 0; `pass-test` 0 failed; `lora-test` every line as
  before; the four greedy JSON outputs (qwen3 0 / 1,300 words, llama3.1:8b 1,300, lora-ab) byte-identical. Desktop host:
  gemma3:270m (session engine) gives the same reply with top_k + top_p as with top_k alone.

## SpawnDev.AI.Server 1.5.0 + SpawnDev.AI 1.4.0 - 2026-11-26 - min_p and the presence penalty

- **`min_p`, `presence_penalty` and `repeat_last_n` reach the sampler.** Ollama `options.min_p` / `presence_penalty` /
  `repeat_last_n`; OpenAI `presence_penalty` and `min_p` (non-standard, accepted as vLLM and llama.cpp do). New
  `AiGenerationOptions.MinP`, `PresencePenalty`, `RepeatLastN` (SpawnDev.AI 1.4.0), forwarded by `AiWorkerClient` too. They
  were read nowhere: a client's min_p was silently dropped. SpawnDev.ILGPU.ML runs them on the batch-decoder engine
  (qwen2, qwen3, llama).
- **A model that cannot honour an option refuses it as the client's error.** A session-engine model (e.g. gemma3) with
  `min_p` or a presence penalty: a 400 with SpawnDev.ILGPU.ML's explanation, or an `error` line once a stream has started
  (was an unhandled 500 with a stack trace). `min_p` on a greedy request is not refused (min-p only filters sampling).
- **Out-of-range values are a 400**, never corrected silently: `min_p` outside [0, 1], a non-finite `presence_penalty`, a
  negative `repeat_last_n`.
- OpenAI and Anthropic error bodies carry the code / type of their status (`code: null`, `invalid_request_error` for a 400);
  every error said "model not found" before.
- Test `MinPOneSamplesExactlyTheGreedyReply` (heavy, through the worker): at min_p = 1 a T = 1.5 sample is the greedy reply
  token for token, while the control (T = 1.5, no min_p) differs.
- Release gate (RTX 4070, against 1.4.9 on the same card): heavy browser suite 90 / 0 / 0; `pass-test` 0 failed; `lora-test` every
  line as on 1.4.9 (the documented syn-30 near-tie); chat-bench qwen3:1.7b-q8_0 at 0 and 1,300 words, llama3.1:8b at 1,300 and
  `lora-ab`: all four JSON outputs byte-identical to 1.4.9's (decode the same within noise). Desktop host checked by hand:
  the 400s, min_p + presence on the batch decoder (Ollama and OpenAI routes), gemma3:270m (session engine) refusing a sampled
  min_p with a 400 and an error line when streaming, and running a greedy request that carries min_p. Cold nuget.org-only
  restore of Server, ServerHost, Demo and TestRunner.

## SpawnDev.AI.Server 1.4.9 - 2026-11-26 - model residency on SpawnDev.ILGPU.ML 5.8.32, SpawnDev.ILGPU 5.4.51

On SpawnDev.ILGPU.ML 5.8.32 (was 5.8.30), SpawnDev.ILGPU 5.4.51 (was 5.4.49). No breaking change: `GpuResidency` is kept,
marked `[Obsolete]`.

- **Which models stay on the GPU is decided by SpawnDev.ILGPU.ML's `ModelResidency`** (replaces this package's
  `GpuResidency`). The budget is now the accelerator's own, so it counts everything ILGPU allocated (KV caches and scratch
  pools included, not only the registered models), and idle pooled scratch is given back before any model is dropped.
  - Browser: a 4 GiB budget, as before.
  - Desktop CUDA (ServerHost): the driver's real free memory at every decision, so the desktop's and other processes' GPU
    use is seen; a third of the memory free at start is kept in reserve beyond each model (the old budget was two thirds of
    free at start). Other desktop backends: a 4 GiB budget.
  - Each eviction is logged: `[ModelResidency] dropped '<kind>' (<MB>, <reason> for '<kind>')`.
  - The speech endpointer (VAD) is no longer in the table: it is small and never evicted; its memory is still counted.
- `GpuResidency` is `[Obsolete]`, unchanged and no longer used by the server; it will be removed in a later minor version.
- SpawnDev.ILGPU.ML 5.8.31 / 5.8.32 for the image, speech and voice models: Conv -> BatchNorm folded, Conv -> Relu applied in
  the convolution's stores, a 1x1 convolution kernel, kernels compiled on first use, and on WebGPU a run ends with a submit
  instead of a completion wait (outputs are read back in queue order, so results are unchanged). Models load whole from hosts
  that gzip their responses.
- Release gate (RTX 4070, against 1.4.8 on the same card): heavy browser suite 89 / 0 / 0; `pass-test` 0 failed; `lora-test`
  cuda: every line as on 1.4.8, including the documented syn-30 near-tie of the session engine (23/24; the batch decoder
  24/24); chat-bench qwen3:1.7b-q8_0 at 0 and 1,300 words, llama3.1:8b at 1,300 words, and `lora-ab` smollm2 Q8_0: all four
  JSON outputs byte-identical to 1.4.8's. Batch-decoder decode, tok/s, 1.4.8 -> 1.4.9: qwen3 at 0 words 185.1 -> 187.2, at
  1,300 words 172.4 -> 177.9; llama3.1:8b at 1,300 words 70.0 -> 72.5 (one run each; no change claimed).

## SpawnDev.AI.Server 1.4.8 - 2026-11-25 - SpawnDev.ILGPU.ML 5.8.30, SpawnDev.ILGPU 5.4.49

On SpawnDev.ILGPU.ML 5.8.30 (was 5.8.15), SpawnDev.ILGPU 5.4.49 (was 5.4.28), SpawnDev.SpawnJS.WebWorkers 2.2.7. No API
change.

- **Models with a SentencePiece vocabulary (Llama 2, Mistral, Gemma) get the right token ids** (SpawnDev.ILGPU.ML): the
  tokenizer took a greedy longest match. Byte-level BPE models (qwen, llama 3, smollm) are unchanged.
- **The browser model cache recovers when the browser clears the site's storage mid-session** and can be capped
  (`HubModelSource.Cache`; default no cap).
- **Compiler memory is freed after a model's first run in the browser** (SpawnDev.ILGPU.ML `CompilerCachePolicy`).
- **Float16 matrices load as Q8_0 as they stream in** when the weights would pass 75% of the device's memory, so more models
  fit an 8 GB card.
- SpawnDev.ILGPU 5.4.29 to 5.4.49: silent wrong-result fixes (unsigned division by a power of two, signed overflow on OpenCL,
  fp32 division and sqrt on OpenCL / WebGPU / WebGL, low-precision conversions), device-loss and lost-kernel fixes in the
  browser, and a failed kernel compile no longer breaks later kernels.
- Release gate (RTX 4070, against 1.4.7 rebuilt on the same card, ML 5.8.15 / ILGPU 5.4.28): heavy browser suite 89 / 0 / 0
  (10.6 min), `pass-test` 0 failed, `lora-test` cuda fails only the documented syn-30 near-tie of the session engine (the same
  line on 1.4.7), the batch decoder 24/24; chat-bench qwen3:1.7b-q8_0 at 0 and 1,300 words and llama3.1:8b at 1,300 words and
  `lora-ab` smollm2 Q8_0: all four JSON outputs byte-identical to 1.4.7's. Decode, batch decoder at 1,300 words, tok/s over
  two interleaved passes: llama3.1:8b 71.9 and 72.3 (1.4.7), 71.5 and 72.1 (1.4.8); qwen3 177.0 and 174.5, 177.4 and 177.8
  (no measurable difference). Cold nuget.org-only restore of Server, ServerHost, Demo and TestRunner resolves ML 5.8.30,
  ILGPU 5.4.49, SpawnJS 3.0.11 (demo, for the CA1416 fix). Not covered: the SentencePiece fix has no model in this gate
  (qwen, llama 3, smollm are byte-level BPE).

## SpawnDev.AI.Server 1.4.7 - 2026-11-12 - SpawnDev.ILGPU.ML 5.8.15 (short prompts' first token sooner on CUDA), SpawnDev.ILGPU 5.4.28

On SpawnDev.ILGPU.ML 5.8.15 (SpawnDev.ILGPU 5.4.28, SpawnDev.AI stays 1.3.0). No API change.

- **Short prompts answer sooner on CUDA** (SpawnDev.ILGPU.ML 5.8.15, measured by it on qwen3:1.7b Q4_K_M, RTX 4070): the
  first token of a short prompt about 2.7x sooner by default and about 2.2x with the opt-in `FastInt8Decode`. The batch
  decoder now hands out a completed token before queuing the next step, and prefill of prompts of 64 tokens or fewer uses
  split-K and 32-row-tile GEMMs; long prompts and decode speed are unchanged. (GGUF_HANDOUT_FIRST=0 restores the old order
  for an A/B.)
- **SpawnDev.ILGPU 5.4.28 fixes** that reach this server through ML: on WebGPU, a view's length read inside a kernel was
  wrong for a slice not starting on a 256-byte boundary and doubled for 64-bit elements, and kernels with by-value struct
  parameters read some parameters from the wrong slots; a DelegateSpecialization kernel could launch through a disposed
  accelerator's launcher (seen in ML's suite on WebGPU); Wasm builds `IntLength` correctly in vectorized kernels.
- `FastInt8Decode` docs: the switch also speeds prefill (ML runs Q4_K / Q6_K prefill as int8 tensor-core GEMMs under it).
- Release gate (RTX 4070 quiet, ML 5.8.15 / ILGPU 5.4.28): heavy suite 89/89, `pass-test` passes, `lora-test` cuda 9/10 (the
  documented syn-30 near-tie on the session engine; the batch decoder 24/24), `lora-ab` 24/24, chat-bench qwen3:1.7b-q8_0 at 0
  and 1,300 words and llama3.1:8b at 1,300 words (decode median 176.7 and 72.6 tok/s at 1,600 tokens): every greedy output
  and lora-ab id list byte-identical to the 1.4.6 gate's (ML 5.8.13). Cold nuget.org-only restore of Server, ServerHost, Demo
  and TestRunner resolves ML 5.8.15 and ILGPU 5.4.28.

## SpawnDev.AI.Server 1.4.6 - 2026-11-11 - SpawnDev.ILGPU.ML 5.8.13 (CUDA long-prompt fix), opt-in fast int8 decode

On SpawnDev.ILGPU.ML 5.8.13 (SpawnDev.ILGPU 5.4.25, SpawnDev.AI stays 1.3.0).

- **FIXED (CUDA, in SpawnDev.ILGPU.ML): wrong logits on prompts over 512 tokens in 1.4.5.** ML 5.8.11 / 5.8.12 ran the
  v projection on a second CUDA stream sharing q|k's matmul scratch; from 512 prefill rows v's dequantized weights could
  overwrite q|k's mid-GEMM on models whose v block type differs from q|k (most Q4_K_M builds: llama3, qwen2.5; qwen3 has
  F16 v and was not affected). Measured by SpawnDev.ILGPU.ML on qwen2.5 1.5B Q4_K_M, 854-token prompt: logits off by up
  to 27. ML 5.8.13 gives v its own matmul (overlap on / off bit-identical). WebGPU / OpenCL were never affected. 1.4.5
  users on CUDA: update.

- **Opt-in fast int8 decode (off by default).** `OllamaCacheModelProvider.FastInt8Decode` (desktop host:
  `SPAWNDEV_AI_INT8_DECODE=1`) turns on SpawnDev.ILGPU.ML's int8-activation decode GEMVs (llama.cpp / Ollama's MMVQ
  scheme) for Q4_K / Q6_K models on CUDA: faster decode at a small, measured accuracy cost (KL 5.5e-3 against fp32, top-1
  96.4%, perplexity +1.1%, measured by SpawnDev.ILGPU.ML). ServerHost chat-bench, qwen3:1.7b (Q4_K_M), RTX 4070, 26-token
  prompt, interleaved off / on / on / off: batch decoder 233.7 / 234.7 -> 259.2 / 259.8 tok/s (+10.9%); the greedy text
  is identical for its first 134 characters, then continues as a coherent alternative. CUDA only (no effect on WebGPU /
  OpenCL, so the browser demo has no toggle); not Q8_0 / F16 / MXFP4, not the Q6_K LM head, not batched multi-sequence
  steps. Applied when a model loads (the switch is process-wide in SpawnDev.ILGPU.ML): set it before loading.
  **Correction (2026-11-11, after release):** on ML 5.8.13 the same switch ALSO runs prefill (prompts of 2+ tokens) of
  Q4_K / Q6_K weights as int8 tensor-core GEMMs (GPUs with int8 tensor cores; env GGUF_INT8_ACT_GEMM=0 keeps prefill on
  the f16 path), so it changes prefill numerics too: measured by SpawnDev.ILGPU.ML (RTX 4070, qwen3:1.7b Q4_K_M) at KL
  4.3e-3 against fp32 on 32..320-token prefills, the same top-1 token 10 of 10. The bench numbers above were taken on ML
  5.8.12, before the int8 prefill existed.
- ML 5.8.12 also brings CUDA prefill ~+23% (F16 split-MMA).

## SpawnDev.AI.Server 1.4.5 - 2026-11-10 - SpawnDev.ILGPU.ML 5.8.11 (faster CUDA decode)

On SpawnDev.ILGPU.ML 5.8.11 (SpawnDev.ILGPU 5.4.24, SpawnDev.AI stays 1.3.0). No API change.

- Faster decode on the batch decoder (ML 5.8.7 - 5.8.11: GEMV warp reductions, vector decode attention, fused Add+RMSNorm,
  top-K on the GPU, and on CUDA the v projection overlapped with q/k through CUDA graph fork/join). ServerHost chat-bench,
  qwen3:1.7b-q8_0, RTX 4070, batch decoder greedy, median of 5: 166.9 -> 182.3 tok/s at a 26-token prompt, 141.3 -> 174.1
  at 1,602 tokens. Greedy text identical to 5.8.6 on both engines at a 26-token prompt.
- ML 5.8.7+ builds with FP contraction and explicit FMAs, and 5.8.11 fixes the rotary of joined projections (CUDA logits move
  by up to ~3e-4). LoRA over Q8_0 (`lora-ab`, smollm2:360m-instruct-q8_0): greedy ids identical to 5.8.6 on all 24 lines in
  every phase.
- `lora-test cuda`: the session engine's base phase is now 23/24 on CUDA too (syn-30 step 3, the same near-tie OpenCL has
  had since 5.8.4): '.' 11.4022 vs '0' 11.4019 at that step on CUDA, a margin of 3e-4 against a 5e-3 logit gap between the
  engines (measured with ML's Bench_OllamaGreedyDivergence_Margin). The batch decoder is 24/24. `lora-test` now names each mismatching line, its first differing step and both
  id sequences.
- Release gate (RTX 4070 quiet, ML 5.8.11): heavy suite 89/89, `pass-test` 15/15, `lora-test` cuda 9/10 (the near-tie above),
  `lora-ab` 24/24 vs 5.8.6, chat-bench as above.

## SpawnDev.AI.Server 1.4.4 - 2026-11-06 - SpawnDev.ILGPU.ML 5.8.6 (faster Q8_0 decode in the browser)

On SpawnDev.ILGPU.ML 5.8.6 (SpawnDev.ILGPU 5.4.16, SpawnDev.AI stays 1.3.0). No API change.

- The batch decoder regroups Q8_0 weights in place at load (`GGMLType.Q8_0G`: per 8 blocks, the 8 fp16 scales as a header, then
  the 256 int8 values; same bytes, no extra memory). Qwen3-1.7B Q8_0 in Chrome WebGPU on an RTX 4070 (measured by
  SpawnDev.ILGPU.ML): decode 147.4 -> 166.3 tok/s at a short prompt, 130.6 -> 145.4 at 1,826 tokens. CUDA gains ~1.5%.
- LoRA over Q8_0 bases: ServerHost `lora-ab` (new) runs the synthetic fixture adapter on smollm2:360m-instruct-q8_0 on the batch
  decoder (set at load, cleared in place, swapped back in place). Against 5.8.5 the greedy ids are identical on all 24 lines in
  every phase, with the float-order-changing Q8 paths off and with the defaults. SmolLM2-360M regroups only ffn_down (K = 2560);
  SpawnDev.ILGPU.ML's `Training_DecoderLora_OverQ8Grouped_MatchesNative` covers a fully regrouped model.

## SpawnDev.AI.Server 1.4.3 - 2026-11-06 - SpawnDev.ILGPU.ML 5.8.5 (faster Q8_0 decode)

On SpawnDev.ILGPU.ML 5.8.5 (SpawnDev.ILGPU 5.4.16, SpawnDev.AI stays 1.3.0). No API change. Skips 5.8.4: its CUDA-graph decode
replay was not invalidated by an in-place LoRA swap, which ServerHost `lora-test` caught (batch decoder base after clearing
the adapter 2/24; 5.8.5: 24/24).

- Q8_0 GGUF models decode about 1.8x faster on CUDA (a vector Q8_0 GEMV, decode attention that skips chunks past the
  position, CUDA-graph replay of decode steps, Q8_0 prefill on tensor cores). ServerHost chat-bench, qwen3:1.7b-q8_0,
  RTX 4070, batch decoder greedy, median of 5: 82.5 -> 164.0 tok/s at a 26-token prompt, 71.9 -> 140.8 at 1,602 tokens;
  greedy text byte-identical to 5.8.3 on both engines at both lengths.
- An in-place adapter swap (`ModelRegistry.SetAdapterAsync` on a resident batch-decoder model) takes effect on the next
  decode on CUDA and WebGPU: the decoder now drops its recorded decode steps when its LoRA set changes.
- ML also fixes a per-run output leak in 23 pipelines and adds a Q6_K vector decode GEMV.
- Release gate (RTX 4070 quiet, ML 5.8.5): heavy suite 89/89, `pass-test` 15/15, `lora-test` cuda 10/10, browser qwen3:4b
  decode 67.1 tok/s.
- Known: `lora-test opencl` session engine, base phase, is 23/24 against the fixture (5.8.3: 24/24): a near-tie on one
  line (syn-30 step 3, logits 11.40754 vs 11.39705) flipped by 5.8.4's tree-summed RMSNorm. CUDA is 24/24.

## SpawnDev.AI.Server 1.4.2 - 2026-11-05 - SpawnDev.ILGPU.ML 5.8.3

On SpawnDev.ILGPU.ML 5.8.3 and SpawnDev.ILGPU 5.4.16 (SpawnDev.SpawnJS 3.0.8; SpawnDev.AI stays 1.3.0). No API change.

- The batch decoder's prefill gets ML 5.8.3's rebuilt tensor-core GEMMs and the ldmatrix flash prefill (all bit-identical to the kernels
  they replace).
- LoRA training for Vertex: the llama3.1:8b step (1,600 tokens, rank 16, RTX 4070) 4.5 s -> 1.78 s since 5.8.2.

## SpawnDev.AI.Server 1.4.1 - 2026-11-05 - training data that matches inference, LoRA adapters

On SpawnDev.ILGPU.ML 5.8.2 (SpawnDev.AI stays 1.3.0). For Vertex's LoRA training with SpawnDev.ILGPU.ML.

- **`AiChatEngine.PassObserver`**: every generation pass (each tool round too) as an `AiChatPass`: the messages and tools it was built
  from, `PromptTokenIds` (the exact ids sent: chat template applied, thinking suppression prefilled), `RenderedPrompt` (those ids as
  text with special tokens kept), `GeneratedTokenIds` (as sampled; the ending stop token excluded), `EndOfTurnTokenIds` (the template's
  stop ids), `EndTokenId` (the stop token that actually ended the pass, e.g. llama 3.1 eot 128009 vs eom 128008), `RawOutput` /
  `VisibleText`, token counts, reused prefix, timings, and `AdapterLabel`. Training input = prompt ids + generated ids + the end token is
  the inference sequence by construction. Null observer costs nothing; a throwing one is reported through PerfLog.
- **`AiChatEngine.TokenizeAsync` / `DecodeAsync`**: the tokenizer exactly as the chat template uses it, for targets the model did not write.
- **LoRA adapters: `ModelRegistry.SetAdapterAsync(model, adapterDirectory | LoraAdapterSet, label)`**: PEFT adapters on either engine,
  remembered per model and applied at every load; on a resident batch-decoder model swapped in place (no reload); null = base model.
  `IAiModelProvider.LoadAsync` gained a LoRA overload (default implementation: base model only).
- Release gate (RTX 4070 quiet, stable packages after a cold nuget.org-only restore): heavy suite 89/89, browser decode qwen3:4b 65.6 tok/s.
- Tests: ServerHost `pass-test` (15 checks) and `lora-test` (10 checks: SpawnDev.ILGPU.ML's smollm2:360m synthetic adapter fixture, both
  engines 24/24 equal to ML's own adapter ids, cleared 24/24 base, in-place swap 24/24).

## SpawnDev.AI 1.3.0 + SpawnDev.AI.Server 1.4.0 - 2026-11-03 - long-term memory, faces, model install, the batch decoder by default

On SpawnDev.ILGPU.ML 5.8.1 and SpawnDev.ILGPU 5.4.15. Release gate (RTX 4070, installed Chrome, stable packages from a cold nuget.org-only
restore): heavy suite 89/89; chat-bench llama3.1:8b CUDA (3,665-token prompt) greedy output identical on both engines.

- **AiMemoryStore / AiMemoryEngine**: long-term memory (episodes, facts, lessons) with cascading hard deletes, ForgetSubject, do-not-learn,
  supersede history and compaction; search on the accelerator (all-MiniLM-L6-v2 + DeviceVectorIndex; 50,000 entries p95 5.6 ms on an
  RTX 4070 including the embed); ConsolidateAsync turns episodes into facts with provenance. Embeddings run at the text's real length
  (MiniLM on the CPU accelerator 374 -> 52 ms per short text, same vectors).
- **AiFaceEngine**: face detection and recognition (YuNet + SFace) with a face registry (introductions, Visitor N guests, expiry).
- **OllamaModelInstaller**: installs a model without Ollama (models.spawndev.com, then registry.ollama.ai).
- **Chat runs on the batch decoder by default** (GgufEngine.Auto: qwen2 / qwen3 / llama, CUDA / OpenCL / WebGPU; the session engine
  otherwise). llama3.1:8b, RTX 4070, 3.7k-token prompt: 200 new tokens over a cached prefix reach the first token in 204 ms, a full prompt
  reads at 1,660 tok/s, decode 45.5 tok/s. On Vertex's RTX 2060 (sm_75) the first word went from ~1.83 s to ~225 ms (tensor-core prefill).
- **Ollama surface**: the final /api/chat and /api/generate frame carries prompt_eval_count, eval_count, total_duration, load_duration,
  prompt_eval_duration and eval_duration (ns); AiChatResult.Timings / AiChatUsage give the same split to library callers.
- **AiSpeakerEngine.WorkingMemoryBytes / ReleaseWorkingMemoryAsync** (with ML 5.8.1 the speaker model's pool is ~0.7 GB, was ~2.1 GB).
- SpeakerProfile.Id, ProfileRemoved / ProfileMerged events; SpeakerRegistry guest expiry and GuestPrefix.
- ServerHost benches: chat-bench (long-context and suffix-prefill modes), embed-bench, speaker-mem, memory-test, memory-consolidate.
- Fixed: Qwen3's think block doubled under WithThinkingSuppressed.

## SpawnDev.AI.Server 1.3.0 - 2026-10-15 - live words: speech to text as it is spoken

- **`AiStreamingSpeechEngine`**: NVIDIA Nemotron Speech Streaming 0.6B (cache-aware FastConformer + RNN-T, the sherpa-onnx 160 ms export from the hub) on the shared accelerator.
  `BeginAsync()` returns an `AiSpeechStream`; feed it 16 kHz audio in any piece size and it returns the words recognised so far (`StreamingUpdate`), `FinishAsync()` flushes the tail. One stream at a time
  (the model keeps the speaker's context in device buffers); weights are held in half precision by default (same transcripts, ~1.2 GB instead of 2.4 GB). MEASURED on LibriSpeech test-clean,
  60 utterances, RTX 4070: 5.63% WER, a 160 ms chunk in a median 72 ms (half weights), first word after a median 900 ms of audio. It is the FAST pass; `AiSpeechEngine` (Parakeet, 3.75%) is still the
  accurate one for the finished utterance.
- On SpawnDev.ILGPU.ML 5.3.10: `Sub`, `Min` and `Max` of operands with the same element count but different shapes (`[N,1]` and `[1,N]`) were silently wrong; the streaming encoder's attention mask
  was one of them.
- **Gate (2026-10-15):** `SpawnDev.AI.TestRunner --heavy`: 80 passed, 0 failed, 0 skipped. The streaming engine is exercised end to end by Vertex's GPU tests on CUDA (live words typed along a spoken
  sentence, the first words 1.5 s into a 6.7 s recording; the long-conversation memory test with the model resident).

## SpawnDev.AI 1.2.0 + SpawnDev.AI.Server 1.2.0 - 2026-10-14 - speech: who is talking, and has the speaker finished?

- **`AiSpeechEngine` runs Parakeet TDT 0.6B v3** (`SpeechModelFamily.ParakeetTdt`, the `istupakov/parakeet-tdt-0.6b-v3-onnx` export; `HalfWeights` stores the 2.4 GB encoder as fp16, 2,012 MiB loaded).
  MEASURED on LibriSpeech test-clean, 60 utterances, RTX 4070: 3.75% word error rate at a 168 ms median, against Whisper tiny's 11.53% at 177 ms. Whisper stays available.
- **`AiSpeakerEngine` + `SpeakerRegistry`: speaker identification.** ReDimNet2-B6 voice embeddings (64 ms each), a registry of the voices that have been introduced, provisional "Guest N"
  voices for strangers (filed only from `MinGuestSeconds` of speech), `Observe` / `Identify` / `Enroll` / `Rename` / `Forget`, and JSON persistence. MEASURED (40 speakers, 240 clips):
  closed-set identification 99.2%, EER 1.33%, and at a threshold that lets 1% of strangers in, 98.9% of enrolled speakers recognised and none named as someone else. The runner-up
  margin (`MinMargin` 0.10) comes from a measured sweep.
- **`AiTurnEngine`: end-of-turn detection.** Smart Turn v3.2 (pipecat-ai, BSD-2) on the shared accelerator: `TurnCompleteAsync(pcm)` is the probability that the speaker has finished.
  6 ms per decision. MEASURED on a live robot session, last spoken sample to transcript: median 490 ms with a fixed half-second silence rule, 162 ms with it.
- On SpawnDev.ILGPU.ML 5.3.9 and SpawnDev.ILGPU 5.3.7.
- **Gate (2026-10-14):** `SpawnDev.AI.TestRunner --heavy` (a published demo in a real browser, the model-backed chat, speech and voice tests): 80 passed, 0 failed, 0 skipped, including 5
  speaker-registry tests on real embeddings. The end-of-turn engine is exercised end to end by Vertex's GPU tests on a desktop accelerator (model within 3e-5 of onnxruntime; the browser
  backends have not been measured for it yet).

## SpawnDev.AI 1.1.1 + SpawnDev.AI.Server 1.1.2 - 2026-10-12 - tool definitions without escapes; Unregister; ML 5.3.7

- **Tool definitions reach the model as plain text.** They were serialized with the default JSON encoder, which writes
  every apostrophe and every quote inside a string as a U+0027 / U+0022 escape and every non-ASCII character as its
  U+XXXX escape. The model reads its prompt as text and copied those escapes, mangled, into its own tool calls.
  MEASURED in Vertex (llama3.1:8b, 31 apostrophes in its tool descriptions): a remembered fact wrapped in the escape
  for U+00A2, a goal set "for e". `AiChatEngine.ToolDefinitionJson(IAiTool)` uses relaxed escaping (still valid JSON).
  Test `ToolDefinitionTests.ToolDefinitionsShowQuotesAsTheModelShouldWriteThem` (red-checked).
- **On SpawnDev.ILGPU.ML 5.3.7 + SpawnDev.ILGPU 5.3.6**: several models in one process stay inside GPU memory (idle
  buffers reclaimed before the driver spills), decode loops no longer leak their outputs, and a cancelled or aborted
  generation no longer poisons the KV-prefix cache (every reply after an interrupted one had been token soup).
- **SpawnDev.AI 1.1.1: `AiToolRegistry.Unregister(name)`.** An app whose abilities come and go (Vertex joins and
  leaves a Minecraft world while its robot body stays connected) must take a tool away when the ability goes, or the
  model keeps being offered it. Test `ToolDefinitionTests.UnregisteredToolLeavesTheList`.

## SpawnDev.AI.Server 1.1.1 - 2026-10-11 - Llama pythonic tool calls

- **A pythonic tool call is a tool call.** llama3.1:8b sometimes answers with `come_here(player='Aubri')` as plain
  text instead of the instructed `<tool_call>` JSON. SpawnDev.ILGPU.ML 5.3.6's `ParseToolCalls` now reads it, so
  `AiChatEngine` executes it, and `TextWithoutToolCalls` is empty for a reply that was nothing but such calls (before,
  the call text came back as the answer: Vertex spoke it aloud and did nothing).
- SpawnDev.ILGPU.ML 5.3.5 -> 5.3.6. SpawnDev.AI stays 1.1.0 (no change).

## SpawnDev.AI 1.1.0 + SpawnDev.AI.Server 1.1.0 - 2026-10-11 - first stable release

- **SpawnDev.AI 1.1.0**: the contracts of 1.1.0-preview.2, unchanged, as a stable release.
- **SpawnDev.AI.Server 1.1.0**: SpawnDev.ILGPU.ML 5.3.4 -> **5.3.5**. That release fixes the attention fusion for
  BERT-family models (a real attention mask was fused away, BERT's K transpose was fed with heads and sequence
  swapped, FusedScaledMatMul could skip its scale): sentence embeddings (all-MiniLM-L6-v2) now match onnxruntime.
  Found by Vertex (LostBeard/Vertex), which consumes this package for chat with tools, speech-to-text and voices.
  No API change from 1.1.0-preview.4.

## SpawnDev.AI.Server 1.1.0-preview.4 - 2026-10-08 - the SpawnJS 3 line

Dependency update, plus three defects found doing it. `SpawnDev.AI` (contracts) is unchanged and stays
1.1.0-preview.2: it has no dependencies and no code change since.

### Changed - dependencies
- **SpawnDev.ILGPU.ML 5.2.19 -> 5.3.4, SpawnDev.ILGPU 5.2.16 -> 5.3.5, SpawnDev.SpawnJS.WebWorkers 2.1.18 -> 2.2.4**,
  which puts the server on SpawnDev.SpawnJS 3 (one .NET/JS crossing per call). The direct ILGPU reference stays:
  NuGet resolves the LOWEST version satisfying ML's floor, so an ILGPU fix released after ML only arrives through it.
- Demo: SpawnDev.SpawnJS.RazorRenderer 2.2.2, SpawnDev.AsyncFileSystem 2.3.0, SpawnDev.Reachy 0.1.0-preview.4,
  SpawnDev.Reachy.Browser 0.1.0-preview.5. Reachy and AsyncFileSystem were released alongside this so the whole
  graph is on SpawnJS 3: Reachy preview.3 asked for SpawnDev.RTC >= 2.2.3 and dragged in RTC 2.2.3's SpawnJS 2 set.
- ServerHost: SpawnDev.ILGPU 5.3.5.

### Fixed
- **`AiWorkerClient.InitAsync` threw a NullReferenceException instead of falling back to a dedicated worker.**
  `GetSharedWebWorker` returns null when it cannot make a shared worker; the result went straight into `_worker`
  and the first `Run` dereferenced it. It now falls back to a dedicated worker, as the method's summary says.
- **The demo published no `main.classic.js` on WebWorkers 2.1.19 - 2.2.2.** Those versions read the Blazor WASM SDK
  as "this app boots through the Blazor JS runtime" and skipped the classic bundle. This app uses the Blazor SDK only
  to compile `.razor` and boots from `main.classic.js`, so the page died on `SyntaxError: Unexpected token '<'` (the
  404 fell back to index.html). Fixed in the library: WebWorkers 2.2.3 keys on the Blazor runtime itself
  (`blazor.webassembly.js`), not the SDK, so the demo needs no flag.
- **"🤗 Connect my Reachy" threw an opaque `TypeError` on every page except the Hugging Face Space.** It read
  `huggingface.variables.OAUTH_CLIENT_ID` as a strict path, and `window.huggingface` exists only inside the Space,
  so localhost and GitHub Pages got "Cannot read properties of undefined (reading 'variables')". It now reads the
  path null-safely and says the button needs the Space page and to use Connect on LAN. Not a SpawnJS 3 change:
  2.1.17 and 3.0.2 walk dotted paths identically.
- **`tools/drive-ai-reachy.cs` had been clicking the wrong button since 2026-09-16.** Its `:has-text("Connect")`
  matched "🤗 Connect my Reachy" before "Connect on LAN", so it ran the WebRTC path on localhost and timed out with
  the motors never on. It now clicks "Connect on LAN".
- `AiVoiceEngine.SpeakAsync`'s docs had split in two, with the summary and first five params sitting on
  `VerboseLogging`; plus ambiguous or dead `cref`s (`ResetStream` -> `ResetStreamAsync`) and a stale duplicate
  summary on `AiWorkerClient.GetArtifactAsync`. A null-flow warning in the demo's save-voice path.

### Verified
- Against a published build: fast suite 50/0 (23 heavy skipped) on WebWorkers 2.2.4; heavy suite 73/0/0 on 2.2.2
  (2.2.3 and 2.2.4 change only build targets, no runtime code). ABI drift gate: every reference across 34
  assembly pairs in the demo output resolves.
- Real Reachy Mini (`tools/drive-ai-reachy.cs`): PASS - motors disabled -> enabled -> disabled, the character's
  "*tilts head*" classified as `Tilt`, peak head movement 0.438 rad from the awake baseline, parked at pitch 0.485.

## Shipped in 1.1.0-preview.3 (2026-09-19) - built-in voices, and speech that finishes before it finishes playing

### Changed - engine to SpawnDev.ILGPU.ML 5.2.15: models load faster and the download bar works

The first thing a visitor to the demo experiences is waiting for a model, so both of these are visible in
the product rather than only in a benchmark. MEASURED on WebGPU / RTX 4070 with Qwen3-1.7B-Q8_0 (1,749 MiB):

**A cached model now loads in 2.8 s instead of 4.5 s** (408 -> 614 MB/s). The "parse" stage fell 2.2 s to
0.6 s. It was never I/O: the GGUF header is 5.7 MiB of a 1,749 MiB file, but it holds 303,323
length-prefixed tokenizer strings that were being read one field at a time. Reading the header region once
and parsing it in memory is the whole fix - the same bytes parse in 16 ms instead of 2,657 ms.

**The download progress bar now moves on a slow connection.** A download segment was simultaneously the
throughput unit, the progress increment and the resume checkpoint, fixed at 64 MiB - so on a 2 MB/s link
the bar froze for 32 seconds at a time, and a dropped connection re-downloaded up to 64 MiB. Segments are
now sized from the measured connection rate to take about 1.5 s each (capped at 16 MiB), which holds that
update interval from 0.5 to 120 MB/s without costing throughput (35.9 s vs 64 MiB's 35.8 s on the same
1.83 GB download, with 113 progress reports instead of 31).

`SpawnDev.AI.ServerHost` moves to SpawnDev.ILGPU 5.2.12 to match what the engine already resolves.


### Added - Kokoro built-in voices, and they are the default

Speaking is the slowest thing in a turn. The voice model this app had CLONES - it is the only thing that
can speak in a voice somebody recorded - and it renders **3.6x SLOWER than realtime** (MEASURED: 73.0 s of
compute for 20.4 s of audio; its flow decoder is 8,621 nodes run four times per utterance). That is the
long pause between spoken chunks, and it is the renderer: no amount of chunking, pipelining or buffering
closes a gap where the audio is produced slower than it plays.

`AiVoiceEngine` now has a second backend. A voice id beginning `kokoro:` is a **built-in voice** - a name
the model already knows - and takes Kokoro-82M instead: 1,885 nodes in ONE pass, no reference clip, no
silence trim, no mel, no prompt features, and nothing to prepare.

MEASURED, same utterance, warm:

| backend | Kokoro | ZipVoice |
| --- | --- | --- |
| WebGPU (real RTX 4070) | **1.84 s for 2.27 s of audio (0.81x)** | 3.6x slower than realtime |
| CUDA | 0.70 s (0.31x) | |

28 English voices, grouped by accent and gender in the picker. **The default is now one of them**, so the
do-nothing path is the fast path - it used to be a bundled clip, which met the "not cloning the user" rule
but still went through the cloning model. ZipVoice stays exactly where it was, for the opt-in case of
speaking in a voice the user deliberately saved.

⚠️ **No wire change.** `SpeakWithVoiceAsync(text, voiceId)` already carried everything needed, so the
dispatch happens inside the engine: the router, the worker transport and the demo all still pass a single
`voice_id` and the engine decides what it means.

⚠️ The two models COEXIST rather than evicting each other. Dropping one to load the other would make a
user who switches voices pay a full model load per switch, and ZipVoice only loads at all if a cloned
voice is picked - which most sessions never do.

Gated by `AiVoiceTests.BuiltInVoiceSpeaksIntelligiblyAndFasterThanRealtime`, which asserts BOTH halves:
the line is read back with the product's own recogniser and scored against what the engine says it spoke
(audio nobody can understand is not fast), and the realtime factor is asserted on the SECOND line, because
every kernel compiles on its first execution - 8.1 s cold against 1.8 s warm on WebGPU.

Requires SpawnDev.ILGPU.ML 5.2.14.

## Shipped in 1.1.0-preview.3 (2026-09-19) - the shared-worker fixes, and two instruments for a path no gate could see
### Changed - the demo defaults to a DEDICATED worker

🔴 Captain's call, 2026-09-10: *"we'll default to dedicated for now. this load time is bullshit and there
is a major bug somewhere that is being overlooked."*

`PreferSharedWorker` now defaults to **false**. This is a MITIGATION, not a design change - the shared
worker is the intended architecture ("multiple pages share a single AI server, just like ollama on the
desktop") and `?worker=shared` opts back in, because a path that cannot be reached cannot be fixed.

A shared worker has no `createSyncAccessHandle` at all, so every storage operation takes the
`createWritable`/Blob fallback. Three real defects on that path are fixed in SpawnDev.WebTorrent 4.2.7 and
it is STILL not fast enough to meet a visitor on: 626 s for a 1.8 GB model against 92.8 s for the same
model in a dedicated worker.

⚠️ **The remaining gap is NOT explained.** Naming it here rather than implying the fixes closed it.

⚠️ What is given up: two tabs each load their own copy of a model, paying the load and the VRAM
separately. That is the trade, made deliberately, for a demo that answers in a minute and a half.


### Changed - consumes SpawnDev.WebTorrent 4.2.7

4.2.6 shipped three defects that only bite in a SHARED worker, which is what a normal visitor gets.
The user-visible symptoms were all here: `Transcription failed: POST /api/transcribe -> 500` with
`Unknown wire type: 6`, the same call failing with "permission problems ... after a reference to a file
was acquired", and hands-free listening, saying "transcribing", then going back to listening - which was
a model load taking **626 seconds** and timing the turn out. See that package's 4.2.7 notes.

### Added - `tools/tap-shared-worker.cs` and `tools/eval-in-shared-worker.cs`

🔴 THE REASON THOSE DEFECTS SURVIVED A FULL DAY OF GREEN GATES. `createSyncAccessHandle` is
DEDICATED-worker only, so the storage fallback runs exactly where a shared worker runs - and a shared
worker's console does not reach `page.Console`. Every gate in `tools/` passes `?worker=dedicated` **in
order to be able to read anything at all**, so the gates systematically select the configuration in which
the bug cannot occur.

CDP lists shared workers as their own targets with a `webSocketDebuggerUrl`, so those logs were always
readable - nobody had asked. `tap-shared-worker.cs` streams the console and exceptions;
`eval-in-shared-worker.cs` evaluates an expression inside the worker, which is how the browser's own
`FileSystemFileHandle.prototype` was instrumented to find a 5.2-second `createWritable`.

⚠️ Cancelling a `ReceiveAsync` ABORTS a WebSocket rather than timing it out, so a per-read timeout kills
the tap on the first quiet moment - exactly when watching a stalled worker matters. One token per session.

## Shipped in 1.1.0-preview.3 (2026-09-19) - the demo meets you on a model that can hold a character

### Removed - `qwen2.5:0.5b-instruct-q8_0`, which had been the default

Captain, on seeing the room gate transcript: "remove it entirely". Two measurements, not a preference:

- **In the room it had one voice.** Two characters with opposite personas ("terse and suspicious" /
  "warm and curious, and you ask one question back") answered `I *look around* for any survivors.` and
  `I *looks around* for any survivors.` - a transcript that reads like a conversation and contains one
  speaker.
- **With tools available it over-called them.** Asked "what colour is a ripe banana?" it called the
  IMAGE GENERATOR and narrated that instead of answering.

The window now defaults to `qwen3:1.7b-q8_0`. Measured on the same gate immediately after the swap:
Zephrin stayed terse, and Qualla asked its question back - two characters, two voices.

### Fixed - a member that repeats another member is asked again

The anti-echo clause was ALREADY in the system prompt when the pair above was produced, so prompting was
not enough. Every other speaker's line arrives as the most recent `user` turn, and restating the last user
turn is the commonest failure of a small model.

`AgentRoom.RunRoundAsync` now re-asks a member whose reply repeats an existing line, **naming the line that
is taken** - without the line itself in the prompt the model is told to differ from nothing.

- The retry's answer is used even if it echoes again: losing a speaker from the round is worse than a
  repeat, because a user can see a repeat and change model but cannot see an absence. When it echoes
  twice the console says the model is too weak for role-play, rather than hiding it.
- `AgentRoom.IsEcho` compares normalised WORD SETS, not strings - the observed pair differed by one
  letter. ⚠️ Apostrophes are dropped rather than split, or "I don't know." and "I don't care." share
  three tokens of four and a real answer is thrown away and re-rolled.
- Gated by `AgentRoomEchoTests` (4 tests, no model). They were watched to FAIL first, which caught three
  real defects in the change: the round runs four turns by default, not two; and both of the above.

### Fixed - the Start button could not state the size it was obtaining consent for

`Home.razor`'s comment claimed "starting the server IS the agreement for the model it will run - the size
is on the button". It was not. `_catalogue` is fetched inside `StartAsync`, so on the landing page it was
empty, `ChoiceFor(_model)` returned null, and the button silently read plain "Start the AI server" while
the click recorded consent. `SizeOfModel` now falls back to the registered `AiWorkerServerOptions.Models`,
which the window scope holds already because the same Program.cs runs in both scopes.

⚠️ This was already wrong at 675 MB; it became the difference between a stated and an unstated 1.8 GB the
moment the default changed.

### Changed - `tools/drive-hands-free.cs` prints the app's own system messages

Captain read `chat (InvalidOperationException: attention slot count mismatch 28/32) did not preload` off
the screen of a window this gate had opened, and it appeared in no log the gate produced - a warm failure
renders as a `.msg.system` bubble, never a console line. The gate hooked only `page.Console`, so it was
blind to exactly the failures the page took the trouble to explain, and reported PASS throughout.

## Shipped in 1.1.0-preview.3 (2026-09-19) - the model cache stores files AS files

### Changed - the demo caches models in SpawnDev.WebTorrent's content-file layout

`StorageLayout = TorrentStorageLayout.ContentFiles` (SpawnDev.WebTorrent 4.2.6). The piece layout stores
every 4 MB piece as its own OPFS file, and every read of one pays `getFileHandle` +
`createSyncAccessHandle` + `close`.

**MEASURED A/B**, same model, same machine, cached both ways, only the layout differing
(qwen2.5:0.5b-instruct-q8_0, 638.5 MB of weights, dedicated worker):

| | `PieceFiles` | `ContentFiles` |
|---|---|---|
| stream READ (OPFS) | 3745 ms (170.5 MB/s) | **647 ms (986.5 MB/s)** |
| sync-handle OPENS | 171, costing 2835 ms | one per content file |
| model-load to ready | 20.6 s | **8.8 s** |

2835 of the 3745 ms were the 171 opens. Host-materialised stayed 0.3 MB of 638.7 MB in both.

⚠️ Existing caches MIGRATE rather than re-download - `client.InitStorageAsync()` restores and then copies
any piece-layout cache into the new layout OPFS-to-OPFS, then reclaims the old directory once every piece
is verified present. Verified against a real model cache: **13 torrents, 3030 pieces, ~12 GB, zero network
fetches**, including gemma4 at 1760 pieces and Qwen3-4B at 596.

### Added - `IAiWorkerApi.BenchmarkOpfsLayoutAsync`

Runs SpawnDev.WebTorrent's `OpfsLayoutProbe` IN THE WORKER, sweeping entry count, lock pressure and entry
size. It has to run there: `createSyncAccessHandle()` does not exist outside a dedicated worker, so a
window-scope benchmark measures the Blob fallback instead of the path production takes.

The probe now also runs in a SHARED worker (it used to throw there) and times the Blob fallback for both
layouts, which answers what `PreferSharedWorker = true` actually costs. MEASURED: **10.8x on the read
path even after the layout is fixed** - 540 ms vs 50 ms for 681 reads of the same single file, or ~8 s
instead of 0.65 s on a 638 MB model. The ContentFiles layout is worth 29-32x with sync handles but only
1.9x without them, because under Blob `slice` + `arrayBuffer` per read becomes the floor.

⚠️ **So worker kind is now the dominant cost, and that default is an open decision.** Dedicated gives
~11x faster model reads and a console the page can see; shared keeps ONE resident model across tabs,
which is why it exists - two tabs each loading their own model would exceed the 4 GB browser VRAM budget.

`OpfsLayoutBenchmarkTests` was rewritten to drive it. The previous version ran in the window over
`GetReadStream` - which reads the ENTIRE file into memory - so it could never have measured the cost being
investigated.

## Shipped in 1.1.0-preview.3 (2026-09-19) - reasoning models, model-driven tools, and an opt-in model catalogue

Library changes since 1.1.0-preview.1. Not published yet.

- **Reasoning models are usable at all.** `AiChatEngine` now suppresses and filters hybrid
  reasoning output. `qwen3:0.6b` shipped in the demo's model list and nothing stripped
  `<think>…</think>`, so the model's private deliberation rendered in the chat bubble AND was read
  aloud by the TTS. Two halves, both needed:
  - `ThinkingStreamer` filters it out of the STREAM (mirrors the existing `ToolAwareStreamer`
    holdback, so a `<thi` split across deltas never flashes on screen). A final-only strip would let
    the whole monologue type itself across the screen and then vanish.
  - `SuppressThinking` (default true) prefills the empty think block at the prompt, exactly as
    `enable_thinking=false` does, using the real vocabulary token id rather than encoded text.
    MEASURED: filtering alone is not enough - at a 384-token budget `qwen3:1.7b` spent the ENTIRE
    budget reasoning and returned nothing, so after filtering the user got silence.
  - Tool calls are now parsed from the STRIPPED text, so a call the model was only *considering*
    inside its reasoning is no longer executed.
- **Model-driven tool calls are reachable.** `AiWorkerClient.ChatStreamAsync` takes `toolsJson`, and
  handles the single non-streamed message the router returns when tools are present - previously such
  a turn succeeded, reported `stop`, and delivered NOTHING to `onDelta`. `ListToolsAsync` enumerates
  the server's tools over the MCP surface and translates them to the OpenAI function shape.
- **`GET /ai/models`** (`AiApiRouter.HubModels`) publishes name, size, purpose and cache progress -
  what a picker needs to state a download's cost BEFORE asking anyone to commit to it.
  `AiWorkerClient.GetModelCatalogueAsync` reads it into `AiModelChoice`.
- **`HubModelOption` serves the ollama registry as well as Hugging Face** - `FromOllama(name, model,
  tag, …)` plus a `Description` for the picker. That is how multi-layer models are published (gemma4
  ships its weights and its vision/audio projector as separate layers), and it is the same path the
  ILGPU.ML demo uses.
- **`HubModelProvider.CachedFraction`** reports how much of a model is local, as progress rather than a
  verdict. `TorrentFileInfo.Name` is empty for the hub's single-file lazy-hash torrents (the name lives
  on the torrent), the loader opens with `deselect: true` so progress is partial by design, and `Done`
  read false on a model that had loaded and answered - so the download guard rests on the user's
  recorded consent instead. Nothing decides anything on this value.

## 1.0.0-preview.1 - Initial extraction

- **SpawnDev.AI**: contracts - `AiChatMessage`/`AiGenerationOptions`/`AiChatRequest`/`AiChatResult`/
  `AiToolCall`/`AiStopKind`, `AiModelInfo`, `IAiChatService`, `IAiServerTransport` (+
  `AiEventStreamKind` SSE/NDJSON framing).
- **SpawnDev.AI.Server**: `OllamaModelStore` (Ollama on-disk cache reader, zero-copy blob
  resolution) and `ModelRegistry` (one-resident-model registry, serialized generation gate, WebGPU
  decode capture/replay enabled by default) extracted from
  `SpawnDev.ILGPU.ML/Examples/06.OllamaServer.Console`; new `AiChatEngine` (`IAiChatService` over
  the registry: chat templating, tool-call parsing, streaming tool-markup holdback) and
  `AiApiRouter` (the full protocol surface - OpenAI + Ollama native + Anthropic Messages -
  transport-free over `IAiServerTransport`, so HTTP hosts and browser-worker MessagePort hosts run
  the same code).
- **SpawnDev.AI.Blazor**: project scaffold (components land next).
- Engine: SpawnDev.ILGPU.ML `4.0.0-preview.6-local.1` (the WebGPU decode capture/replay stack -
  browser decode 1.5 -> 34 tok/s token-identical on qwen2.5-0.5b/RTX 4070).

## 1.0.0-preview.2 - Model providers + the in-browser worker server

- **IAiModelProvider**: model sources abstracted - `OllamaCacheModelProvider` (desktop: Ollama's
  on-disk cache, zero-copy) and `HubModelProvider` (browser: GGUF streamed from the SpawnDev hub
  via WebTorrent/HF straight onto the GPU). `ModelRegistry` is now provider-independent;
  `LoadedModel.Info` replaces the file-coupled `Meta`.
- **AiWireFrame** (contracts): the message-boundary response frame (json/text/start/event/raw/end/
  error) mirroring IAiServerTransport writes 1:1.
- **AiWorkerServer / IAiWorkerApi**: the in-browser AI server - lives in a (shared) web worker,
  lazy-inits WebGPU + hub registry on first request, answers the full protocol surface over
  marshalled callback frames (SpawnDev.BlazorJS.WebWorkers expression dispatch).
- **AiWorkerClient**: window-side handle - attaches the shared worker (name "SpawnDevAI", dedicated
  fallback), `RequestJsonAsync` for buffered calls, `ChatStreamAsync` streaming message deltas over
  the Ollama-native NDJSON surface.
- **AddSpawnDevAI(options)**: one DI call registers server + client in all scopes.
- Desktop regression gate re-run after the provider refactor: /api/generate on CUDA still answers
  correctly through OllamaCacheModelProvider.

## 1.0.0-preview.3 - Image generation + server-side tools (the agentic loop)

- **SpawnDev.AI**: `IAiTool` / `AiToolExecutionResult` / `AiToolArtifact` / `AiToolRegistry` - the
  server-side tool contracts (JSON-in/JSON-out; binary artifacts travel out of band via the bounded
  artifact store). `AiChatResult.Artifacts` carries tool-produced binaries to typed clients.
- **SpawnDev.AI.Server**:
  - `AiImageEngine`: image-model residency slot beside the LLM (per-kind residency), hub-streamed
    weights, serialized generation. Verified-first model list (sd-turbo, E2E-gated).
  - `GenerateImageTool`: the built-in image tool; PNG via the new dependency-free `PngEncoder`
    (works on desktop AND Blazor WASM).
  - **Agentic loop in `AiChatEngine`**: when the client sends no tools and server tools are
    registered, definitions are injected, the model's calls are EXECUTED server-side, results
    re-enter the conversation (bounded rounds), and artifact references are appended
    deterministically as `ai-artifact://{id}` markdown.
  - `AiApiRouter`: OpenAI-compatible `POST /v1/images/generations` (b64_json) +
    `GET /ai/artifacts/{id}`.
- VERIFIED LIVE (RTX 4070): /v1/images/generations produced a photorealistic fox (seed 7); the
  full agentic chain - "draw me a sailboat at sunset" through qwen2.5-coder-7B calling
  generate_image, SD-Turbo painting it, qwen describing it - produced a painterly sailboat,
  fetched by artifact id.
- Engine: SpawnDev.ILGPU.ML 4.0.0-preview.6-local.3.

## 1.0.0-preview.5 - Storage-quota runaway fix + browser storage management

- **Storage-quota browser-download runaway FIXED** (engine dep bump → SpawnDev.ILGPU.ML
  4.0.0-preview.7, which pulls SpawnDev.WebTorrent 3.2.12 + SpawnDev.BlazorJS 3.5.15). A browser
  model download whose OPFS piece store hit the quota used to re-request the same piece forever (169
  identical range GETs; origin ballooning) because a failing OPFS write leaked its swap file per
  attempt and the torrent re-requested the unflagged piece. Now the write aborts-on-throw (no swap
  leak) and the torrent classifies the failure and pauses with an `OnError` instead of hot-looping.
- **Browser storage management UI** (Seven): the chat footer shows OPFS usage/quota with a "clear"
  button - OPFS is invisible to Chrome DevTools ("Clear site data" doesn't touch it), so the app is
  its own storage manager. Plus a `?worker=dedicated` diagnostic switch (`PreferSharedWorker`) that
  forces a dedicated worker.

## 1.0.0-preview.6 - MCP tools surface

- **MCP (Model Context Protocol) surface** - `POST /mcp` on `AiApiRouter` (JSON-RPC 2.0, gated on a tool
  registry): `initialize` (echoes the client's protocol version), `tools/list` (each tool's `name` /
  `description` / `inputSchema` from its JSON schema), `tools/call` (executes the tool; returns `content`
  as text plus any image artifacts inline as base64 `image` content; tool errors in-band via `isError`),
  `ping`, and JSON-RPC notifications (202, no body). This is the third of the three surfaces the tool
  registry was designed for (internal agentic loop + OpenAI/Ollama/Anthropic protocols + MCP) - one
  `IAiTool` registration now also serves any MCP client (Claude CLI, agents). Verified end-to-end against
  the desktop HTTP host: initialize / tools/list / ping / notification / error paths, plus a real
  `generate_image` call returning a 512x512 PNG as inline MCP image content.

## 1.0.0-preview.7 - LLM/image co-residence crash fix (one large GPU model resident per device)

- **Cross-kind GPU eviction.** The LLM (`ModelRegistry`) and the image pipeline (`AiImageEngine`) each held
  a multi-GB resident model on the SAME accelerator with no coordination, so an LLM + SD-Turbo (UNet 1.7 GB
  + VAE + text-encoder) co-residence blew past the WebGPU device budget → device loss → the browser page
  crashed. Reported symptoms: "the LLM can't do image-gen (crashes the page)" and "image-gen twice in a row
  crashes." Fix: each engine now evicts the OTHER kind before it loads/runs - an `EvictOtherKind` hook called
  gate-free at the start of `ModelRegistry.AcquireAsync` / `AiImageEngine.GenerateAsync`, plus an
  `EvictAsync()` on each, wired in `AiWorkerServer` - so only ONE large model is resident per device. Proven
  end-to-end on hardware WebGPU (real Chrome, `tools/drive-ai-coreside.cs`): chat → image-gen → image-gen →
  chat completes with NO page crash. Tradeoff: an LLM↔image switch reloads the incoming model (OPFS→GPU);
  letting a small LLM + tiled SD-Turbo co-reside when they actually fit is a follow-up optimization.

## 1.1.0-preview.1 - Voice: speech in, speech out, and hands-free turns

- **Speech to text.** `AiSpeechEngine` + `/api/transcribe` bring Whisper into the stack, with tests that
  assert a known transcript rather than "some text came back". Whisper loads through the lazy-hash torrent
  path rather than `ModelHub`.
- **Voice input in the chat UI.** Speak, get an editable transcript before it is sent.
- **Voice output (ZipVoice).** Replies are spoken back in the user's own reference voice, including long
  replies, with an optional per-request cap override.
- **Hands-free speech to speech.** A real endpointer (not a fixed window), models warmed in the order the
  turn needs them, and progress reported while the turn runs. Warming the voice with a synthesis was costing
  the first turn 88 seconds and no longer happens.
- **Stop actually stops.** `AiWorkerServer.FrameTransport.Aborted` was hardcoded to
  `CancellationToken.None`, so all 27 `t.Aborted` call sites in `AiApiRouter` were inert on the browser
  worker path, which is the path the demo uses. Desktop `ServerHost` passed `HttpContext.RequestAborted`, so
  it read as working everywhere. Cancellation was already marshalled by SpawnDev.SpawnJS.WebWorkers, so no
  abort frame was needed. Gated by `StopCancelsGenerationInsideTheWorker`, red-checked PASS/FAIL/PASS.
- **Brevity cap cuts only at sentence ends**, never mid-sentence.
- **A real VRAM budget** replaces the eviction ring.
- Engine: SpawnDev.ILGPU.ML `5.2.12`.
- Test harness: results stream live with an elapsed stamp and a heartbeat naming the in-flight test (a heavy
  run used to print nothing at all for its whole budget); the voice gate now produces audio a human can
  listen to and scores the read-back against what the engine actually spoke rather than what it was asked to
  speak; `tools/check-tools-compile.cs` compiles the loose tool scripts, which nothing did before.

## 1.0.0-preview.11 - Compound repo+crew grounding + coherent Ground toggle

- **Compound "what is X and who is on the crew?" grounds BOTH sections.** A message that names a repo AND
  asks about the crew previously grounded only the repo section (which has no crew), so the crew half was
  invented. Grounding now appends the crew section when crew intent co-occurs with a repo match. (The tiny
  0.5B still doesn't always weave both halves into one answer - a model-capability limit, not a grounding
  gap; the crew data is reliably in context.)
- **`GroundGitHubOnIntent` toggle is now coherent.** Grounding-provider tools are excluded from the callable
  tool list only WHILE grounding is on; turning grounding off makes them model-callable again, so the toggle
  cleanly switches between engine-grounding (small models) and native model tool-calling (capable models).

## 1.0.0-preview.10 - Index-aware grounding: any LostBeard repo, from one cached request

- **Pre-built digest (`spawndev-index.md`) + daily workflow.** `tools/build-index.cs` gathers every non-fork
  LostBeard repo (bug-repro/test/demo repos filtered out) into one markdown digest - SpawnDev libraries
  (primary) + the apps built with them (Anaglyphohol, AubsCraft, LostSpawns, rendusa, ...) + the crew, each
  with a description + README excerpt. `.github/workflows/build-spawndev-index.yml` refreshes it twice daily
  with the Actions GITHUB_TOKEN (5000/hr). The browser AI fetches this ONCE from `raw.githubusercontent.com`
  (CDN, cached in-session) instead of spending the user's anonymous `api.github.com` budget (60/hr per IP).
- **Grounding is now index-aware and works for ANY repo, via `IAiGroundingProvider`.** The grounding
  intent+resolution moved out of the engine into `GitHubTool` (which owns the digest): it recognizes any repo
  named in the digest - not just `SpawnDev.*` - plus crew/list/general "spawndev/lostbeard" questions, and
  returns the matching digest section (or a live overview if the digest lacks it). The engine just asks any
  registered `IAiGroundingProvider` for reference text and injects it. `github_lookup` itself is also
  index-first: list + repo-overview calls serve from the cached digest (0 api calls); only a specific file or
  a non-default-owner repo hits the live API.
- **Grounding tools are no longer advertised as model-callable.** Grounding already injects the answer as
  context, so dangling `github_lookup` in front of a small model just made it emit malformed calls (or try
  to "look up" the capital of France) instead of answering - any `IAiGroundingProvider` server tool is now
  excluded from the injected tool list. Crew questions inject only the crew section, not all ~70 repos.
  Verified on the 0.5B: 6/6 SpawnDev/app questions grounded correct (incl. Anaglyphohol from the digest),
  control ("capital of France") ungrounded and answered normally.
- Demo: "about SpawnDev 🧬" preset; system prompt reflects automatic grounding. Diagnostics: `probe-github`
  now covers a non-SpawnDev app (Anaglyphohol) and a control question.

## 1.0.0-preview.9 - GitHub lookup tool (ask about the SpawnDev libraries + crew)

- **`GitHubTool` (`github_lookup`).** A read-only, host-ALLOWLISTED GitHub tool so the chat model can answer
  questions about the SpawnDev libraries, their code/docs, and the crew. No args → lists all SpawnDev repos +
  descriptions; `{repo}` → that project's description + README (crew/credits preserved through truncation);
  `{repo,path}` → a specific file. Every request URL is built internally from a validated `owner/name`+path
  against `api.github.com` / `raw.githubusercontent.com` only (no SSRF; owner defaults to LostBeard), both
  CORS-friendly so it runs in the browser worker as-is. Anonymous, in-process cached. Verified directly:
  list/read/file all correct, 404 + path-traversal blocked.
- **GitHub grounding (`AiChatEngine.GroundGitHubOnIntent`, default on).** A small model NEVER calls the tool
  for SpawnDev questions (0/5 measured) and instead answers INACCURATELY from its own memory - reductive or
  invented (e.g. reducing the six-backend GPU compute library SpawnDev.ILGPU to "OpenCL on Linux": a real
  capability, but a misleading one-backend/one-OS caricature; and outright wrong on others like WebTorrent).
  So when the message mentions "spawndev" (a zero-false-positive trigger; battery 0 FP/0 FN over 9 cases),
  the engine pre-fetches the authoritative GitHub info and injects it as reference context. Result on the
  0.5B: **5/5 grounded, answers now correct** - real crew list, "1,021 typed wrappers", the full backend
  list. Same shared-engine philosophy as the image forcing.
- **Demo:** default system prompt tells the model it can look up SpawnDev on GitHub; new "about SpawnDev 🧬"
  preset chip. Diagnostics: ServerHost `probe-github` (model call-rate), `probe-github-tool` (tool correctness).

## 1.0.0-preview.8 - Reliable image requests (pre-emptive tool forcing) + agent settings UI

- **The bug:** a small instruct model (qwen2.5-0.5b, the browser's default) REFUSES ~40% of plain image
  requests - "draw a cat" → *"I'm sorry, but I can't draw."* - because emitting the `generate_image` tool
  call is its own stochastic decision, and the refusal is the GREEDY ARGMAX (measured on the exact HF GGUF the
  browser streams AND the Ollama GGUF: 4/7 image, 3/7 refuse at both temp 0.3 and temp 0). No prompt or
  sampling tweak makes it reliable. This had been latent for a long time and only surfaced now that image
  generation itself works.
- **The fix (`AiChatEngine.ForceImageToolOnIntent`, default on).** When the latest user turn clearly asks to
  CREATE a visual, the engine bypasses the model's routing decision entirely: it prefills the assistant turn
  with the `generate_image` tool-call opener so the model can ONLY write the caption, then executes the tool
  itself. No refusal path exists. The model still authors the caption (greedy ~48-token pass); a deterministic
  strip of the user text is the fallback. Lives in the shared engine, so it fixes the desktop host, the
  browser worker, and every protocol surface at once. Measured on the browser's HF `qwen2.5-0.5b` GGUF:
  **7/7 image requests now generate (was 4/7), 0 refusals**, with clean model-authored captions ("draw a cat"
  → `a cat`). A precise intent detector (imperative draw/paint/sketch, or a create/show/want verb + a visual
  noun) scores **25/25 on a labeled battery, 0 false-positives / 0 false-negatives** - "tell me about the Mona
  Lisa painting", "who painted the Sistine Chapel?", "show me the code for a for loop" all correctly stay text.
  Control set through the full engine: 4/4 non-image prompts answer as TEXT with no spurious draws.
- **Caption source: deterministic first, model only as fallback (perf).** An LLM-prompted image was ~35s vs
  ~10s for the direct button because captioning with the model thrashed VRAM: it loaded the LLM (evicting the
  resident SD-Turbo), then image-gen evicted the LLM to reload SD-Turbo - two big loads per image, and every
  consecutive "draw X" repeated the thrash. The forced path now derives the caption by stripping the imperative
  off the user text ("draw a cat" → "a cat"; "draw a majestic dragon over a castle at sunset" keeps the full
  detail, which the 48-token model pass would truncate), touching NO model - so a resident SD-Turbo stays
  resident and consecutive image requests run ~10s warm like the direct button. The model caption pass remains
  only as a fallback for a subject-less request (bare "make a picture").
- **Demo: agent settings panel (⚙️).** The system prompt is now user-viewable/editable (with Reset to
  default), alongside Temperature and Max-response-tokens sliders. An empty system prompt is allowed (bare
  model). Model + image-model pickers already lived in the header.
- **Diagnostics:** `SpawnDev.AI.ServerHost probe-hub [model]` (loads the exact HF hub GGUF and measures
  tool-call reliability) and `probe-intent` (model-free intent-detector battery) - repeatable regression tools.
- Fixed the ServerHost's stale direct `SpawnDev.ILGPU` pin (4.17.2 → 4.17.6) that blocked its build against
  ML preview.13.
