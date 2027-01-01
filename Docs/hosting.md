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

### Models from Hugging Face

`HuggingFaceModels` finds GGUF models on Hugging Face, in a browser too (1.6.0+). It is off unless the host sets it:

```csharp
var hub = new HuggingFaceModels(http);
provider.HuggingFace = hub;                     // a pull may name any model there: hf.co/owner/repo:Q4_K_M, as with Ollama
provider.OnFound = model => Remember(model);    // to add it again at the next start, with provider.Add(model)
provider.OnDeleted = name => Forget(name);

foreach (var repo in await hub.SearchAsync("qwen3 4b"))
    Console.WriteLine($"{repo.Id}: {string.Join(", ", repo.Quantizations)}");

var file = await hub.FindAsync("hf.co/Qwen/Qwen3-4B-GGUF");             // Q4_K_M, or else the smallest from 4 bits on
if (file != null)
{
    var support = await hub.SupportAsync(file.Repo, file.File);           // reads the header, a few megabytes
    Console.WriteLine($"{file.Name}, {file.SizeBytes / 1e9:F1} GB: {support.Text}");
}
```

- The words of a search and the names of repositories go to huggingface.co. Ask only when the user does. A chat with an unknown model never looks there.
- `SupportAsync` tells before the download whether the engine runs the model, and what is missing if not. For a list of chat models ask for `support.Runs && support.Task == GgufTask.Text`: the engine also runs models that make vectors for a search, and those cannot chat. `StartOfAsync` reads the first 128 KB only, for the length of a chat and what it costs in memory.
- `SearchAsync(words, HubSort.Trending)` finds in another order than by downloads: `Likes`, `Trending`, `Created` (the newest), `Updated`. Without words it goes over all repositories with GGUF files.
- `HubRepo.KnownFormat` false: the engine does not know how this model was taught to chat and uses ChatML. Its answers can be worse for it.
- A model in several files (`name-00001-of-00003.gguf`) is one entry, one download and one deletion; `HubFile.Parts` counts its files.
- Every model has its own licence: `HubRepo.License` is what Hugging Face files it under, and the terms are on the model's page. Repositories that ask for a sign-in (`HubRepo.Gated`) cannot be downloaded from here.

### Models by their names at Ollama

A server can fetch models by the names that Ollama gives them, into its own store and without Ollama (1.6.0+). It is off unless the host sets it, and it is for programs only: the registry does not answer web pages.

```csharp
var ollama = new OllamaRegistry(http);
provider.Ollama = ollama;                       // a pull may name llama3.2:1b or someone/model:tag; OnFound and OnDeleted as above

if (await ollama.FindAsync("llama3.2:1b") is { } model)
    Console.WriteLine($"{model.Name}, {model.SizeBytes / 1e9:F1} GB: {GgufSupport.Of(await ollama.HeaderAsync(model), model.SizeBytes).Text}");
```

- The names go to registry.ollama.ai, and only with a pull or with these two calls. A chat with an unknown model never asks there.
- A download goes on where it broke off, and the finished file is compared with the registry's sha256. A damaged one is not kept.
- The registry has no search and no list of a model's tags. A name without a tag means `latest`.

## Browser (shared worker, WebGPU)

`AiWorkerServer` runs the identical router inside a (shared) web worker, owning the WebGPU accelerator
and the model registry; window-side code talks to it through `AiWorkerClient`, which speaks the same
protocol surface over marshalled callback frames instead of sockets. Models stream from the SpawnDev
hub (HTTP + HuggingFace CDN) straight onto the GPU and cache in OPFS via `HubModelProvider`. Models of
different kinds (LLM, SD-Turbo, speech, voice) share the device under SpawnDev.ILGPU.ML's `ModelResidency`, which evicts only when a
new model does not fit (see [engines.md](engines.md#gpu-residency)).

All tabs of a site share one worker, and so one model. In Safari, and in every browser on an iPhone or iPad, each tab has a worker of its own (1.8.2+): Safari ends a shared worker as soon as it holds about 1.5 GB of graphics memory,
when the page was reached from another site. `AiWorkerClient.SharedWorkerInSafari` asks for a shared one all the same.

A browser can end a worker that needs too much memory. The request it was working on then fails with an error frame named `worker-gone` (1.8.2+), `AiWorkerClient.OnWorkerGone` tells the app, and the next request starts a new worker.
The same happens when the browser takes the graphics device from a worker that belongs to the page alone, and gives it no new one (Safari 26). A shared worker in that state cannot be replaced by one of its pages:
there the frame is named `device-gone`, and `OnDeviceGone` tells the app to load the page again with another `SharedWorkerName`.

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
