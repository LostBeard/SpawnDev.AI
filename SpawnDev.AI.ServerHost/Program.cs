// SpawnDev.AI.ServerHost - the thin desktop host: Kestrel on :11434 (Ollama drop-in), every request
// routed to the transport-free AiApiRouter. The SAME router runs in a browser worker over a
// MessagePort transport - this file is only the HTTP skin + accelerator selection.
using System.Text.Json;

using ILGPU.Runtime;
using SpawnDev.AI;
using SpawnDev.AI.Server;

int port = int.TryParse(Environment.GetEnvironmentVariable("SPAWNDEV_AI_PORT"), out var p) && p > 0 ? p : 11434;

// Diagnostic: keeps the PTX of every CUDA kernel a command uses in this folder (one file each), to look at them or to compare two versions.
if (Environment.GetEnvironmentVariable("SPAWNDEV_AI_CUDA_KERNELS") is { Length: > 0 } kernelFolder)
{
    SpawnDev.ILGPU.CudaKernelStore.Directory = kernelFolder;
    SpawnDev.ILGPU.CudaKernelStore.Enabled = true;
}

// Diagnostic: `probe-intent` runs the model-free image-intent detector battery (false pos/neg). No GPU.
if (args.Length > 0 && args[0] == "probe-intent")
{
    Environment.ExitCode = ProbeHub.CheckIntent();
    return;
}

// Test: `json-test` - answers held to a JSON schema (JsonFormChecks.cs). No model, no GPU.
if (args.Length > 0 && args[0] == "json-test")
{
    Environment.ExitCode = JsonFormChecks.Run();
    return;
}

// Bench: `chat-bench [model] [cuda|opencl|cpu] [contextWords]` - decode speed on the session engine vs Auto (batch decoder) + greedy equality (ChatBench.cs).
if (args.Length > 0 && args[0] == "chat-bench")
{
    Environment.ExitCode = await ChatBench.RunAsync(args);
    return;
}

// Gate: `memory-consolidate [model] [cpu|cuda|opencl] [quality]` - ConsolidateAsync with a real chat model (ConsolidateChecks.cs).
if (args.Length > 0 && args[0] == "memory-consolidate")
{
    Environment.ExitCode = await ConsolidateChecks.RunAsync(args);
    return;
}

// Gate: `lora-test [cuda|opencl] [fixtureDir]` - LoRA adapters via ModelRegistry.SetAdapterAsync on both engines vs ML's outputs (LoraChecks.cs).
if (args.Length > 0 && args[0] == "lora-test")
{
    Environment.ExitCode = await LoraChecks.RunAsync(args);
    return;
}

// A/B: `lora-ab [cuda|opencl] [model] [outJson]` - the fixture's adapter on another base (default smollm2:360m-instruct-q8_0) on the
// batch decoder; writes every phase's greedy ids so two ML versions can be compared token for token (LoraChecks.RunAbAsync).
if (args.Length > 0 && args[0] == "lora-ab")
{
    Environment.ExitCode = await LoraChecks.RunAbAsync(args);
    return;
}

// Gate: `pass-test [model] [cuda|opencl|cpu]` - AiChatEngine.PassObserver: exact rendered prompt + raw output per pass (PassObserverChecks.cs).
if (args.Length > 0 && args[0] == "pass-test")
{
    Environment.ExitCode = await PassObserverChecks.RunAsync(args);
    return;
}

// Gate: `warm-test [modelA] [modelB] [cuda|opencl|cpu]` - AiChatEngine.EnsureReadyAsync warms what is resident now, not a remembered name (WarmChecks.cs).
// Gate: `speech-merged-test [cuda|opencl|cpu]` - AiSpeechEngine loads Whisper's MERGED decoder and transcribes exactly what the
// two-file pair does (SpeechMergedChecks.cs).
if (args.Length > 0 && args[0] == "voice-test")
{
    Environment.ExitCode = await VoiceChecks.RunAsync(args);
    return;
}
// Gate: `voice-pull-test [cuda|opencl|cpu]` - one pull brings Kokoro and all its voices, which then speak without a network, also when they are dropped meanwhile (VoicePullChecks.cs).
if (args.Length > 0 && args[0] == "voice-pull-test")
{
    Environment.ExitCode = await VoicePullChecks.RunAsync(args);
    return;
}

// Gate: `train-test [toy|smollm2|<name of a model>] [cuda|opencl|cpu] [folder]` - AiTrainingEngine teaches a model, and the model then says it in a chat (TrainingChecks.cs). `toy` needs 1 MB.
if (args.Length > 0 && args[0] == "train-test")
{
    Environment.ExitCode = await TrainingChecks.RunAsync(args);
    return;
}

// Gate: `mesh-test [none|cut|trellis2] [cuda|opencl|cpu] [folder] [picture.png]` - AiMeshEngine makes 3D objects from pictures (MeshChecks.cs). `none` needs no download.
if (args.Length > 0 && args[0] == "mesh-test")
{
    Environment.ExitCode = await MeshChecks.RunAsync(args);
    return;
}

// Gate: `video-test [none|ltx-video] [cuda|opencl|cpu] [folder]` - AiVideoEngine makes videos from words and pictures (VideoChecks.cs). `none` needs no download.
if (args.Length > 0 && args[0] == "video-test")
{
    Environment.ExitCode = await VideoChecks.RunAsync(args);
    return;
}

// Gate: `picture-test [toy|sd-turbo|flux2-klein|files] [cuda|opencl|cpu] [folder]` - AiImageEngine draws, tells how far it is, can be stopped and dropped (PictureChecks.cs). `toy` needs no download.
if (args.Length > 0 && args[0] == "picture-test")
{
    Environment.ExitCode = await PictureChecks.RunAsync(args);
    return;
}

// Gate: `own-voice-test [cuda|opencl|cpu]` - one pull brings all that a recorded voice needs, and it says other words without a network (OwnVoiceChecks.cs).
if (args.Length > 0 && args[0] == "own-voice-test")
{
    Environment.ExitCode = await OwnVoiceChecks.RunAsync(args);
    return;
}

// Gate: `speech-pull-test [cuda|opencl|cpu]` - one pull brings all files of whisper-tiny, and a delete removes them (SpeechPullChecks.cs).
if (args.Length > 0 && args[0] == "speech-pull-test")
{
    Environment.ExitCode = await SpeechPullChecks.RunAsync(args);
    return;
}
// Gate: `speech-long-test [cuda|opencl|cpu]` - more than 30 s of speech is heard to its end, and the language is passed on (SpeechLongChecks.cs).
if (args.Length > 0 && args[0] == "speech-long-test")
{
    Environment.ExitCode = await SpeechLongChecks.RunAsync(args);
    return;
}
if (args.Length > 0 && args[0] == "speech-merged-test")
{
    Environment.ExitCode = await SpeechMergedChecks.RunAsync(args);
    return;
}

if (args.Length > 0 && args[0] == "warm-test")
{
    Environment.ExitCode = args.ElementAtOrDefault(1) == "experts" ? await WarmChecks.RunExpertsAsync(args) : await WarmChecks.RunAsync(args);
    return;
}

// Gate: `ollama-client-test [cpu|cuda|opencl] [path of ollama.exe]` - ps, pull, delete, load and unload, installed models only, and Ollama's own program (OllamaClientChecks.cs).
if (args.Length > 0 && args[0] == "ollama-client-test")
{
    Environment.ExitCode = await OllamaClientChecks.RunAsync(args);
    return;
}

// Gate: `embedding-test [cpu|cuda|opencl]` - /api/embed and /v1/embeddings with all-MiniLM-L6-v2 (EmbeddingChecks.cs). Network, 91 MB.
if (args.Length > 0 && args[0] == "embedding-test")
{
    Environment.ExitCode = await EmbeddingChecks.RunAsync(args);
    return;
}

// Gate: `reply-test [cuda|opencl]` - tool calls as real models write them, each family in its own form (ReplyChecks.cs).
if (args.Length > 0 && args[0] == "reply-test")
{
    Environment.ExitCode = await ReplyChecks.RunAsync(args);
    return;
}

// Gate: `thinking-test [cpu|cuda|opencl] [models folder]` - reasoning on request, on every chat route, with Qwen3 0.6B (ThinkingChecks.cs).
if (args.Length > 0 && args[0] == "thinking-test")
{
    Environment.ExitCode = await ThinkingChecks.RunAsync(args);
    return;
}

// Gate: `format-test [cuda|opencl|cpu] folder [name part]` - answers in the form of a JSON schema, with every model of that folder and over HTTP (FormatChecks.cs).
if (args.Length > 0 && args[0] == "format-test")
{
    Environment.ExitCode = await FormatChecks.RunAsync(args);
    return;
}

// Gate: `ahead-test [cuda|opencl|cpu] folder` - a picture is read while the user still types, with a model and its mmproj file in that folder (AheadChecks.cs).
if (args.Length > 0 && args[0] == "ahead-test")
{
    Environment.ExitCode = await AheadChecks.RunAsync(args);
    return;
}

// Gate: `vision-test [cuda|opencl|cpu] [folder]` - pictures in a chat, on every route, with a model and its mmproj file in that folder (VisionChecks.cs).
if (args.Length > 0 && args[0] == "vision-test")
{
    Environment.ExitCode = await VisionChecks.RunAsync(args);
    return;
}

// Gate: `draft-test [cuda|opencl] folder [another model's draft file]` - a model with the small one beside it that drafts for it (DraftChecks.cs).
if (args.Length > 2 && args[0] == "draft-test")
{
    Environment.ExitCode = await DraftChecks.RunAsync(args);
    return;
}

// Gate: `beside-test [cuda|opencl] folder [name part]` - a chat, a voice and a transcription at the same time on one accelerator (BesideChecks.cs).
if (args.Length > 2 && args[0] == "beside-test")
{
    Environment.ExitCode = await BesideChecks.RunAsync(args);
    return;
}

// `tool-count [cuda|opencl] folder [name part]` - counts how the calls of tools go wrong with every model of a folder (ToolCallCount.cs). No gate.
if (args.Length > 2 && args[0] == "tool-count")
{
    Environment.ExitCode = await ToolCallCount.RunAsync(args);
    return;
}

// Gate: `split-model-test` - a model in several files is listed, pulled, continued and deleted as one (SplitModelChecks.cs). No network, no GPU. `split-model-test real [cuda|opencl|cpu] [folder]`: the same with a real one, 4.7 GB.
if (args.Length > 0 && args[0] == "split-model-test")
{
    Environment.ExitCode = args.ElementAtOrDefault(1) == "real" ? await SplitModelChecks.RealAsync(args.ElementAtOrDefault(2) ?? "cuda", args.ElementAtOrDefault(3)) : await SplitModelChecks.RunAsync();
    return;
}

// Gate: `hugging-face-test` - search, files, names and pulls of GGUF models on Hugging Face (HuggingFaceChecks.cs). Network, about 3 MB, no GPU.
if (args.Length > 0 && args[0] == "hugging-face-test")
{
    Environment.ExitCode = await HuggingFaceChecks.RunAsync();
    return;
}

// Gate: `kept-test [cuda|opencl|cpu] [model | folder] [tokens] [times]` - a long chat is taken up again from the disk (KeptChatChecks.cs). A real small model, about 1 GB of graphics memory.
if (args.Length > 0 && args[0] == "kept-test")
{
    Environment.ExitCode = await KeptChatChecks.RunAsync(args);
    return;
}

// Gate: `length-test [cuda|opencl|cpu] [model]` - the length of a model grows with the chat (LengthChecks.cs). A real small model, about 1 GB of graphics memory.
if (args.Length > 0 && args[0] == "length-test")
{
    Environment.ExitCode = await LengthChecks.RunAsync(args);
    return;
}

// Gate: `update-test` - whether models that are here have a newer version (UpdateChecks.cs). Network, about 4 MB, no GPU.
if (args.Length > 0 && args[0] == "update-test")
{
    Environment.ExitCode = await UpdateChecks.RunAsync();
    return;
}

// Gate: `ollama-registry-test` - models by their names at Ollama: names, headers, pulls that break off, damaged files (OllamaRegistryChecks.cs). Network, about 6 MB, no GPU.
if (args.Length > 0 && args[0] == "ollama-registry-test")
{
    Environment.ExitCode = await OllamaRegistryChecks.RunAsync();
    return;
}

// `local-models`: what other programs keep on this computer, as an app finds it (LocalModels.FindAll), and how many each of the places has.
if (args.Length > 0 && args[0] == "local-models")
{
    var all = LocalModels.FindAll();
    foreach (var m in all) Console.WriteLine($"{m.Owner,-14} {m.SizeBytes / 1e9,7:F2} GB  {m.Name}{(m.VisionFiles.Count > 0 ? "  (sees)" : "")}{(m.DraftFiles.Count > 0 ? "  (drafts)" : "")}");
    Console.WriteLine($"{all.Count} models: Ollama {LocalModels.FindOllama().Count}, LM Studio {LocalModels.FindLmStudio().Count}, Hugging Face {LocalModels.FindHuggingFace().Count}, Unsloth {LocalModels.FindUnsloth().Count}; what Unsloth shares with the others is listed once");
    return;
}

// Gate: `local-models-test [cpu|cuda|opencl] [path of ollama.exe]` - models that Ollama, LM Studio and Hugging Face keep on this computer (LocalModelChecks.cs).
if (args.Length > 0 && args[0] == "local-models-test")
{
    Environment.ExitCode = await LocalModelChecks.RunAsync(args);
    return;
}

// Gate: `model-size-test [cuda|opencl] <model> ...` - what the models of other programs on this computer are expected to need, and what they hold (LocalModelChecks.cs).
if (args.Length > 0 && args[0] == "model-size-test")
{
    Environment.ExitCode = await LocalModelChecks.RunSizesAsync(args);
    return;
}

// Gate: `hive-test [modelA] [modelB] [cuda|opencl|cpu] [adapterDir]` - ModelRegistry's Managed mode and the hive directives (Load / Pin / Unload / Drain, 409 / 503),
// the planner telemetry and the request adapter field (HiveChecks.cs).
if (args.Length > 0 && args[0] == "hive-test")
{
    Environment.ExitCode = await HiveChecks.RunAsync(args);
    return;
}

// Gate: `hive-unit [model]` - the model-free half of hive-test: ModelRegistry.CanFitAsync and GET /ai/hive/canfit + /ai/hive/state on an empty budget
// (the provider's estimate from the GGUF header; nothing loads). CPU accelerator, no GPU.
if (args.Length > 0 && args[0] == "hive-unit")
{
    Environment.ExitCode = await HiveChecks.RunUnitAsync(args);
    return;
}

// Gate: `hive-transport-test [model] [cuda|opencl|cpu]` - the hive peer transport (HiveAiServerTransport / HiveAiServerHost / HiveAiClient) over an
// in-memory two-channel pipe with out-of-order delivery: same bytes as the worker transport, reordering, Cancel, close, Retry-After, backpressure (HiveTransportChecks.cs).
if (args.Length > 0 && args[0] == "hive-transport-test")
{
    Environment.ExitCode = await HiveTransportChecks.RunAsync(args);
    return;
}

// Gate: `hive-transport-unit` - the model-free half of hive-transport-test (frame format, reorder buffer, error mapping, /v1/models, 503). CPU, nothing loads.
if (args.Length > 0 && args[0] == "hive-transport-unit")
{
    Environment.ExitCode = await HiveTransportChecks.RunUnitAsync(args);
    return;
}

// Gate: `resume-test [model] [cuda|opencl|cpu]` - resume_final_message (AiChatRequest.ResumeFinalMessage), the continuation a hive router's failover resends:
// prefix + continuation = the uninterrupted greedy text on every chat protocol, the cap counted across the splice, red-checked (ResumeChecks.cs).
if (args.Length > 0 && args[0] == "resume-test")
{
    Environment.ExitCode = await ResumeChecks.RunAsync(args);
    return;
}

// Gate: `resume-unit [model]` - the model-free half of resume-test (the field's 400s on every chat route). CPU, nothing loads.
if (args.Length > 0 && args[0] == "resume-unit")
{
    Environment.ExitCode = await ResumeChecks.RunUnitAsync(args);
    return;
}

// Probe: `speaker-mem [cpu|cuda|opencl]` - AiSpeakerEngine's working pool, what a release frees, and what re-allocating costs (SpeakerMemProbe.cs).
if (args.Length > 0 && args[0] == "speaker-mem")
{
    Environment.ExitCode = await SpeakerMemProbe.RunAsync(args);
    return;
}

// Bench: `embed-bench [cpu|cuda|opencl]` - AiMemoryEngine embedding time at MaxTokens 16/32/64/128 and agreement with 128 (EmbedBench.cs).
if (args.Length > 0 && args[0] == "embed-bench")
{
    Environment.ExitCode = await EmbedBench.RunAsync(args);
    return;
}

// Gate: `memory-test [cpu|cuda|opencl] [entries]` - AiMemoryEngine vs the reference search, real MiniLM (MemoryChecks.cs). Default CPU (Velocity).
if (args.Length > 0 && args[0] == "memory-test")
{
    Environment.ExitCode = await MemoryChecks.RunAsync(args);
    return;
}

// Gate: `face-test [fixtureDir]` - AiFaceEngine's managed / device-view / RGBA / LookAsync paths agree, recognition works (FaceChecks.cs). CPU (Velocity), no GPU.
if (args.Length > 0 && args[0] == "face-test")
{
    Environment.ExitCode = await FaceChecks.RunAsync(args);
    return;
}

// Gate: `install-live [model] [root]` - a full install of a hosted model from models.spawndev.com only (InstallerChecks.RunLiveAsync). Network + disk, no GPU.
if (args.Length > 0 && args[0] == "install-live")
{
    Environment.ExitCode = await InstallerChecks.RunLiveAsync(args);
    return;
}

// Gate: `install-test [modelsRoot]` - OllamaModelInstaller against the real registry (InstallerChecks.cs). No GPU.
if (args.Length > 0 && args[0] == "install-test")
{
    Environment.ExitCode = await InstallerChecks.RunAsync(args);
    return;
}

// Diagnostic: `probe-github-tool` exercises the GitHub tool directly (list/read/file/errors). No GPU.
if (args.Length > 0 && args[0] == "probe-github-tool")
{
    Environment.ExitCode = await ProbeHub.CheckGitHubToolAsync();
    return;
}

// Accelerator: CUDA > OpenCL > CPU (desktop host; the browser host uses WebGPU).
// Kernels compiled in an earlier start are read from disk (SpawnDev.ILGPU's docs: precompiled-shaders.md, "Desktop CUDA").
SpawnDev.ILGPU.CudaKernelStore.Enabled = true;
SpawnDev.ILGPU.OpenCLKernelStore.Enabled = true;
var context = SpawnDev.ILGPU.ML.MLContext.Create().ToContext();
Accelerator accelerator =
    context.Devices.FirstOrDefault(d => d.AcceleratorType == AcceleratorType.Cuda)?.CreateAccelerator(context)
    ?? context.Devices.FirstOrDefault(d => d.AcceleratorType == AcceleratorType.OpenCL)?.CreateAccelerator(context)
    // Velocity (SIMD) is the CPU compute backend; the plain CPU device is a debugging backend only.
    ?? SpawnDev.ILGPU.ML.MLContext.CreateCpuAccelerator(context);
Console.WriteLine($"[SpawnDev.AI] accelerator: {accelerator.Name} ({accelerator.AcceleratorType})");
new PhotoDecoder(accelerator).Install();

// ── Diagnostic: `probe-hub [modelName]` loads the EXACT HuggingFace GGUF the BROWSER worker uses (via
// HubModelProvider) and runs the image tool-calling probe, isolating tool-CALLING (does the model emit a
// <tool_call>?) from image generation with a stub tool. Answers whether the browser's HF GGUF refuses
// tool calls where the Ollama-cached GGUF (normal host path) succeeds. Kept as a repeatable diagnostic.
if (args.Length > 0 && args[0] == "probe-hub")
{
    await ProbeHub.RunAsync(accelerator, args.Length > 1 ? args[1] : "qwen2.5:0.5b-instruct-q8_0");
    return;
}

// Diagnostic: `probe-github [model]` measures whether the model CALLS github_lookup for library questions.
if (args.Length > 0 && args[0] == "probe-github")
{
    await ProbeHub.RunGitHubAsync(accelerator, args.Length > 1 ? args[1] : "qwen2.5:0.5b-instruct-q8_0");
    return;
}

// ── Diagnostic: `probe-demo [model] [prompt]` reproduces the DEMO's exact chat path on the desktop GPU:
// same hub GGUF, same tools registered, same system prompt, same top_p sampling, same streaming call.
// This is the gate for "does the demo answer coherently" - greedy/no-tools probes have passed while the
// demo emitted garbage (LFM2, 2026-07-15), so verify here before declaring a chat fix done.
if (args.Length > 0 && args[0] == "probe-demo")
{
    await ProbeHub.RunDemoAsync(accelerator,
        args.Length > 1 ? args[1] : "lfm2:1.2b-q4_k_m",
        args.Length > 2 ? args[2] : "Explain how you run entirely inside my browser.");
    return;
}

// Diagnostic: `probe-gen <ollama-model>` loads a cached model through our pipeline + generates (arch check).
if (args.Length > 0 && args[0] == "probe-gen")
{
    await ProbeHub.RunGenAsync(accelerator, args.Length > 1 ? args[1] : "qwen3:14b-q4_K_M");
    return;
}

// Diagnostic: `probe-native <ollama-model>` measures NATIVE tool routing (forcing+grounding OFF) from the
// Ollama cache - sweep any cached model (qwen2.5, qwen3, ...) to see which tier can drop the compensations.
if (args.Length > 0 && args[0] == "probe-native")
{
    await ProbeHub.RunNativeAsync(accelerator, args.Length > 1 ? args[1] : "qwen2.5:1.5b-instruct-q4_K_M");
    return;
}

var store = new OllamaModelStore();
Console.WriteLine($"[SpawnDev.AI] Ollama cache: {OllamaModelStore.DefaultRoot()} (exists: {store.CacheExists}, models: {store.List().Count})");
// SPAWNDEV_AI_INT8_DECODE=1: the opt-in faster decode and prefill at a small accuracy cost (int8 activations in the Q4_K / Q6_K
// decode GEMVs and prefill GEMMs, CUDA only; see OllamaCacheModelProvider.FastInt8Decode). Off unless asked for.
bool fastInt8 = Environment.GetEnvironmentVariable("SPAWNDEV_AI_INT8_DECODE") == "1";
if (fastInt8) Console.WriteLine("[SpawnDev.AI] fast int8 decode: ON (SPAWNDEV_AI_INT8_DECODE=1; CUDA Q4_K/Q6_K models, small accuracy cost)");
await using var registry = new ModelRegistry(new OllamaCacheModelProvider(store) { FastInt8Decode = fastInt8 ? true : null }, accelerator);
var engine = new AiChatEngine(registry)
{
    PerfLog = line => Console.WriteLine($"[perf] {line}"),
};

// Model delivery on DESKTOP: HttpClientModelSource + FileModelStore - plain HTTP through the hub, cached
// on local disk, resumable. No WebTorrent, and no OPFS (that is HubModelSource, which is browser-only);
// both satisfy IModelSource, which is why the engines take the interface.
using var imageHttp = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
var modelStore = SpawnDev.ILGPU.ML.Hub.FileModelStore.Default();
var modelSource = new SpawnDev.ILGPU.ML.Hub.HttpClientModelSource(imageHttp, modelStore);
Console.WriteLine($"[models] cache: {modelStore.RootDirectory}");

// Image generation: hub-streamed, its own residency slot beside the LLM. The generate_image tool lets any
// chatting model produce images; /v1/images/generations serves DALL-E-compatible clients directly.
using var images = new AiImageEngine(modelSource, imageHttp, accelerator)
{
    OnLoadProgress = (stage, pct) => { if (pct % 25 == 0) Console.WriteLine($"[image-load] {stage} {pct}%"); },
};
var tools = new AiToolRegistry();
tools.Register(new GenerateImageTool(images, tools));
tools.Register(new GitHubTool(imageHttp));   // SpawnDev library/crew Q&A via GitHub (allowlisted hosts)
engine.Tools = tools;

// Speech in and voice out, so the whole hands-free loop is reachable over plain HTTP - no browser, no
// Playwright. The browser worker wires the same two engines; having them here means /api/transcribe and
// /api/speak can be exercised with curl, which is how they get verified before anyone clicks anything.
using var speech = new AiSpeechEngine(modelSource, imageHttp, accelerator)
{
    OnLoadProgress = (stage, pct) => { if (pct % 25 == 0) Console.WriteLine($"[speech-load] {stage} {pct}%"); },
};
using var voice = new AiVoiceEngine(modelSource, imageHttp, accelerator)
{
    OnLoadProgress = (stage, pct) => Console.WriteLine($"[voice-load] {stage} {pct}%"),
};
// Residency is a BUDGET, not a ring (SpawnDev.ILGPU.ML ModelResidency; two measurements shaped it: 130 s of needless
// re-uploads with an eviction ring, a 96%-VRAM freeze with no eviction at all).
//
// On CUDA the manager reads the driver's REAL free memory at every decision, which also sees the desktop and other
// processes; a third of what was free at start is kept in reserve beyond each model (the old budget was two thirds of
// free). Elsewhere there is no free-memory number, so the host sets a 4 GiB budget, as before.
var residency = new SpawnDev.ILGPU.ML.ModelResidency(accelerator) { Log = Console.WriteLine };
if (accelerator.TryGetFreeMemory(out long freeVram))
{
    residency.ReserveBytes = freeVram / 3;
    Console.WriteLine($"[SpawnDev.AI] GPU residency: driver free memory, {residency.ReserveBytes / 1048576} MB kept in reserve "
                    + $"(free {freeVram / 1048576} MB)");
}
else
{
    residency.BudgetBytes = 4L * 1024 * 1024 * 1024;
    Console.WriteLine($"[SpawnDev.AI] GPU residency budget: {residency.BudgetBytes / 1048576} MB (no free-memory number on this backend)");
}
residency.Register("image", () => images.IsLoaded, () => images.NeededBytes,
    async () => { await images.EvictAsync(); return true; });
residency.Register("speech", () => speech.IsLoaded, () => speech.NeededBytes,
    async () => { await speech.EvictAsync(); return true; });
// ⚠️ 800 MB, not 450: the voice kind can hold BOTH models at once - Kokoro (~326 MB, the default,
// loaded for any ordinary reply) and ZipVoice (~450 MB, loaded only if a cloned voice is picked).
// They coexist deliberately, so a user switching voices does not pay a model load per switch.
residency.Register("voice", () => voice.IsLoaded, () => 800L * 1024 * 1024,
    async () => { await voice.EvictAsync(); return true; });
images.EvictOtherKind = () => residency.EnsureRoomForAsync("image", images.MoreBytes);
speech.EvictOtherKind = () => residency.EnsureRoomForAsync("speech");
voice.EvictOtherKind = () => residency.EnsureRoomForAsync("voice");

// The same progress channel the browser serves, so GET /ai/progress answers here too and a desktop
// client watching a cold multi-GB pull sees the same bytes-and-stage the demo page does.
var progress = new AiProgressTracker(modelSource);
images.OnLoadProgress = Chain(images.OnLoadProgress, (stage, pct) => progress.ReportStage(images.LoadingModel, stage, pct));
speech.OnLoadProgress = Chain(speech.OnLoadProgress, (stage, pct) => progress.ReportStage("speech recognition", stage, pct));
voice.OnLoadProgress = Chain(voice.OnLoadProgress, (stage, pct) => progress.ReportStage("the voice", stage, pct));

var router = new AiApiRouter(engine)
{
    Images = images, Tools = tools, Speech = speech, Voice = voice, Progress = progress,
};

// Keep the console lines these engines were already configured with: the log is how a headless host is
// debugged, and replacing it with the tracker would trade one blind spot for another.
static Action<string, int> Chain(Action<string, int>? first, Action<string, int> second)
    => (stage, pct) => { first?.Invoke(stage, pct); second(stage, pct); };

var builder = WebApplication.CreateBuilder(args);
builder.Logging.SetMinimumLevel(LogLevel.Warning);
builder.WebHost.ConfigureKestrel(k => k.ListenAnyIP(port));
var app = builder.Build();

app.Run(async ctx =>
{
    JsonElement? body = null;
    if (ctx.Request.HasFormContentType)
    {
        // OpenAI's clients send the pictures to change as files in a form.
        try { body = await ImageForm.ToJsonAsync(ctx.Request); }
        catch (Exception ex) when (ex is InvalidDataException or BadHttpRequestException) { /* no form after all - routes treat it as empty */ }
    }
    else if (ctx.Request.ContentLength is > 0 || ctx.Request.Headers.TransferEncoding.Count > 0)
    {
        try
        {
            using var doc = await JsonDocument.ParseAsync(ctx.Request.Body, default, ctx.RequestAborted);
            body = doc.RootElement.Clone();
        }
        catch (JsonException) { /* non-JSON body - routes treat it as empty */ }
    }
    var transport = new HttpAiServerTransport(ctx);
    bool handled;
    try
    {
        // the query string goes with the path (GET /ai/hive/canfit?model=...): the router splits it off
        handled = await router.TryHandleAsync(ctx.Request.Method, (ctx.Request.Path.Value ?? "/") + ctx.Request.QueryString.Value, body, transport);
    }
    catch (FileNotFoundException ex) { await transport.WriteJsonAsync(404, new { error = ex.Message }); return; }
    catch (OperationCanceledException) { return; }   // client went away - generation aborted, GPU freed
    if (!handled)
        await transport.WriteJsonAsync(404, new { error = $"unknown route {ctx.Request.Method} {ctx.Request.Path}" });
});

Console.WriteLine($"[SpawnDev.AI] Ollama-compatible server listening on http://localhost:{port}");
await app.RunAsync();

/// <summary>The HTTP skin of <see cref="IAiServerTransport"/>: JSON responses, SSE, and NDJSON over
/// an ASP.NET <see cref="HttpContext"/> - flushed per write (streaming clients time out on silence).</summary>
sealed class HttpAiServerTransport : IAiServerTransport
{
    private static readonly JsonSerializerOptions J = new(JsonSerializerDefaults.Web);
    private readonly HttpContext _ctx;
    public HttpAiServerTransport(HttpContext ctx) => _ctx = ctx;

    public CancellationToken Aborted => _ctx.RequestAborted;

    public async Task WriteJsonAsync(int statusCode, object payload)
    {
        _ctx.Response.StatusCode = statusCode;
        _ctx.Response.ContentType = "application/json";
        await _ctx.Response.WriteAsync(JsonSerializer.Serialize(payload, J), Aborted);
    }

    public Task WriteJsonAsync(int statusCode, object payload, IReadOnlyDictionary<string, string> headers)
    {
        foreach (var (name, value) in headers) _ctx.Response.Headers[name] = value;
        return WriteJsonAsync(statusCode, payload);
    }

    public async Task WriteTextAsync(int statusCode, string text)
    {
        _ctx.Response.StatusCode = statusCode;
        _ctx.Response.ContentType = "text/plain";
        await _ctx.Response.WriteAsync(text, Aborted);
    }

    public async Task StartEventStreamAsync(AiEventStreamKind kind)
    {
        _ctx.Response.ContentType = kind == AiEventStreamKind.Sse ? "text/event-stream" : "application/x-ndjson";
        if (kind == AiEventStreamKind.Sse) _ctx.Response.Headers.CacheControl = "no-cache";
        _kind = kind;
        await _ctx.Response.Body.FlushAsync(Aborted);
    }
    private AiEventStreamKind _kind;

    public async Task WriteEventAsync(string? eventName, object payload)
    {
        string json = JsonSerializer.Serialize(payload, J);
        string frame = _kind == AiEventStreamKind.Sse
            ? (eventName != null ? $"event: {eventName}\ndata: {json}\n\n" : $"data: {json}\n\n")
            : json + "\n";
        await _ctx.Response.WriteAsync(frame, Aborted);
        await _ctx.Response.Body.FlushAsync(Aborted);
    }

    public async Task WriteRawAsync(string text)
    {
        await _ctx.Response.WriteAsync(text, Aborted);
        await _ctx.Response.Body.FlushAsync(Aborted);
    }
}
