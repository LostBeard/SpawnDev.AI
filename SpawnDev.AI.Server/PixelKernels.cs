using ILGPU;
using ILGPU.Runtime;

namespace SpawnDev.AI.Server;

/// <summary>
/// Pictures on the chip, both ways: four bytes for each pixel in one int, red lowest, as canvases and PNG files have them, and three floats from 0 to 1 for each pixel, as the pipelines of
/// SpawnDev.ILGPU.ML take and give them. So the pixels of a page never have to pass through .NET.
/// </summary>
internal sealed class PixelKernels(Accelerator chip) : IDisposable
{
    private Action<Index1D, ArrayView1D<int, Stride1D.Dense>, ArrayView1D<float, Stride1D.Dense>, ArrayView1D<float, Stride1D.Dense>>? _unpack;
    private Action<Index1D, ArrayView1D<float, Stride1D.Dense>, ArrayView1D<int, Stride1D.Dense>>? _pack;
    // What each byte is as a float. WebGPU allows a division on the chip to be off by a little, and the picture would then not be the one that is drawn from the bytes.
    private MemoryBuffer1D<float, Stride1D.Dense>? _values;

    private static void UnpackImpl(Index1D i, ArrayView1D<int, Stride1D.Dense> packed, ArrayView1D<float, Stride1D.Dense> values, ArrayView1D<float, Stride1D.Dense> picture)
        => picture[i] = values[(packed[i / 3] >> ((i % 3) << 3)) & 0xFF]; // << 3: Microsoft's older shader compiler folds some shifts by 8 * x wrongly

    // The same steps as in the pipelines that hand out bytes.
    private static int Level(float value)
    {
        int level = (int)(value * 255f + 0.5f);
        return level < 0 ? 0 : level > 255 ? 255 : level;
    }

    private static void PackImpl(Index1D i, ArrayView1D<float, Stride1D.Dense> picture, ArrayView1D<int, Stride1D.Dense> packed)
    {
        int at = 3 * (int)i;
        packed[i] = Level(picture[at]) | (Level(picture[at + 1]) << 8) | (Level(picture[at + 2]) << 16) | (255 << 24);
    }

    /// <summary>The bytes as floats, without the fourth one.</summary>
    public void Unpack(ArrayView1D<int, Stride1D.Dense> packed, ArrayView1D<float, Stride1D.Dense> picture)
    {
        _values ??= chip.Allocate1D([.. Enumerable.Range(0, 256).Select(b => b / 255f)]);
        _unpack ??= chip.LoadAutoGroupedStreamKernel<Index1D, ArrayView1D<int, Stride1D.Dense>, ArrayView1D<float, Stride1D.Dense>, ArrayView1D<float, Stride1D.Dense>>(UnpackImpl);
        _unpack((int)picture.Length, packed, _values.View, picture);
    }

    /// <summary>The floats as bytes; the fourth one is 255.</summary>
    public void Pack(ArrayView1D<float, Stride1D.Dense> picture, ArrayView1D<int, Stride1D.Dense> packed)
    {
        _pack ??= chip.LoadAutoGroupedStreamKernel<Index1D, ArrayView1D<float, Stride1D.Dense>, ArrayView1D<int, Stride1D.Dense>>(PackImpl);
        _pack((int)packed.Length, picture, packed);
    }

    public void Dispose() => _values?.Dispose();
}
