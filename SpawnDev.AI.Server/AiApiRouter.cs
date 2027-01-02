using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SpawnDev.AI.Server;

/// <summary>
/// The Ollama-compatible API surface, transport-free: OpenAI-compat (/v1/chat/completions SSE,
/// /v1/models), Ollama native (/api/chat NDJSON, /api/generate, /api/tags, /api/show, /api/version),
/// and Anthropic Messages (/v1/messages SSE + count_tokens - Claude CLI). Extracted from the proven
/// Examples/06.OllamaServer.Console endpoints; every route drives one <see cref="AiChatEngine"/> and
/// writes through <see cref="IAiServerTransport"/> - the desktop HTTP host and the browser worker
/// host run THIS same code.
/// </summary>
public sealed partial class AiApiRouter
{
    private static readonly JsonSerializerOptions J = new(JsonSerializerDefaults.Web);
    private readonly AiChatEngine _engine;

    public AiApiRouter(AiChatEngine engine) => _engine = engine;

    /// <summary>Optional image engine - enables /v1/images/generations (OpenAI-compatible).</summary>
    public AiImageEngine? Images { get; set; }

    /// <summary>
    /// Optional hub model provider - enables <c>GET /ai/models</c>, the catalogue a picker needs.
    /// </summary>
    /// <remarks>
    /// Separate from <c>/api/tags</c>, which answers "what can I ask for" in Ollama's shape. This answers
    /// the question a UI has to settle BEFORE downloading gigabytes: how big is it, what is it for, and is
    /// it already here. Without the last one the user is asked to consent to a download that may cost
    /// nothing, or told nothing about one that costs 7 GB.
    /// </remarks>
    public HubModelProvider? HubModels { get; set; }

    /// <summary>Lets a client add models to <see cref="HubModels"/> (POST /ai/models). For a page and its own worker, which has no list of its own; off by default.</summary>
    public bool AllowAddingModels { get; set; }

    /// <summary>Optional tool registry - enables /ai/artifacts/{id} (base64 fetch of tool outputs).</summary>
    public AiToolRegistry? Tools { get; set; }

    /// <summary>
    /// Optional progress tracker - enables <c>GET /ai/progress</c>, what the server is busy with.
    /// </summary>
    /// <remarks>
    /// ⚠️ Deliberately its own route rather than frames on the request that is waiting. The page showing
    /// progress is very often not the page doing the work (a shared worker serves every tab, and the tab
    /// that started a download can be closed), so progress has to be a question anyone can ask at any
    /// time - not a side channel of one in-flight call.
    /// </remarks>
    public AiProgressTracker? Progress { get; set; }

    /// <summary>Optional voice engine - enables /api/speak (text to speech).</summary>
    /// <remarks>
    /// Separate from <see cref="Speech"/> on purpose: an app can want to LISTEN without talking back (a
    /// dictation box) or to talk without listening (a read-aloud button), and each engine holds a different
    /// model resident on a shared GPU. Coupling them would force both loads on anyone who wanted either.
    /// </remarks>
    public AiVoiceEngine? Voice { get; set; }

    /// <summary>Optional speech engine - enables /api/transcribe (speech to text).</summary>
    public AiSpeechEngine? Speech { get; set; }

    /// <summary>Optional endpointer - enables /api/vad (where an utterance starts and stops).</summary>
    /// <remarks>
    /// Separate from <see cref="Speech"/> for the same reason <see cref="Voice"/> is: a caller that already
    /// knows the bounds of its audio (a file, a push-to-talk button) needs the recogniser and not this,
    /// while a hands-free loop needs this BEFORE it has anything to recognise.
    /// </remarks>
    public AiVadEngine? Vad { get; set; }

    /// <summary>
    /// Let clients download and delete models (POST /api/pull, DELETE /api/delete). Off by default, because it lets whoever reaches this server fill or clear its
    /// disk: both answer 403 until the host turns it on. A web page can reach a server on localhost too, so a host that turns this on should answer only requests
    /// whose Origin header is missing or one it knows.
    /// </summary>
    public bool AllowModelChanges { get; set; }

    /// <summary>
    /// Read the field <c>keep_as</c> of a chat request, at the top of its body on every chat route: the name under which <see cref="AiChatEngine.KeptChats"/> may write this chat to the disk (<see cref="AiChatRequest.KeepAs"/>). Off by default, and the field
    /// is then ignored: only for a handler that nobody but the host's own window reaches. Whoever can set it can fill the store and replace a chat of that name.
    /// </summary>
    public bool TakesKeepAs { get; set; }
    private string? KeepAsOf(JsonElement req) => TakesKeepAs && req.ValueKind == JsonValueKind.Object && req.TryGetProperty("keep_as", out var name) && name.ValueKind == JsonValueKind.String && name.GetString() is { Length: > 0 and <= 200 } given ? given : null;

    /// <summary>
    /// Serve only chat models that are on this device already, as Ollama does: the lists leave the others out, and a request for one is a 404 (which makes
    /// "ollama run" pull it first). Off by default: a request for a configured model that is not here downloads it, whatever its size.
    /// Needs a provider that implements <see cref="IAiModelProvider.InstalledAsync"/>, as the built-in ones do. The image, speech and voice engines and the hive's
    /// load directive are not affected: they download what they need.
    /// </summary>
    public bool InstalledModelsOnly { get; set; }

    /// <summary>
    /// Says of each chat model, by its name, whether this router answers for it. One that it does not is on no list, and a request for it is a 404, as if it did not exist. Null: for all.
    /// For a host with several routers, whose callers may not all have the same: an adapter that learned from private chats could repeat some of them to anyone who asks.
    /// </summary>
    public Func<string, bool>? Offers { get; set; }

    /// <summary>
    /// Answer the hive's own routes (<c>/ai/hive/*</c>): what is loaded here, and the directives that load, pin and unload models, change the budget and the mode. Off by default: whoever reaches
    /// them decides what this server runs, with any adapter that it can read, and sees every model, whatever <see cref="Offers"/> says. For a caller that is the host itself, such as the page of a
    /// worker (<see cref="AiWorkerServer"/> turns it on). A hive member in this process needs no routes.
    /// </summary>
    public bool AllowHiveDirectives { get; set; }

    /// <summary>
    /// Let clients say how a model is loaded (<c>POST /ai/models/settings</c>) and read what it runs with (GET). Null, the default: no such route. The host hands the table to its registry
    /// (<see cref="ModelRegistry.SettingsFor"/>); whoever reaches this decides how much memory a model takes.
    /// </summary>
    public ModelSettingsTable? Settings { get; set; }

    /// <summary>What the models may hold on the device together, in bytes, and whether that was measured or is still the value the host began with. Shown with a model's settings. Null, the default: not shown.</summary>
    public Func<(long? Bytes, bool Measured)>? Budget { get; set; }

    /// <summary>Server version string reported by /api/version.</summary>
    public string Version { get; set; } = "0.1.0-spawndev";

    /// <summary>
    /// How long a chat stream may be silent, while a long prompt is read or a tool call is written, before the client gets a sign of life: a <c>ping</c> event on
    /// <c>/v1/messages</c>, as Anthropic sends it, and a comment line on <c>/v1/chat/completions</c>, which every reader of event streams skips. Ollama's format has
    /// nothing like it. Zero: never.
    /// </summary>
    public TimeSpan StreamPulse { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// When a stream begins at the latest, on the routes that <see cref="StreamPulse"/> is for. It begins when the model is loaded and the prompt fits, so that a refusal is a real 400 or 409. While a model loads for long, or another
    /// request runs, a client would see nothing at all until then, and give up: after this time it gets the headers and the signs of life, and a refusal comes as an error event. Zero: it waits for the model.
    /// </summary>
    public TimeSpan StreamStartsWithin { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Route one request. Returns false when the (method, path) is not part of this API (the host
    /// decides what a miss means - 404 on HTTP, an error frame on a worker port).
    /// </summary>
    public async Task<bool> TryHandleAsync(string method, string path, JsonElement? body, IAiServerTransport t)
    {
        method = method.ToUpperInvariant();
        // A query string (GET /ai/hive/canfit?model=...): the HTTP host passes it after the path, a frame transport as the peer sent it.
        string query = "";
        int q = path.IndexOf('?');
        if (q >= 0) { query = path[(q + 1)..]; path = path[..q]; }
        path = path.TrimEnd('/');
        if (path.Length == 0) path = "/";
        if (!AllowHiveDirectives && path.StartsWith("/ai/hive/", StringComparison.Ordinal)) return false;

        switch (method, path)
        {
            case ("GET", "/"): await t.WriteTextAsync(200, "Ollama is running (SpawnDev.AI)"); return true;
            case ("HEAD", "/"): await t.WriteTextAsync(200, ""); return true;
            case ("GET", "/api/version"): await t.WriteJsonAsync(200, new { version = Version }); return true;
            case ("GET", "/api/tags"): await ApiTags(t); return true;
            case ("GET", "/v1/models"): await V1Models(t); return true;
            case ("GET", "/api/ps"): await ApiPs(t); return true;
            case ("POST", "/api/show"): await ApiShow(Body(body), t); return true;
            case ("POST", "/api/pull"): await ApiPull(Body(body), t); return true;
            case ("DELETE", "/api/delete"): await ApiDelete(Body(body), t); return true;
            case ("POST", "/v1/chat/completions"): await ChatRoute(Body(body), t, Protocol.OpenAi, tt => RefusalsAsBadRequest(tt, Protocol.OpenAi, ttt => V1ChatCompletions(Body(body), ttt))); return true;
            case ("POST", "/v1/completions"): await ChatRoute(Body(body), t, Protocol.OpenAi, tt => RefusalsAsBadRequest(tt, Protocol.OpenAi, ttt => V1Completions(Body(body), ttt))); return true;
            case ("POST", "/v1/responses"): await ChatRoute(Body(body), t, Protocol.OpenAi, tt => RefusalsAsBadRequest(tt, Protocol.OpenAi, ttt => V1Responses(Body(body), ttt))); return true;
            case ("POST", "/api/chat"): await ChatRoute(Body(body), t, Protocol.Ollama, tt => RefusalsAsBadRequest(tt, Protocol.Ollama, ttt => ApiChat(Body(body), ttt))); return true;
            case ("POST", "/api/generate"): await ChatRoute(Body(body), t, Protocol.Ollama, tt => RefusalsAsBadRequest(tt, Protocol.Ollama, ttt => ApiGenerate(Body(body), ttt))); return true;
            case ("POST", "/v1/messages"): await ChatRoute(Body(body), t, Protocol.Anthropic, tt => RefusalsAsBadRequest(tt, Protocol.Anthropic, ttt => V1Messages(Body(body), ttt))); return true;
            case ("POST", "/api/embed") when Embeddings != null: await ApiEmbed(Body(body), t); return true;
            case ("POST", "/api/embeddings") when Embeddings != null: await ApiEmbeddings(Body(body), t); return true;
            case ("POST", "/v1/embeddings") when Embeddings != null: await V1Embeddings(Body(body), t); return true;
            case ("POST", "/v1/messages/count_tokens"): await ChatRoute(Body(body), t, Protocol.Anthropic, tt => V1CountTokens(Body(body), tt)); return true;
            // ?cached=0: the in-memory state alone (Cached null), without the provider's cache walk: what a poller that only watches for changes asks for.
            case ("GET", "/ai/hive/state"):
                await t.WriteJsonAsync(200, ParseQuery(query).GetValueOrDefault("cached") == "0" ? _engine.Registry.GetState() : await _engine.Registry.GetStateAsync(t.Aborted));
                return true;
            case ("GET", "/ai/hive/canfit"): await HiveCanFit(query, t); return true;
            case ("POST", _) when path.StartsWith("/ai/hive/", StringComparison.Ordinal): return await HiveRoute(path["/ai/hive/".Length..], Body(body), t);
            case ("POST", "/v1/images/generations") when Images != null: await V1Images(Body(body), t); return true;
            case ("POST", "/v1/images/edits") when Images != null: await V1Images(Body(body), t, edit: true); return true;
            case ("POST", "/mcp") when Tools != null: await Mcp(Body(body), t); return true;
            case ("POST", "/api/transcribe") when Speech != null: await ApiTranscribe(Body(body), t); return true;
            case ("POST", "/api/vad") when Vad != null: await ApiVad(Body(body), t); return true;
            case ("POST", "/api/warm"): await ApiWarm(Body(body), t); return true;
            case ("POST", "/api/speak") when Voice != null: await ApiSpeak(Body(body), t); return true;
            case ("POST", "/api/voices") when Voice != null: await ApiPrepareVoice(Body(body), t); return true;
            case ("GET", "/api/voices") when Voice != null:
                await t.WriteJsonAsync(200, new { voices = Voice.VoiceIds }); return true;
            case ("GET", _) when Tools != null && path.StartsWith("/ai/artifacts/", StringComparison.Ordinal):
                await GetArtifact(path["/ai/artifacts/".Length..], t); return true;
            case ("GET", "/ai/models") when HubModels != null:
                await t.WriteJsonAsync(200, new
                {
                    models = (await HubModels.CatalogueAsync()).Where(m => Offers?.Invoke(m.Name) != false).Select(m => new
                    {
                        name = m.Name,
                        sizeBytes = m.SizeBytes,
                        description = m.Description,
                        cachedFraction = m.CachedFraction,
                        canChat = HubModels.Models.FirstOrDefault(o => o.Name == m.Name)?.Embedding == null,
                    }),
                });
                return true;
            case ("POST", "/ai/models") when HubModels != null && AllowAddingModels:
            {
                // { name, repo, file, sizeBytes, description, passes, visionFile, visionBytes, draftFile, draftBytes }: what HubModelOption has. The same again changes nothing.
                var b = Body(body);
                string Field(string name) => b.ValueKind == JsonValueKind.Object && b.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
                if (Field("name").Length == 0 || !HuggingFaceModels.IsUsersFile(Field("repo")) && Field("repo").Split('/').Length != 2 || Field("file").Length == 0) { await OllamaError(t, "name, repo (owner/name) and file are required", 400); return true; }
                long Bytes(string name) => b.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var bytes) && bytes > 0 ? bytes : 0;
                HubModels.Add(new HubModelOption(Field("name"), Field("repo"), Field("file"), Bytes("sizeBytes"), Field("description"))
                    { VisionFile = Field("visionFile") is { Length: > 0 } eye ? eye : null, VisionBytes = Bytes("visionBytes"), DraftFile = Field("draftFile") is { Length: > 0 } small ? small : null, DraftBytes = Bytes("draftBytes"), Passes = b.TryGetProperty("passes", out var passes) && passes.ValueKind == JsonValueKind.Number && passes.TryGetInt32(out var times) ? times : null });
                await t.WriteJsonAsync(200, new { status = "success" });
                return true;
            }
            case ("GET", "/ai/models/settings") when Settings != null: await GetModelSettings(ParseQuery(query).GetValueOrDefault("name"), t); return true;
            case ("POST", "/ai/models/settings") when Settings != null: await SetModelSettings(Body(body), t); return true;
            case ("GET", "/ai/models/updates"): await GetModelUpdates(ParseQuery(query).GetValueOrDefault("name"), t); return true;
            case ("POST", "/ai/models/check"): await CheckStoredModel(Body(body), t); return true;
            case ("GET", "/ai/progress") when Progress != null:
                await t.WriteJsonAsync(200, Progress.Snapshot()); return true;
            case ("GET", "/ai/image-models") when Images != null:
                await t.WriteJsonAsync(200, new
                {
                    @default = Images.DefaultModel,
                    models = Images.Models.Select(m => new { name = m.Name, note = m.Note }),
                });
                return true;
            default: return false;
        }
    }

    // ── How a model is loaded: { name, contextLength, kvPrecision ("F16", "BF16", "F32"), expertCacheBytes, drafts, pictures }. What is null or missing is automatic, so { name } alone takes all of it back.
    // Nothing is loaded here: the registry compares the settings before the next request, and the same ones again change nothing. ──
    private async Task SetModelSettings(JsonElement req, IAiServerTransport t)
    {
        if (await SettingsModel(GetString(req, "name"), t) is not string canonical) return;
        ModelSettings settings;
        try { settings = req.Deserialize<ModelSettings>(SettingsJson)!; }
        catch (JsonException ex) { await OllamaError(t, "not settings of a model: " + ex.Message, 400); return; }
        if (settings.ContextLength is <= 0 || settings.ExpertCacheBytes is < 0) { await OllamaError(t, "contextLength has to be above 0, expertCacheBytes not below", 400); return; }
        Settings![canonical] = settings == new ModelSettings() ? null : settings;
        await t.WriteJsonAsync(200, new { status = "success" });
    }

    private async Task GetModelSettings(string? name, IAiServerTransport t)
    {
        if (await SettingsModel(name, t) is not string canonical) return;
        var own = Settings![canonical] ?? new();
        var run = _engine.Registry.RunInfo(canonical);
        var length = await _engine.Registry.LengthAsync(canonical, t.Aborted);
        var (budget, measured) = Budget?.Invoke() ?? default;
        await t.WriteJsonAsync(200, new
        {
            name = canonical,
            settings = new { contextLength = own.ContextLength, kvPrecision = own.KvPrecision?.ToString(), expertCacheBytes = own.ExpertCacheBytes, drafts = own.Drafts, pictures = own.Pictures },
            // how long a chat can get: a client that shortens chats itself does so above mayGrowTo only (null: not known before the model is here)
            length = new { automatic = length.Automatic, tokens = length.Tokens, mayGrowTo = length.MayGrowTo, noRoomForMore = length.NoRoomForMore },
            // highest: the most that was held at one time. stillHeld: of destroyed buffers, in WebKit. most and needs: where a device has a fixed limit (an iPhone), what it gives one model, and what this one takes for certain with its present length.
            budget = budget is long bytes ? new
            {
                bytes, measured, allocated = _engine.Registry.AllocatedDeviceBytes, highest = OperatingSystem.IsBrowser() ? SpawnDev.ILGPU.WebGPU.WebGPUBufferAccounting.PeakBytes : (long?)null,
                stillHeld = OperatingSystem.IsBrowser() ? SpawnDev.ILGPU.WebGPU.WebGPUBufferAccounting.DestroyedBytes : (long?)null, most = _engine.Registry.MostBytes?.Invoke(), needs = await _engine.Registry.CertainBytesAsync(canonical, length.Tokens, t.Aborted),
            } : null,
            running = run == null ? null : new
            {
                engine = run.Engine.ToString(), contextLength = run.ContextLength, kvPrecision = run.KvPrecision?.ToString(), drafts = run.Drafts,
                lastDrafts = run.LastDrafts is { } last ? new { steps = last.Steps, drafted = last.Drafted, right = last.Right } : null,
                expertMemoryBytes = run.ExpertMemoryBytes, expertMisses = run.ExpertMisses, expertsStayInFile = run.ExpertsStayInFile,
                pictures = run.Pictures, noPicturesBecause = run.NoPicturesBecause, stepRecorded = run.StepRecorded,
            },
        });
    }

    private async Task<string?> SettingsModel(string? name, IAiServerTransport t)
    {
        if (string.IsNullOrEmpty(name)) { await OllamaError(t, "name is required", 400); return null; }
        var canonical = await _engine.Registry.Provider.ResolveAsync(name, t.Aborted);
        if (canonical == null || Offers?.Invoke(canonical) == false) { await OllamaError(t, $"model '{name}' not found", 404); return null; }
        return canonical;
    }

    private static readonly JsonSerializerOptions SettingsJson = new(JsonSerializerDefaults.Web) { Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter<SpawnDev.ILGPU.ML.Kernels.KVCachePrecision>() } };

    // ── OpenAI: POST /v1/images/generations (DALL-E-compatible; b64_json response), and /v1/images/edits with
    // the pictures in the JSON body, as "images": [{ "image_url": "data:image/png;base64,..." }] or "image". A
    // form with files, as OpenAI's own clients send it, is for the HTTP host to turn into that. ──
    private async Task V1Images(JsonElement req, IAiServerTransport t, bool edit = false)
    {
        string prompt = GetString(req, "prompt") ?? "";
        if (string.IsNullOrWhiteSpace(prompt)) { await OpenAiError(t, "'prompt' is required", 400); return; }
        string? model = GetString(req, "model");
        int n = Math.Clamp(GetInt(req, "n") ?? 1, 1, 4);
        int? seed = GetInt(req, "seed");
        var size = GetString(req, "size");
        int? width = null, height = null;
        if (size is { Length: > 0 } and not "auto")
        {
            if (size.Split('x') is not [var w, var h] || !int.TryParse(w, out var wide) || !int.TryParse(h, out var high)) { await OpenAiError(t, $"'size' has to be like 512x512, or auto, and is '{size}'", 400); return; }
            (width, height) = (wide, high);
        }
        List<AiImageInput> pictures = [];
        if (edit)
        {
            if (req.TryGetProperty("mask", out var mask) && mask.ValueKind != JsonValueKind.Null) { await OpenAiError(t, "'mask' is not supported: say in the prompt what should change", 400); return; }
            model ??= Images!.Models.FirstOrDefault(m => m.MaxReferences > 0)?.Name;
            var given = GivenPictures(req);
            if (given.Length == 0) { await OpenAiError(t, "'images' is required: the pictures to change", 400); return; }
            if (Images!.Resolve(model) is not { } option) { await OpenAiError(t, $"Image model '{model}' is not in the image model list.", 404); return; }
            if (option.TooMany(given.Length) is { } many) { await OpenAiError(t, many, 400); return; } // before any is decoded
            try { pictures = [.. given.Select(ReadPicture)]; }
            catch (ArgumentException ex) { await OpenAiError(t, ex.Message, 400); return; }
        }

        var data = new List<object>();
        for (int i = 0; i < n; i++)
        {
            AiGeneratedImage img;
            try { img = await Images!.GenerateAsync(new AiImageRequest(prompt) { Model = model, Seed = seed is int s ? s + i : null, Width = width, Height = height, References = pictures }, t.Aborted); }
            catch (FileNotFoundException ex) { await OpenAiError(t, ex.Message, 404); return; }
            catch (ArgumentException ex) { await OpenAiError(t, ex.Message, 400); return; }
            var png = PngEncoder.EncodeRgba(img.Rgba, img.Width, img.Height);
            data.Add(new { b64_json = Convert.ToBase64String(png), revised_prompt = prompt, seed = img.Seed });
        }
        await t.WriteJsonAsync(200, new { created = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), data });
    }

    /// <summary>The pictures of a request to change some, as they were sent.</summary>
    private static JsonElement[] GivenPictures(JsonElement req)
    {
        var given = req.TryGetProperty("images", out var many) ? many : req.TryGetProperty("image", out var one) ? one : default;
        return given.ValueKind switch { JsonValueKind.Array => [.. given.EnumerateArray()], JsonValueKind.Undefined or JsonValueKind.Null => [], _ => [given] };
    }

    private static AiImageInput ReadPicture(JsonElement picture)
    {
        var text = picture.ValueKind == JsonValueKind.Object ? GetString(picture, "image_url") ?? GetString(picture, "b64_json") : picture.ValueKind == JsonValueKind.String ? picture.GetString() : null;
        if (text is null) throw new ArgumentException("a picture has to be a data URL or base64: { \"image_url\": \"data:image/png;base64,...\" }");
        if (text.StartsWith("http", StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("pictures are not fetched from an address: send them as data URLs");
        try { return AiImageInput.FromPng(Convert.FromBase64String(text.StartsWith("data:", StringComparison.Ordinal) ? text[(text.IndexOf(',') + 1)..] : text)); }
        catch (FormatException) { throw new ArgumentException("a picture is no valid base64"); }
    }

    // ── GET /ai/artifacts/{id}: base64 fetch of a stored tool artifact (generated image). ──
    private async Task GetArtifact(string id, IAiServerTransport t)
    {
        var a = Tools!.GetArtifact(id);
        if (a == null) { await t.WriteJsonAsync(404, new { error = $"artifact '{id}' not found (evicted or never existed)" }); return; }
        await t.WriteJsonAsync(200, new { id = a.Id, mime = a.MimeType, label = a.Label, b64 = Convert.ToBase64String(a.Data) });
    }

    // ── MCP (Model Context Protocol) surface: JSON-RPC 2.0 over POST /mcp. Exposes the AiToolRegistry so
    // Claude CLI / any MCP agent can list + call the server's tools (generate_image, ...). Request-response
    // only - initialize / tools/list / tools/call / ping (server-initiated streaming isn't needed for tools),
    // so a single JSON response is returned (valid under Streamable HTTP). Same registry the internal agentic
    // loop and the /v1 tool surfaces read - one registration, three surfaces. ──
    private const string McpProtocolVersion = "2024-11-05";

    private async Task Mcp(JsonElement req, IAiServerTransport t)
    {
        string? method = req.TryGetProperty("method", out var mEl) && mEl.ValueKind == JsonValueKind.String ? mEl.GetString() : null;
        // A JSON-RPC message with no "id" is a NOTIFICATION (e.g. notifications/initialized) - acknowledge with
        // 202 and no JSON-RPC response body, ever.
        bool isNotification = !req.TryGetProperty("id", out var idEl);
        if (isNotification) { await t.WriteTextAsync(202, ""); return; }
        object? id = JsonRpcId(idEl);

        if (string.IsNullOrEmpty(method)) { await McpError(t, id, -32600, "Invalid Request: missing 'method'"); return; }
        req.TryGetProperty("params", out var prm);

        switch (method)
        {
            case "initialize":
                // Echo the client's requested protocol version when present (signals we speak it); else our default.
                string proto = prm.ValueKind == JsonValueKind.Object
                    && prm.TryGetProperty("protocolVersion", out var vEl) && vEl.ValueKind == JsonValueKind.String
                    ? vEl.GetString()! : McpProtocolVersion;
                await McpResult(t, id, new
                {
                    protocolVersion = proto,
                    capabilities = new { tools = new { } },
                    serverInfo = new { name = "SpawnDev.AI", version = Version },
                });
                return;

            case "ping":
                await McpResult(t, id, new { });
                return;

            case "tools/list":
                var list = (Tools?.List() ?? (IReadOnlyList<IAiTool>)Array.Empty<IAiTool>()).Select(x => new
                {
                    name = x.Name,
                    description = x.Description,
                    inputSchema = ParseSchema(x.ParametersJsonSchema),
                }).ToArray();
                await McpResult(t, id, new { tools = list });
                return;

            case "tools/call":
                if (prm.ValueKind != JsonValueKind.Object || !prm.TryGetProperty("name", out var nameEl) || nameEl.ValueKind != JsonValueKind.String)
                { await McpError(t, id, -32602, "Invalid params: 'name' is required"); return; }
                var tool = Tools?.Get(nameEl.GetString()!);
                if (tool == null) { await McpError(t, id, -32602, $"Unknown tool '{nameEl.GetString()}'"); return; }

                // MCP passes arguments as a JSON object; the tool contract takes the arguments JSON as a string.
                string argsJson = prm.TryGetProperty("arguments", out var argsEl) && argsEl.ValueKind == JsonValueKind.Object
                    ? argsEl.GetRawText() : "{}";
                AiToolExecutionResult exec;
                try { exec = await tool.ExecuteAsync(argsJson, t.Aborted).ConfigureAwait(false); }
                catch (Exception ex) { exec = new AiToolExecutionResult($"Tool '{tool.Name}' threw: {ex.Message}") { IsError = true }; }

                // Content = the text the caller reads, plus any image artifacts inline (base64). A tool error is
                // reported via isError=true with the message as text (per MCP, tool errors are in-band, not JSON-RPC
                // errors - those are reserved for protocol failures).
                var content = new List<object> { new { type = "text", text = exec.TextForModel } };
                if (exec.Artifacts != null)
                    foreach (var a in exec.Artifacts)
                        if (a.MimeType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
                            content.Add(new { type = "image", data = Convert.ToBase64String(a.Data), mimeType = a.MimeType });
                await McpResult(t, id, new { content, isError = exec.IsError });
                return;

            default:
                await McpError(t, id, -32601, $"Method not found: {method}");
                return;
        }
    }

    private Task McpResult(IAiServerTransport t, object? id, object result) =>
        t.WriteJsonAsync(200, new { jsonrpc = "2.0", id, result });

    private Task McpError(IAiServerTransport t, object? id, int code, string message) =>
        t.WriteJsonAsync(200, new { jsonrpc = "2.0", id, error = new { code, message } });

    // A tool's ParametersJsonSchema is a JSON string; MCP tools/list needs it as a JSON object. Fall back to a
    // permissive empty-object schema if a tool ships malformed schema text (never break the whole list).
    private static JsonNode ParseSchema(string schemaJson)
    {
        try { return JsonNode.Parse(schemaJson) ?? new JsonObject { ["type"] = "object" }; }
        catch { return new JsonObject { ["type"] = "object" }; }
    }

    // JSON-RPC id echoes back with its original type (string | number | null).
    private static object? JsonRpcId(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.String => e.GetString(),
        JsonValueKind.Number => e.TryGetInt64(out var l) ? l : e.GetDouble(),
        _ => null,
    };

    private static JsonElement Body(JsonElement? body)
    {
        if (body is { } b) return b;
        using var d = JsonDocument.Parse("{}");
        return d.RootElement.Clone();
    }

    // ── Protocol-shaped errors ──
    private Task OpenAiError(IAiServerTransport t, string msg, int code, string? errorCode = null) =>
        t.WriteJsonAsync(code, new { error = new { message = msg, type = "invalid_request_error", code = errorCode ?? (code == 404 ? "model_not_found" : null) } });
    // Ollama's shape has only "error"; the rest lets a client shorten the chat and ask again by itself.
    private static object TooLong(AiPromptTooLongException ex) => new { error = ex.Message, code = AiRequestException.TooLong, tokens = ex.Tokens, maximum = ex.Maximum };
    private Task OllamaError(IAiServerTransport t, string msg, int code) =>
        t.WriteJsonAsync(code, new { error = msg });
    private Task AnthropicError(IAiServerTransport t, string msg, int code) =>
        t.WriteJsonAsync(code, new { type = "error", error = new { type = code == 404 ? "not_found_error" : "invalid_request_error", message = msg } });

    private enum Protocol { OpenAi, Ollama, Anthropic }

    private Task ProtocolError(IAiServerTransport t, Protocol protocol, string msg, int code) => protocol switch
    {
        Protocol.OpenAi => OpenAiError(t, msg, code),
        Protocol.Anthropic => AnthropicError(t, msg, code),
        _ => OllamaError(t, msg, code),
    };

    /// <summary>
    /// The chat request's optional <c>adapter</c> field, the same on every chat route (OpenAI, Ollama <c>/api/chat</c> and <c>/api/generate</c>, Anthropic;
    /// top level, not inside Ollama's <c>options</c>): a string naming the adapter (<c>"adapter": "tutor"</c> or a PEFT directory path, strength 1), or an
    /// object as in a hive directive's <c>adapters</c> list (<c>"adapter": { "name": "tutor" | "path": "D:/adapters/tutor", "strength": 0.5 }</c>, strength
    /// defaults to 1). Absent or null = null (no adapter expectation: the request is served exactly as without the field). Anything else is an
    /// <see cref="ArgumentException"/> (400).
    /// </summary>
    private static AdapterRef? ReadChatAdapter(JsonElement req)
    {
        if (req.ValueKind != JsonValueKind.Object || !req.TryGetProperty("adapter", out var a) || a.ValueKind == JsonValueKind.Null) return null;
        string? name;
        float strength = 1f;
        if (a.ValueKind == JsonValueKind.String) name = a.GetString();
        else if (a.ValueKind == JsonValueKind.Object)
        {
            name = GetString(a, "name") ?? GetString(a, "path");
            if (a.TryGetProperty("strength", out var s) && s.ValueKind != JsonValueKind.Null)
            {
                if (s.ValueKind != JsonValueKind.Number || !float.IsFinite(strength = s.GetSingle()))
                    throw new ArgumentException("'adapter.strength' must be a finite number");
            }
        }
        else throw new ArgumentException("'adapter' must be a string (an adapter name or directory) or an object { \"name\" or \"path\", \"strength\" }");
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("'adapter' needs a non-empty name or path");
        return new AdapterRef(name, strength);
    }

    /// <summary>
    /// The chat request's optional top-level <c>resume_final_message</c> field (<see cref="AiChatRequest.ResumeFinalMessage"/>), the same on every chat
    /// route that takes <c>messages</c> (OpenAI, Ollama <c>/api/chat</c>, Anthropic): true = the last message is an assistant message this request
    /// already produced, and the model continues it (a hive router's failover, HiveChatRouter). Absent, null or false = as before (a trailing
    /// assistant message is a closed turn). Read after <see cref="CheckResume"/> accepted the body.
    /// </summary>
    private static bool ReadResume(JsonElement req) => GetBool(req, "resume_final_message") ?? false;

    /// <summary>
    /// 400 (<see cref="ArgumentException"/>) for a <c>resume_final_message</c> that is not a boolean, or true on a body whose <c>messages</c> does not
    /// end with a non-empty assistant message (nothing to resume; <c>/api/generate</c> has no messages, so it can never resume).
    /// </summary>
    private static void CheckResume(JsonElement req)
    {
        if (req.ValueKind != JsonValueKind.Object || !req.TryGetProperty("resume_final_message", out var r) || r.ValueKind is JsonValueKind.Null or JsonValueKind.False) return;
        if (r.ValueKind != JsonValueKind.True) throw new ArgumentException("'resume_final_message' must be a boolean");
        JsonElement last = default;
        if (req.TryGetProperty("messages", out var msgs) && msgs.ValueKind == JsonValueKind.Array && msgs.GetArrayLength() > 0) last = msgs[msgs.GetArrayLength() - 1];
        if (last.ValueKind != JsonValueKind.Object || GetString(last, "role") != "assistant"
            || !last.TryGetProperty("content", out var c) || ExtractContent(c).Length == 0)
            throw new ArgumentException("'resume_final_message' needs 'messages' ending with a non-empty assistant message (the text to resume)");
    }

    /// <summary>
    /// A model that cannot honour a requested option refuses it with <see cref="NotSupportedException"/> (SpawnDev.ILGPU.ML: min_p
    /// or the presence penalty on a model that runs on the session engine). That is the client's request, not a server fault: a
    /// 400 in the protocol's error shape before anything was sent, or an error event in the stream once it has started. Was an
    /// unhandled 500 with a stack trace.
    /// </summary>
    private async Task RefusalsAsBadRequest(IAiServerTransport t, Protocol protocol, Func<IAiServerTransport, Task> handler)
    {
        var tracked = new StartTrackingTransport(t);
        try { await handler(tracked); }
        catch (NotSupportedException ex)
        {
            if (!tracked.Started)
            {
                await (protocol switch
                {
                    Protocol.OpenAi => OpenAiError(t, ex.Message, 400, ex is AiPromptTooLongException ? "context_length_exceeded" : null),
                    Protocol.Anthropic => AnthropicError(t, ex.Message, 400),
                    _ => ex is AiPromptTooLongException tooLong ? t.WriteJsonAsync(400, TooLong(tooLong)) : OllamaError(t, ex.Message, 400),
                });
                return;
            }
            // already streaming: the status is sent, so the refusal goes in the stream (each protocol's error event)
            switch (protocol)
            {
                case Protocol.Anthropic: await t.WriteEventAsync("error", new { type = "error", error = new { type = "invalid_request_error", message = ex.Message } }); break;
                case Protocol.OpenAi: await t.WriteEventAsync(null, new { error = new { message = ex.Message, type = "invalid_request_error" } }); break;
                default: await t.WriteEventAsync(null, ex is AiPromptTooLongException tooLong ? TooLong(tooLong) : new { error = ex.Message, code = "invalid_request" }); break;
            }
        }
    }

    /// <summary>
    /// The residency refusals of a chat route (SpawnDev.Hive, <see cref="ModelRegistry.Mode"/>), the same on every protocol so a hive router reads one shape:
    /// a Managed server asked for a model it does not hold answers <c>409 { "error": "model_not_assigned", "model": ..., "assigned": [...] }</c>; a draining
    /// server answers <c>503 { "error": "draining", "retry_after": seconds }</c> with a Retry-After header. Checked before the route starts (an Ollama stream
    /// starts before it acquires the model); a refusal that still comes after a stream started (an Unload between the check and the acquire) is the
    /// protocol's error event.
    /// </summary>
    /// <remarks>
    /// The optional <c>adapter</c> field (<see cref="ReadChatAdapter"/>) is checked here too: in Managed mode an adapter variant that is not assigned is the same
    /// 409 (with <c>adapter</c> in the body); in OnDemand mode an adapter other than the one the server runs the model with is a 400 in the protocol's error
    /// shape (<see cref="AdapterMismatchException"/>), as is a malformed field. A request without the field is checked exactly as before.
    /// </remarks>
    private async Task ChatRoute(JsonElement req, IAiServerTransport t, Protocol protocol, Func<IAiServerTransport, Task> handler)
    {
        AdapterRef? adapter;
        try { adapter = ReadChatAdapter(req); CheckResume(req); }
        catch (ArgumentException ex) { await ProtocolError(t, protocol, ex.Message, 400); return; }
        // Before anything else looks at the model: a refusal of the residency would tell that it exists, and with which adapter.
        if (await IsHiddenAsync(GetString(req, "model"), t.Aborted)) { await ProtocolError(t, protocol, $"model '{GetString(req, "model")}' not found", 404); return; }
        if (Embeddings?.Find(GetString(req, "model") ?? "") is { } silent) { await ProtocolError(t, protocol, $"\"{silent.Name}\" does not support chat", 400); return; }
        var tracked = new StartTrackingTransport(t);
        try
        {
            await _engine.Registry.CheckServableAsync(GetString(req, "model") ?? "", adapter, t.Aborted);
            await handler(tracked);
        }
        catch (AdapterMismatchException ex) when (!tracked.Started)
        {
            // From CheckServableAsync (one thrown inside a route is a NotSupportedException that RefusalsAsBadRequest already answered).
            await ProtocolError(t, protocol, ex.Message, 400);
        }
        catch (Exception ex) when (ex is ModelNotAssignedException or ModelDrainingException or ModelNoRoomException)
        {
            if (!tracked.Started)
            {
                if (ex is ModelNoRoomException)
                {
                    await (protocol switch
                    {
                        Protocol.OpenAi => OpenAiError(t, ex.Message, 409, AiRequestException.NoRoom),
                        Protocol.Anthropic => t.WriteJsonAsync(409, new { type = "error", error = new { type = AiRequestException.NoRoom, message = ex.Message } }),
                        _ => t.WriteJsonAsync(409, new { error = ex.Message, code = AiRequestException.NoRoom }),
                    });
                    return;
                }
                if (ex is ModelNotAssignedException { Adapter: { } wanted } nad)
                    await t.WriteJsonAsync(409, new { error = "model_not_assigned", model = nad.Model, adapter = new { name = wanted.NameOrPath, strength = wanted.Strength }, assigned = nad.Assigned, message = nad.Message });
                else if (ex is ModelNotAssignedException na)
                    await t.WriteJsonAsync(409, new { error = "model_not_assigned", model = na.Model, assigned = na.Assigned, message = na.Message });
                else
                {
                    int retry = ((ModelDrainingException)ex).RetryAfterSeconds;
                    await t.WriteJsonAsync(503, new { error = "draining", retry_after = retry, message = ex.Message },
                        new Dictionary<string, string> { ["Retry-After"] = retry.ToString(System.Globalization.CultureInfo.InvariantCulture) });
                }
                return;
            }
            string code = ex switch { ModelNotAssignedException => "model_not_assigned", ModelNoRoomException => AiRequestException.NoRoom, _ => "draining" };
            switch (protocol)
            {
                case Protocol.Anthropic: await t.WriteEventAsync("error", new { type = "error", error = new { type = code, message = ex.Message } }); break;
                case Protocol.OpenAi: await t.WriteEventAsync(null, new { error = new { message = ex.Message, type = code } }); break;
                // "code" (not in Ollama's shape, which has only "error"): lets a client tell this refusal from a failure (AiChatStreamReader).
                default: await t.WriteEventAsync(null, new { error = ex.Message, code }); break;
            }
        }
    }

    /// <summary>
    /// The hive directives (POST /ai/hive/{directive}; <see cref="ModelRegistry"/>'s Managed mode). JSON in, <c>{ "loaded": id or null, "state": AiHiveState }</c>
    /// out (GET /ai/hive/state returns the state alone). A model body is <c>{ "model": "qwen3:1.7b", "adapters": [ { "name": "tutor" | "path": "D:/adapters/tutor",
    /// "strength": 0.5 } ] }</c> (<see cref="ModelRef"/>; strength defaults to 1).
    /// <list type="bullet">
    /// <item><c>mode</c> <c>{ "mode": "managed" | "ondemand" }</c>: switch modes (<see cref="ModelRegistry.SetModeAsync"/>).</item>
    /// <item><c>load</c> (model body, optional <c>"mayEvict": [assignment ids]</c>): assign and load; answers once it is resident, with its id in <c>loaded</c>. The
    /// assignment is in the state meanwhile (<c>state: "Loading"</c> with its <c>progress</c>), and after a failure (<c>state: "Failed"</c> with its <c>error</c>).
    /// <c>mayEvict</c> (<see cref="ModelRegistry.LoadAsync(ModelRef, IReadOnlyCollection{string}?, IProgress{AiLoadProgress}?, CancellationToken)"/>): room is made by dropping
    /// only those idle assignments, least recently used first and no more than needed; <c>[]</c> drops nothing (load only if it fits as is); absent or null = the residency
    /// drops the least recently used idle models itself, as before. When the allowed drops cannot make room: 409 <c>{ "error": "model_room", "model", "id", "shortBytes",
    /// "needs": [ { "id", "bytes" } ], "dropped": [], "message" }</c> with nothing loaded or dropped (<c>needs</c>: the other idle models that would also have to go, least
    /// recently used first, by assignment id, or by residency key for another kind's; <c>dropped</c> lists drops only when the plan's sizes were wrong); an assignment the
    /// load created is removed again, an existing one is Failed with the reason. An id in <c>mayEvict</c> that is not an assignment of this server is a 400.</item>
    /// <item>Instead of the model body, <c>{ "id": assignment id }</c> names the model by its assignment id (<see cref="ModelRegistry.ModelRefForAssignmentIdAsync"/>:
    /// a hive directive's model key), for load, pin, unpin and unload; an id this server could not have is a 400 with <c>"code": "not_an_assignment_id"</c>.</item>
    /// <item><c>expect</c> <c>{ "ids": [assignment ids], "end": false | true }</c>: announce loads that are about to start (<see cref="ModelRegistry.ExpectLoad"/>), or end the
    /// announcements (<see cref="ModelRegistry.EndExpectedLoad"/>); answers <c>{ "expected": ids, "end": bool }</c> without the state. The announcement is made synchronously
    /// when the request is handled, before anything awaits, so a request that reaches this server after it (in channel order: the browser hive member posts it on the
    /// SharedWorker's port while the Load directive is dispatched, before the directive is acknowledged) waits for the load instead of a 409. Any mode.</item>
    /// <item><c>pin</c> / <c>unpin</c> (model body): hold / drop the lease that keeps it resident under memory pressure.</item>
    /// <item><c>unload</c> (model body): unassign; a model in use drops after its running request.</item>
    /// <item><c>drain</c> <c>{}</c>: refuse new requests (503), answer once the queued and running ones finished (state.drained = true).</item>
    /// <item><c>resume</c> <c>{}</c>: take requests again.</item>
    /// <item><c>budget</c> <c>{ "bytes": n }</c> (n &gt; 0, or null to clear): the residency's budget (<see cref="ModelRegistry.SetBudgetAsync"/>; SpawnDev.Hive's SetBudget,
    /// finding F: this host's share of a device it shares). Idle models are trimmed to it at once (state.recentEvictions: reason Trimmed), a model in use or pinned
    /// is kept, and every later load is placed within it. Any mode. The state's <c>budgetBytes</c> is the new budget.</item>
    /// </list>
    /// Errors: 404 an unknown model or adapter, 400 a bad body (a mayEvict id that is not an assignment included) or a directive outside Managed mode, both
    /// <c>{ "error": message }</c>; 409 <c>model_room</c> (above) for a load whose <c>mayEvict</c> cannot make room.
    /// </summary>
    private async Task<bool> HiveRoute(string directive, JsonElement req, IAiServerTransport t)
    {
        var registry = _engine.Registry;
        if (directive == "expect")
        {
            // Synchronous up to the announcement: nothing above this line awaits (see the summary).
            List<string> ids;
            bool end;
            try { (ids, end) = ReadExpect(req); }
            catch (ArgumentException ex) { await t.WriteJsonAsync(400, new { error = ex.Message }); return true; }
            foreach (var id in ids) { if (end) registry.EndExpectedLoad(id); else registry.ExpectLoad(id); }
            await t.WriteJsonAsync(200, new { expected = ids, end });
            return true;
        }
        try
        {
            string? loaded = null;
            switch (directive)
            {
                case "mode":
                    var mode = GetString(req, "mode")?.ToLowerInvariant() switch
                    {
                        "managed" => ResidencyMode.Managed,
                        "ondemand" or "on_demand" => ResidencyMode.OnDemand,
                        _ => throw new ArgumentException("body needs 'mode': managed or ondemand"),
                    };
                    await registry.SetModeAsync(mode, t.Aborted); break;
                case "load":
                    // mayEvict (SpawnDev.Hive M2, PLAN-Hive finding A): only the named assignments may be dropped for this load (SpawnDev.ILGPU.ML 5.8.47's planned
                    // AcquireAsync), never an unconstrained load the planner did not ask for. Absent or null: the residency's own least-recently-used choice, as before.
                    var mayEvict = ReadMayEvict(req);
                    var toLoad = await ReadModelRefAsync(req, registry, t.Aborted);
                    loaded = mayEvict != null
                        ? await registry.LoadAsync(toLoad, mayEvict, null, t.Aborted)
                        : await registry.LoadAsync(toLoad, null, t.Aborted);
                    break;
                case "pin": await registry.PinAsync(await ReadModelRefAsync(req, registry, t.Aborted), t.Aborted); break;
                case "unpin": await registry.UnpinAsync(await ReadModelRefAsync(req, registry, t.Aborted), t.Aborted); break;
                case "unload": await registry.UnloadAsync(await ReadModelRefAsync(req, registry, t.Aborted), t.Aborted); break;
                case "drain": await registry.DrainAsync(t.Aborted); break;
                case "resume": registry.Resume(); break;
                case "budget": await registry.SetBudgetAsync(ReadBudget(req), t.Aborted); break;
                default: return false;
            }
            await t.WriteJsonAsync(200, new { loaded, state = await registry.GetStateAsync(t.Aborted) });
        }
        catch (ModelRoomRefusedException ex)
        {
            await t.WriteJsonAsync(409, new
            {
                error = "model_room", model = ex.Model, id = ex.Id, shortBytes = ex.ShortBytes,
                needs = ex.Needs.Select(n => new { id = n.Id, bytes = n.Bytes }), dropped = ex.Dropped.Select(n => new { id = n.Id, bytes = n.Bytes }), message = ex.Message,
            });
        }
        catch (FileNotFoundException ex) { await t.WriteJsonAsync(404, new { error = ex.Message }); }
        catch (FormatException ex) { await t.WriteJsonAsync(400, new { error = ex.Message, code = "not_an_assignment_id" }); }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or NotSupportedException)
        { await t.WriteJsonAsync(400, new { error = ex.Message }); }
        return true;
    }

    // A directive's model: { "id": assignment id } (ModelRefForAssignmentIdAsync; FormatException for an id this server could not have), else the model body.
    private static async Task<ModelRef> ReadModelRefAsync(JsonElement req, ModelRegistry registry, CancellationToken ct)
    {
        if (req.ValueKind == JsonValueKind.Object && req.TryGetProperty("id", out var id) && id.ValueKind != JsonValueKind.Null)
        {
            if (id.ValueKind != JsonValueKind.String || id.GetString() is not { Length: > 0 } s) throw new ArgumentException("'id' must be a non-empty assignment id string");
            return await registry.ModelRefForAssignmentIdAsync(s, ct);
        }
        return ReadModelRef(req);
    }

    // The expect body: { "ids": [non-empty strings], "end": bool (default false) }.
    private static (List<string> Ids, bool End) ReadExpect(JsonElement req)
    {
        if (req.ValueKind != JsonValueKind.Object || !req.TryGetProperty("ids", out var arr) || arr.ValueKind != JsonValueKind.Array)
            throw new ArgumentException("body needs 'ids': an array of assignment ids");
        var ids = new List<string>();
        foreach (var e in arr.EnumerateArray())
            ids.Add(e.ValueKind == JsonValueKind.String && e.GetString() is { Length: > 0 } s ? s : throw new ArgumentException("each 'ids' entry must be a non-empty assignment id string"));
        bool end = req.TryGetProperty("end", out var en) && en.ValueKind == JsonValueKind.True;
        return (ids, end);
    }

    /// <summary>
    /// GET /ai/hive/canfit?model=qwen3:1.7b[&amp;adapter=name-or-dir[&amp;strength=0.5]][&amp;mayEvict=id1,id2]: would that model fit on this server now, before anything
    /// loads (any mode). Without <c>mayEvict</c> (<see cref="ModelRegistry.CanFitAsync(ModelRef, CancellationToken)"/>): 200 <see cref="AiHiveFit"/>: <c>{ id, bytes,
    /// bytesSource, resident, fits, fitsWithoutDropping, freeBytes, reclaimableBytes, droppableBytes }</c>. With it (comma-separated assignment ids; <c>mayEvict=</c> empty
    /// = drop nothing), the plan a load with that <c>mayEvict</c> follows (<see cref="ModelRegistry.CanFitAsync(ModelRef, IReadOnlyCollection{string}, CancellationToken)"/>):
    /// 200 <see cref="AiHiveDropPlan"/>: <c>{ id, bytes, bytesSource, resident, fits, drops: [ { id, bytes } ], needs: [ { id, bytes } ], shortBytes, freeBytes,
    /// reclaimableBytes }</c>. 400 a missing model, a strength without an adapter or one that is not a number, a mayEvict id that is not an assignment; 404 a model or
    /// adapter the server does not know; both <c>{ "error": message }</c>.
    /// </summary>
    private async Task HiveCanFit(string query, IAiServerTransport t)
    {
        try
        {
            var args = ParseQuery(query);
            string model = args.GetValueOrDefault("model") is { Length: > 0 } m ? m : throw new ArgumentException("query needs 'model' (GET /ai/hive/canfit?model=name[&adapter=name-or-dir&strength=1])");
            string? adapter = args.GetValueOrDefault("adapter");
            float strength = 1f;
            if (args.GetValueOrDefault("strength") is { } s)
            {
                if (string.IsNullOrEmpty(adapter)) throw new ArgumentException("'strength' needs 'adapter'");
                if (!float.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out strength) || !float.IsFinite(strength))
                    throw new ArgumentException($"'strength' must be a number (got '{s}')");
            }
            var modelRef = new ModelRef(model, string.IsNullOrEmpty(adapter) ? null : new[] { new AdapterRef(adapter, strength) });
            if (args.TryGetValue("mayEvict", out var mayEvict))
                await t.WriteJsonAsync(200, await _engine.Registry.CanFitAsync(modelRef, mayEvict.Split(',', StringSplitOptions.RemoveEmptyEntries), t.Aborted));
            else
                await t.WriteJsonAsync(200, await _engine.Registry.CanFitAsync(modelRef, t.Aborted));
        }
        catch (FileNotFoundException ex) { await t.WriteJsonAsync(404, new { error = ex.Message }); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException) { await t.WriteJsonAsync(400, new { error = ex.Message }); }
    }

    // A URL query (no leading '?'): name=value pairs split on '&', percent-decoded with '+' as a space; a repeated name keeps its last value.
    private static Dictionary<string, string> ParseQuery(string query)
    {
        var args = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = pair.IndexOf('=');
            static string Decode(string s) => Uri.UnescapeDataString(s.Replace('+', ' '));
            args[Decode(eq < 0 ? pair : pair[..eq])] = eq < 0 ? "" : Decode(pair[(eq + 1)..]);
        }
        return args;
    }

    // The load body's optional "mayEvict": null when absent or null (the residency's own choice), else the assignment ids (an empty array = drop nothing).
    private static IReadOnlyList<string>? ReadMayEvict(JsonElement req)
    {
        if (req.ValueKind != JsonValueKind.Object || !req.TryGetProperty("mayEvict", out var me) || me.ValueKind == JsonValueKind.Null) return null;
        if (me.ValueKind != JsonValueKind.Array) throw new ArgumentException("'mayEvict' must be an array of assignment ids (or null / absent)");
        var ids = new List<string>();
        foreach (var e in me.EnumerateArray())
            ids.Add(e.ValueKind == JsonValueKind.String && e.GetString() is { Length: > 0 } s ? s : throw new ArgumentException("each 'mayEvict' entry must be a non-empty assignment id string"));
        return ids;
    }

    // The budget body's "bytes": a positive integer, or null to clear the budget. Absent, zero, negative or not an integer is a 400.
    private static long? ReadBudget(JsonElement req)
    {
        if (req.ValueKind != JsonValueKind.Object || !req.TryGetProperty("bytes", out var b))
            throw new ArgumentException("body needs 'bytes': the budget in bytes (a positive integer), or null to clear it");
        if (b.ValueKind == JsonValueKind.Null) return null;
        if (b.ValueKind != JsonValueKind.Number || !b.TryGetInt64(out long bytes) || bytes <= 0)
            throw new ArgumentException($"'bytes' must be a positive integer number of bytes, or null to clear the budget (got {b.GetRawText()})");
        return bytes;
    }

    private static ModelRef ReadModelRef(JsonElement req)
    {
        string model = GetString(req, "model") ?? throw new ArgumentException("body needs 'model'");
        List<AdapterRef>? adapters = null;
        if (req.TryGetProperty("adapters", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            adapters = new();
            foreach (var a in arr.EnumerateArray())
            {
                string nameOrPath = GetString(a, "name") ?? GetString(a, "path") ?? throw new ArgumentException("each adapter needs 'name' or 'path'");
                adapters.Add(new AdapterRef(nameOrPath, GetFloat(a, "strength") ?? 1f));
            }
        }
        return new ModelRef(model, adapters);
    }

    /// <summary>A transport that records whether a response has started (a status or a stream was written).</summary>
    private sealed class StartTrackingTransport(IAiServerTransport inner) : IAiServerTransport
    {
        public bool Started { get; private set; }
        public CancellationToken Aborted => inner.Aborted;
        public Task WriteJsonAsync(int statusCode, object payload) { Started = true; return inner.WriteJsonAsync(statusCode, payload); }
        public Task WriteJsonAsync(int statusCode, object payload, IReadOnlyDictionary<string, string> headers) { Started = true; return inner.WriteJsonAsync(statusCode, payload, headers); }
        public Task WriteTextAsync(int statusCode, string text) { Started = true; return inner.WriteTextAsync(statusCode, text); }
        public Task StartEventStreamAsync(AiEventStreamKind kind) { Started = true; return inner.StartEventStreamAsync(kind); }
        public Task WriteEventAsync(string? eventName, object payload) { Started = true; return inner.WriteEventAsync(eventName, payload); }
        public Task WriteRawAsync(string text) { Started = true; return inner.WriteRawAsync(text); }
    }

    // ── Listing / metadata ──
    private async Task ApiTags(IAiServerTransport t)
    {
        var models = new List<object>();
        foreach (var (m, here) in await ServedAsync(t.Aborted))
            models.Add(new
            {
                name = m.Name,
                model = m.Name,
                modified_at = GoTime(here?.ModifiedUtc),
                size = here?.SizeBytes ?? m.SizeBytes,
                digest = here?.Digest ?? NoDigest,
                details = Details(m),
            });
        await t.WriteJsonAsync(200, new { models });
    }

    private async Task V1Models(IAiServerTransport t)
    {
        var data = (await ServedAsync(t.Aborted)).Select(m => new
        { id = m.Model.Name, @object = "model", created = 0, owned_by = "spawndev-ai" });
        await t.WriteJsonAsync(200, new { @object = "list", data });
    }

    // GET /api/ps: what is in device memory. Nothing expires here (a model stays until another needs the room, or a client sends keep_alive 0): Ollama's "Forever".
    private async Task ApiPs(IAiServerTransport t)
    {
        var models = new List<object>();
        foreach (var (id, bytes, info, contextLength) in _engine.Registry.Loaded().Where(l => Offers?.Invoke(l.Info?.Name ?? l.Id) != false))
            models.Add(new
            {
                name = id,
                model = id,
                size = bytes,
                digest = (await _engine.Registry.Provider.InstalledAsync(info?.Name ?? id, t.Aborted))?.Digest ?? NoDigest,
                details = Details(info ?? new AiModelInfo(id, bytes, "", "", 0, [])),
                expires_at = GoTime(DateTime.MaxValue),
                size_vram = _engine.Registry.OnProcessor ? 0 : bytes,
                context_length = contextLength,
            });
        foreach (var (option, bytes) in Embeddings?.Loaded() ?? [])
            if (await _engine.ShowModelAsync(option.Name, t.Aborted) is { } info)
                models.Add(new
                {
                    name = option.Name,
                    model = option.Name,
                    size = bytes,
                    digest = (await _engine.Registry.Provider.InstalledAsync(option.Name, t.Aborted))?.Digest ?? NoDigest,
                    details = Details(info),
                    expires_at = GoTime(DateTime.MaxValue),
                    size_vram = _engine.Registry.OnProcessor ? 0 : bytes,
                    context_length = option.Embedding!.MaxTokens,
                });
        await t.WriteJsonAsync(200, new { models });
    }

    // POST /api/pull { model, stream } - Ollama's progress frames: a status, then the file's digest with total and completed, then "success" or an error.
    private async Task ApiPull(JsonElement req, IAiServerTransport t)
    {
        if (await ModelChangesRefusedAsync(t)) return;
        string name = ModelName(req);
        if (name.Length == 0) { await OllamaError(t, "model is required", 400); return; }
        var provider = _engine.Registry.Provider;
        var hidden = await IsHiddenAsync(name, t.Aborted);
        // The same words for a model that is hidden and for one that nobody has.
        string Why(Exception ex) => Offers != null && ex is FileNotFoundException ? $"model '{name}' not found" : ex.Message;
        Task PullAsync(Func<AiPullProgress, Task> report) => hidden ? throw new FileNotFoundException() : provider.PullAsync(name, report, t.Aborted);
        if (!(GetBool(req, "stream") ?? true))
        {
            try { await PullAsync(_ => Task.CompletedTask); }
            catch (ModelNoRoomException ex) { await t.WriteJsonAsync(409, new { error = ex.Message, code = AiRequestException.NoRoom }); return; }
            catch (Exception ex) when (ex is not OperationCanceledException) { await OllamaError(t, Why(ex), ex is FileNotFoundException ? 404 : 500); return; }
            await t.WriteJsonAsync(200, new { status = "success" });
            return;
        }
        await t.StartEventStreamAsync(AiEventStreamKind.Ndjson);
        try
        {
            await t.WriteEventAsync(null, new { status = "pulling manifest" });
            await PullAsync(p =>
            {
                string file = p.Digest.StartsWith("sha256:", StringComparison.Ordinal) ? p.Digest[7..19] : p.Digest;
                return t.WriteEventAsync(null, new { status = "pulling " + file, digest = p.Digest, total = p.TotalBytes, completed = p.CompletedBytes });
            });
        }
        // The answer has started with 200, so a failure is a frame, as with Ollama. A client that is gone gets none.
        catch (ModelNoRoomException ex) when (!t.Aborted.IsCancellationRequested) { await t.WriteEventAsync(null, new { error = ex.Message, code = AiRequestException.NoRoom }); return; }
        catch (Exception ex) when (!t.Aborted.IsCancellationRequested) { await t.WriteEventAsync(null, new { error = Why(ex) }); return; }
        await t.WriteEventAsync(null, new { status = "success" });
    }

    // DELETE /api/delete { model }: out of device memory, then off the disk.
    private async Task ApiDelete(JsonElement req, IAiServerTransport t)
    {
        if (await ModelChangesRefusedAsync(t)) return;
        string name = ModelName(req);
        if (name.Length == 0) { await OllamaError(t, "model is required", 400); return; }
        if (Offers != null && await ServedAsync(name, t.Aborted) == null) { await OllamaError(t, $"model '{name}' not found", 404); return; }
        await _engine.Registry.EvictAsync(name, t.Aborted);
        if (Embeddings?.Find(name) is { } silent) await Embeddings.ReleaseAsync(silent);
        bool deleted;
        try { deleted = await _engine.Registry.Provider.DeleteAsync(name, t.Aborted); }
        // being downloaded, or loaded again by another request since the line above (the file is open)
        catch (Exception ex) when (ex is InvalidOperationException or IOException) { await OllamaError(t, ex.Message, 409); return; }
        catch (NotSupportedException ex) { await OllamaError(t, ex.Message, 403); return; }   // another program's file (CombinedModelProvider)
        if (deleted) await t.WriteTextAsync(200, "");
        else await OllamaError(t, $"model '{name}' not found", 404);
    }

    // GET /ai/models/updates?name=...: which models have a newer version than the one that is here. Without a name: all that are here. Asks the places they came from, downloads nothing.
    private async Task GetModelUpdates(string? name, IAiServerTransport t)
    {
        if (await ModelChangesRefusedAsync(t)) return;
        List<string> names;
        if (string.IsNullOrEmpty(name)) names = [.. (await ServedAsync(t.Aborted)).Where(m => m.Here != null).Select(m => m.Model.Name)];
        else if (await HereAsync(name, t) is { } one) names = [one];
        else return;
        var updates = await _engine.Registry.Provider.CheckUpdatesAsync(names, t.Aborted);
        await t.WriteJsonAsync(200, new { models = updates.Select(u => JsonSerializer.SerializeToElement(u, AiModelUpdate.Json)) });
    }

    // POST /ai/models/check { name }: reads the files through whose version nobody recorded. Frames like a pull's, then the model as the route above tells about it.
    private async Task CheckStoredModel(JsonElement req, IAiServerTransport t)
    {
        if (await ModelChangesRefusedAsync(t) || await HereAsync(ModelName(req), t) is not { } name) return;
        await t.StartEventStreamAsync(AiEventStreamKind.Ndjson);
        try
        {
            var update = await _engine.Registry.Provider.CheckStoredAsync(name, p => t.WriteEventAsync(null, new { status = "checking " + p.Digest, digest = p.Digest, total = p.TotalBytes, completed = p.CompletedBytes }), t.Aborted);
            await t.WriteEventAsync(null, new { status = "success", model = update == null ? (JsonElement?)null : JsonSerializer.SerializeToElement(update, AiModelUpdate.Json) });
        }
        catch (Exception ex) when (!t.Aborted.IsCancellationRequested) { await t.WriteEventAsync(null, new { error = ex.Message }); }
    }

    // The name of a model that is on this device and that this router answers for; otherwise the client is told, in the same words for a model that is hidden.
    private async Task<string?> HereAsync(string name, IAiServerTransport t)
    {
        if (name.Length == 0) { await OllamaError(t, "name is required", 400); return null; }
        var provider = _engine.Registry.Provider;
        if (await provider.ResolveAsync(name, t.Aborted) is { } known && Offers?.Invoke(known) != false && await provider.InstalledAsync(known, t.Aborted) != null) return known;
        await OllamaError(t, $"model '{name}' not found", 404);
        return null;
    }

    private async Task<bool> ModelChangesRefusedAsync(IAiServerTransport t)
    {
        if (!AllowModelChanges) { await OllamaError(t, "this server does not let clients download or delete models (AiApiRouter.AllowModelChanges is off)", 403); return true; }
        if (!_engine.Registry.Provider.CanChangeModels) { await OllamaError(t, "the models of this server are managed elsewhere: it cannot download or delete them", 501); return true; }
        return false;
    }

    // What Ollama's command line shows as ID when there is no file to name (it cuts 12 characters without looking, so it needs some).
    private static readonly string NoDigest = new('0', 64);

    private static object Details(AiModelInfo m) => new
    { parent_model = "", format = "gguf", family = m.Family, families = new[] { m.Family }, parameter_size = "", quantization_level = m.QuantizationLevel };

    // UTC with a Z: System.Text.Json writes the + of an offset as \u002B, which is the same string in JSON but which Go's time parser does not undo. Null = Go's zero time ("Never").
    private static string GoTime(DateTime? utc) => utc is { } at ? DateTime.SpecifyKind(at, DateTimeKind.Utc).ToString("o") : "0001-01-01T00:00:00Z";

    // The models this server answers for, each with its copy on this device (null when it has none).
    private async Task<List<(AiModelInfo Model, AiInstalledModel? Here)>> ServedAsync(CancellationToken ct)
    {
        var served = new List<(AiModelInfo, AiInstalledModel?)>();
        foreach (var m in await _engine.ListModelsAsync(ct))
        {
            var here = await _engine.Registry.Provider.InstalledAsync(m.Name, ct);
            if ((here != null || !InstalledModelsOnly) && Offers?.Invoke(m.Name) != false) served.Add((m, here));
        }
        return served;
    }

    // One model as this server answers for it, or null: unknown, not offered, or not on this device when only those count. Offers is asked with the name on the list, however the caller spells it.
    private async Task<AiModelInfo?> ServedAsync(string name, CancellationToken ct)
        => InstalledModelsOnly && await _engine.Registry.Provider.InstalledAsync(name, ct) == null || await _engine.ShowModelAsync(name, ct) is not { } model || Offers?.Invoke(model.Name) == false ? null : model;

    // A model that is there and that this router does not answer for. False for a name that nobody has.
    private async Task<bool> IsHiddenAsync(string? name, CancellationToken ct)
        => Offers != null && !string.IsNullOrEmpty(name) && await _engine.Registry.Provider.ResolveAsync(name, ct) is { } known && !Offers(known);

    // Chosen models only, so a name has to be looked up before anything else is done with it.
    private bool IsChoosy => InstalledModelsOnly || Offers != null;

    // Ollama's clients send "model", older ones "name", and its command line both, one of them empty.
    private static string ModelName(JsonElement req) => GetString(req, "model") is { Length: > 0 } model ? model : GetString(req, "name") ?? "";

    private async Task ApiShow(JsonElement req, IAiServerTransport t)
    {
        string name = ModelName(req);
        var m = await ServedAsync(name, t.Aborted);
        if (m == null) { await OllamaError(t, $"model '{name}' not found", 404); return; }

        var modelInfo = new Dictionary<string, object> { ["general.architecture"] = m.Family };
        if (m.ContextLength > 0) modelInfo[$"{m.Family}.context_length"] = m.ContextLength;

        await t.WriteJsonAsync(200, new
        {
            license = "",
            modelfile = $"# Modelfile for {m.Name}",
            parameters = "",
            template = "",
            details = Details(m),
            model_info = modelInfo,
            capabilities = m.Capabilities,
        });
    }

    // ── OpenAI: /v1/chat/completions ──
    private async Task V1ChatCompletions(JsonElement req, IAiServerTransport t)
    {
        string model = GetString(req, "model") ?? "";
        if (await ServedAsync(model, t.Aborted) == null)
        { await OpenAiError(t, $"model '{model}' not found", 404); return; }
        var messages = ParseMessages(req, "messages");
        bool stream = GetBool(req, "stream") ?? false;
        var options = ReadOpenAiOptions(req);
        if (SamplingError(options) is string samplingError) { await OpenAiError(t, samplingError, 400); return; }
        options.Stops = GetStringArray(req, "stop");
        if (FormatError(ReadFormat(req), options) is string formatError) { await OpenAiError(t, formatError, 400); return; }
        var tools = GetTools(req);
        string id = "chatcmpl-" + Guid.NewGuid().ToString("N")[..24];
        long created = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        var adapter = ReadChatAdapter(req);
        var request = new AiChatRequest { Model = model, Messages = messages, Options = options, ToolsJson = tools, KeepAs = KeepAsOf(req), Adapter = adapter?.NameOrPath, AdapterStrength = adapter?.Strength, ResumeFinalMessage = ReadResume(req), LongPrompt = AiLongPrompt.Refuse, Think = ReadThink(req) };

        if (!stream)
        {
            var res = await _engine.ChatAsync(request, t.Aborted);
            var message = new Dictionary<string, object?> { ["role"] = "assistant", ["content"] = res.ToolCalls.Count > 0 ? null : res.Text };
            if (res.Thinking != null) message["reasoning"] = res.Thinking;   // Ollama's name for it; OpenAI itself keeps it to itself
            if (res.ToolCalls.Count > 0) message["tool_calls"] = res.ToolCalls.Select((tc, ix) => new
                { id = OpenAiCallId(ix), type = "function", function = new { name = tc.Name, arguments = tc.ArgumentsJson } }).ToArray();
            string finish = res.ToolCalls.Count > 0 ? "tool_calls" : FinishReason(res);
            await t.WriteJsonAsync(200, new
            {
                id, @object = "chat.completion", created, model,
                choices = new[] { new { index = 0, message, finish_reason = finish } },
                usage = OpenAiUsage(res),
            });
            return;
        }

        // With tools too: a client that asked for a stream reads nothing at all from a JSON body (OpenAI's own library, 2.15.0). The engine holds the markup of a
        // tool call back from the text, and the calls come at the end, each whole in one chunk.
        // The stream starts when the engine has taken the request: until then the answer can still be a 400.
        await using var alive = new PulsingTransport(t, StreamPulse, quiet => quiet.WriteRawAsync(": still working\n\n"));
        t = alive;
        var start = Once(() => t.StartEventStreamAsync(AiEventStreamKind.Sse));
        alive.StartWithin(StreamStartsWithin, start);
        bool first = true;
        async Task Say(string kind, string text)
        {
            await start();
            var delta = first ? new Dictionary<string, string> { ["role"] = "assistant", [kind] = text } : new Dictionary<string, string> { [kind] = text };
            first = false;
            await t.WriteEventAsync(null, new { id, @object = "chat.completion.chunk", created, model, choices = new[] { new { index = 0, delta, finish_reason = (string?)null } } });
        }
        request.OnThinking = thought => Say("reasoning", thought);
        var res2 = await _engine.ChatStreamAsync(request, text => Say("content", text), start, t.Aborted);
        await start();
        foreach (var (tc, ix) in res2.ToolCalls.Select((tc, ix) => (tc, ix)))
        {
            var call = new { index = ix, id = OpenAiCallId(ix), type = "function", function = new { name = tc.Name, arguments = tc.ArgumentsJson } };
            object delta = first ? new { role = "assistant", content = (string?)null, tool_calls = new[] { call } } : new { tool_calls = new[] { call } };
            first = false;
            await t.WriteEventAsync(null, new { id, @object = "chat.completion.chunk", created, model, choices = new[] { new { index = 0, delta, finish_reason = (string?)null } } });
        }
        await t.WriteEventAsync(null, new { id, @object = "chat.completion.chunk", created, model, choices = new[] { new { index = 0, delta = new { }, finish_reason = res2.ToolCalls.Count > 0 ? "tool_calls" : FinishReason(res2) } } });
        if (WantsUsage(req)) await t.WriteEventAsync(null, new { id, @object = "chat.completion.chunk", created, model, choices = Array.Empty<object>(), usage = OpenAiUsage(res2) });
        await alive.DisposeAsync();
        await t.WriteRawAsync("data: [DONE]\n\n");
    }

    private static string OpenAiCallId(int index) => $"call_{index}_{Guid.NewGuid().ToString("N")[..8]}";

    private static object OpenAiUsage(AiChatResult r) => new { prompt_tokens = r.PromptTokens, completion_tokens = r.GeneratedTokens, total_tokens = r.PromptTokens + r.GeneratedTokens, prompt_tokens_details = new { cached_tokens = r.ReusedPromptTokens } };
    // OpenAI's prompt tokens have the reused ones in them, Anthropic's do not: there the prompt's length is the sum of the three
    private static object AnthropicUsage(AiChatResult r) => new { input_tokens = r.PromptTokens - r.ReusedPromptTokens, cache_creation_input_tokens = 0, cache_read_input_tokens = r.ReusedPromptTokens, output_tokens = r.GeneratedTokens };

    // stream_options.include_usage: a last chunk without choices has the token counts.
    private static bool WantsUsage(JsonElement req) =>
        req.TryGetProperty("stream_options", out var o) && o.ValueKind == JsonValueKind.Object && GetBool(o, "include_usage") == true;

    // ── Ollama native: /api/chat + /api/generate ──
    private async Task ApiChat(JsonElement req, IAiServerTransport t)
    {
        string model = GetString(req, "model") ?? "";
        var modelInfo = await ServedAsync(model, t.Aborted);
        if (modelInfo == null)
        { await OllamaError(t, $"model '{model}' not found", 404); return; }
        var messages = ParseMessages(req, "messages");
        if (messages.Count == 0) { await LoadOrUnload(req, model, "message", new { role = "assistant", content = "" }, t); return; }
        bool stream = GetBool(req, "stream") ?? true; // Ollama defaults to streaming
        var options = ReadOllamaOptions(req, modelInfo.DefaultOptionsJson);
        if (SamplingError(options) is string samplingError) { await OllamaError(t, samplingError, 400); return; }
        if (FormatError(ReadFormat(req), options) is string formatError) { await OllamaError(t, formatError, 400); return; }
        string created = GoTime(DateTime.UtcNow);
        var tools = GetTools(req);
        var adapter = ReadChatAdapter(req);
        bool refuse = GetBool(req, "truncate") == false   // Ollama's field: an error instead of a shortened conversation
            || options.Format != null && GetBool(req, "resume_final_message") == true;   // the model has to be loaded to know whether the text can go on in the form
        var request = new AiChatRequest { Model = model, Messages = messages, Options = options, ToolsJson = tools, KeepAs = KeepAsOf(req), Adapter = adapter?.NameOrPath, AdapterStrength = adapter?.Strength, ResumeFinalMessage = ReadResume(req), LongPrompt = refuse ? AiLongPrompt.Refuse : AiLongPrompt.DropOldest, Think = ReadThink(req) };

        // Ours: the question is still being typed. The chat before it and its pictures are read, and nothing is answered.
        if (GetBool(req, "ahead") == true)
        {
            var read = await _engine.ReadAheadAsync(request, t.Aborted);
            await t.WriteJsonAsync(200, new { model, created_at = created, message = OllamaMessage("", null), done = true, done_reason = "ahead", prompt_eval_count = read.PromptTokens, ahead = new { pictures = read.Pictures, read = read.ReadTokens, stopped = read.Stopped } });
            return;
        }

        static string DoneReason(AiChatResult r) => r.ToolCalls.Count > 0 ? "stop" : OllamaDone(r);
        static object[] Calls(AiChatResult r) => r.ToolCalls.Select(tc => (object)new { function = new { name = tc.Name, arguments = ParseJsonOrEmpty(tc.ArgumentsJson) } }).ToArray();

        if (!stream)
        {
            var res = await _engine.ChatAsync(request, t.Aborted);
            // A tool call empties content (Ollama shape): the raw markup must not leak as visible text.
            var message = OllamaMessage(res.ToolCalls.Count > 0 ? "" : res.Text, res.Thinking);
            if (res.ToolCalls.Count > 0) message["tool_calls"] = Calls(res);
            await t.WriteJsonAsync(200, OllamaDoneFrame(model, created, "message", message, res, DoneReason(res)));
            return;
        }

        // With tools too, word by word: the engine holds the markup of a tool call back from the text, and the calls come in a message of their own before the last one.

        var start = Once(() => t.StartEventStreamAsync(AiEventStreamKind.Ndjson));
        request.OnThinking = async thought =>
        {
            await start();
            await t.WriteEventAsync(null, new { model, created_at = created, message = OllamaMessage("", thought), done = false });
        };
        if (!refuse) await start();   // nothing left to refuse: the client hears from us while the model loads
        var res2 = await _engine.ChatStreamAsync(request, async delta =>
        {
            await start();
            await t.WriteEventAsync(null, new { model, created_at = created, message = new { role = "assistant", content = delta }, done = false });
        }, start, t.Aborted);
        await start();
        if (res2.ToolCalls.Count > 0) await t.WriteEventAsync(null, new { model, created_at = created, message = new { role = "assistant", content = "", tool_calls = Calls(res2) }, done = false });
        await t.WriteEventAsync(null, OllamaDoneFrame(model, created, "message", new { role = "assistant", content = "" }, res2, DoneReason(res2)));
    }

    // "thinking" only where there is some, as Ollama sends it: older clients do not know the field.
    private static Dictionary<string, object?> OllamaMessage(string content, string? thinking)
    {
        var message = new Dictionary<string, object?> { ["role"] = "assistant", ["content"] = content };
        if (thinking != null) message["thinking"] = thinking;
        return message;
    }

    /// <summary>
    /// Whether the model is to reason first: Ollama's <c>think</c> (true, false or a level), OpenAI's <c>reasoning_effort</c> or <c>reasoning.effort</c>, Anthropic's
    /// <c>thinking.type</c>. Null when the request does not say. A level counts as yes: the models here know no levels. A model that cannot reason just answers.
    /// </summary>
    private static bool? ReadThink(JsonElement req)
    {
        static bool? Level(string? level) => level is null or "" ? null : level is not ("none" or "off" or "false");
        if (req.TryGetProperty("think", out var think) && think.ValueKind is JsonValueKind.True or JsonValueKind.False or JsonValueKind.String)
            return think.ValueKind == JsonValueKind.String ? Level(think.GetString()) : think.GetBoolean();
        if (req.TryGetProperty("thinking", out var thinking) && thinking.ValueKind == JsonValueKind.Object)
            return GetString(thinking, "type") switch { "enabled" or "adaptive" => true, "disabled" => false, _ => null };
        return Level(GetString(req, "reasoning_effort") ?? (req.TryGetProperty("reasoning", out var r) && r.ValueKind == JsonValueKind.Object ? GetString(r, "effort") : null));
    }

    /// <summary>
    /// The form of the answer that a request asks for: Ollama's <c>format</c> ("json" or a schema), OpenAI's <c>response_format</c> and, in /v1/responses, <c>text.format</c>
    /// (<c>json_object</c>, <c>json_schema</c>), Anthropic's <c>output_config.format</c>. Undefined when the request does not say.
    /// </summary>
    private static JsonElement ReadFormat(JsonElement req)
    {
        static JsonElement In(JsonElement of, string name) => of.ValueKind == JsonValueKind.Object && of.TryGetProperty(name, out var value) ? value : default;
        foreach (var given in new[] { In(req, "format"), In(req, "response_format"), In(In(req, "text"), "format"), In(In(req, "output_config"), "format"), In(req, "output_format") })
            if (given.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null)) return given;
        return default;
    }

    /// <summary>Null when the form can be held to (<see cref="AiGenerationOptions.Format"/>), else what is wrong with it.</summary>
    private static string? FormatError(JsonElement given, AiGenerationOptions options)
    {
        if (given.ValueKind == JsonValueKind.Undefined) return null;
        if (given.ValueKind == JsonValueKind.String)
        {
            if (given.GetString() is "" or "text") return null;
            if (given.GetString() != "json") return $"format '{given.GetString()}' is not supported: \"json\" or a JSON schema";
            options.Format = "json";
            return null;
        }
        var schema = given;
        if (given.ValueKind == JsonValueKind.Object && given.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String)
            switch (type.GetString())
            {
                case "text": return null;
                case "json_object": options.Format = "json"; return null;
                case "json_schema":
                    if (given.TryGetProperty("json_schema", out var named)) schema = named;     // /v1/chat/completions has one more level
                    if (schema.ValueKind != JsonValueKind.Object || !schema.TryGetProperty("schema", out schema)) return "the format 'json_schema' has no 'schema'";
                    break;
            }
        try { _ = new Json.JsonRules(schema); }
        catch (Json.JsonSchemaException e) { return e.Message; }
        options.Format = schema.GetRawText();
        return null;
    }

    private async Task ApiGenerate(JsonElement req, IAiServerTransport t)
    {
        string model = GetString(req, "model") ?? "";
        var modelInfo = await ServedAsync(model, t.Aborted);
        if (modelInfo == null)
        { await OllamaError(t, $"model '{model}' not found", 404); return; }
        string prompt = GetString(req, "prompt") ?? "";
        if (prompt.Length == 0) { await LoadOrUnload(req, model, "response", "", t); return; }
        bool stream = GetBool(req, "stream") ?? true;
        var options = ReadOllamaOptions(req, modelInfo.DefaultOptionsJson);
        if (SamplingError(options) is string samplingError) { await OllamaError(t, samplingError, 400); return; }
        if (FormatError(ReadFormat(req), options) is string formatError) { await OllamaError(t, formatError, 400); return; }
        string created = GoTime(DateTime.UtcNow);
        var adapter = ReadChatAdapter(req);
        var request = new AiChatRequest
        {
            Model = model,
            Messages = GetString(req, "system") is { Length: > 0 } system ? [new AiChatMessage("system", system), new AiChatMessage("user", prompt) { Pictures = PicturesOf(req) }] : [new AiChatMessage("user", prompt) { Pictures = PicturesOf(req) }],
            Options = options, KeepAs = KeepAsOf(req), Adapter = adapter?.NameOrPath, AdapterStrength = adapter?.Strength, Think = ReadThink(req),
            OnThinking = stream ? async thought => await t.WriteEventAsync(null, new { model, created_at = created, response = "", thinking = thought, done = false }) : null,
        };

        if (!stream)
        {
            var res = await _engine.ChatAsync(request, t.Aborted);
            var whole = OllamaDoneFrame(model, created, "response", res.Text, res, OllamaDone(res));
            if (res.Thinking != null) whole["thinking"] = res.Thinking;
            await t.WriteJsonAsync(200, whole);
            return;
        }
        await t.StartEventStreamAsync(AiEventStreamKind.Ndjson);
        var res2 = await _engine.ChatStreamAsync(request, async delta =>
            await t.WriteEventAsync(null, new { model, created_at = created, response = delta, done = false }),
            t.Aborted);
        await t.WriteEventAsync(null, OllamaDoneFrame(model, created, "response", "", res2, OllamaDone(res2)));
    }

    private static bool IsUnload(JsonElement req) => req.TryGetProperty("keep_alive", out var keep) && (keep.ValueKind == JsonValueKind.Number ? keep.GetDouble() == 0
        : keep.ValueKind == JsonValueKind.String && keep.GetString() is "0" or "0s" or "0m" or "0h" or "0ms");

    // A chat or a generate without anything to answer is how Ollama's clients load a model ahead of time or, with keep_alive 0, let go of it
    // ("ollama run" sends the one before its first question, "ollama stop" and "ollama rm" the other). Nothing is generated.
    private async Task LoadOrUnload(JsonElement req, string model, string bodyKey, object body, IAiServerTransport t)
    {
        bool unload = IsUnload(req);
        if (unload) await _engine.Registry.EvictAsync(model, t.Aborted);
        else await (await _engine.Registry.AcquireAsync(model, t.Aborted)).DisposeAsync();
        await t.WriteJsonAsync(200, new Dictionary<string, object?>
        { ["model"] = model, ["created_at"] = GoTime(DateTime.UtcNow), [bodyKey] = body, ["done"] = true, ["done_reason"] = unload ? "unload" : "load" });
    }

    // ── Anthropic Messages: /v1/messages (+count_tokens) - Claude CLI ──
    private async Task V1CountTokens(JsonElement req, IAiServerTransport t)
    {
        string model = GetString(req, "model") ?? "";
        if (IsChoosy && await ServedAsync(model, t.Aborted) == null) { await AnthropicError(t, $"model '{model}' not found", 404); return; }
        var messages = AnthropicMessages(req);
        int n = await _engine.CountTokensAsync(model, messages, AnthropicTools(req) is { Count: > 0 } tools ? tools : null, t.Aborted);
        await t.WriteJsonAsync(200, new { input_tokens = n });
    }

    private async Task V1Messages(JsonElement req, IAiServerTransport t)
    {
        string model = GetString(req, "model") ?? "";
        if (await ServedAsync(model, t.Aborted) == null)
        { await AnthropicError(t, $"model '{model}' not found", 404); return; }
        var messages = AnthropicMessages(req);
        bool stream = GetBool(req, "stream") ?? false;
        var options = ReadAnthropicOptions(req);
        options.Stops = GetStringArray(req, "stop_sequences");
        if (FormatError(ReadFormat(req), options) is string formatError) { await AnthropicError(t, formatError, 400); return; }
        var tools = AnthropicTools(req);
        string id = "msg_" + Guid.NewGuid().ToString("N")[..24];
        var adapter = ReadChatAdapter(req);
        var request = new AiChatRequest { Model = model, Messages = messages, Options = options, ToolsJson = tools, KeepAs = KeepAsOf(req), Adapter = adapter?.NameOrPath, AdapterStrength = adapter?.Strength, ResumeFinalMessage = ReadResume(req), LongPrompt = AiLongPrompt.Refuse, Think = ReadThink(req) };

        if (!stream)
        {
            var res = await _engine.ChatAsync(request, t.Aborted);
            bool hasTool = res.ToolCalls.Count > 0;
            var content = new List<object>();
            if (res.Thinking != null) content.Add(new { type = "thinking", thinking = res.Thinking, signature = "" });
            if (!hasTool) content.Add(new { type = "text", text = res.Text });
            else if (res.TextWithoutToolCalls.Length > 0) content.Add(new { type = "text", text = res.TextWithoutToolCalls });
            foreach (var tc in res.ToolCalls)
                content.Add(new { type = "tool_use", id = "toolu_" + Guid.NewGuid().ToString("N")[..20], name = tc.Name, input = ParseJsonOrEmpty(tc.ArgumentsJson) });
            await t.WriteJsonAsync(200, new
            {
                id, type = "message", role = "assistant", model,
                content, stop_reason = hasTool ? "tool_use" : AnthropicStop(res), stop_sequence = (string?)null,
                usage = AnthropicUsage(res),
            });
            return;
        }

        // Streaming (Claude CLI times out on buffered silence): text deltas stream live - the engine
        // holds back tool markup when tools are present - and tool_use blocks emit at the end.
        // Streaming also makes a client disconnect ABORT generation (the event write throws).
        // It starts when the engine has taken the request. Until then the answer can still be a 400, after which Claude Code compacts the conversation.
        await using var alive = new PulsingTransport(t, StreamPulse, quiet => quiet.WriteEventAsync("ping", new { type = "ping" }));
        t = alive;
        // One block after the other: the reasoning if there is any, the text, the calls.
        var (block, open) = (-1, (string?)null);
        async Task Close() { if (open != null) await t.WriteEventAsync("content_block_stop", new { type = "content_block_stop", index = block }); open = null; }
        async Task Open(string kind)
        {
            if (open == kind) return;
            await Close();
            (block, open) = (block + 1, kind);
            await t.WriteEventAsync("content_block_start", new { type = "content_block_start", index = block, content_block = kind == "text" ? (object)new { type = "text", text = "" } : new { type = "thinking", thinking = "", signature = "" } });
        }
        var start = Once(async () =>
        {
            await t.StartEventStreamAsync(AiEventStreamKind.Sse);
            await t.WriteEventAsync("message_start", new { type = "message_start", message = new { id, type = "message", role = "assistant", model, content = Array.Empty<object>(), stop_reason = (string?)null, stop_sequence = (string?)null, usage = new { input_tokens = 0, output_tokens = 1 } } });
            if (request.Think != true) await Open("text");
        });
        alive.StartWithin(StreamStartsWithin, start);
        request.OnThinking = async thought =>
        {
            await start();
            await Open("thinking");
            await t.WriteEventAsync("content_block_delta", new { type = "content_block_delta", index = block, delta = new { type = "thinking_delta", thinking = thought } });
        };
        var sres = await _engine.ChatStreamAsync(request, async delta =>
        {
            await start();
            await Open("text");
            await t.WriteEventAsync("content_block_delta", new { type = "content_block_delta", index = block, delta = new { type = "text_delta", text = delta } });
        }, start, t.Aborted);
        await start();
        if (open != "text" && sres.ToolCalls.Count == 0) await Open("text"); // an empty answer is one too
        await Close();

        int bi = block + 1;
        foreach (var tc in sres.ToolCalls)
        {
            await t.WriteEventAsync("content_block_start", new { type = "content_block_start", index = bi, content_block = new { type = "tool_use", id = "toolu_" + Guid.NewGuid().ToString("N")[..20], name = tc.Name, input = new { } } });
            await t.WriteEventAsync("content_block_delta", new { type = "content_block_delta", index = bi, delta = new { type = "input_json_delta", partial_json = tc.ArgumentsJson } });
            await t.WriteEventAsync("content_block_stop", new { type = "content_block_stop", index = bi });
            bi++;
        }
        await t.WriteEventAsync("message_delta", new { type = "message_delta", delta = new { stop_reason = sres.ToolCalls.Count > 0 ? "tool_use" : AnthropicStop(sres), stop_sequence = (string?)null }, usage = AnthropicUsage(sres) });     // message_start comes before anything is counted; these are the numbers that count
        await alive.DisposeAsync();
        await t.WriteEventAsync("message_stop", new { type = "message_stop" });
    }

    // The stream's beginning, which the engine asks for when it has taken the request, and the first delta if there was no prompt (AiChatEngine.ChatStreamAsync).
    // A timer may ask for it at the same time (PulsingTransport.StartWithin): each caller waits until it is written.
    private static Func<Task> Once(Func<Task> action)
    {
        var begun = new Lazy<Task>(action);
        return () => begun.Value;
    }

    // ── Request parsing (protocol JSON → contracts) ──
    private static string? GetString(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    private static bool? GetBool(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) && (v.ValueKind == JsonValueKind.True || v.ValueKind == JsonValueKind.False) ? v.GetBoolean() : null;
    // Some programs write a whole number as 8.0, or one far beyond an int for "no limit": GetInt32 throws at both.
    private static int? GetInt(JsonElement e, string name)
        => !e.TryGetProperty(name, out var v) || v.ValueKind != JsonValueKind.Number ? null : v.TryGetInt32(out int whole) ? whole : (int)Math.Clamp(v.GetDouble(), int.MinValue, int.MaxValue);
    private static float? GetFloat(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetSingle() : null;
    private static string[]? GetStringArray(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var v)) return null;
        if (v.ValueKind == JsonValueKind.String) return new[] { v.GetString()! };
        if (v.ValueKind == JsonValueKind.Array) return v.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToArray();
        return null;
    }

    // An empty list when the request rules tools out: "tool_choice": "none" (OpenAI), { "type": "none" } (Anthropic)
    private static List<string>? GetTools(JsonElement req)
    {
        if (RulesToolsOut(req)) return [];
        if (!req.TryGetProperty("tools", out var tl) || tl.ValueKind != JsonValueKind.Array || tl.GetArrayLength() == 0) return null;
        var list = new List<string>();
        foreach (var tool in tl.EnumerateArray()) list.Add(tool.GetRawText());
        return list;
    }

    private static bool RulesToolsOut(JsonElement req) => (GetString(req, "tool_choice") ?? (req.TryGetProperty("tool_choice", out var choice) && choice.ValueKind == JsonValueKind.Object ? GetString(choice, "type") : null)) == "none";

    /// <summary>
    /// The tools of an Anthropic request in the form that the models' templates read: <c>{ name, input_schema }</c> becomes <c>{ type: "function", function: { name, parameters } }</c>. As they came, a template
    /// found no parameters (Inkling 2 was told <c>"parameters":{}</c>), or did not take the tools at all, and the model got a general text about tools in place of its own (Gemma 4).
    /// </summary>
    private static List<string>? AnthropicTools(JsonElement req) => GetTools(req)?.ConvertAll(json =>
    {
        using var given = JsonDocument.Parse(json);
        var tool = given.RootElement;
        if (tool.ValueKind != JsonValueKind.Object || tool.TryGetProperty("function", out _)) return json;
        return ChatTool(tool, tool.TryGetProperty("input_schema", out _) ? "input_schema" : "parameters");
    });

    private static JsonElement ParseJsonOrEmpty(string json)
    {
        try { using var d = JsonDocument.Parse(json); return d.RootElement.Clone(); }
        catch { using var d = JsonDocument.Parse("{}"); return d.RootElement.Clone(); }
    }

    // messages[] → AiChatMessage list. Anthropic content can be block arrays; assistant tool_calls and
    // role:"tool" results are rendered back into <tool_call>/<tool_response> markup (ChatML round-trip).
    // Anthropic's "system" is a string or a list of text blocks (Claude Code always sends a list), and it may add messages with the role system. Those before the
    // first answer belong to the same instructions: models know one system message, at the start, and a question they are to answer comes last.
    private static List<AiChatMessage> AnthropicMessages(JsonElement req)
    {
        return WithInstructions(ParseMessages(req, "messages"), req.TryGetProperty("system", out var s) ? ExtractContent(s) : "");
    }

    private static List<AiChatMessage> WithInstructions(List<AiChatMessage> messages, string instructions)
    {
        int answer = messages.FindIndex(m => m.Role == "assistant");
        var early = messages.Take(answer < 0 ? messages.Count : answer).Where(m => m.Role == "system").ToList();
        messages.RemoveAll(m => early.Any(e => ReferenceEquals(e, m)));
        var system = string.Join("\n\n", early.Select(m => m.Content).Prepend(instructions).Where(text => text.Length > 0));
        if (system.Length > 0) messages.Insert(0, new AiChatMessage("system", system));
        return messages;
    }

    private static List<AiChatMessage> ParseMessages(JsonElement req, string name)
    {
        var list = new List<AiChatMessage>();
        if (req.TryGetProperty(name, out var msgs) && msgs.ValueKind == JsonValueKind.Array)
        {
            foreach (var m in msgs.EnumerateArray())
            {
                string role = m.TryGetProperty("role", out var r) ? r.GetString() ?? "user" : "user";
                string content = m.TryGetProperty("content", out var c) ? ExtractContent(c) : "";

                if (role == "assistant" && m.TryGetProperty("tool_calls", out var tcs) && tcs.ValueKind == JsonValueKind.Array)
                {
                    var sb = new StringBuilder(content);
                    foreach (var tc in tcs.EnumerateArray())
                    {
                        if (!tc.TryGetProperty("function", out var fn)) continue;
                        string fname = fn.TryGetProperty("name", out var nn) ? nn.GetString() ?? "" : "";
                        string fargs = fn.TryGetProperty("arguments", out var aa)
                            ? (aa.ValueKind == JsonValueKind.String ? aa.GetString() ?? "{}" : aa.GetRawText())
                            : "{}";
                        sb.Append($"\n<tool_call>\n{{\"name\": \"{fname}\", \"arguments\": {fargs}}}\n</tool_call>");
                    }
                    content = sb.ToString();
                }
                if (role == "tool")
                {
                    content = $"<tool_response>\n{content}\n</tool_response>";
                    role = "user";
                }
                list.Add(new AiChatMessage(role, content) { Pictures = PicturesOf(m) });
            }
        }
        return list;
    }

    /// <summary>
    /// The pictures of a message in each protocol's form: Ollama's <c>images</c> (base64), OpenAI's <c>image_url</c> and <c>input_image</c>, Anthropic's <c>image</c>, also inside the result of a tool. In the place of the data
    /// can stand the id of a picture that was sent before (<see cref="AiChatPicture.Id"/>). Nothing is fetched from an address: a stranger could have the server ask for anything in its network.
    /// </summary>
    private static List<AiChatPicture>? PicturesOf(JsonElement message)
    {
        List<AiChatPicture>? found = null;
        if (message.TryGetProperty("images", out var images) && images.ValueKind == JsonValueKind.Array)
            foreach (var image in images.EnumerateArray()) Add(image.ValueKind == JsonValueKind.String ? image.GetString() : null);
        if (message.TryGetProperty("content", out var content)) Blocks(content);
        return found;

        void Blocks(JsonElement blocks)
        {
            if (blocks.ValueKind != JsonValueKind.Array) return;
            foreach (var block in blocks.EnumerateArray())
            {
                if (block.ValueKind != JsonValueKind.Object) continue;
                switch (GetString(block, "type"))
                {
                    case "image_url" or "input_image":
                        Add(block.TryGetProperty("image_url", out var url) && url.ValueKind == JsonValueKind.Object ? GetString(url, "url") : GetString(block, "image_url"));
                        break;
                    case "image":
                        Add(block.TryGetProperty("source", out var source) && source.ValueKind == JsonValueKind.Object ? GetString(source, "data") ?? GetString(source, "url") : null);
                        break;
                    case "tool_result":
                        if (block.TryGetProperty("content", out var inside)) Blocks(inside);
                        break;
                }
            }
        }

        void Add(string? text)
        {
            if (string.IsNullOrEmpty(text)) throw new AiPictureException("a picture of the chat has no data: send it as base64 or as a data URL");
            if (text.StartsWith("http:", StringComparison.OrdinalIgnoreCase) || text.StartsWith("https:", StringComparison.OrdinalIgnoreCase)) throw new AiPictureException("pictures are not fetched from an address: send them as data URLs");
            if (AiChatPicture.IsId(text)) { (found ??= []).Add(AiChatPicture.FromId(text)); return; }
            try { (found ??= []).Add(AiChatPicture.FromFile(Convert.FromBase64String(text.StartsWith("data:", StringComparison.Ordinal) ? text[(text.IndexOf(',') + 1)..] : text))); }
            catch (FormatException) { throw new AiPictureException("a picture of the chat is no valid base64"); }
        }
    }

    private static string ExtractContent(JsonElement c)
    {
        if (c.ValueKind == JsonValueKind.String) return c.GetString() ?? "";
        if (c.ValueKind == JsonValueKind.Array) // OpenAI/Anthropic content blocks
        {
            var sb = new StringBuilder();
            foreach (var block in c.EnumerateArray())
            {
                string btype = block.TryGetProperty("type", out var bt) ? bt.GetString() ?? "" : "";
                if (btype == "tool_use")
                {
                    string nm = block.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                    string inp = block.TryGetProperty("input", out var ip) ? ip.GetRawText() : "{}";
                    sb.Append($"\n<tool_call>\n{{\"name\": \"{nm}\", \"arguments\": {inp}}}\n</tool_call>");
                }
                else if (btype == "tool_result")
                {
                    string rc = block.TryGetProperty("content", out var cc)
                        ? (cc.ValueKind == JsonValueKind.String ? cc.GetString() ?? "" : ExtractContent(cc)) : "";
                    sb.Append($"<tool_response>\n{rc}\n</tool_response>");
                }
                else if (block.TryGetProperty("text", out var tx) && tx.ValueKind == JsonValueKind.String)
                {
                    if (sb.Length > 0 && sb[^1] != '\n') sb.Append('\n');   // blocks are paragraphs: "...</note>" and "Name a planet" are not one word
                    sb.Append(tx.GetString());
                }
            }
            return sb.ToString();
        }
        return "";
    }

    private AiGenerationOptions ReadOpenAiOptions(JsonElement req)
    {
        var o = new AiGenerationOptions { MaxOutputTokens = GetInt(req, "max_tokens") ?? GetInt(req, "max_completion_tokens") ?? _engine.DefaultOutputTokens };
        ApplySampling(o, GetFloat(req, "temperature"), GetFloat(req, "top_p"), null, GetInt(req, "seed"));
        // presence_penalty is OpenAI's own field; min_p is not, but vLLM and llama.cpp accept it in OpenAI requests too
        if (GetFloat(req, "presence_penalty") is float pp) o.PresencePenalty = pp;
        if (GetFloat(req, "min_p") is float mp) o.MinP = mp;
        return o;
    }
    private AiGenerationOptions ReadAnthropicOptions(JsonElement req)
    {
        var o = new AiGenerationOptions { MaxOutputTokens = GetInt(req, "max_tokens") ?? _engine.DefaultOutputTokens };
        ApplySampling(o, GetFloat(req, "temperature"), GetFloat(req, "top_p"), GetInt(req, "top_k"), null);
        return o;
    }
    /// <summary>
    /// Ollama's options as Ollama resolves them: its defaults (api/types.go DefaultOptions: temperature 0.8, top_k 40, top_p 0.9,
    /// repeat_penalty 1.0, repeat_last_n 64, min_p and presence_penalty 0, a random seed), then the model's own PARAMETERs
    /// (<paramref name="modelDefaultsJson"/>, its params layer: qwen3 sets temperature 0.6, top_k 20, top_p 0.95), then the
    /// request's <c>options</c>. A client that sends no options samples as it would on Ollama; it was greedy before (1.5.3).
    /// </summary>
    private AiGenerationOptions ReadOllamaOptions(JsonElement req, string? modelDefaultsJson)
    {
        float temperature = 0.8f, topP = 0.9f, repeatPenalty = 1.0f, minP = 0f, presence = 0f;
        int topK = 40, repeatLastN = 64;
        int? seed = null, numPredict = null;
        void Apply(JsonElement opt)
        {
            if (GetFloat(opt, "temperature") is float tv) temperature = tv;
            if (GetFloat(opt, "top_p") is float tp) topP = tp;
            if (GetInt(opt, "top_k") is int tk) topK = tk;
            if (GetFloat(opt, "repeat_penalty") is float rp && rp > 0) repeatPenalty = rp;
            if (GetFloat(opt, "min_p") is float mp) minP = mp;
            if (GetFloat(opt, "presence_penalty") is float pp) presence = pp;
            if (GetInt(opt, "repeat_last_n") is int n) repeatLastN = n;
            if (GetInt(opt, "seed") is int sd) seed = sd >= 0 ? sd : null;   // Ollama: a negative seed = a random one
            if (GetInt(opt, "num_predict") is int np) numPredict = np;
        }
        if (!string.IsNullOrEmpty(modelDefaultsJson))
        {
            try
            {
                using var defaults = JsonDocument.Parse(modelDefaultsJson);
                if (defaults.RootElement.ValueKind == JsonValueKind.Object) Apply(defaults.RootElement);
            }
            catch (JsonException) { /* an unreadable params layer: Ollama's defaults stand */ }
        }
        if (req.TryGetProperty("options", out var opt) && opt.ValueKind == JsonValueKind.Object) Apply(opt);

        // num_predict < 0 is Ollama's "until the model stops" (-1) or "fill the context" (-2): the server's own cap applies
        var o = new AiGenerationOptions { MaxOutputTokens = numPredict switch { null or 0 => _engine.DefaultOutputTokens, < 0 => int.MaxValue, int cap => cap } };
        ApplySampling(o, temperature, topP, topK, seed);
        o.RepetitionPenalty = repeatPenalty;
        o.MinP = minP;
        o.PresencePenalty = presence;
        o.RepeatLastN = repeatLastN;
        return o;
    }

    /// <summary>Null when the sampling options are usable, else what is wrong (sent back as a 400, never silently corrected).</summary>
    private static string? SamplingError(AiGenerationOptions o)
    {
        if (!(o.MinP >= 0f && o.MinP <= 1f)) return $"min_p must be in [0, 1], got {o.MinP}";
        if (!float.IsFinite(o.PresencePenalty)) return "presence_penalty must be a finite number";
        if (o.RepeatLastN is int n && n < 0) return $"repeat_last_n must be >= 0, got {n}";
        return null;
    }
    private static void ApplySampling(AiGenerationOptions o, float? temp, float? topP, int? topK, int? seed)
    {
        if (seed is int s) o.Seed = s;
        if (temp is float tv && tv > 0)
        {
            o.Temperature = tv;
            // top_p is kept with top_k too: Ollama applies both, and the engine does where the model's engine can (ToConfig)
            o.TopP = topP ?? 1.0f;
            if (topK is int k && k > 0) { o.Strategy = "top_k"; o.TopK = k; }
            else o.Strategy = "top_p";
        }
        else o.Strategy = "greedy";
    }

    /// <summary>
    /// POST /api/transcribe - speech to text. Body: <c>{ samples: number[], sample_rate: int, language?: "en", times?: true, model?: "whisper-tiny" }</c>, mono
    /// PCM in [-1, 1]. Responds <c>{ text, model, inference_ms, segments }</c>; the last is <c>[{ start, end, text }]</c> in seconds where <c>times</c> asked for it.
    /// </summary>
    /// <remarks>
    /// ⚠️ PCM as a JSON number array is deliberately the FIRST cut, not the end state: it is the simplest
    /// thing that works over both transports (HTTP and the worker MessagePort) and lets the speech loop be
    /// gated end to end. It is also the WRONG shape for real audio - 30 s at 16 kHz is 480,000 numbers, and
    /// JSON-encoding that violates the standing "bulk bytes stay out of the .NET heap" rule. The follow-up
    /// is a binary frame (or a transferred Float32Array on the worker port); the route and the engine do not
    /// change when that lands.
    /// </remarks>
    private async Task ApiTranscribe(JsonElement body, IAiServerTransport t)
    {
        if (!body.TryGetProperty("samples", out var samplesEl) || samplesEl.ValueKind != JsonValueKind.Array)
        {
            await t.WriteJsonAsync(400, new { error = "body needs a 'samples' array of mono PCM in [-1,1]" });
            return;
        }
        var sampleRate = body.TryGetProperty("sample_rate", out var srEl) && srEl.TryGetInt32(out var sr)
            ? sr : 16000;

        var samples = new float[samplesEl.GetArrayLength()];
        var i = 0;
        foreach (var v in samplesEl.EnumerateArray()) samples[i++] = (float)v.GetDouble();

        if (samples.Length == 0)
        {
            await t.WriteJsonAsync(400, new { error = "'samples' was empty" });
            return;
        }

        try
        {
            var options = new AiTranscribeOptions
            {
                Language = body.TryGetProperty("language", out var spoken) && spoken.ValueKind == JsonValueKind.String ? spoken.GetString() : null,
                Times = body.TryGetProperty("times", out var times) && times.ValueKind == JsonValueKind.True,
                Model = body.TryGetProperty("model", out var named) && named.ValueKind == JsonValueKind.String ? named.GetString() : null,
            };
            await t.WriteJsonAsync(200, (await Speech!.TranscribeAsync(samples, sampleRate, options, t.Aborted).ConfigureAwait(false)).Wire(options.Times));
        }
        catch (AiUnknownModelException ex) { await t.WriteJsonAsync(404, new { error = ex.Message }); }
        catch (Exception ex)
        {
            // Report the failure rather than an empty transcript: "" is indistinguishable from silence, and
            // a caller cannot tell a broken model from a quiet microphone.
            // ⚠️ Include the STACK. A bare "NullReferenceException: Arg_NullReferenceException" names nothing
            // - it cost a round trip of guessing before this was added. The frames are what identify the
            // failing call, and this runs in a worker whose exceptions are not otherwise visible.
            await t.WriteJsonAsync(500, new
            {
                error = $"{ex.GetType().Name}: {ex.Message}",
                detail = ex.ToString().Length > 2000 ? ex.ToString()[..2000] : ex.ToString(),
            });
        }
    }

    /// <summary>
    /// POST /api/warm - make model kinds resident NOW. Body: <c>{ kinds: ["vad","speech","voice"] }</c>.
    /// Responds <c>{ warmed: [...], failed: [{ kind, error, stopped? }] }</c>; stopped = true: a chat's message came before the model was ready, and goes first.
    /// </summary>
    /// <remarks>
    /// <para>
    /// ⚠️ WHY. A hands-free conversation loads three models, and lazily it loads each one INSIDE the turn
    /// that needs it - so the user's first sentence is followed by a recogniser download, and the first
    /// reply by a voice download. MEASURED in the demo: the first spoken reply cost <b>88.7 s</b>, nearly
    /// all of it a cold ZipVoice load (two int8 graphs plus a 54 MB vocoder pulled out of a remote
    /// archive), and it happened after the text answer was already on screen. The work is the same either
    /// way; what changes is WHEN. Warming while the microphone is open spends it during the seconds the
    /// user is talking anyway.
    /// </para>
    /// <para>
    /// ⚠️ Partial success is REPORTED, not thrown. Warming is an optimisation - a kind that fails to warm
    /// must still be attempted lazily by its own route later, and turning the conversation off because a
    /// preload failed would be worse than the delay it avoids.
    /// </para>
    /// </remarks>
    private async Task ApiWarm(JsonElement body, IAiServerTransport t)
    {
        var kinds = GetStringArray(body, "kinds") ?? System.Array.Empty<string>();
        if (kinds.Length == 0) kinds = new[] { "vad", "speech", "voice" };

        var warmed = new List<string>();
        var failed = new List<object>();
        foreach (var kind in kinds)
        {
            try
            {
                switch (kind.ToLowerInvariant())
                {
                    case "vad" when Vad != null: await Vad.EnsureReadyAsync(t.Aborted); warmed.Add("vad"); break;
                    case "speech" when Speech != null: await Speech.EnsureReadyAsync(t.Aborted); warmed.Add("speech"); break;
                    case "voice" when Voice != null: await Voice.EnsureReadyAsync(t.Aborted); warmed.Add("voice"); break;
                    // ⚠️ "chat" needs a MODEL, unlike the other three - each of those owns exactly one.
                    // Body: { kinds: ["chat"], model: "...", system?, tools?, think? }, the last three as the chat's requests will have them. Without a model there is nothing to warm and
                    // saying so beats silently warming whatever happens to be resident.
                    case "chat":
                    {
                        var model = GetString(body, "model");
                        if (string.IsNullOrWhiteSpace(model))
                            failed.Add(new { kind, error = "warming \"chat\" requires a \"model\" in the body" });
                        else if (IsChoosy && await ServedAsync(model, t.Aborted) == null)
                            failed.Add(new { kind, error = $"model '{model}' not found" });
                        else if (await _engine.EnsureReadyAsync(model, GetString(body, "system"), GetTools(body), ReadThink(body), t.Aborted)) warmed.Add("chat");
                        else failed.Add(new { kind, stopped = true, error = "a message came first and stopped it" });
                        break;
                    }
                    default: failed.Add(new { kind, error = "no such engine on this server" }); break;
                }
            }
            catch (Exception ex)
            {
                failed.Add(new { kind, error = $"{ex.GetType().Name}: {ex.Message}" });
            }
        }

        await t.WriteJsonAsync(200, new { warmed = warmed.ToArray(), failed = failed.ToArray() });
    }

    /// <summary>
    /// POST /api/vad - where an utterance starts and stops. Body:
    /// <c>{ samples: number[], reset?: bool, flush?: bool }</c>, mono PCM at 16 kHz continuing the stream
    /// fed so far. Responds
    /// <c>{ speech_active, probability, spans: [{ start, length }], frame_ms, mean_frame_ms, model }</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// ⚠️ <b>Spans, not samples.</b> A closed utterance comes back as offsets into the CALLER'S stream, not
    /// as audio. The caller already holds every sample it sent; returning a 20 s utterance as a JSON number
    /// array would be 320,000 numbers to express what two integers say. This is the one audio route that
    /// does not have the "wrong shape for bulk audio" caveat the others carry, and it is deliberate.
    /// </para>
    /// <para>
    /// ⚠️ <c>reset</c> is not cosmetic: the offsets are counted from the first sample after the last reset,
    /// so a caller reopening its microphone must reset or it gets offsets pointing past its new buffer.
    /// <c>flush</c> closes speech still in progress - without it, the last thing said before the microphone
    /// closed is never emitted, because the detector waits for trailing silence it will now never see.
    /// </para>
    /// </remarks>
    private async Task ApiVad(JsonElement body, IAiServerTransport t)
    {
        var reset = body.TryGetProperty("reset", out var rEl)
                    && rEl.ValueKind == JsonValueKind.True;
        var flush = body.TryGetProperty("flush", out var fEl)
                    && fEl.ValueKind == JsonValueKind.True;

        float[] samples = Array.Empty<float>();
        if (body.TryGetProperty("samples", out var samplesEl) && samplesEl.ValueKind == JsonValueKind.Array)
        {
            samples = new float[samplesEl.GetArrayLength()];
            var i = 0;
            foreach (var v in samplesEl.EnumerateArray()) samples[i++] = (float)v.GetDouble();
        }

        try
        {
            // ⚠️ A reset LOADS the model if it is not resident yet, and that is the point: callers reset
            // just before opening the microphone, so this is the one moment when paying for the load costs
            // nobody anything. Leaving it lazy put the load on the first audio frame instead, with the
            // microphone already running and audio queueing behind it - MEASURED at 17.6 s to endpoint a
            // 4.0 s utterance.
            if (reset)
            {
                await Vad!.EnsureReadyAsync(t.Aborted).ConfigureAwait(false);
                await Vad!.ResetStreamAsync(t.Aborted).ConfigureAwait(false);
            }

            var update = samples.Length > 0
                ? await Vad!.AcceptAsync(samples, t.Aborted).ConfigureAwait(false)
                : new AiVadUpdate(false, Vad!.LastProbability, Array.Empty<AiSpeechSpan>(), 0);

            if (flush)
            {
                var tail = await Vad!.FlushAsync(t.Aborted).ConfigureAwait(false);
                if (tail.Spans.Count > 0)
                    update = update with { Spans = update.Spans.Concat(tail.Spans).ToArray() };
            }

            await t.WriteJsonAsync(200, new
            {
                speech_active = update.SpeechActive,
                probability = update.Probability,
                spans = update.Spans.Select(s => new { start = s.StartSample, length = s.Length }).ToArray(),
                frame_ms = update.FrameMs,
                mean_frame_ms = Vad!.MeanFrameMs,
                model = Vad!.ModelName,
            });
        }
        catch (Exception ex)
        {
            // As /api/transcribe: report it with the STACK. A silent endpointer is indistinguishable from
            // a quiet room, and the loop would wait forever on one.
            await t.WriteJsonAsync(500, new
            {
                error = $"{ex.GetType().Name}: {ex.Message}",
                detail = ex.ToString().Length > 2000 ? ex.ToString()[..2000] : ex.ToString(),
            });
        }
    }

    /// <summary>
    /// POST /api/speak - text to speech, in a cloned voice. Body:
    /// <c>{ text, reference_samples: number[], reference_text, sample_rate }</c>.
    /// Responds <c>{ samples, sample_rate, model, inference_ms, duration_seconds }</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// ⚠️ <c>reference_samples</c> is REQUIRED and there is no default voice. ZipVoice clones - it speaks in
    /// the voice of a clip you give it - so in a conversation the reference is the turn the user just spoke,
    /// and the assistant answers in their voice. An engine that silently substituted some stock voice when
    /// the reference was missing would be a different product quietly pretending to be this one.
    /// </para>
    /// <para>
    /// ⚠️ Same first-cut caveat as /api/transcribe: PCM as a JSON number array is the simplest thing that
    /// works over BOTH transports (HTTP and the worker MessagePort), and it is the wrong shape for real
    /// audio - a few seconds at 24 kHz is a six-figure array of numbers, which violates the standing "bulk
    /// bytes stay out of the .NET heap" rule. The follow-up is a binary frame or a transferred
    /// Float32Array; neither the route nor the engine changes when that lands.
    /// </para>
    /// </remarks>
    private async Task ApiSpeak(JsonElement body, IAiServerTransport t)
    {
        var text = body.TryGetProperty("text", out var textEl) ? textEl.GetString() ?? "" : "";
        if (string.IsNullOrWhiteSpace(text))
        {
            await t.WriteJsonAsync(400, new { error = "body needs a non-empty 'text'" });
            return;
        }

        // ── A PREPARED VOICE NEEDS NO REFERENCE ON THE WIRE ────────────────────────────────────────────
        // 🔴 This is the expensive half of one-shot cloning, and it was being paid PER REPLY. The reference
        // crossed the transport as a JSON number array every single time - the remark above already calls
        // that "the wrong shape for real audio", a six-figure array for a few seconds at 24 kHz - and the
        // engine then re-trimmed it and re-ran the mel over it to rebuild prompt features that never change
        // for a voice. With a prepared voice the reference crosses ONCE, at /api/voices, and a reply carries
        // only its text and a voice id.
        var voiceId = body.TryGetProperty("voice_id", out var vidEl) ? vidEl.GetString() ?? "" : "";
        if (!string.IsNullOrWhiteSpace(voiceId))
        {
            if (!Voice!.HasVoice(voiceId))
            {
                await t.WriteJsonAsync(400, new
                {
                    error = $"voice '{voiceId}' is not prepared - POST /api/voices with its reference clip "
                          + "first, or omit voice_id to clone from reference_samples",
                    voices = Voice.VoiceIds,
                });
                return;
            }
            await SpeakPreparedAsync(body, text, voiceId, t);
            return;
        }

        if (!body.TryGetProperty("reference_samples", out var refEl) || refEl.ValueKind != JsonValueKind.Array
            || refEl.GetArrayLength() == 0)
        {
            await t.WriteJsonAsync(400, new
            {
                error = "body needs a non-empty 'reference_samples' array - this voice is CLONED from a "
                      + "reference clip, so there is no default voice to fall back to",
            });
            return;
        }

        var referenceText = body.TryGetProperty("reference_text", out var rtEl) ? rtEl.GetString() ?? "" : "";
        var sampleRate = body.TryGetProperty("sample_rate", out var srEl) && srEl.TryGetInt32(out var sr)
            ? sr : 16000;

        var reference = new float[refEl.GetArrayLength()];
        var i = 0;
        foreach (var v in refEl.EnumerateArray()) reference[i++] = (float)v.GetDouble();

        try
        {
            // Optional: a caller can ask for a longer read-out than the default brevity cap. Honoured
            // because the cap is a product choice, not an engine limit (the long-utterance defect it used
            // to hide was fixed in ILGPU.ML 5.2.7-local.11).
            // ⚠️ ValueKind FIRST. TryGetInt32 THROWS on a non-number element instead of returning false, and
            // the client serialises `max_spoken_characters: null` whenever no override is given - so the
            // property EXISTS and is Null, and the "Try" name reads as safe when it is not. That 500'd every
            // ordinary speak request the moment this field was added.
            int? maxSpoken = body.TryGetProperty("max_spoken_characters", out var msEl)
                && msEl.ValueKind == JsonValueKind.Number
                && msEl.TryGetInt32(out var ms) && ms > 0 ? ms : null;
            // Hand the voice a recogniser. ZipVoice draws fresh noise per synthesis and some draws come
            // out as fluent speech that is not the requested sentence at all - a defect invisible to
            // amplitude, duration and every other check, and the direct cause of the "high pitch weird
            // noises" the Captain reported on 2026-09-04 (read-back scored 0% word overlap, "[INAUDIBLE]").
            // This router is the one place that holds BOTH engines, so it is where the loop closes.
            // ⚠️ OFF BY DEFAULT, AND THE REASON MATTERS. This was wired in on 2026-09-04 because spoken
            // replies came back garbled, on the theory that ZipVoice had drawn bad noise. It had not: the
            // garbling was a SHAPE defect in ILGPU.ML (a compile-time output shape used as runtime truth),
            // fixed in 5.2.9 - after which the same lines read back at 100%, verbatim, on the FIRST draw on
            // both CUDA and WebGPU. Re-rolling is a mitigation for a cause that no longer exists, and it
            // costs a full Whisper transcription per synthesis.
            // It also currently trips a SEPARATE, pre-existing defect: transcribing inside a synthesis
            // replays Whisper's captured encoder plan and raises "[Buffer (unlabeled)] used in submit while
            // destroyed". That bug is real and open - it is NOT the reason this defaults off, and turning
            // this on is the fastest way to reproduce it.
            Func<float[], int, Task<string>>? readBack = !Voice!.VerifyByReadBack || Speech == null
                ? null
                : async (audio, rate) =>
                    (await Speech.TranscribeAsync(audio, rate).ConfigureAwait(false)).Text ?? "";

            // Optional pinned noise draw, so a caller can make a synthesis REPRODUCIBLE. Same ValueKind-first
            // guard as max_spoken_characters above: TryGetInt32 THROWS on a non-number element rather than
            // returning false, and clients serialise an absent value as null.
            int? noiseSeed = body.TryGetProperty("noise_seed", out var nsEl)
                && nsEl.ValueKind == JsonValueKind.Number
                && nsEl.TryGetInt32(out var ns) ? ns : null;

            var result = await Voice!.SpeakAsync(text, referenceText, reference, sampleRate, maxSpoken,
                    readBack, noiseSeed)
                .ConfigureAwait(false);
            await t.WriteJsonAsync(200, new
            {
                samples = result.Samples,
                sample_rate = result.SampleRate,
                model = result.Model,
                inference_ms = result.InferenceMs,
                duration_seconds = result.DurationSeconds,
                // ⚠️ Carried back because the engine runs in a SHARED WORKER, whose console is not the page
                // console - a Console.WriteLine there is invisible to the window, to DevTools on the page,
                // and to a Playwright gate. The transcribe route already does this for the same reason.
                decoder_ms = result.DecoderMs,
                decoder_first_step_ms = result.DecoderFirstStepMs,
                capture_status = result.CaptureStatus,
                // What the engine ACTUALLY said, after MaxSpokenCharacters. A caller that scores a
                // read-back against its own request measures the cap, not the voice - see AiSpeech.SpokenText.
                spoken_text = result.SpokenText,
            });
        }
        catch (Exception ex)
        {
            // Same reasoning as ApiTranscribe: report the failure WITH frames. Silence is
            // indistinguishable from a working model that produced nothing, and this runs in a worker
            // whose exceptions are not otherwise visible.
            await t.WriteJsonAsync(500, new
            {
                error = $"{ex.GetType().Name}: {ex.Message}",
                detail = ex.ToString().Length > 2000 ? ex.ToString()[..2000] : ex.ToString(),
            });
        }
    }

    private static string FinishReason(AiChatResult r) => r.Stop == AiStopKind.Length ? "length" : "stop";
    private static string OllamaDone(AiChatResult r) => r.Stop == AiStopKind.Length ? "length" : "stop";

    /// <summary>
    /// The final Ollama frame (done = true) with Ollama's usage and timing fields: prompt_eval_count, eval_count and, when the engine timed the
    /// pass, total_duration, load_duration, prompt_eval_duration, eval_duration in NANOSECONDS (Ollama's unit). Clients such as `ollama run
    /// --verbose` and Open WebUI compute tok/s as eval_count / eval_duration, so a duration the engine did not measure is OMITTED rather than
    /// sent as 0 (a 0 there is a division by zero in the client).
    /// </summary>
    private static Dictionary<string, object?> OllamaDoneFrame(string model, string created, string bodyKey, object body, AiChatResult r, string doneReason)
    {
        var f = new Dictionary<string, object?>
        {
            ["model"] = model, ["created_at"] = created, [bodyKey] = body, ["done"] = true, ["done_reason"] = doneReason,
            ["prompt_eval_count"] = r.PromptTokens, ["eval_count"] = r.GeneratedTokens,
        };
        if (r.UnreadToolCall != null) f["unread_tool_call"] = r.UnreadToolCall;     // not Ollama's: other clients skip it
        static long Ns(double ms) => (long)Math.Round(ms * 1_000_000);
        if (r.Timings is { } tm)
        {
            f["total_duration"] = Ns(tm.TotalMs);
            f["load_duration"] = Ns(tm.LoadMs);
            if (tm.PromptEvalMs is { } p) f["prompt_eval_duration"] = Ns(p);
            if (tm.EvalMs is { } e && e > 0) f["eval_duration"] = Ns(e);
        }
        return f;
    }
    private static string AnthropicStop(AiChatResult r) => r.Stop == AiStopKind.Length ? "max_tokens" : "end_turn";

    /// <summary>
    /// POST /api/voices - prepare ("train") a voice ONCE. Body:
    /// <c>{ voice_id, display_name, reference_text, reference_samples: number[], sample_rate }</c>.
    /// </summary>
    /// <remarks>
    /// ⚠️ <c>reference_text</c> must be the clip's EXACT transcript. Anything present in the audio and
    /// missing here bleeds into the start of every line the voice speaks - a defect that is invisible in the
    /// text and audible in the output, and it is why deriving the reference from a recogniser's guess at the
    /// user's last utterance was a poor default.
    /// </remarks>
    private async Task ApiPrepareVoice(JsonElement body, IAiServerTransport t)
    {
        var voiceId = body.TryGetProperty("voice_id", out var idEl) ? idEl.GetString() ?? "" : "";
        if (string.IsNullOrWhiteSpace(voiceId))
        {
            await t.WriteJsonAsync(400, new { error = "body needs a non-empty 'voice_id'" });
            return;
        }
        if (!body.TryGetProperty("reference_samples", out var refEl) || refEl.ValueKind != JsonValueKind.Array
            || refEl.GetArrayLength() == 0)
        {
            await t.WriteJsonAsync(400, new { error = "body needs a non-empty 'reference_samples' array" });
            return;
        }

        var displayName = body.TryGetProperty("display_name", out var dnEl) ? dnEl.GetString() ?? "" : "";
        var referenceText = body.TryGetProperty("reference_text", out var rtEl) ? rtEl.GetString() ?? "" : "";
        var sampleRate = body.TryGetProperty("sample_rate", out var srEl) && srEl.TryGetInt32(out var sr)
            ? sr : 16000;

        var reference = new float[refEl.GetArrayLength()];
        var i = 0;
        foreach (var v in refEl.EnumerateArray()) reference[i++] = (float)v.GetDouble();

        try
        {
            var voice = await Voice!.PrepareVoiceAsync(voiceId, displayName, referenceText, reference, sampleRate)
                .ConfigureAwait(false);
            await t.WriteJsonAsync(200, new
            {
                voice_id = voice.Id,
                display_name = voice.DisplayName,
                prompt_frames = voice.PromptFrames,
                reference_seconds = voice.ReferenceSeconds,
                reference_speech_seconds = voice.ReferenceSpeechSeconds,
                voices = Voice.VoiceIds,
            });
        }
        catch (Exception ex)
        {
            await t.WriteJsonAsync(500, new { error = $"preparing voice '{voiceId}' failed: {ex.Message}" });
        }
    }

    /// <summary>Speak in an already-prepared voice - no reference on the wire, no mel, no prompt rebuild.</summary>
    private async Task SpeakPreparedAsync(JsonElement body, string text, string voiceId, IAiServerTransport t)
    {
        // Same ValueKind-first guards as the cloned path: TryGetInt32 THROWS on a non-number element rather
        // than returning false, and clients serialise an absent value as null.
        int? maxSpoken = body.TryGetProperty("max_spoken_characters", out var msEl)
            && msEl.ValueKind == JsonValueKind.Number
            && msEl.TryGetInt32(out var ms) && ms > 0 ? ms : null;
        int? noiseSeed = body.TryGetProperty("noise_seed", out var nsEl)
            && nsEl.ValueKind == JsonValueKind.Number
            && nsEl.TryGetInt32(out var ns) ? ns : null;

        try
        {
            var result = await Voice!.SpeakWithVoiceAsync(text, voiceId, maxSpoken, noiseSeed)
                .ConfigureAwait(false);
            await t.WriteJsonAsync(200, new
            {
                samples = result.Samples,
                sample_rate = result.SampleRate,
                model = result.Model,
                inference_ms = result.InferenceMs,
                duration_seconds = result.DurationSeconds,
                decoder_ms = result.DecoderMs,
                spoken_text = result.SpokenText,
                voice_id = voiceId,
            });
        }
        catch (Exception ex)
        {
            await t.WriteJsonAsync(500, new { error = $"speaking in voice '{voiceId}' failed: {ex.Message}" });
        }
    }

}
