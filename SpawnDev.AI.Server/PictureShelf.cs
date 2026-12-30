using System.Runtime.InteropServices;
using SpawnDev.ILGPU.ML.Pipelines;
using SpawnDev.ILGPU.ML.Preprocessing;
using SpawnDev.SpawnJS;
using SpawnDev.SpawnJS.JSObjects;

namespace SpawnDev.AI.Server;

/// <summary>
/// What a loaded model's vision part made of the pictures it was shown, so that a picture is read once and not again with every question about it. They lie on the device and go with the model.
/// Used by one request at a time (the registry's gate); only <see cref="DeviceBytes"/> is read from elsewhere.
/// </summary>
internal sealed class PictureShelf : IDisposable
{
    /// <summary>What may stay of pictures that the last request did not show: some 25 to 100 of them. Those of the request itself always stay.</summary>
    internal const long Spare = 256L << 20;
    /// <summary>More than any camera of a phone has. A small file can name a huge size, and each pixel takes four bytes.</summary>
    internal const long MostPixels = 210_000_000;

    private readonly Dictionary<string, (EncodedPicture Picture, long Bytes, long Used)> _seen = new(StringComparer.Ordinal);
    private long _clock, _bytes;

    public long DeviceBytes => Interlocked.Read(ref _bytes);
    /// <summary>How many the vision part has read since the model was loaded.</summary>
    public int Encoded { get; private set; }

    /// <summary>All that are only named have to be known: an error must not come after minutes of reading the others, or of loading the part that sees.</summary>
    public void Check(IReadOnlyList<AiChatPicture> asked)
    {
        foreach (var p in asked)
            if (p.File == null && !_seen.ContainsKey(p.Id) && !asked.Any(q => q.File != null && q.Id == p.Id))
                throw new AiPictureException($"unknown picture {p.Id}: it was not sent to this model since it was loaded. Send the file.", p.Id);
    }

    /// <summary>The pictures of a conversation, each read by the vision part unless it was before: only then is that part asked for. <see cref="Check"/> comes first.</summary>
    public async Task<IReadOnlyDictionary<string, EncodedPicture>> GetAsync(IEnumerable<AiChatPicture> pictures, Func<CancellationToken, Task<GgufVisionEncoder>> eye, CancellationToken ct)
    {
        var wanted = new Dictionary<string, EncodedPicture>(StringComparer.Ordinal);
        long now = ++_clock;
        var asked = pictures.ToList();
        foreach (var p in asked.OrderBy(p => p.File == null))
        {
            if (wanted.ContainsKey(p.Id)) continue;
            ct.ThrowIfCancellationRequested();
            if (!_seen.TryGetValue(p.Id, out var kept))
            {
                var made = await EncodeAsync(p.File!, await eye(ct).ConfigureAwait(false), ct).ConfigureAwait(false);
                kept = (made, made.Rows.Length * sizeof(float), now);
                Interlocked.Add(ref _bytes, kept.Bytes);
                Encoded++;
            }
            _seen[p.Id] = kept with { Used = now };
            wanted[p.Id] = kept.Picture;
        }
        long spare = _seen.Values.Where(k => k.Used != now).Sum(k => k.Bytes);
        foreach (var (id, old) in _seen.Where(k => k.Value.Used != now).OrderBy(k => k.Value.Used).ToList())
        {
            if (spare <= Spare) break;
            _seen.Remove(id);
            old.Picture.Dispose();
            Interlocked.Add(ref _bytes, -old.Bytes);
            spare -= old.Bytes;
        }
        return wanted;
    }

    private static async Task<EncodedPicture> EncodeAsync(byte[] file, GgufVisionEncoder eye, CancellationToken ct)
    {
        var format = PictureDecoder.FormatOf(file) ?? throw new AiPictureException("a picture of the chat is no picture file");
        if (format == "PNG" && PngDecoder.GetDimensions(file) is var (wide, high) && (long)wide * high > MostPixels) throw new AiPictureException($"a picture of the chat is too large: {wide} x {high}");
        if (OperatingSystem.IsBrowser() && PictureDecoder.Other == null && format is not ("TIFF" or "PNM")) return await EncodeInBrowserAsync(file, format, eye, ct).ConfigureAwait(false);
        DecodedPicture? picture;
        // The host's decoder is asked here: ML would say of a photo that it could not read that there is no decoder for its kind.
        var photo = format is "JPEG" or "WebP" ? PictureDecoder.Other : null;
        try { picture = await (photo != null ? photo(file) : PictureDecoder.DecodeAsync(file)).ConfigureAwait(false); }
        catch (NotSupportedException ex) { throw new AiPictureException($"this server cannot read a {format} file of the chat: {ex.Message}"); }
        if (picture == null) throw new AiPictureException($"a picture of the chat is a damaged {format} file{(photo != null ? ", or one that this server's decoder does not know" : "")}");
        return await eye.EncodeAsync(MemoryMarshal.Cast<byte, int>(picture.Rgba).ToArray(), picture.Width, picture.Height, ct).ConfigureAwait(false);     // (red is the low byte in both)
    }

    /// <summary>The browser reads every kind it can show, turned as the camera held it, and its pixels go to the device without passing through .NET.</summary>
    private static async Task<EncodedPicture> EncodeInBrowserAsync(byte[] file, string format, GgufVisionEncoder eye, CancellationToken ct)
    {
        var js = SpawnJSRuntime.Instance;
        using var blob = new Blob(new[] { file });
        var worker = js.GlobalThis as WorkerGlobalScope;     // (the runtime keeps it)
        ImageBitmap? bitmap = null;
        try
        {
            try { bitmap = worker != null ? await worker.CreateImageBitmap(blob) : await js.WindowThis!.CreateImageBitmap(blob); }
            catch (Exception ex) { throw new AiPictureException($"the browser cannot read a picture of the chat ({format}): {ex.Message}"); }
            int wide = (int)bitmap.Width, high = (int)bitmap.Height;
            if ((long)wide * high > MostPixels) throw new AiPictureException($"a picture of the chat is too large: {wide} x {high}");
            using var canvas = new OffscreenCanvas(wide, high);
            using var context = canvas.Get2DContext(new CanvasRenderingContext2DSettings { WillReadFrequently = true });
            context.DrawImage(bitmap, 0, 0);
            using var image = context.GetImageData(0, 0, wide, high);
            using var pixels = image.Data;
            return await eye.EncodeAsync(pixels, wide, high, ct).ConfigureAwait(false);
        }
        finally { bitmap?.Close(); bitmap?.Dispose(); }
    }

    public void Dispose()
    {
        foreach (var kept in _seen.Values) kept.Picture.Dispose();
        _seen.Clear();
        Interlocked.Exchange(ref _bytes, 0);
    }
}
