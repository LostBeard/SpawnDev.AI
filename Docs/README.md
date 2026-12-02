# SpawnDev.AI Documentation

Detailed reference for SpawnDev.AI. The top-level [README](../README.md) is the concise overview; the
factual details live here.

| Doc | Covers |
|---|---|
| [protocols.md](protocols.md) | Every HTTP/worker endpoint and which client each is compatible with (OpenAI, Ollama, Anthropic, MCP, image generation). |
| [engines.md](engines.md) | The engines on the shared GPU: chat (decoders, timings, `PassObserver`, LoRA adapters), memory, faces, speech, VAD, end-of-turn, speaker ID, voice, images, model install, and GPU residency. |
| [hosting.md](hosting.md) | Running the server on the desktop (Kestrel, `:11434`) and in the browser (shared worker on WebGPU). The Blazor demo. |
| [tools.md](tools.md) | The server-side tool system: `IAiTool`, `AiToolRegistry`, the built-in `generate_image` and `github_lookup` tools, the artifact store, and the MCP surface. |
| [hive.md](hive.md) | Serving as a SpawnDev.Hive peer: managed residency, the `/ai/hive/*` routes, the desktop and browser (leading-tab) peers, failover, and every hive gate. |
| [reliability.md](reliability.md) | How small in-browser models are made reliable: pre-emptive image-tool forcing and GitHub grounding (RAG) over a daily-built repository digest. |

All four are transport-neutral: the same `AiApiRouter` / `AiChatEngine` code runs over HTTP on the
desktop and over a MessagePort in a browser worker.
