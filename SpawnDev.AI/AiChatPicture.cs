using System.Security.Cryptography;

namespace SpawnDev.AI;

/// <summary>
/// A picture that a chat message shows the model (<see cref="AiChatMessage.Pictures"/>): the bytes of its file, or only its id when the server has seen it before. Every request holds the whole conversation, so a client
/// sends a picture once and then its id. The server forgets a picture when the model is unloaded, and then answers with an <see cref="AiPictureException"/> that has the id: the client sends the file again.
/// </summary>
public sealed class AiChatPicture
{
    private const string Scheme = "sha256:";

    private AiChatPicture(string id, byte[]? file) => (Id, File) = (id, file);

    /// <summary><c>sha256:</c> and the 64 digits of its file. The same file is the same picture, whoever sent it.</summary>
    public string Id { get; }

    /// <summary>The bytes of the file, as it lies on a disk. Null: the server is expected to know the picture.</summary>
    public byte[]? File { get; }

    /// <summary>A PNG, BMP or TIFF file. Others (JPEG, WebP) when the server has a decoder for them: a browser does, and so does SpawnDev.AI.ServerHost.</summary>
    public static AiChatPicture FromFile(byte[] file) => new(IdOf(file), file);

    /// <summary>A picture that was sent before.</summary>
    /// <exception cref="ArgumentException">It is no such id.</exception>
    public static AiChatPicture FromId(string id) => IsId(id) ? new(id.ToLowerInvariant(), null) : throw new ArgumentException($"no id of a picture: it is {Scheme} and 64 digits", nameof(id));

    /// <summary>The id a file has. It can be worked out anywhere (in a browser with <c>crypto.subtle</c>), so nobody has to ask the server for it.</summary>
    public static string IdOf(ReadOnlySpan<byte> file) => Scheme + Convert.ToHexStringLower(SHA256.HashData(file));

    /// <summary>Whether a text is the id of a picture and not, say, its file as base64.</summary>
    public static bool IsId(string text) => text.Length == Scheme.Length + 64 && text.StartsWith(Scheme, StringComparison.Ordinal) && !text.AsSpan(Scheme.Length).ContainsAnyExcept("0123456789abcdefABCDEF");
}

/// <summary>A picture of a chat that the model cannot be shown, and why. A server answers it with a 400: a picture is never left out in silence.</summary>
/// <param name="message">What is wrong with it.</param>
/// <param name="unknownId">The id that the server does not know (any more). Send the file.</param>
public sealed class AiPictureException(string message, string? unknownId = null) : NotSupportedException(message)
{
    /// <summary>Set when the picture was only named, and has to be sent.</summary>
    public string? UnknownId { get; } = unknownId;
}
