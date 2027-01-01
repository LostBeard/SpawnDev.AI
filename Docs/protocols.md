# Protocol surfaces

`AiApiRouter` answers one method+path per route and writes through `IAiServerTransport`, so the same
routing code serves HTTP (desktop) and MessagePort frames (browser worker). A route marked in italics is only present
when the router has that engine: *(tools)* `Tools` (`AiToolRegistry`), *(images)* `Images` (`AiImageEngine`),
*(speech)* `Speech` (`AiSpeechEngine`), *(VAD)* `Vad` (`AiVadEngine`), *(voice)* `Voice` (`AiVoiceEngine`),
*(hub models)* `HubModels` (`HubModelProvider`), *(progress)* `Progress` (`AiProgressTracker`).

## Endpoints

| Method + path | Surface | Notes |
|---|---|---|
| `GET /` , `HEAD /` | - | `"Ollama is running (SpawnDev.AI)"` liveness. |
| `GET /api/version` | Ollama | Server version string. |
| `GET /api/tags` | Ollama | List models. |
| `GET /api/ps` | Ollama | The models in device memory (1.5.6+). |
| `POST /api/show` | Ollama | Model metadata + capabilities. |
| `POST /api/pull` | Ollama | Download a model, with progress frames or `stream: false` (1.5.6+). 403 unless the host sets `AllowModelChanges`. |
| `DELETE /api/delete` | Ollama | Take a model out of memory and off the disk (1.5.6+). 403 unless the host sets `AllowModelChanges`; 409 while its file is in use. |
| `POST /api/chat` | Ollama native | NDJSON stream (default) or buffered. |
| `POST /api/generate` | Ollama native | Single-prompt completion. |
| `POST /api/embed`, `POST /api/embeddings` *(embeddings)* | Ollama | Texts as numbers, see below. The second is the older one, for one text. |
| `GET /v1/models` | OpenAI | List models. |
| `POST /v1/chat/completions` | OpenAI | SSE stream or buffered; `tool_calls` in the response, in a stream after the text. `stream_options.include_usage` adds a chunk with the token counts. |
| `POST /v1/completions` | OpenAI | One prompt (put to the model as a question, as Ollama does it), SSE stream or buffered. No `suffix`. |
| `POST /v1/embeddings` *(embeddings)* | OpenAI | The same, as lists of numbers or `encoding_format: "base64"`. |
| `POST /v1/responses` | OpenAI Responses | SSE stream or buffered; functions as tools. Nothing is kept: `input` brings the whole conversation. 400 for `previous_response_id`, `conversation`, `background` and files. OpenAI's own tools (`web_search`, ...) are left out, and the answer's `tools` name what the model had. |
| `POST /v1/messages` | Anthropic Messages | SSE stream (works with Claude CLI); `tool_use` blocks. |
| `POST /v1/messages/count_tokens` | Anthropic | Prompt token count, with system prompt and tools. |
| `POST /v1/images/generations` *(images)* | OpenAI Images | DALL-E-compatible: `prompt`, `model`, `size` (`512x512`, or `auto`), `n` (1 to 4) and `seed`. The answer is always `b64_json`, a PNG. A size the model cannot draw is a 400. |
| `POST /v1/images/edits` *(images)* | OpenAI Images | Changes or combines pictures: as above, and `images`: `[{ "image_url": "data:image/png;base64,..." }]`. PNG only, no `mask`. SpawnDev.AI.ServerHost also takes the form with files that OpenAI's clients send. |
| `POST /mcp` *(tools)* | MCP (JSON-RPC 2.0) | `initialize` / `ping` / `tools/list` / `tools/call`. |
| `GET /ai/artifacts/{id}` *(tools)* | SpawnDev | Base64 fetch of a tool's binary output (generated image). |
| `GET /ai/image-models` *(images)* | SpawnDev | Default + available image models. |
| `GET /ai/models` *(hub models)* | SpawnDev | The hub catalogue: name, size, description, and how much of each is already cached. |
| `POST /ai/models` *(hub models, in a browser's worker)* | SpawnDev | Adds a model of Hugging Face: `{ name, repo, file, sizeBytes, description, passes, visionFile, visionBytes, draftFile, draftBytes }`, the first three are required. `visionFile` is the file of the repository that sees (`mmproj`), for pictures in a chat. `draftFile` is the small model that drafts for this one (`mtp-*.gguf`). |
| `GET /ai/models/updates` | SpawnDev | Which models have a newer version where they came from, see [below](#a-newer-version-of-a-model). 403 unless the host sets `AllowModelChanges`. |
| `POST /ai/models/check` | SpawnDev | Reads the files of a model whose version nobody recorded, see [below](#a-newer-version-of-a-model). 403 as above. |
| `GET /ai/progress` *(progress)* | SpawnDev | A snapshot of model downloads and loads in progress. |
| `POST /api/transcribe` *(speech)* | SpawnDev | Speech to text. `{ samples, sample_rate, language?, model?, times? }` (mono PCM in [-1, 1]) -> `{ text, model, inference_ms, segments }`. `"times": true` (1.8.2+) fills `segments` with `{ start, end, text }` for each sentence, in seconds, for subtitles. `model` is `whisper-tiny` or `parakeet-tdt-0.6b-v3`; another name is a 404. |
| `POST /api/vad` *(VAD)* | SpawnDev | Where an utterance starts and stops. `{ samples, reset?, flush? }` (16 kHz, continuing the stream) -> `{ speech_active, probability, spans: [{ start, length }], ... }`. Spans are offsets into the caller's own stream, counted from the last `reset`. |
| `POST /api/speak` *(voice)* | SpawnDev | Text to speech. `{ text, voice_id }` for a built-in or prepared voice, or `{ text, reference_samples, reference_text, sample_rate }` to clone -> `{ samples, sample_rate, model, inference_ms, duration_seconds }`. |
| `POST /api/voices` *(voice)* | SpawnDev | Prepare a cloned voice once: `{ voice_id, display_name, reference_text, reference_samples, sample_rate }`. `reference_text` must be the clip's exact transcript. |
| `GET /api/voices` *(voice)* | SpawnDev | The voice ids available to `/api/speak`. |
| `POST /api/chat` with `"ahead": true` | SpawnDev | Reads a chat while its user still types: `{ model, messages, tools, think, options, truncate, "ahead": true }` as the question will have them, without the question. When a picture is attached, the last message has the picture and no text yet. Nothing is answered: `{ done_reason: "ahead", prompt_eval_count, ahead: { pictures, read, stopped } }`. The question can come at any time and goes on behind it, any other message goes first and stops it. |
| `POST /api/warm` | SpawnDev | Load models ahead of use: `{ kinds: ["vad", "speech", "voice"] }` (the default), and `"chat"` with a `model`. With `system`, `tools` and `think` as the chat's requests will have them, the chat model reads those ahead: send it when a model is chosen and for each new chat. A message that comes meanwhile goes first. A kind that fails to warm is reported, not thrown, and loads lazily later. |

The audio routes carry PCM as JSON number arrays for now, which works over both transports; a binary frame is the
planned follow-up and will not change the routes.

## Client compatibility

Verified against the Ollama CLI/clients, OpenAI-compatible clients, and the Claude CLI (Anthropic
Messages). The Anthropic path streams text deltas live and emits `tool_use` blocks at the end; the
engine holds back tool-call markup so raw JSON never leaks as visible text.

`ollama-client-test [cpu|cuda|opencl] [path of ollama.exe]` in `SpawnDev.AI.ServerHost` runs Ollama's own program against the server: list, run, ps, show,
stop, pull and rm. What a host decides for such clients (`AllowModelChanges`, `InstalledModelsOnly`) is in [hosting.md](hosting.md#models-clients-may-use-and-change).

A chat without messages, or a generate without a prompt, loads the model; with `keep_alive` 0 it unloads it. Other `keep_alive` values change nothing: a
model stays in memory until another one needs the room.

## Answers in JSON

A program that reads the answer can ask for JSON, or for the JSON of a schema. The model is held to it while it writes: at each step the tokens that do not fit are left out, so the answer is what the schema says, with any model and at any
temperature.

| Route | JSON | A schema |
|---|---|---|
| `/api/chat`, `/api/generate` | `"format": "json"` | `"format": { ...the schema... }` |
| `/v1/chat/completions` | `"response_format": { "type": "json_object" }` | `{ "type": "json_schema", "json_schema": { "name": "...", "schema": { ... } } }` |
| `/v1/responses` | `"text": { "format": { "type": "json_object" } }` | `{ "type": "json_schema", "name": "...", "schema": { ... } }` |
| `/v1/messages` | - | `"output_config": { "format": { "type": "json_schema", "schema": { ... } } }` |

In C#: `AiGenerationOptions.Format`.

- **Say in the prompt what you want.** The model does not see the schema, only its effect. The form is certain, the values are the model's. Name the notation too: asked for a `date` without a word about `YYYY-MM-DD`, small models began
  with the day ("10 December 1815"), and the form made `1018-12-01` of it.
- **An answer that reaches the token limit is cut off** and is no whole JSON: `done_reason` and `finish_reason` are `length`. Give a text a `maxLength`, a list `maxItems`.
- A model that thinks does that first, freely. When the request has tools, the model can call one instead of answering.
- Held to: `type`, `properties`, `required`, `additionalProperties`, `items`, `prefixItems`, `minItems`, `maxItems`, `enum`, `const`, `pattern`, `minLength`, `maxLength`, `minimum` and `maximum` of an integer, `anyOf`, `oneOf` (as `anyOf`), `allOf`,
  `$ref` inside of the schema, `nullable`, and as `format`: `date`, `time`, `date-time`, `duration`, `email`, `ipv4`, `ipv6`, `uuid`, `uri`. Properties come in the order of the schema. An object that names its properties has no others unless `additionalProperties` says so.
- Not held to, and not an error: `multipleOf`, `uniqueItems`, the limits of a number that is no integer, other formats, and `format` or a length beside a `pattern`.
- Any other word that changes the form (`not`, `if`, `patternProperties`, ...), and a pattern that looks around or back, is a 400 that names it.

## Pictures in a chat

For models that see ([engines.md](engines.md#pictures-in-a-chat)); `/api/show` names their capability `vision`.

| Route | Where the picture stands |
|---|---|
| `/api/chat`, `/api/generate` | `images: ["<base64>"]`, in a message or beside the prompt |
| `/v1/chat/completions` | `{ "type": "image_url", "image_url": { "url": "data:image/png;base64,..." } }` |
| `/v1/responses` | `{ "type": "input_image", "image_url": "data:image/png;base64,..." }` |
| `/v1/messages` | `{ "type": "image", "source": { "type": "base64", "media_type": "image/png", "data": "..." } }`, also in a `tool_result` |

- Each turn brings the whole conversation, so its pictures travel again. A client can send a picture's id in place of its data once the model has seen it: `sha256:` and the SHA-256 of the file in small hexadecimal digits. After the
  model was unloaded the id is unknown, and the answer is a 400 that names it: send the data then.
- Addresses (`https://...`) are not fetched: 400.
- A picture is never left out silently. A model that cannot see, a file that is no picture, or a context too short for it is a 400 that says so. Only the pictures in a tool's result become a note for a model that cannot see.

## Embeddings

`AiApiRouter.Embeddings` turns the routes on. `AiEmbeddingEngine.AllMiniLm` is `all-minilm`, the name Ollama has for all-MiniLM-L6-v2: 384 numbers of length 1, 46 MB (the same file as Ollama's), English. It goes
into the `HubModelProvider`'s list like any model, so it is listed, pulled and deleted like one; `/api/show` names the capability `embedding`. It shares the device's memory with the
chat models, and gives way when it is idle.

In a browser the worker has the routes when the model is in `AiWorkerServerOptions.Models`, and `AiWorkerClient.EmbedAsync(model, texts)` returns the numbers. Two things differ there. Nothing is downloaded by a request:
a model that is not on the device is a 404, and `/api/pull` brings it. And the model takes only room that is left beside the models for chat, speech and voice: without it the answer is a 409 with the code `model_room`,
and the chat model stays loaded. Another host gets the same with `AiApiRouter.InstalledEmbeddingsOnly` and `AiEmbeddingEngine.MayDrop`. In `/ai/models` such a model has `canChat: false`.

- It reads 256 tokens of a text, about 190 words. The rest is left out, or with `truncate: false` (`/api/embed` only) answered with 400.
- `dimensions` takes the first so many numbers and brings them to length 1 again.
- Only texts: lists of token numbers, which some OpenAI clients send, belong to OpenAI's models and get 400. (LangChain: `check_embedding_ctx_length=False`.)
- A chat model asked for embeddings gets 400, and so does this one asked to chat.

## Reasoning before the answer

Off unless a request asks for it, also with models that Ollama lets think by default: a small device answers sooner without it. (`AiChatEngine.SuppressThinking` = false turns the default around.)

| Route | Asked for with | Comes as |
|---|---|---|
| `/api/chat`, `/api/generate` | `think`: true, false or a level | `message.thinking`, or `thinking` |
| `/v1/chat/completions` | `reasoning_effort`, or `reasoning.effort` | `reasoning` in the message and the deltas (Ollama's name for it) |
| `/v1/responses` | `reasoning.effort` | an item of the type `reasoning` with a summary, before the message |
| `/v1/messages` | `thinking.type`: `enabled` or `adaptive` | a `thinking` block before the text, with an empty signature |

Every level but `none` counts as yes. The reasoning uses up the answer's token limit; when that ends first, there is reasoning and no answer. `/api/show` names the capability
`thinking`. A model without it just answers, and says nothing of a request it could not follow. Reasoning that a client sends back is not shown to the model again.

## Conversations longer than the context

| Route | What happens (1.5.6+) |
|---|---|
| `/v1/messages` | 400, `prompt is too long: N tokens > M maximum`. Claude Code then shortens the conversation itself. |
| `/v1/chat/completions` | 400 with the code `context_length_exceeded`. |
| `/api/chat` | The oldest whole messages are left out, as Ollama does it. System messages, the user's latest question and the last message stay, and a tool's result goes together with its call. With `truncate: false`: 400. |

The 400 comes before a stream starts. `/api/chat` leaves out about a quarter of the context at a time, so that the next turns begin with the same text and the
cached prefix is used again. In code: `AiChatRequest.LongPrompt` (`DropOldest`, the default, or `Refuse`, which throws `AiPromptTooLongException`).
`/api/chat` adds to its 400 what a program needs to shorten the chat itself: `{ "error", "code": "context_length_exceeded", "tokens", "maximum" }`.

### A length that grows with the chat

In the browser a model that nobody chose a length for starts with `AiWorkerServerOptions.MaxSeqLen` tokens, or with half of them, down to 2,048, where that many have no room beside the model (not in Safari, where the room cannot be measured). When a chat no longer fits, the model is loaded again with twice the length, or more if the chat needs it, up to the
model's own limit. If the device has no room for that, it gets the longest that fits. A chat that needs more tries again once other models have given back enough memory, and otherwise after ten minutes (`ModelRegistry.TryLongerAgainAfter`). Only what still doesn't fit then is treated as in the table. The
store for a chat is made as a whole at the load, so the longest at once would take memory for chats that stay short. Other hosts turn it on with `ModelRegistry.GrowsWithTheChat`.

GET `/ai/models/settings?name=...` tells about it, also before the model is loaded:

| Field | Meaning |
|---|---|
| `length.automatic` | Nobody chose a length for this model. |
| `length.tokens` | The length it has, or would be loaded with. |
| `length.mayGrowTo` | The longest it can get. A client that shortens chats itself does so above this only. `null`: not known before the model is here. |
| `length.noRoomForMore` | `mayGrowTo` comes from the device, not from the model. |
| `budget.bytes`, `budget.measured`, `budget.allocated` | What all models may hold on the device together, whether that was measured or is still the value the server began with, and what is allocated there now. |
| `budget.highest`, `budget.stillHeld` | In a browser (1.8.2+): the most that was held at one time, and what Safari still holds of memory that was given back. |
| `budget.most`, `budget.needs` | On an iPhone (1.8.2+): what the phone gives a page, and what this model takes for certain with its present length. `null` elsewhere. |

While the model is loaded again, GET `/ai/progress` has the new length in `forTokens`.

## How a model is loaded

Where the host keeps settings for each model (`AiApiRouter.Settings`), POST `/ai/models/settings` changes them. `name` says which model. Whatever is missing or `null` is automatic, so `{ "name": "..." }` alone takes everything back.
Nothing is loaded by this: the next request loads the model anew if its settings have changed. A setting that a model doesn't have changes nothing.

| Field | Meaning | Automatic |
|---|---|---|
| `contextLength` | Prompt and answer together, in tokens. | the host's length, and see above |
| `kvPrecision` | What the chat's memory holds: `"F16"`, `"BF16"`, or `"F32"` with twice the memory. | `"F16"` |
| `expertCacheBytes` | For a mixture of experts: device memory for its experts. | as much as there is room for |
| `drafts` | Whether the next tokens are guessed first and checked together: by the model itself (Qwen4), or by a small model beside it (Gemma 4). `true`: also on other devices than CUDA, and the small model is fetched if it isn't here. `false`: never. | on CUDA, where there is room |
| `pictures` | The part of a model that sees. `true`: loaded with the model, and fetched if it isn't here. `false`: never, and pictures are refused. | loaded with the first picture |

GET gives them back as `settings`, and in `running` what a loaded model really runs with (`null`: it isn't loaded): `engine`, `contextLength`, `kvPrecision`, `drafts`, `lastDrafts` (`steps`, `drafted`, `right` of the last answer),
`expertMemoryBytes`, `expertMisses`, `expertsStayInFile`, `pictures`, `noPicturesBecause`, and `stepRecorded`: whether the work for one token is recorded and only played again for the next, which is faster (`null`: not known; with drafts whole rounds are recorded instead).

## A newer version of a model

Publishers put new files under old names, even with the same size. GET `/ai/models/updates?name=...` asks the place that a model came from whether a download would bring something else; without a name it asks for all models that
are here. Nothing is downloaded, and nobody is asked unless a client calls it. The answer is `{ "models": [...] }`:

| Field | Meaning |
|---|---|
| `name` | The model. |
| `state` | `"same"`, `"newer"`, or `"unknown"` when nobody can say. |
| `why` | With `unknown`: the reason, for people. |
| `canBeChecked` | `unknown` because it was never recorded which bytes are here (an older download): the route below finds out. |
| `bytes`, `publishedAt` | What an update would download, and when the newest of it was published (`null`: the publisher doesn't say). |
| `files` | The same for each file: `name`, `state`, `bytes`, `publishedAt`, `canBeChecked`. |

A model can have several files, also a part that sees, which it shares with others of its repository. It is newer when one file is. A model that is not here is a 404, and one that another program on the computer manages is left out.

POST `/ai/models/check { "name": "..." }` reads those files once and records their sha256. It answers with frames like those of `/api/pull` (`status`, `digest`, `total`, `completed`), and at the end with `"status": "success"` and
the `model` as above. In C#: `AiWorkerClient.GetModelUpdatesAsync` and `CheckStoredModelAsync`, `IAiModelProvider.CheckUpdatesAsync` and `CheckStoredAsync`.

To bring the newer version, delete the model (DELETE `/api/delete`, which takes it out of device memory too) and pull it again. A pull alone changes nothing for a model that is here. Until the pull has finished there is no model, so
ask before it. DELETE answers 409 while the model is being downloaded, or when another request has just loaded it again.

## A model that finds no memory

A load for which the device or the computer has not enough memory is a 409 with the code `model_room` (`error.type` for Anthropic), or an error event with it when the stream has begun. Chrome on Windows often gives no such error:
it moves memory of a full card to the computer's own, and everything gets slow.

An iPhone ends the page that holds too much (`AiWorkerServerOptions.PhoneBytes`, 1,152 MB). There a model that can never fit is refused before its download, in a chat and in a pull (1.8.2+): only its header is fetched. One that just fits
starts with a shorter chat, and reads long prompts in smaller parts.

## Sampling / options mapping

Each protocol's sampling fields map onto the neutral `AiGenerationOptions` (`MaxOutputTokens`,
`Strategy` greedy/top_p/top_k, `Temperature`, `TopP`, `TopK`, `RepetitionPenalty`, `MinP`, `PresencePenalty`,
`RepeatLastN`, `Seed`, `Stops`).
Requested output tokens are clamped to the engine's `MaxOutputTokens` cap (agentic clients routinely
ask for far more than a small local model should produce).

| Field | Ollama `options` | OpenAI | Anthropic |
|---|---|---|---|
| `MinP` (0..1, 0 = off; sampling only) | `min_p` | `min_p` (as vLLM and llama.cpp accept it) | - |
| `PresencePenalty` (0 = off) | `presence_penalty` | `presence_penalty` | - |
| `RepeatLastN` (penalty window, default 64) | `repeat_last_n` | - | - |

`MinP` and `PresencePenalty` run on the batch-decoder engine (qwen2, qwen3, llama). A model on the session engine refuses a
request that sets them (a 400, or an error line once a stream has started) instead of ignoring them; `min_p` on a greedy
request is not a refusal, since min-p only filters sampling. A value out of range is a 400 (`min_p` outside [0, 1], a
negative `repeat_last_n`), never corrected silently. OpenAI's `frequency_penalty` is not supported.

**Defaults on the Ollama routes (1.5.3+).** Options the request does not set come from the model's own PARAMETERs (the params
layer of its Ollama manifest, `AiModelInfo.DefaultOptionsJson`), and what those do not set from Ollama's defaults: temperature
0.8, top_k 40, top_p 0.9, repeat_penalty 1.0, repeat_last_n 64, min_p and presence_penalty 0, a random seed. So a request with
no options samples, as on Ollama. The OpenAI-compatible and Anthropic routes are greedy unless the request sets a temperature.

## Timings

The final `/api/chat` and `/api/generate` frame carries Ollama's timing fields: `prompt_eval_count`, `eval_count`,
`total_duration`, `load_duration`, `prompt_eval_duration` and `eval_duration` (nanoseconds). A duration the engine did not
measure is omitted rather than sent as 0. Library callers get the same split as `AiChatResult.Timings` /
`AiChatUsage` (see [engines.md](engines.md#chat-aichatengine-modelregistry)).

## Streams while a model loads

A stream begins when the model is loaded and the prompt fits, so that a refusal is a real 400 or 409. When that takes longer than `AiApiRouter.StreamStartsWithin` (30 seconds), the stream of an OpenAI or Anthropic route begins anyway,
and a refusal is an error event in it. A stream that is silent gets a sign of life every 10 seconds (`AiApiRouter.StreamPulse`): a `ping` event for Anthropic, a comment line for OpenAI.

## Tool calling on every surface

When a request carries no client tools, the engine injects the registered server tools, parses the
model's tool calls out of the generated text (ChatML `<tool_call>`, bare JSON, and ```` ```json ````
fences are all handled), executes them server-side, and continues the conversation with the results
(bounded by `MaxToolRounds`). See [tools.md](tools.md).

Small models write calls that are not quite JSON. What is clear is mended (missing or misplaced brackets, doubled braces, line ends in a string). A call that cannot be read, also one that the length limit cut off, comes as text at the
end of the answer. In `/api/chat` the last frame then has the same text as `unread_tool_call`, and `AiChatResult` as `UnreadToolCall`, so that an app can take it off and have the model try again.

`"tool_choice": "none"` (OpenAI) and `{ "type": "none" }` (Anthropic) rule out both kinds, the client's and the server's. Any other `tool_choice` counts as `auto`: no model is forced to call.
