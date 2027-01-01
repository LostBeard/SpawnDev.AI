<div align="center">

# SpawnDev.AI

[![NuGet](https://img.shields.io/nuget/v/SpawnDev.AI.svg?label=nuget&logo=nuget)](https://www.nuget.org/packages/SpawnDev.AI)
[![Downloads](https://img.shields.io/nuget/dt/SpawnDev.AI.svg?label=downloads)](https://www.nuget.org/packages/SpawnDev.AI)
[![Live demo](https://img.shields.io/badge/live%20demo-open-2ea44f.svg)](https://lostbeard.github.io/SpawnDev.AI/)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE.txt)
[![Sponsor](https://img.shields.io/badge/sponsor-LostBeard-ea4aaa.svg?logo=githubsponsors)](https://github.com/sponsors/LostBeard)

</div>

> SpawnDev libraries are built and maintained by the SpawnDev development team, which uses AI agents in its daily work.

Run and serve local LLMs and image generation everywhere .NET runs - desktop **and the browser** - on the
[SpawnDev.ILGPU.ML](https://github.com/LostBeard/SpawnDev.ILGPU.ML) inference engine (GGUF models,
KV-cache decode, SD-Turbo image generation, WebGPU dispatch-plan capture/replay). LLM decode and
SD-Turbo text-to-image both run in-browser on WebGPU, no server or native install.

| Package | What |
|---|---|
| **SpawnDev.AI** | Core contracts: chat messages/options/results (with timings), tool-calling types, the `IAiChatService` surface, the `IAiServerTransport` abstraction, the long-term memory store (`AiMemoryStore`) and the voice/face registry (`SpeakerRegistry`). |
| **SpawnDev.AI.Server** | An **Ollama-compatible model server as a library**: OpenAI (`/v1/chat/completions` SSE), Ollama native (`/api/chat`, `/api/generate`, `/api/tags`, `/api/show`), Anthropic Messages (`/v1/messages` SSE - works with Claude CLI), OpenAI image generation (`/v1/images/generations`, SD-Turbo), and an MCP surface (`/mcp`). One protocol router, transport-free: host it over HTTP on desktop (drop-in on `:11434`) or over a MessagePort in a browser shared worker - the same code path serves both. Includes a server-side **agentic tool loop** with two built-in tools (image generation + GitHub library/crew lookup) and small-model reliability aids. Beyond chat, on the same GPU: speech to text (Whisper / Parakeet, and streaming Nemotron), voice activity and end-of-turn detection, text to speech (Kokoro voices, ZipVoice cloning, whose model files are not for commercial use), speaker and face recognition, long-term memory search, and LoRA adapters on chat models. Reads desktop models from Ollama's on-disk cache (and can install them without Ollama); streams browser models from the SpawnDev hub onto WebGPU. |

## Why

Local LLM serving shouldn't require a native install. The same `AiApiRouter` that answers `curl
localhost:11434/api/chat` on a desktop can run inside a shared worker in a browser tab, decoding on
WebGPU at interactive speed (on an RTX 4070: qwen3:1.7b Q8_0 at ~166 tok/s and qwen3:4b at ~65 tok/s in the browser). On the desktop the batch
decoder serves llama3.1:8b at 45.5 tok/s, with the first token 204 ms after 200 new tokens over a cached 3.7k-token prompt. Tool calling is parsed server-side into structured calls on every protocol surface.

## Tools & in-browser reliability

The chat model can generate images and answer questions about the SpawnDev libraries and crew via a
server-side [tool system](Docs/tools.md) (one registration serves the internal agentic loop, MCP, and
protocol clients; binary outputs travel out of band through an artifact store). Because the in-browser
default is a tiny model, the engine makes the common cases reliable without depending on the model's
own tool-calling: it pre-emptively **forces** the image tool on a clear "draw X" request and
**grounds** SpawnDev questions from a daily-built repository digest fetched once from a CDN. Details:
[Docs/reliability.md](Docs/reliability.md).

## Documentation

[Docs/](Docs/) - [protocols](Docs/protocols.md) (every endpoint + client compatibility),
[engines](Docs/engines.md) (chat, memory, faces, speech, voice, LoRA adapters, model install),
[hosting](Docs/hosting.md) (desktop + browser + the demo), [hive](Docs/hive.md) (pooling GPUs across machines and tabs with
SpawnDev.Hive), [tools](Docs/tools.md), and
[reliability](Docs/reliability.md).

## Quick start (desktop, Ollama-compatible)

```csharp
using SpawnDev.AI.Server;

var store = new OllamaModelStore();                    // ~/.ollama/models (or OLLAMA_MODELS)
var registry = new ModelRegistry(new OllamaCacheModelProvider(store), accelerator);  // any SpawnDev.ILGPU accelerator
var engine = new AiChatEngine(registry);
var router = new AiApiRouter(engine);
// host it: map every request to router.TryHandleAsync(method, path, bodyJson, yourTransport)
```

## The demo: a room of characters

Two hosted builds of the same Blazor WASM app:

| Where | URL | Reachy Mini |
|---|---|---|
| **Hugging Face Space** (preferred for the robot) | [huggingface.co/spaces/LostBeard/spawndev-ai](https://huggingface.co/spaces/LostBeard/spawndev-ai) | Works: WebRTC through Hugging Face's signalling server. Requires a Hugging Face login. |
| **GitHub Pages** | [lostbeard.github.io/SpawnDev.AI](https://lostbeard.github.io/SpawnDev.AI/) | Does **not** work. The page cannot use the HF signalling / OAuth path that reaches your robot. |

Both run the group chat entirely in your browser on WebGPU. You make **characters** - name, persona,
model, voice, body and how animated they are - and they talk to each other and to you. Everything
persists in OPFS, so a cast survives a reload.

- **A scene** belongs to the room, not to a character, and every member is handed it verbatim. A
  persona is who someone IS; a scene is where everybody is right now.
- **Each member hears the ones before it** in the same round, which is what makes it a conversation
  rather than several models answering the same question.
- **A voice per character**, streamed sentence-by-sentence so it starts talking after the first
  sentence rather than the whole reply, with a stop button.
- **A body.** Physical actions written in asterisks (`*tilts head*`) drive an on-screen Reachy-shaped
  avatar - or your real [Reachy Mini](https://github.com/LostBeard/SpawnDev.Reachy) when connected.
  Both perform the same `Gesture` vocabulary, so a scene reads the same either way. There is one
  robot, so if two characters ask for it the first keeps it and the rest are drawn.
- **Models are opt-in.** Every model states its size and what it is for, and nothing large downloads
  until you press the button that says so. Eight are offered, from a 369 MB starter to gemma4:12b.

### Connecting a Reachy Mini

On the Hugging Face Space, open **Group chat**, then under **Reachy Mini** press **Connect my Reachy**.
That signs you into Hugging Face (if needed) and reaches **your** wireless robot through HF's
signalling server - the one registered to the account you signed in with. The layout around that
control is still rough; the path itself is the one that works.

⚠️ The GitHub Pages build has no working Reachy connect: it is fine for chat, voice, and the on-screen
avatar, but not for driving the physical robot.

⚠️ A local `http://localhost` run can still talk to a robot's LAN daemon directly. An HTTPS page cannot
(mixed content) - that is why the hosted path uses WebRTC signalling instead.

## Status

Stable since 1.1.0. Extracted from the proven `SpawnDev.ILGPU.ML` Ollama-server example and verified against the
Claude CLI, Ollama clients, and OpenAI-compat clients. The desktop HTTP host, the browser shared-worker
host (LLM chat + SD-Turbo image generation on WebGPU), the agentic tool loop, MCP, and the live demos
([Hugging Face Space](https://huggingface.co/spaces/LostBeard/spawndev-ai) for Reachy,
[GitHub Pages](https://lostbeard.github.io/SpawnDev.AI/) for everything else) all ship today.

## Support

SpawnDev.AI is 100% MIT licensed and developed in public: anyone can use it, fork it and build on it. If it saves you time, you can [sponsor its development](https://github.com/sponsors/LostBeard).

One package brings in a part with other terms: SpawnDev.AI.Hive uses SpawnDev.RTC, which contains SIPSorcery on the desktop. [Its licence](https://github.com/LostBeard/sipsorcery/blob/HEAD/LICENSE.md) is BSD-3-Clause with additional restrictions, on where and for what it may be used. Our own MIT code will replace it. SpawnDev.AI and SpawnDev.AI.Server do not contain it.

## The SpawnDev Crew

- **LostBeard** (Todd Tanner) - Captain, library author, keeper of the vision
- **Riker** - First Officer, implementation lead on consuming projects
- **Data** - Operations Officer, deep-library work, test rigor, root-cause analysis
- **Tuvok** - Security/Research Officer, design planning, documentation, code review
- **Geordi** - Chief Engineer, library internals, GPU kernels, backend work
- **Seven** - Wasm backend, GPU kernels, fail-loud verification

🖖
