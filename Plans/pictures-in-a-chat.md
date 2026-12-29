# Pictures in a chat (SpawnDev.AI 1.8 or 1.9)

For BrainSpawn (Worf's number 3, 2026-12-28). Tested on 2026-12-28: `vision-test cuda` passes with Gemma 4 E2B, Qwen3.5 9B and Inkling 2 Mini (42 checks each), and `ChatPictureTests` in a browser on WebGPU with Qwen3.5 0.8B (PNG, JPEG, WebP). In the branch of 1.8.0. ML 5.8.88 has what is under it: `GgufVisionEncoder` (Qwen4, Qwen3.5, Gemma 4, Inkling 2, Muse Glimmer), `ChatTemplates.BuildChatPrompt(..., pictures)`, `GgufGenerator.CreateAsync(..., mmproj)` and `GenerateAsync(..., pictures)`, decoders for PNG and JPEG.

## The message
- `AiChatMessage` gets `IReadOnlyList<AiChatPicture>? Pictures`, null for text. `new AiChatMessage("user", "...")` stays as it is.
- `AiChatPicture` is one of two: the bytes of a picture's file, or its id. The id is the SHA-256 of the file, so a client can work it out itself and no route for uploads is needed.
- They stand before the text of their message, user messages only (that is what the templates know).

## A picture is sent and read once
- Every turn needs all pictures of the conversation again (`GenerateAsync`: "those of earlier turns too"). So the server keeps what the vision tower made of a picture, by a hash of its bytes, as long as the model is loaded and up to a bound. The second turn costs nothing for the first turn's picture, and the prefix cache still counts (`EncodedPicture.Key`).
- In a browser the worker lets the browser read the file (`createImageBitmap`), and the pixels go to the device without passing through .NET (`GgufVisionEncoder.EncodeAsync(TypedArray, ...)`).
- An unknown id is an error that says so, so that the page can send the picture again after the model was loaded anew.

## The file beside the model (mmproj)
- Hugging Face: found in the same repository, F16 before BF16 before F32; fetched by a pull after the model, when the model's header says that it takes pictures; deleted with the last quantization that uses it. The model is complete without it, so its size is told apart. Ollama's cache has the path already (`OllamaModelStore.MmprojPath`). LM Studio and Hugging Face's cache: beside the model.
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
- Another device may not have seen a picture, and then answers its id with an error that names it. The bytes are allowed in every route, the hive's too (Worf).
- One message of the hive holds 64 MB at most (`SwarmSession.MaxMessageBytes`), as base64 about 48 MB of picture files.
- A request above 16 KB goes over the bulk channel, as answers do, or it would hold up everything else. Its cancel goes over both channels: on the control channel alone it could arrive first and stop nothing.
- A request over the limit is refused by the sender, with the reason. The receiver would close the connection, and end everybody's requests.

## Open
- A picture in the result of a tool stands before `<tool_response>`, not in it, and some templates know such a result by its first words. To be tried with Gemma 4, Qwen3.5 and Inkling 2 (Tuvok builds another way if it answers badly).
- Whether a vision file belongs to a model is told by the width of its last layer; `GGUFGraphBuilder.WhyTowerDoesNotFit` takes over with the next ML.
- JPEG and WebP on a desktop: the host sets `PictureDecoder.Other` (`PhotoDecoder.cs` in SpawnDev.AI.ServerHost, with SpawnDev.Codecs).

## Tests
- Real models, on CUDA and in a browser: a picture with known text and colours; two pictures of the same size in one conversation, asked about the first and the second (a mix-up is what the key is for); a second turn that encodes nothing; each route with the clients of Ollama and OpenAI.
