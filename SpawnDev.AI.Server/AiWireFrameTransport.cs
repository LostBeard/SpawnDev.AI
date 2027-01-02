using System.Text.Json;

namespace SpawnDev.AI.Server;

/// <summary>
/// An <see cref="IAiServerTransport"/> whose every write becomes exactly one <see cref="AiWireFrame"/>: the shape of every non-HTTP host
/// (the browser worker's callback, a hive peer channel). Subclasses decide only where a frame goes (<see cref="EmitAsync"/>); the
/// write-to-frame mapping and the request serving with its error mapping (<see cref="ServeAsync"/>) live here once, so the hosts cannot drift.
/// </summary>
public abstract class AiWireFrameTransport : IAiServerTransport
{
    private static readonly JsonSerializerOptions J = new(JsonSerializerDefaults.Web);

    /// <param name="aborted">The request's <see cref="IAiServerTransport.Aborted"/>.</param>
    /// <param name="endAfterTerminal">
    /// True: an "end" frame closes every response, after a single json/text/error frame too (the worker's shape: its client completes when
    /// the call returns, not on a frame). False: the terminal frame itself ends the response (<see cref="HiveAiWire.IsTerminal"/>), so
    /// nothing is written after it (the hive shape, where the client completes on the terminal frame).
    /// </param>
    protected AiWireFrameTransport(CancellationToken aborted, bool endAfterTerminal)
    {
        Aborted = aborted;
        EndAfterTerminal = endAfterTerminal;
    }

    /// <inheritdoc/>
    public CancellationToken Aborted { get; }

    /// <summary>See the constructor's <c>endAfterTerminal</c>.</summary>
    public bool EndAfterTerminal { get; }

    /// <summary>
    /// Carry response headers in the frame's "h" field (default true). False drops them, which is how a frame looked before the field
    /// existed; a gate turns it off to prove the field is what carries Retry-After across the hop (its red-check).
    /// </summary>
    public bool CarryHeaders { get; set; } = true;

    /// <summary>A json / text / error frame was written.</summary>
    public bool Terminal { get; private set; }

    /// <summary>An event stream was started.</summary>
    public bool StreamStarted { get; private set; }

    /// <summary>Deliver one frame. Called once per write, in write order; the next write waits for it.</summary>
    protected abstract Task EmitAsync(AiWireFrame frame);

    /// <inheritdoc/>
    public Task WriteJsonAsync(int statusCode, object payload) => WriteJsonCoreAsync(statusCode, payload, null);

    /// <inheritdoc/>
    public Task WriteJsonAsync(int statusCode, object payload, IReadOnlyDictionary<string, string> headers)
        => WriteJsonCoreAsync(statusCode, payload, CarryHeaders && headers.Count > 0 ? new Dictionary<string, string>(headers) : null);

    private Task WriteJsonCoreAsync(int statusCode, object payload, Dictionary<string, string>? headers)
    {
        Terminal = true;
        return EmitAsync(new AiWireFrame { T = "json", Status = statusCode, Data = JsonSerializer.Serialize(payload, J), Headers = headers });
    }

    /// <inheritdoc/>
    public Task WriteTextAsync(int statusCode, string text)
    {
        Terminal = true;
        return EmitAsync(new AiWireFrame { T = "text", Status = statusCode, Data = text });
    }

    /// <inheritdoc/>
    public Task StartEventStreamAsync(AiEventStreamKind kind)
    {
        StreamStarted = true;
        return EmitAsync(new AiWireFrame { T = "start", Kind = kind == AiEventStreamKind.Sse ? "sse" : "ndjson" });
    }

    /// <inheritdoc/>
    public Task WriteEventAsync(string? eventName, object payload)
        => EmitAsync(new AiWireFrame { T = "event", Name = eventName, Data = JsonSerializer.Serialize(payload, J) });

    /// <inheritdoc/>
    public Task WriteRawAsync(string text) => EmitAsync(new AiWireFrame { T = "raw", Data = text });

    /// <summary>An "error" frame (status 500, the exception's message). Skipped when a terminal frame already ended the response (hive shape).</summary>
    public Task ErrorAsync(Exception ex)
    {
        if (Terminal && !EndAfterTerminal) return Task.CompletedTask;
        Terminal = true;
        return EmitAsync(new AiWireFrame { T = "error", Status = 500, Data = ex.Message, Name = ex is AiDeviceGoneException ? AiWireFrame.DeviceGone : null });
    }

    /// <summary>An "end" frame was written (<see cref="EndAsync"/>, or one relayed by <see cref="RelayAsync"/>): the response is over.</summary>
    public bool Ended { get; private set; }

    /// <summary>
    /// The "end" frame: always with <see cref="EndAfterTerminal"/>, otherwise only when no terminal frame ended the response (a stream, or nothing written).
    /// Never a second one: a response that already ended (a relayed "end") is left as it is.
    /// </summary>
    public Task EndAsync()
    {
        if (Ended || (Terminal && !EndAfterTerminal)) return Task.CompletedTask;
        Ended = true;
        return EmitAsync(new AiWireFrame { T = "end" });
    }

    /// <summary>
    /// Writes a frame another frame transport produced (<see cref="AiFrameRelay"/>: the browser hive member relays the SharedWorker's answer to a
    /// hive peer), keeping this transport's rules: a json / text / error frame is terminal, a "start" starts a stream, and "end" is
    /// <see cref="EndAsync"/> (so the worker's "end" after a single terminal frame is dropped in the hive shape, where the terminal frame itself
    /// ends the response). Nothing is written after a terminal frame in the hive shape, and nothing after "end". The frame object is passed on as
    /// it is (no copy); its headers are dropped when <see cref="CarryHeaders"/> is false.
    /// </summary>
    public Task RelayAsync(AiWireFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (Ended) return Task.CompletedTask;
        switch (frame.T)
        {
            case "end": return EndAsync();
            case "json" or "text" or "error":
                if (Terminal && !EndAfterTerminal) return Task.CompletedTask;
                Terminal = true;
                break;
            case "start": StreamStarted = true; break;
        }
        return EmitAsync(!CarryHeaders && frame.Headers != null ? frame with { Headers = null } : frame);
    }

    /// <summary>
    /// Serve one request over a frame transport: route it, answer an unknown route and a <see cref="FileNotFoundException"/> with a 404 json frame,
    /// any other exception with an error frame, then end the response (<see cref="EndAsync"/>). The worker server and the hive host both serve
    /// through this, so their error mapping is one piece of code.
    /// </summary>
    /// <param name="t">The response's transport.</param>
    /// <param name="getRouter">The router (the worker initializes its engines lazily here, so an init failure is an error frame too).</param>
    /// <param name="method">HTTP-style method.</param>
    /// <param name="path">Route path.</param>
    /// <param name="readBody">Parses the request body (a malformed body is an error frame too); null = no body.</param>
    /// <remarks>Throws only when the transport's own <see cref="EmitAsync"/> throws (a closed channel): there is then no one left to tell.</remarks>
    public static async Task ServeAsync(AiWireFrameTransport t, Func<Task<AiApiRouter>> getRouter, string method, string path, Func<JsonElement?> readBody)
    {
        try
        {
            try
            {
                var router = await getRouter().ConfigureAwait(false);
                var body = readBody();
                bool handled = await router.TryHandleAsync(method, path, body, t).ConfigureAwait(false);
                if (!handled)
                    await t.WriteJsonAsync(404, new { error = $"unknown route {method} {path}" }).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // After a terminal frame (hive shape) nothing more can be said: ErrorAsync skips, and a 404 would be a second terminal frame.
                if (ex is FileNotFoundException && (!t.Terminal || t.EndAfterTerminal))
                    await t.WriteJsonAsync(404, new { error = ex.Message }).ConfigureAwait(false);
                else
                    await t.ErrorAsync(ex).ConfigureAwait(false);
            }
        }
        finally
        {
            await t.EndAsync().ConfigureAwait(false);
        }
    }

    /// <summary>A JSON body from its UTF-8 bytes (null when empty), parsed without decoding to a string.</summary>
    public static JsonElement? ParseBody(ReadOnlyMemory<byte> utf8)
    {
        if (utf8.IsEmpty) return null;
        using var doc = JsonDocument.Parse(utf8);
        return doc.RootElement.Clone();
    }

    /// <summary>A JSON body from a string (null when empty or whitespace), as the worker gets it.</summary>
    public static JsonElement? ParseBody(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }
}

/// <summary>The browser took the graphics device away and gives this worker no new one. Only a new worker helps (<see cref="AiWorkerClient.DeviceGone"/>). Its error frame is named <see cref="AiWireFrame.DeviceGone"/>.</summary>
public sealed class AiDeviceGoneException(string message) : IOException(message);

/// <summary>There is nothing in this browser that a model could run on. Lists, downloads and deleting work without it, and after a request that needed it the browser is asked again.</summary>
public sealed class AiNoDeviceException(string message) : NotSupportedException(message);

/// <summary>The browser ended the page's AI worker in the middle of a request, as it does with one that needs too much memory, or the page was left and is kept for a return (<see cref="AiWorkerClient.OnWorkerGone"/>). The next request starts a new one.</summary>
public sealed class AiWorkerGoneException() : IOException("The worker that runs the model has ended: the page was left and came back, or the browser ended it, most likely because it needed too much memory. Ask again: a new one is started, and the model is loaded again. If it happens again, choose a smaller model or a shorter length.");
