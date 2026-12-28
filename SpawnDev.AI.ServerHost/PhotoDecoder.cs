using ILGPU.Runtime;
using SpawnDev.Codecs;
using SpawnDev.Codecs.Images;
using SpawnDev.Codecs.Images.Jpeg;
using SpawnDev.Codecs.Images.WebP;
using SpawnDev.ILGPU.ML.Preprocessing;

/// <summary>
/// JPEG and WebP for the pictures of a chat, with SpawnDev.Codecs. SpawnDev.AI.Server leaves them to the host, since that library is 29 MB and a browser reads both by itself.
/// </summary>
sealed class PhotoDecoder(Accelerator accelerator) : IDisposable
{
    // Each decoder takes one file at a time.
    private readonly SemaphoreSlim _one = new(1, 1);
    private JpegDecoderGpu? _jpeg;
    private WebPDecoderGpu? _webp;

    /// <summary>Has SpawnDev.ILGPU.ML ask it for the files that it does not read itself.</summary>
    public void Install() => PictureDecoder.Other = DecodeAsync;

    /// <summary>Null for other files and damaged ones. Throws a <see cref="NotSupportedException"/> for a picture of more than 268 million pixels.</summary>
    public async Task<DecodedPicture?> DecodeAsync(byte[] file)
    {
        var format = PictureDecoder.FormatOf(file);
        if (format is not ("JPEG" or "WebP")) return null;
        await _one.WaitAsync().ConfigureAwait(false);
        try
        {
            // A phone keeps a photo as its sensor saw it and notes how it was held: turned here, or the model would see it lying on its side.
            var picture = format == "JPEG" ? await (_jpeg ??= new(accelerator)).DecodeAsync(file, PixelFormat.Rgba8, new JpegDecodeOptions { ApplyOrientation = true }).ConfigureAwait(false)
                : await (_webp ??= new(accelerator)).DecodeAsync(file, PixelFormat.Rgba8).ConfigureAwait(false);
            return new DecodedPicture(picture.Info.Width, picture.Info.Height, picture.Pixels);
        }
        catch (ImageDecodeException) { return null; }
        catch (DecodeLimitException ex) { throw new NotSupportedException(ex.Message, ex); }     // thrown before memory is taken for it
        finally { _one.Release(); }
    }

    public void Dispose()
    {
        if (PictureDecoder.Other == DecodeAsync) PictureDecoder.Other = null;
        _jpeg?.Dispose();
        _webp?.Dispose();
    }
}
