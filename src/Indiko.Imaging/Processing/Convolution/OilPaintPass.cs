using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using Indiko.Imaging.Memory;

namespace Indiko.Imaging.Processing.Convolution;

/// <summary>
/// The oil-paint effect: each pixel takes the mean colour of the most common intensity level in a
/// (2r+1)² window around it.
/// </summary>
/// <remarks>
/// Intensity is the mean of the three premultiplied colour channels, cut into
/// <c>levels</c> equal bins; ties go to the darker bin. The window's per-bin counts and colour
/// sums slide along each row as in a sliding-histogram median (Huang, Yang and Tang, 1979): a step
/// removes the leaving column and adds the entering one, so the cost per pixel grows with the
/// radius, not its square. Colour and alpha are averaged premultiplied.
/// </remarks>
internal sealed class OilPaintPass(int levels, int radius, BorderMode border, Rectangle? area) : NeighbourhoodPass(area)
{
    protected override void Process(PassContext context, PixelBuffer source, PixelBuffer destination, Rectangle area) =>
        Tiles.Run(context, area, 1 << 20, Math.Max(16, 2 * radius), 2 * (2L * radius + 1) * 4 + levels, tile => RunTile(source, destination, tile));

    private void RunTile(PixelBuffer source, PixelBuffer destination, Rectangle tile)
    {
        var r = radius;
        var size = 2 * r + 1;
        var padded = tile.Width + 2 * r;
        var rowFloats = padded * 4;
        var ringRows = size;

        var floatPool = ArrayPool<float>.Shared;
        var bytePool = ArrayPool<byte>.Shared;
        var ring = floatPool.Rent(ringRows * rowFloats);
        var bins = bytePool.Rent(ringRows * padded);
        var output = floatPool.Rent(tile.Width * 4);
        var counts = new int[levels];
        var sums = new float[levels * 4];
        var starts = new int[size];
        try
        {
            var first = tile.Y - r;
            for (var j = 0; j < 2 * r; j++)
            {
                Load(source, first + j, tile.X - r, padded, ring.AsSpan((j % ringRows) * rowFloats, rowFloats), bins.AsSpan((j % ringRows) * padded, padded));
            }

            for (var y = tile.Y; y < tile.Bottom; y++)
            {
                var newest = y - first + r;
                Load(source, first + newest, tile.X - r, padded, ring.AsSpan((newest % ringRows) * rowFloats, rowFloats), bins.AsSpan((newest % ringRows) * padded, padded));
                for (var k = 0; k < size; k++)
                {
                    starts[k] = (y - first + k) % ringRows;
                }

                Array.Clear(counts);
                Array.Clear(sums);
                ref var pixels = ref MemoryMarshal.GetArrayDataReference(ring);
                ref var binRef = ref MemoryMarshal.GetArrayDataReference(bins);
                ref var countRef = ref MemoryMarshal.GetArrayDataReference(counts);
                ref var sumRef = ref MemoryMarshal.GetArrayDataReference(sums);
                for (var x = 0; x < size; x++)
                {
                    Column(ref pixels, ref binRef, starts, rowFloats, padded, x, ref countRef, ref sumRef, 1);
                }

                var result = output.AsSpan(0, tile.Width * 4);
                for (var x = 0; x < tile.Width; x++)
                {
                    if (x > 0)
                    {
                        Column(ref pixels, ref binRef, starts, rowFloats, padded, x - 1, ref countRef, ref sumRef, -1);
                        Column(ref pixels, ref binRef, starts, rowFloats, padded, x + 2 * r, ref countRef, ref sumRef, 1);
                    }

                    var best = 0;
                    for (var b = 1; b < levels; b++)
                    {
                        if (counts[b] > counts[best])
                        {
                            best = b;
                        }
                    }

                    var mean = Vector128.LoadUnsafe(ref sumRef, (nuint)(best * 4)) / Vector128.Create((float)counts[best]);
                    mean.StoreUnsafe(ref MemoryMarshal.GetReference(result), (nuint)(x * 4));
                }

                PremultipliedRows.Write(destination, y, tile.X, tile.Width, result);
            }
        }
        finally
        {
            floatPool.Return(ring);
            bytePool.Return(bins);
            floatPool.Return(output);
        }
    }

    private void Load(PixelBuffer source, int virtualRow, int x0, int count, Span<float> row, Span<byte> bins)
    {
        PremultipliedRows.ReadPadded(source, Border.Map(virtualRow, source.Height, border), x0, count, border, row);
        var scale = levels / 3f;
        var top = levels - 1;
        for (var x = 0; x < count; x++)
        {
            var sum = row[x * 4] + row[x * 4 + 1] + row[x * 4 + 2];
            var bin = (int)(sum * scale);
            bins[x] = (byte)(bin < 0 ? 0 : bin > top ? top : bin);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Column(ref float pixels, ref byte bins, int[] starts, int rowFloats, int padded, int x, ref int counts, ref float sums, int delta)
    {
        var sign = Vector128.Create((float)delta);
        for (var k = 0; k < starts.Length; k++)
        {
            var slot = starts[k];
            int bin = Unsafe.Add(ref bins, slot * padded + x);
            Unsafe.Add(ref counts, bin) += delta;
            ref var s = ref Unsafe.Add(ref sums, bin * 4);
            var p = Vector128.LoadUnsafe(ref pixels, (nuint)(slot * rowFloats + x * 4));
            Vector128.FusedMultiplyAdd(p, sign, Vector128.LoadUnsafe(ref s)).StoreUnsafe(ref s);
        }
    }
}
