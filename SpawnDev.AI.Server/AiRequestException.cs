using System.Net;
using System.Text.Json;

namespace SpawnDev.AI.Server;

/// <summary>The server refused a chat, or failed at it. <see cref="Code"/> says why, where the server gives a reason that a program can act on.</summary>
public sealed class AiRequestException : HttpRequestException
{
    /// <summary>The conversation is longer than the model's length: shorten it to <see cref="Maximum"/> and ask again. Sent before any word of the answer.</summary>
    public const string TooLong = "context_length_exceeded";
    /// <summary>There is not enough memory to load the model (<see cref="ModelNoRoomException"/>).</summary>
    public const string NoRoom = "model_room";

    /// <summary><see cref="TooLong"/>, <see cref="NoRoom"/>, or another code of the server; null when it gave none.</summary>
    public string? Code { get; }
    /// <summary>With <see cref="TooLong"/>: the length of the conversation.</summary>
    public int? Tokens { get; }
    /// <summary>With <see cref="TooLong"/>: the longest one that fits, with room for an answer.</summary>
    public int? Maximum { get; }

    internal AiRequestException(string path, string? body, int status) : base($"{path}: {body}", null, status == 0 ? null : (HttpStatusCode)status)
    {
        try
        {
            using var doc = JsonDocument.Parse(body ?? "");
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return;
            if (root.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.String) Code = code.GetString();
            if (root.TryGetProperty("tokens", out var tokens) && tokens.TryGetInt32(out int length)) Tokens = length;
            if (root.TryGetProperty("maximum", out var maximum) && maximum.TryGetInt32(out int most)) Maximum = most;
        }
        catch (JsonException) { }   // a text, not JSON
    }
}
