# Pictures in a chat (SpawnDev.AI 1.8 or 1.9)

For BrainSpawn (Worf's number 3, 2026-12-28). A design, nothing is built. ML 5.8.88 has what is under it: `GgufVisionEncoder` (Qwen4, Qwen3.5, Gemma 4, Inkling 2, Muse Glimmer), `ChatTemplates.BuildChatPrompt(..., pictures)`, `GgufGenerator.CreateAsync(..., mmproj)` and `GenerateAsync(..., pictures)`, decoders for PNG and JPEG.

## The message
- `AiChatMessage` gets `IReadOnlyList<AiChatPicture>? Pictures`, null for text. `new AiChatMessage("user", "...")` stays as it is.
- `AiChatPicture` is one of two: the bytes of a PNG or JPEG file, or the id of a picture the server has already.
- They stand before the text of their message, user messages only (that is what the templates know).

## A picture is sent and read once
- Every turn needs all pictures of the conversation again (`GenerateAsync`: "those of earlier turns too"). So the server keeps what the vision tower made of a picture, by a hash of its bytes, as long as the model is loaded and up to a bound. The second turn costs nothing for the first turn's picture, and the prefix cache still counts (`EncodedPicture.Key`).
- In a browser a page gives the pixels once (`ArrayBuffer`, transferred, never in .NET: `GgufVisionEncoder.EncodeAsync(TypedArray, ...)`), gets an id, and sends the id.
- An unknown id is an error that says so, so that the page can send the picture again after the model was loaded anew.

## The file beside the model (mmproj)
- Hugging Face: found in the same repository, F16 before BF16 before F32; downloaded with the model and deleted with it; counted in the size that is shown. Ollama's cache has the path already (`OllamaModelStore.MmprojPath`). LM Studio and Hugging Face's cache: beside the model.
- `AiModelInfo` capabilities: "vision" when the file is there and `GGUFGraphBuilder.TakesPictures` says yes.
- Its memory belongs to the model's (`ModelSettingsTable.Estimate`, `ModelNeeds`).

## Routes
- Ollama: `images` (base64) in a message of `/api/chat`, and in `/api/generate`.
- OpenAI: `content` as a list with `image_url` (data URLs) in `/v1/chat/completions`, and `input_image` in `/v1/responses`, which is a 400 today.
- Anthropic: `image` blocks with base64 in `/v1/messages`.
- Addresses on the web are refused as for drawing: the server fetches nothing on behalf of a stranger.
- A model that reads no pictures: 400 that says so. A picture is never dropped in silence.

## Decided (12-28)
- `ModelSettings.Pictures` has three states (Worf): null loads the vision part with the first picture, true with the model, false never. TJ used such a switch in Unsloth Desktop.
- ML gets `AddVisionAsync(stream)` for models loaded with `pictures: true` (Tuvok). Loading that way costs a text chat one small copy per step. The part itself is 0.64 GB for Inkling 2 and 0.99 GB for Gemma 4 E2B; for models with experts their pool has to give that back. Until then null means: with the model where there is room.

## Through the hive
- An id means nothing on another device, so the bytes are allowed in every route, the hive's too (Worf).
- One message of the hive holds 64 MB at most (`SwarmSession.MaxMessageBytes`), as base64 about 48 MB of picture files.
- **To change:** `HiveSwarmBinding.SendRequestAsync` always sends on the control channel. Answers go to the bulk channel above 16 KB (`HiveSwarmWire.ChannelFor`), and a request with a picture has to as well, or it holds up everything else.
- To check: where a request over the limit is refused, and whether the text of that error says why.

## Open
- WebP: no decoder in ML. In a browser the page decodes everything.

## Tests
- Real models, on CUDA and in a browser: a picture with known text and colours; two pictures of the same size in one conversation, asked about the first and the second (a mix-up is what the key is for); a second turn that encodes nothing; each route with the clients of Ollama and OpenAI.
