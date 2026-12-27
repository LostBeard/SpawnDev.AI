# Hosting

The protocol logic (`AiApiRouter` + `AiChatEngine`) is transport-free. A host only implements
`IAiServerTransport` (how to write a response) and provides an accelerator + a model provider.

## Desktop (HTTP, Ollama drop-in)

`SpawnDev.AI.ServerHost` is a thin Kestrel host listening on `:11434` (override with
`SPAWNDEV_AI_PORT`). It picks the best accelerator (CUDA > OpenCL > CPU) and reads models straight from
Ollama's on-disk cache (content-addressed blobs, zero-copy) via `OllamaCacheModelProvider`.

```csharp
var store = new OllamaModelStore();                     // ~/.ollama/models (or OLLAMA_MODELS)
var registry = new ModelRegistry(new OllamaCacheModelProvider(store), accelerator);
var engine = new AiChatEngine(registry);
using var images = new AiImageEngine(source, http, accelerator);
var tools = new AiToolRegistry();
tools.Register(new GenerateImageTool(images, tools));
tools.Register(new GitHubTool(http));
engine.Tools = tools;
var router = new AiApiRouter(engine) { Images = images, Tools = tools };
// map each HTTP request -> router.TryHandleAsync(method, path, body, new HttpAiServerTransport(ctx))
```

Point any Ollama / OpenAI / Anthropic client at `http://localhost:11434`.

To fetch a model on first run without Ollama installed, `OllamaModelInstaller` writes it into the same
cache (see [engines.md](engines.md#installing-models-ollamamodelinstaller)).

### Models clients may use and change

Both are off by default (1.5.6+):

```csharp
var router = new AiApiRouter(engine)
{
    InstalledModelsOnly = true,   // as Ollama: only chat models on this device are listed and served, the others are a 404
    AllowModelChanges = true,     // clients may download and delete models (/api/pull, /api/delete)
};
```

- Without `InstalledModelsOnly`, a request for a model that is configured but not here downloads it, whatever its size.
- `AllowModelChanges` lets whoever reaches the server fill or clear its disk. A web page can reach a server on localhost too, so answer only requests whose
  `Origin` header is missing or one you know. `HubModelProvider.RefusePull` can refuse a single download, for example when the disk is nearly full.
- `AllowHiveDirectives` (1.6.0+, off by default) answers `/ai/hive/*`: whoever reaches these routes decides which models and adapters are loaded, and sees all of them. Turn it on only where the
  caller is your own program. Up to 1.5.6 they were always answered.
- `Offers` hides chat models from the callers of one router, for example one with an adapter that learned from private chats: `Offers = name => name != "my-own"`.
- Models come and go through `HubModelProvider`. `OllamaCacheModelProvider` only reads Ollama's own store and refuses both routes.

## Browser (shared worker, WebGPU)

`AiWorkerServer` runs the identical router inside a (shared) web worker, owning the WebGPU accelerator
and the model registry; window-side code talks to it through `AiWorkerClient`, which speaks the same
protocol surface over marshalled callback frames instead of sockets. Models stream from the SpawnDev
hub (HTTP + HuggingFace CDN) straight onto the GPU and cache in OPFS via `HubModelProvider`. Models of
different kinds (LLM, SD-Turbo, speech, voice) share the device under SpawnDev.ILGPU.ML's `ModelResidency`, which evicts only when a
new model does not fit (see [engines.md](engines.md#gpu-residency)).

Register in DI in **all** scopes (the same `Program.cs` runs in window and worker; only the worker
instance touches the GPU):

```csharp
builder.Services.AddSpawnDevAI(options =>
{
    options.Models.Add(new HubModelOption("qwen2.5:0.5b-instruct-q8_0",
        "Qwen/Qwen2.5-0.5B-Instruct-GGUF", "qwen2.5-0.5b-instruct-q8_0.gguf"));
});
```

An app that asks its users before it downloads should set `options.ServerTools = false` (1.5.6+). By default the server brings two tools of its own,
`generate_image` and `github_lookup`: "draw me a cat" then loads the image model, whatever chat model was chosen.

## The demo

`SpawnDev.AI.Demo` is a Blazor WebAssembly app (GitHub Pages) that starts the shared-worker server on
one click: LLM chat + image generation, 100% on the visitor's GPU. It exposes a model picker, an
agent-settings panel (editable system prompt, temperature, max-tokens), and lets the chat model both
paint images and answer questions about the SpawnDev libraries (see [reliability.md](reliability.md)).

**The demo publishes untrimmed and without AOT** (`PublishTrimmed=false`, `RunAOTCompilation=false`).
SpawnDev.ILGPU itself now supports trimming, and Blazor AOT with the IL kept (see its README), but this
app's full stack (SpawnDev.ILGPU.ML, the speech and voice engines, Reachy) has not been verified trimmed or
AOT-compiled, so keep those settings until it has.
