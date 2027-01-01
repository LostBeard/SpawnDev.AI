using System.Text.Json;
using System.Text.Json.Serialization;

namespace SpawnDev.AI;

/// <summary>
/// One frame of a served response crossing a message boundary (worker postMessage, a hive peer channel, or any
/// non-HTTP pipe). A response is either a single terminal frame (json/text) or a stream:
/// start → event* → end. The frame types mirror <see cref="IAiServerTransport"/> writes 1:1.
/// </summary>
public sealed record AiWireFrame
{
    /// <summary>"json" | "text" | "start" | "event" | "raw" | "end" | "error".</summary>
    [JsonPropertyName("t")] public required string T { get; init; }
    /// <summary>HTTP-style status for "json"/"text"/"error" frames.</summary>
    [JsonPropertyName("s")] public int Status { get; init; }
    /// <summary>Stream framing for "start" frames: "sse" | "ndjson".</summary>
    [JsonPropertyName("k")] public string? Kind { get; init; }
    /// <summary>The <see cref="Name"/> of an "error" frame when the browser took the graphics device away and gives the worker no new one: only a new worker helps.</summary>
    public const string DeviceGone = "device-gone";
    /// <summary>The <see cref="Name"/> of an "error" frame when the browser ended the worker in the middle of a request (too much memory). The next request starts a new one.</summary>
    public const string WorkerGone = "worker-gone";

    /// <summary>SSE event name for "event" frames (null = plain data / NDJSON line). "error" frames: <see cref="DeviceGone"/>, <see cref="WorkerGone"/>, or null.</summary>
    [JsonPropertyName("n")] public string? Name { get; init; }
    /// <summary>Payload: response JSON, text, event JSON, or raw frame text.</summary>
    [JsonPropertyName("d")] public string? Data { get; init; }
    /// <summary>
    /// Response headers of a "json" frame (a 503's <c>Retry-After</c>), from
    /// <see cref="IAiServerTransport.WriteJsonAsync(int, object, IReadOnlyDictionary{string, string})"/>. Null when the response had none.
    /// </summary>
    /// <remarks>
    /// ⚠️ Omitted from the JSON when null, so every frame without headers serializes byte for byte as it did before the field existed,
    /// and a frame from an older server (no "h") parses with this null. Without it a header did not survive a non-HTTP hop: the hive
    /// router reads Retry-After off the 503 to know when to try this peer again.
    /// </remarks>
    [JsonPropertyName("h")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, string>? Headers { get; init; }

    private static readonly JsonSerializerOptions J = new(JsonSerializerDefaults.Web);

    /// <summary>Serialize for the wire.</summary>
    public string ToJson() => JsonSerializer.Serialize(this, J);

    /// <summary>Serialize for the wire as UTF-8, straight from the serializer (no intermediate string).</summary>
    public byte[] ToUtf8() => JsonSerializer.SerializeToUtf8Bytes(this, J);

    /// <summary>Parse a wire frame.</summary>
    public static AiWireFrame FromJson(string json) => JsonSerializer.Deserialize<AiWireFrame>(json, J)
        ?? throw new FormatException("null AiWireFrame");

    /// <summary>Parse a wire frame from its UTF-8 bytes (what <see cref="ToUtf8"/> wrote), without decoding to a string first.</summary>
    public static AiWireFrame FromUtf8(ReadOnlySpan<byte> utf8) => JsonSerializer.Deserialize<AiWireFrame>(utf8, J)
        ?? throw new FormatException("null AiWireFrame");
}
