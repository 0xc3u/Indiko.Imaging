using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Indiko.Imaging.Conversion;
using Indiko.Imaging.Memory;

namespace Indiko.Imaging.Processing.Convolution;

/// <summary>
/// The per-channel median of a (2r+1)² window, on premultiplied values.
/// </summary>
/// <remarks>
/// <para>
/// 8-bit storages use the sliding-histogram median of T. S. Huang, G. J. Yang and G. Y. Tang,
/// "A fast two-dimensional median filtering algorithm", IEEE Trans. ASSP 27(1), 1979: moving one
/// pixel along a row removes the column leaving the window from a 256-bin histogram and adds the
/// column entering it, so a step costs 2(2r+1) updates instead of a sort. The median is found
/// through a two-level histogram (16 coarse bins of 16), as in S. Perreault and P. Hébert,
/// "Median filtering in constant time", IEEE Trans. Image Processing 16(9), 2007.
/// </para>
/// <para>
/// Other storages take the median of the exact float values by selection. Either way, a preserved
/// alpha is the source's own, and colour is the median of premultiplied colour divided by the
/// output alpha, so colour hidden under transparent pixels never spreads.
/// </para>
/// </remarks>
internal sealed class MedianPass(int radius, bool preserveAlpha, BorderMode border, Rectangle? area) : NeighbourhoodPass(area)
{
    protected override void Process(PassContext context, PixelBuffer source, PixelBuffer destination, Rectangle area)
    {
        var format = source.Format;
        var bytes = format.Component == ComponentType.U8 && format.Model is ColorModel.Rgba or ColorModel.Rgb or ColorModel.Gray;
        var window = (2L * radius + 1) * (2 * radius + 1);
        if (bytes)
        {
            Tiles.Run(context, area, int.MaxValue, Math.Max(16, 4 * radius), 4 * (2L * radius + 1) * 2, tile => BytesTile(source, destination, tile));
        }
        else
        {
            Tiles.Run(context, area, int.MaxValue, Math.Max(16, 4 * radius), 4 * window * 4, tile => FloatTile(source, destination, tile));
        }
    }

    // ---------------- 8-bit: sliding histograms ----------------

    private void BytesTile(PixelBuffer source, PixelBuffer destination, Rectangle tile)
    {
        var format = source.Format;
        var channels = format.Channels;
        var hasAlpha = format.HasAlpha;
        var premultiply = hasAlpha && !format.Premultiplied;
        var r = radius;
        var size = 2 * r + 1;
        var padded = tile.Width + 2 * r;
        var rowBytes = padded * channels;
        var ringRows = size;
        var median = (size * size) / 2;

        // Which channels take a median; a preserved alpha is copied from the source instead.
        var filtered = hasAlpha && preserveAlpha ? channels - 1 : channels;

        var pool = ArrayPool<byte>.Shared;
        var ring = pool.Rent(ringRows * rowBytes);
        var output = pool.Rent(tile.Width * channels);
        var fine = new int[channels * 256];
        var coarse = new int[channels * 16];
        var columns = new int[padded];
        var starts = new int[size];
        for (var x = 0; x < padded; x++)
        {
            columns[x] = Border.Map(tile.X - r + x, source.Width, border);
        }

        try
        {
            var first = tile.Y - r;
            for (var j = 0; j < 2 * r; j++)
            {
                LoadBytes(source, first + j, columns, channels, premultiply, ring.AsSpan((j % ringRows) * rowBytes, rowBytes));
            }

            for (var y = tile.Y; y < tile.Bottom; y++)
            {
                var newest = y - first + r;
                LoadBytes(source, first + newest, columns, channels, premultiply, ring.AsSpan((newest % ringRows) * rowBytes, rowBytes));

                // The window's rows in the ring, top to bottom.
                for (var k = 0; k < size; k++)
                {
                    starts[k] = ((y - first + k) % ringRows) * rowBytes;
                }

                Array.Clear(fine);
                Array.Clear(coarse);
                ref var ringRef = ref MemoryMarshal.GetArrayDataReference(ring);
                ref var fineRef = ref MemoryMarshal.GetArrayDataReference(fine);
                ref var coarseRef = ref MemoryMarshal.GetArrayDataReference(coarse);

                // The first window: columns 0 … 2r of the padded row.
                for (var x = 0; x < size; x++)
                {
                    AddColumn(ref ringRef, starts, x * channels, filtered, ref fineRef, ref coarseRef, 1);
                }

                for (var x = 0; x < tile.Width; x++)
                {
                    if (x > 0)
                    {
                        AddColumn(ref ringRef, starts, (x - 1) * channels, filtered, ref fineRef, ref coarseRef, -1);
                        AddColumn(ref ringRef, starts, (x + 2 * r) * channels, filtered, ref fineRef, ref coarseRef, 1);
                    }

                    for (var c = 0; c < filtered; c++)
                    {
                        output[x * channels + c] = Find(ref Unsafe.Add(ref fineRef, c * 256), ref Unsafe.Add(ref coarseRef, c * 16), median);
                    }
                }

                var target = destination.GetRow(y).Slice(tile.X * channels, tile.Width * channels);
                var result = output.AsSpan(0, tile.Width * channels);
                if (hasAlpha && preserveAlpha)
                {
                    var src = source.GetRow(y).Slice(tile.X * channels, tile.Width * channels);
                    for (var x = 0; x < tile.Width; x++)
                    {
                        var a = src[x * channels + channels - 1];
                        result[x * channels + channels - 1] = a;
                        if (!premultiply)
                        {
                            // Premultiplied storage: colour may not exceed the kept alpha.
                            for (var c = 0; c < channels - 1; c++)
                            {
                                result[x * channels + c] = Math.Min(result[x * channels + c], a);
                            }
                        }
                    }
                }

                if (premultiply)
                {
                    FastPaths.Unpremultiply8(result, target, tile.Width);
                }
                else
                {
                    result.CopyTo(target);
                }
            }
        }
        finally
        {
            pool.Return(ring);
            pool.Return(output);
        }
    }

    private void LoadBytes(PixelBuffer source, int virtualRow, int[] columns, int channels, bool premultiply, Span<byte> row)
    {
        var input = source.GetRow(Border.Map(virtualRow, source.Height, border));
        var padded = columns.Length;
        switch (channels)
        {
            case 4:
                var i4 = MemoryMarshal.Cast<byte, uint>(input);
                var o4 = MemoryMarshal.Cast<byte, uint>(row);
                for (var x = 0; x < padded; x++)
                {
                    o4[x] = i4[columns[x]];
                }

                if (premultiply)
                {
                    FastPaths.Premultiply8(row, row, padded);
                }

                break;
            case 3:
                for (var x = 0; x < padded; x++)
                {
                    var s = columns[x] * 3;
                    row[x * 3] = input[s];
                    row[x * 3 + 1] = input[s + 1];
                    row[x * 3 + 2] = input[s + 2];
                }

                break;
            default:
                for (var x = 0; x < padded; x++)
                {
                    row[x] = input[columns[x]];
                }

                break;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AddColumn(ref byte ring, int[] starts, int offset, int filtered, ref int fine, ref int coarse, int delta)
    {
        var channels = filtered;
        for (var k = 0; k < starts.Length; k++)
        {
            ref var p = ref Unsafe.Add(ref ring, starts[k] + offset);
            for (var c = 0; c < channels; c++)
            {
                int v = Unsafe.Add(ref p, c);
                Unsafe.Add(ref fine, c * 256 + v) += delta;
                Unsafe.Add(ref coarse, c * 16 + (v >> 4)) += delta;
            }
        }
    }

    /// <summary>The value of rank <paramref name="rank"/> (0-based) in a two-level histogram.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte Find(ref int fine, ref int coarse, int rank)
    {
        var bin = 0;
        var below = 0;
        while (below + Unsafe.Add(ref coarse, bin) <= rank)
        {
            below += Unsafe.Add(ref coarse, bin);
            bin++;
        }

        var v = bin * 16;
        while (below + Unsafe.Add(ref fine, v) <= rank)
        {
            below += Unsafe.Add(ref fine, v);
            v++;
        }

        return (byte)v;
    }

    // ---------------- every other storage: selection on floats ----------------

    private void FloatTile(PixelBuffer source, PixelBuffer destination, Rectangle tile)
    {
        var r = radius;
        var size = 2 * r + 1;
        var padded = tile.Width + 2 * r;
        var rowFloats = padded * 4;
        var ringRows = size;
        var median = (size * size) / 2;
        var hasAlpha = source.Format.HasAlpha;
        var filtered = hasAlpha && preserveAlpha ? 3 : 4;

        var pool = ArrayPool<float>.Shared;
        var ring = pool.Rent(ringRows * rowFloats);
        var output = pool.Rent(tile.Width * 4);
        var values = new float[size * size];
        try
        {
            var first = tile.Y - r;
            for (var j = 0; j < 2 * r; j++)
            {
                PremultipliedRows.ReadPadded(source, Border.Map(first + j, source.Height, border), tile.X - r, padded, border, ring.AsSpan((j % ringRows) * rowFloats, rowFloats));
            }

            for (var y = tile.Y; y < tile.Bottom; y++)
            {
                var newest = y - first + r;
                PremultipliedRows.ReadPadded(source, Border.Map(first + newest, source.Height, border), tile.X - r, padded, border, ring.AsSpan((newest % ringRows) * rowFloats, rowFloats));

                var result = output.AsSpan(0, tile.Width * 4);
                if (filtered == 3)
                {
                    PremultipliedRows.Read(source, y, tile.X, tile.Width, result);
                }

                for (var x = 0; x < tile.Width; x++)
                {
                    for (var c = 0; c < filtered; c++)
                    {
                        var n = 0;
                        for (var k = 0; k < size; k++)
                        {
                            var row = ((y - first + k) % ringRows) * rowFloats;
                            for (var dx = 0; dx < size; dx++)
                            {
                                values[n++] = ring[row + (x + dx) * 4 + c];
                            }
                        }

                        result[x * 4 + c] = Select(values, median);
                    }
                }

                if (filtered == 3)
                {
                    // The colour median may exceed the kept alpha; keep it inside.
                    for (var x = 0; x < tile.Width; x++)
                    {
                        var a = result[x * 4 + 3];
                        result[x * 4] = Math.Min(result[x * 4], a);
                        result[x * 4 + 1] = Math.Min(result[x * 4 + 1], a);
                        result[x * 4 + 2] = Math.Min(result[x * 4 + 2], a);
                    }
                }

                PremultipliedRows.Write(destination, y, tile.X, tile.Width, result);
            }
        }
        finally
        {
            pool.Return(ring);
            pool.Return(output);
        }
    }

    /// <summary>The <paramref name="k"/>-th smallest value (0-based), by Hoare's selection; reorders <paramref name="values"/>.</summary>
    internal static float Select(Span<float> values, int k)
    {
        var lo = 0;
        var hi = values.Length - 1;
        while (lo < hi)
        {
            var pivot = values[(lo + hi) >>> 1];
            var i = lo;
            var j = hi;
            while (i <= j)
            {
                while (values[i] < pivot)
                {
                    i++;
                }

                while (values[j] > pivot)
                {
                    j--;
                }

                if (i <= j)
                {
                    (values[i], values[j]) = (values[j], values[i]);
                    i++;
                    j--;
                }
            }

            if (k <= j)
            {
                hi = j;
            }
            else if (k >= i)
            {
                lo = i;
            }
            else
            {
                return values[k];
            }
        }

        return values[k];
    }
}
