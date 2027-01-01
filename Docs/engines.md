# Engines

Everything in `SpawnDev.AI.Server` runs on one shared SpawnDev.ILGPU accelerator (CUDA, OpenCL or Velocity on the
desktop, WebGPU in the browser). Each engine follows the same shape: one resident model of its kind, a load gate,
`EnsureReadyAsync()` to load ahead of the first call, and `EvictAsync()` to free the GPU. Models stream through
`IModelSource` (from models.spawndev.com: into OPFS in the browser, into the model folder on the desktop) unless noted.

## GPU residency

SpawnDev.ILGPU.ML's `ModelResidency` decides which models may stay on the GPU together and evicts only when a new model
genuinely does not fit, least recently used first, after idle pooled scratch was reclaimed. Its budget is the accelerator's
(`Accelerator.DeviceMemoryBudgetBytes`, everything ILGPU allocated: KV caches and scratch included): 4 GiB in the browser,
where WebGPU reports no memory figure; on a CUDA desktop the driver's free memory with a third kept in reserve. The
endpointer is not in its table (it must never be evicted). This repo's own `GpuResidency` did the same over declared model
sizes until 2026-11-25. The approach replaced an eviction ring in which every model kind evicted every other kind before loading (measured: three
interleaved image + chat turns spent ~130 s re-uploading an SD-Turbo UNet on a GPU with 10.6 GB free). It also keeps
headroom, because letting everything co-reside wedged a 12 GB card at 96% when Whisper joined an 8B LLM and the voice
cloner.

## Chat (`AiChatEngine`, `ModelRegistry`)

- **Two decoders.** `GgufEngine.Auto` (the default on `OllamaCacheModelProvider` and `HubModelProvider`) uses the batch
  decoder for qwen2 / qwen3 / llama on CUDA / OpenCL / WebGPU, and the session generator otherwise. llama3.1:8b on an
  RTX 4070 with a 3.7k-token prompt: 200 new tokens over a cached prefix reach the first token in 204 ms, a full prompt
  reads at 1,660 tok/s, decode runs at 45.5 tok/s. Tensor-core prefill on CUDA sm_75+. Q8_0 models (SpawnDev.ILGPU.ML 5.8.6):
  qwen3:1.7b-q8_0 on an RTX 4070 decodes at 166.9 tok/s on CUDA at a short prompt and 141.3 at 1,602 prompt tokens
  (ServerHost `chat-bench`); in Chrome on WebGPU at about 166 tok/s (measured by SpawnDev.ILGPU.ML). The batch decoder
  regroups Q8_0 weights in place at load (`GGMLType.Q8_0G`: same bytes, no extra memory), so code that inspects the
  decoder's weight types sees `Q8_0G`, not `Q8_0`.
- **Timings.** `AiChatResult.Timings` (`AiChatTimings`: load, prompt eval, eval, total ms) and `AiChatUsage`
  (`DecodeTokensPerSecond`). The Ollama routes report the same split; see [protocols.md](protocols.md#timings).
- **`PassObserver`** (`Action<AiChatPass>?`): every generation pass, each tool round included, with the exact
  `PromptTokenIds` sent (chat template applied), `RenderedPrompt` (those ids as text with special tokens kept),
  `GeneratedTokenIds`, `EndOfTurnTokenIds`, `EndTokenId` (the stop token that ended the pass; null on a length stop),
  `RawOutput` / `VisibleText`, token counts, reused prefix, timings and `AdapterLabel`. Prompt ids + generated ids + the
  end token is the inference sequence by construction, which is what training data for the same model should be. A null
  observer costs nothing; one that throws is reported through PerfLog and does not fail the chat.
- **`TokenizeAsync(model, text)` / `DecodeAsync(model, ids)`**: the tokenizer exactly as the chat template uses it.

### Pictures in a chat

```csharp
var answer = await engine.ChatAsync(new AiChatRequest
{
    Model = "hf.co/unsloth/Qwen3.5-2B-GGUF:Q4_K_M",
    Messages = [new("user", "What is on this photo?") { Pictures = [AiChatPicture.FromFile(await File.ReadAllBytesAsync("photo.png"))] }],
});
```

- A model that sees has a second file, the `mmproj`. A pull brings it, and one in the folder of a model from Ollama, LM Studio or Hugging Face is found. A model without it is complete, and answers texts. It is loaded with the first picture of a chat (`ModelSettings.Pictures` = true: with the model).
- It takes memory on the device, so `ModelSettings.Pictures` decides: null (the default) loads it where there is room, true always, false never. `ModelRegistry.RunInfo(name)` tells what came of it: `Pictures`, and `NoPicturesBecause`.
- Each picture is read once per loaded model. `AiChatPicture.FromId(id)` names one that it has seen.
- PNG, BMP, TIFF and PNM are read everywhere, and in a browser all that it can show. For JPEG and WebP on a desktop the host sets `PictureDecoder.Other`, for example with SpawnDev.Codecs:
  [PhotoDecoder.cs](../SpawnDev.AI.ServerHost/PhotoDecoder.cs) is all it takes.

### A small model that drafts for a large one

Google has a second, small model for each Gemma 4 (`mtp-*.gguf`). It guesses the next tokens, and the large model checks several guesses in one step. Only its own tokens are taken, so guesses change no answer, they only make it come sooner.
In a browser on an NVIDIA card (GTX 16, RTX 20 and later) a model takes the inputs of its large matrices in 8 bits, as llama.cpp does, and with a draft model beside it those of the smaller ones, too. So the two can word an answer differently.

- A pull brings the file, on a desktop and in a browser whose graphics card gains from it. It is also found beside the model, in a folder `MTP` there, or one folder up.
- `ModelSettings.Drafts` decides: null (the default) uses it on CUDA, and in a browser on an NVIDIA card (GTX 16, RTX 20 and later), when the device has room for all of the model beside it; true also elsewhere, false never. `ModelRunInfo.Drafts` tells whether it is in use, and `LastDrafts` how many guesses were right.
- With a LoRA adapter the model writes without it.

### LoRA adapters

```csharp
await registry.SetAdapterAsync("llama3.1:8b", @"C:\adapters\my-lora");   // a PEFT adapter directory
await registry.SetAdapterAsync("llama3.1:8b", adapterSet, "my-label");    // a SpawnDev.ILGPU.ML LoraAdapterSet
await registry.SetAdapterAsync("llama3.1:8b", (string?)null);             // back to the base model
```

The adapter is remembered per model and applied at every load. On a resident batch-decoder model it is swapped in place
(no reload); otherwise the model reloads with it. Works on both decoders. `IAiModelProvider.LoadAsync` has a LoRA
overload whose default implementation loads the base model only.

## Memory (`AiMemoryStore`, `AiMemoryEngine`)

`AiMemoryStore` (in `SpawnDev.AI`) owns long-term memories (episodes, facts, lessons) and their rules: hard deletes that
cascade to whatever was derived from an entry, `ForgetSubject`, do-not-learn, `Supersede` history and `Compact`.
`AiMemoryEngine` embeds text (all-MiniLM-L6-v2 by default) and searches the store on the accelerator by meaning,
recency and importance; only the k best results leave the device. 50,000 entries: p95 5.6 ms on an RTX 4070 including
the embed. `ConsolidateAsync(chat, model, ...)` turns episodes into facts with provenance; conflicting facts are
superseded.

## Faces (`AiFaceEngine`)

YuNet finds faces, SFace embeds each one, and a registry of introduced faces says whose it is (`LookAsync`, `Enroll`,
`Registry.Forget`). A face nobody has named is filed under a provisional guest that expires (`GuestLifetime`). Face embeddings are personal data: the engine sends them
nowhere, and the registry can forget one person or everyone. Licences: YuNet MIT, SFace Apache 2.0.

## Voices and speech

| Engine | Model | What it does | Licence of the model |
|---|---|---|---|
| `AiSpeechEngine` | Whisper (default `whisper-tiny`) or Parakeet TDT 0.6B v3 (set `ModelRepo`, or name it in a call: `AiTranscribeOptions.Model`) | Transcribes a finished utterance, and says when each sentence was said (`AiTranscribeOptions.Times`; checked on speech of known times: Whisper tiny within 0.33 s, Parakeet within 0.48 s). Parakeet: 3.75% WER on 60 LibriSpeech clips at a 168 ms median (Whisper tiny: 11.53%). | Whisper: Apache 2.0. Parakeet: CC BY 4.0 |
| `AiStreamingSpeechEngine` | NVIDIA Nemotron Speech Streaming 0.6B | Words while they are spoken: `BeginAsync()`, feed 16 kHz audio to the stream, `FinishAsync()`. 5.63% WER; a 160 ms chunk in ~70 ms. One stream at a time. | [NVIDIA Open Model License](https://www.nvidia.com/en-us/agreements/enterprise-software/nvidia-open-model-license/) |
| `AiVadEngine` | Silero | Where an utterance starts and stops; returns spans into the caller's own stream, not audio. | MIT |
| `AiTurnEngine` | Smart Turn v3.2 | How likely the speaker is finished, judged from the last 8 s of audio. | BSD 2-Clause |
| `AiSpeakerEngine` | ReDimNet2 | Who is speaking (`IdentifyAsync`, `ObserveAsync`, `EnrollAsync`). 99.2% closed-set identification, EER 1.2% on 40 LibriSpeech speakers. `ReleaseWorkingMemoryAsync()` frees its working pool (~0.7 GB with SpawnDev.ILGPU.ML 5.8.1+). | MIT |
| `AiVoiceEngine` | Kokoro (built-in voices), ZipVoice (cloning) | Text to speech. The voice id picks the model: Kokoro renders faster than realtime in a browser; ZipVoice speaks in a recorded voice but is slower than realtime. | Kokoro: Apache 2.0. **ZipVoice: CC BY-NC, not for commercial use** |

**Cloned voices are not for commercial use.** ZipVoice's code is under the Apache license, but its model files are under CC BY-NC because of the recordings they were trained on
([model card](https://huggingface.co/k2-fsa/ZipVoice), section 4). An application should say so before it downloads them, and clone a voice only with the consent of the person it belongs to.
The built-in Kokoro voices are free of this. The licences above are those the model cards name; the models are not part of these packages.

## Images (`AiImageEngine`)

Text to picture in its own residency slot. Serves `/v1/images/generations`, the `generate_image` tool and MCP.

| Name | Model | What it draws | Download | Licence |
|---|---|---|---|---|
| `sd-turbo` (default) | SD-Turbo | 512x512 or 256x256 in one step | 2.5 GB | Stability AI Non-Commercial Research Community License |
| `flux2-klein` | FLUX.2 klein 4B, 4-bit | 256 to 1024 on each side in four steps; changes and combines up to 10 pictures | 4.7 GB | Apache License 2.0 |

```csharp
var made = await images.GenerateAsync(new AiImageRequest("a photo of a red fox in the snow")
{
    Model = "flux2-klein", Width = 1024, Height = 768, Seed = 7,
    Progress = p => Console.WriteLine($"{p.Stage} {p.Step}/{p.Steps}"),   // Reading, Loading, Drawing 1/4 ..., Finishing
}, cancel);
```

The weights come with the first picture. An app that downloads them ahead gives `AiImageEngine.SdTurbo` or `AiImageEngine.Flux2Klein` to its `HubModelProvider`: one pull, one deletion.
`Models` takes others of the same two kinds (`ImageModelOption.Family`). `NeededBytes` is what the model residency has to make room for.
A larger picture takes more, and so do pictures to change: 5.9 GB for 512x512 with `flux2-klein`, 7.0 GB for 1024x1024. When the model is loaded already, `MoreBytes` says what it needs beside
what it has. Hand it to SpawnDev.ILGPU.ML's residency:

```csharp
residency.Register("image", () => images.IsLoaded, () => images.NeededBytes, async () => { await images.EvictAsync(); return true; });
images.EvictOtherKind = () => residency.EnsureRoomForAsync("image", images.MoreBytes);
```

## Installing models (`OllamaModelInstaller`)

Installs Ollama models into an Ollama-layout cache (the one `OllamaModelStore` and `OllamaCacheModelProvider` read, and
Ollama itself reads) without Ollama, so an app can fetch its model on first run. Sources: models.spawndev.com, then
registry.ollama.ai. Each layer is hashed as it streams, a partial download resumes with a Range request, and the
manifest is written last, so an interrupted install is invisible rather than broken.

```csharp
var installer = new OllamaModelInstaller(http);              // the default Ollama models directory
var model = await installer.InstallAsync("qwen3:4b");
```
