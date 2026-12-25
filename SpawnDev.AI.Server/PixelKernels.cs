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
    private Action<Index1D, ArrayView1D<int, Stride1D.Dense>, ArrayView1D<int, Stride1D.Dense>, int>? _look;
    private Action<Index1D, ArrayView1D<int, Stride1D.Dense>, int>? _clear;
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

    private const int Threads = 1024;

    private static void LookImpl(Index1D p, ArrayView1D<int, Stride1D.Dense> packed, ArrayView1D<int, Stride1D.Dense> counts, int pixels)
    {
        int clear = 0, solid = 0;
        for (int i = p; i < pixels; i += Threads)
        {
            int alpha = (packed[i] >> 24) & 0xFF;
            if (alpha < 255) clear++;
            if (alpha > 127) solid++;
        }
        counts[2 * p] = clear;
        counts[2 * p + 1] = solid;
    }

    /// <summary>How many pixels are at least a little see-through, and how many hide more than half of what is behind them.</summary>
    public async Task<(int Clear, int Solid)> LookAsync(ArrayView1D<int, Stride1D.Dense> packed)
    {
        using var counts = chip.Allocate1D<int>(2 * Threads);
        _look ??= chip.LoadAutoGroupedStreamKernel<Index1D, ArrayView1D<int, Stride1D.Dense>, ArrayView1D<int, Stride1D.Dense>, int>(LookImpl);
        _look(Threads, packed, counts.View, (int)packed.Length);
        await chip.SynchronizeAsync().ConfigureAwait(false);
        var all = await SpawnDev.ILGPU.SpawnDevContextExtensions.CopyToHostAsync(counts.View).ConfigureAwait(false);
        return (all.Where((_, i) => i % 2 == 0).Sum(), all.Where((_, i) => i % 2 == 1).Sum());
    }

    private static void ClearImpl(Index1D i, ArrayView1D<int, Stride1D.Dense> packed, int below)
    {
        if (((packed[i] >> 24) & 0xFF) < below) packed[i] = packed[i] & 0xFFFFFF;
    }

    /// <summary>Pixels that hide less than this (of 255) of what is behind them become wholly see-through.</summary>
    public void Clear(ArrayView1D<int, Stride1D.Dense> packed, int below)
    {
        _clear ??= chip.LoadAutoGroupedStreamKernel<Index1D, ArrayView1D<int, Stride1D.Dense>, int>(ClearImpl);
        _clear((int)packed.Length, packed, below);
    }

    public void Dispose() => _values?.Dispose();
}
