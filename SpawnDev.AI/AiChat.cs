namespace SpawnDev.AI;

/// <summary>One chat turn. <see cref="Role"/> is "system" / "user" / "assistant" (tool round-trips are
/// rendered INTO content by the serving layer - &lt;tool_call&gt;/&lt;tool_response&gt; blocks - so the
/// message list stays protocol-neutral).</summary>
public sealed record AiChatMessage(string Role, string Content)
{
    /// <summary>Pictures the model is shown before the text of this message, in the user's messages only. Null: none. A model that cannot see refuses them (<see cref="AiPictureException"/>).</summary>
    public IReadOnlyList<AiChatPicture>? Pictures { get; init; }
}

/// <summary>Why a generation ended.</summary>
public enum AiStopKind
{
    /// <summary>Natural stop: EOS, a stop token, or a stop string.</summary>
    Stop,
    /// <summary>Truncated at the output-token cap (small models often never emit EOS - a UI should mark this).</summary>
    Length,
    /// <summary>Cancelled by the caller / client disconnect.</summary>
    Cancelled,
}

/// <summary>Protocol-neutral sampling + budget options (each protocol adapter maps its own fields here).</summary>
public sealed class AiGenerationOptions
{
    /// <summary>Output-token cap. Servers additionally clamp to their configured maximum.</summary>
    public int MaxOutputTokens { get; set; } = 512;
    /// <summary>"greedy" | "top_p" | "top_k". Temperature &lt;= 0 means greedy regardless.</summary>
    public string Strategy { get; set; } = "greedy";
    public float Temperature { get; set; } = 1.0f;
    public float TopP { get; set; } = 1.0f;
    public int TopK { get; set; } = 40;
    /// <summary>Repetition penalty (multiplicative; 1.0 = off). Small models want ~1.1-1.15: below
    /// that they loop verbatim; far above it, common grammatical tokens get punished into broken
    /// sentences (both measured on qwen2.5-0.5b).</summary>
    public float RepetitionPenalty { get; set; } = 1.0f;
    /// <summary>Min-p in [0, 1] (0 = off): after top-k / top-p, keep only tokens whose probability is at least this times the
    /// best token's (Ollama / llama.cpp <c>min_p</c>). Sampling only (ignored when greedy). The batch-decoder engine runs it;
    /// a model on the session engine rejects a request that sets it rather than ignoring it.</summary>
    public float MinP { get; set; } = 0f;
    /// <summary>Presence penalty (0 = off): subtracted from the logit of every distinct token already in the window (Ollama
    /// <c>presence_penalty</c>, OpenAI <c>presence_penalty</c>), after the repetition penalty. Batch-decoder engine; a session-engine
    /// model rejects a request that sets it.</summary>
    public float PresencePenalty { get; set; } = 0f;
    /// <summary>How many of the latest tokens the repetition and presence penalties look at (Ollama <c>repeat_last_n</c>), or null
    /// for the engine's default (64).</summary>
    public int? RepeatLastN { get; set; }
    /// <summary>Seed for deterministic sampling, or null.</summary>
    public int? Seed { get; set; }
    /// <summary>Write on until <see cref="MaxOutputTokens"/>, also when the model says that it is done. For measuring speed, and for making a model ready.</summary>
    public bool IgnoreEos { get; set; }
    /// <summary>Extra stop strings (protocol "stop" / "stop_sequences").</summary>
    public string[]? Stops { get; set; }
    /// <summary>
    /// The form of the answer: null for any text, <c>"json"</c> for a JSON object, or a JSON schema as text, which the answer then fits. The model is held to it while it
    /// writes: tokens that do not fit are left out. Its reasoning is free, and so is a call of a tool. Say in the prompt what the JSON is for: the model does not see the schema.
    /// An answer that reaches <see cref="MaxOutputTokens"/> is cut off and is no whole JSON.
    /// </summary>
    public string? Format { get; set; }
}

/// <summary>A parsed tool call the model emitted. <see cref="ArgumentsJson"/> is the raw JSON argument
/// object text (protocol adapters decide string-vs-object encoding).</summary>
public sealed record AiToolCall(string Name, string ArgumentsJson);

/// <summary>A chat request against a served model.</summary>
public sealed class AiChatRequest
{
    public required string Model { get; init; }
    public required IReadOnlyList<AiChatMessage> Messages { get; init; }
    public AiGenerationOptions Options { get; init; } = new();
    /// <summary>Tool definitions as raw JSON strings (forwarded verbatim into the chat template's tool
    /// block; the model answers with &lt;tool_call&gt; markup the server parses back out). Null: the server's own, if it has some. An empty list: none at all.</summary>
    public IReadOnlyList<string>? ToolsJson { get; init; }

    /// <summary>
    /// The LoRA adapter the request expects the model to run with (the protocols' optional <c>adapter</c> field): an adapter name, or a PEFT adapter
    /// directory path. Null (the default) = no expectation, the server's own choice. A hive peer (Managed mode) serves the assigned variant of
    /// <see cref="Model"/> with exactly this adapter and <see cref="AdapterStrength"/>, and refuses with 409 model_not_assigned when it holds none; an
    /// OnDemand server never swaps adapters per request, so one that runs <see cref="Model"/> with another adapter (or none) refuses with 400.
    /// </summary>
    public string? Adapter { get; init; }

    /// <summary>The strength of <see cref="Adapter"/> (1 = as trained, the default when null). Ignored without <see cref="Adapter"/>.</summary>
    public float? AdapterStrength { get; init; }

    /// <summary>
    /// RESUME the last message (the protocols' optional top-level <c>resume_final_message</c> field): <see cref="Messages"/> ends with an
    /// assistant message that is output THIS request already produced (a hive router failing a stream over to another peer resends the
    /// prompt plus what the caller has received so far). The model continues that message instead of answering after it: the prompt is the
    /// conversation before it with the generation prompt opened, then the message's text as tokens, and generation picks up from there. The
    /// output-token cap counts the resumed text's tokens as already generated and the result's token counts are those of the whole message, so
    /// a resumed reply ends where the uninterrupted one would have. The returned text is only the continuation.
    /// </summary>
    /// <remarks>
    /// The resumed text is re-tokenized, so the continuation equals the uninterrupted generation when that text's tokenization is the one the
    /// model produced (the usual case; a model can emit a non-canonical split that re-encoding does not reproduce). Any vocabulary: on a
    /// SentencePiece vocabulary (gemma, Llama 2, Mistral) the continuation keeps the leading space of its first text (the space at the splice),
    /// which a fresh answer drops; a byte-level BPE vocabulary (qwen, Llama 3, smollm2) has no such trim.
    /// </remarks>
    public bool ResumeFinalMessage { get; init; }

    /// <summary>What happens when the conversation does not fit into the model's context.</summary>
    public AiLongPrompt LongPrompt { get; init; }

    /// <summary>
    /// A name for this chat, the same in each of its requests, which allows the engine to write it to the disk when it is long and another chat takes its place on the device, so that it is not read again when it comes back (<c>AiChatEngine.KeptChats</c>,
    /// when the host has set it). Null: nothing of it is ever written. A request over HTTP can name one only where the host allows it (<c>AiApiRouter.TakesKeepAs</c>).
    /// </summary>
    public string? KeepAs { get; init; }

    /// <summary>
    /// Whether the model is to reason before it answers, where it can: true or false, or null for the server's default (which is off). The reasoning counts as generated
    /// tokens, within <see cref="AiGenerationOptions.MaxOutputTokens"/>, and comes separately from the answer: <see cref="AiChatResult.Thinking"/>, <see cref="OnThinking"/>.
    /// </summary>
    public bool? Think { get; init; }

    /// <summary>Gets the reasoning piece by piece while it is written, before the answer's first text. Only when the model was asked to think.</summary>
    public Func<string, Task>? OnThinking { get; set; }
}

/// <summary>What a server does with a conversation that is longer than the model's context.</summary>
public enum AiLongPrompt
{
    /// <summary>
    /// Forget the oldest messages, whole ones, as Ollama does. System messages, the user's latest question and the last message stay, and a tool's result
    /// goes together with its call. More than necessary goes at once (a quarter of the context), so that the next turns begin with the same text and its cached
    /// part is used again. When what has to stay is too long by itself, the prompt loses its beginning.
    /// </summary>
    DropOldest,
    /// <summary>Refuse with <see cref="AiPromptTooLongException"/>, as OpenAI and Anthropic do: their clients shorten the conversation themselves.</summary>
    Refuse,
}

/// <summary>The conversation is longer than the model's context (<see cref="AiLongPrompt.Refuse"/>). The message is Anthropic's, which its clients look for.</summary>
public sealed class AiPromptTooLongException(int tokens, int maximum) : NotSupportedException($"prompt is too long: {tokens} tokens > {maximum} maximum")
{
    /// <summary>The conversation's length.</summary>
    public int Tokens { get; } = tokens;
    /// <summary>The longest one that fits with room for an answer.</summary>
    public int Maximum { get; } = maximum;
}

/// <summary>What was read of a chat while its user still types (<c>POST /api/chat</c> with <c>"ahead": true</c>).</summary>
/// <param name="Pictures">The pictures that the model knows now. The question can name them by their ids.</param>
/// <param name="PromptTokens">The length of what was read, up to and including the last picture, or up to the words of the question. 0: only the pictures, because a message came, or because the chat is too long and its question would be refused.</param>
/// <param name="ReadTokens">How many of them were new to the model.</param>
/// <param name="Stopped">A message came first, or the caller stopped it. It can be asked for again.</param>
public sealed record AiReadAhead(int Pictures, int PromptTokens, int ReadTokens, bool Stopped);

/// <summary>A completed (non-streamed or fully-buffered) chat result.</summary>
/// <param name="Text">What the model says. Calls of tools stand behind it, each as JSON between &lt;tool_call&gt; and &lt;/tool_call&gt;, whatever form the model gave them.</param>
/// <param name="PromptTokens">The prompt's length.</param>
/// <param name="GeneratedTokens">The tokens of the reply, reasoning included.</param>
/// <param name="Stop">Why the reply ended.</param>
/// <param name="ToolCalls">The tools the model calls.</param>
public sealed record AiChatResult(
    string Text,
    int PromptTokens,
    int GeneratedTokens,
    AiStopKind Stop,
    IReadOnlyList<AiToolCall> ToolCalls)
{
    /// <summary><see cref="Text"/> without the calls.</summary>
    public string TextWithoutToolCalls { get; init; } = Text;

    /// <summary>
    /// A call of an offered tool that cannot be read, as the model wrote it, else null: cut off by the length limit, or no valid JSON. Without it an app would show the call as the answer: it also stands at the end of <see cref="Text"/>, for clients
    /// that know nothing of this, so take it off there. An app can tell the model so, as the result of a call, and let it try again.
    /// </summary>
    public string? UnreadToolCall { get; init; }

    /// <summary>What the model reasoned before it answered (<see cref="AiChatRequest.Think"/>), else null. Only <see cref="Written"/> has it, too.</summary>
    public string? Thinking { get; init; }

    /// <summary>The reply as the model wrote it, reasoning, calls and all marks included: what belongs into the conversation when it goes on after a call. Null when no model wrote it.</summary>
    public string? Written { get; init; }

    /// <summary>Binary artifacts produced by SERVER-side tool executions during this generation
    /// (generated images etc.). UIs render these inline; the text references them as
    /// "ai-artifact://{id}". Null when no server tool ran.</summary>
    public IReadOnlyList<AiToolArtifact>? Artifacts { get; init; }

    /// <summary>Where the time of the (last) generation pass went, measured by the engine. Null when the engine did not time it.</summary>
    public AiChatTimings? Timings { get; init; }

    /// <summary>How many of <see cref="PromptTokens"/> the model still knew from the request before, and did not read again.</summary>
    public int ReusedPromptTokens { get; init; }
}

/// <summary>
/// Where one generation pass spent its time, in milliseconds, measured by the engine around the decoder (the same split Ollama reports as
/// load_duration / prompt_eval_duration / eval_duration).
/// </summary>
/// <param name="LoadMs">Acquiring the model: 0-ish when it was resident, the whole download + GPU upload when it was not.</param>
/// <param name="PromptEvalMs">The engine's time to first token: from the start of the decoder call until the first token was known on the host
/// (prefill plus the first sample; SpawnDev.ILGPU.ML GenerationStats.TimeToFirstTokenMs, measured inside the engine). Null when the engine did not time it.</param>
/// <param name="EvalMs">The engine's decode: from the first token to the last, as known on the host (GenerationStats.DecodeMs; llama.cpp's convention, so
/// GeneratedTokens / EvalMs is the rate Ollama and llama.cpp print; (GeneratedTokens - 1) / EvalMs is the strict per-step rate). Null as above.</param>
/// <param name="TotalMs">The whole pass, load included.</param>
public sealed record AiChatTimings(double LoadMs, double? PromptEvalMs, double? EvalMs, double TotalMs);

/// <summary>
/// What a finished chat turn cost, as the server reported it in Ollama's final frame (prompt_eval_count, eval_count and the *_duration
/// fields). <see cref="Timings"/> is null when the server sent no durations (an older server, or real Ollama without them).
/// </summary>
public sealed record AiChatUsage(int PromptTokens, int GeneratedTokens, AiChatTimings? Timings)
{
    /// <summary>Decode rate over the steps after the first token, (GeneratedTokens - 1) / EvalMs, in tokens per second; null when unknown.</summary>
    public double? DecodeTokensPerSecond =>
        Timings?.EvalMs is { } e && e > 0 && GeneratedTokens > 1 ? (GeneratedTokens - 1) / (e / 1000.0) : null;
}

/// <summary>
/// A model a user can choose, with everything needed to decide BEFORE committing to the download.
/// </summary>
/// <param name="Name">What to pass as the model name.</param>
/// <param name="SizeBytes">Approximate download size. 0 when unknown.</param>
/// <param name="Description">What it is good for, and its trade-off.</param>
/// <param name="CachedFraction">
/// How much of this model is already on the device, 0..1, or null when nothing has fetched it.
/// </param>
/// <remarks>
/// ⚠️ <paramref name="CachedFraction"/> IS PROGRESS, NOT A VERDICT. It never reliably reaches 1.0 for the
/// lazy-hash torrents the hub serves, because their reported length is piece-aligned and overstates the
/// file. Show it; do not decide anything on it. Whether the user AGREED to a download is a separate fact,
/// and one a host can actually persist.
/// </remarks>
public sealed record AiModelChoice(string Name, long SizeBytes, string Description, double? CachedFraction)
{
    /// <summary>False for a model that answers no chat, such as one for embeddings: a list to choose a chat model from leaves it out.</summary>
    public bool CanChat { get; init; } = true;
}
