using System.Buffers;
using System.Runtime.InteropServices;
using Indiko.Imaging.Memory;

namespace Indiko.Imaging.Processing;

/// <summary>How a histogram equalisation maps luma.</summary>
public enum HistogramMethod
{
    /// <summary>One mapping for the whole image, from its cumulative histogram.</summary>
    Global,

    /// <summary>
    /// Contrast-limited adaptive equalisation (CLAHE): a mapping per tile of a
    /// <see cref="HistogramOptions.Tiles"/> × <see cref="HistogramOptions.Tiles"/> grid, interpolated
    /// bilinearly between tile centres.
    /// </summary>
    AdaptiveTiles,

    /// <summary>
    /// Adaptive equalisation with a window that slides with each pixel: the window is the size of
    /// one tile, and each pixel is mapped by the histogram of the window around it. Slow, exact.
    /// The local histograms have at most 256 bins whatever <see cref="HistogramOptions.LuminanceLevels"/> says.
    /// </summary>
    AdaptiveSlidingWindow,

    /// <summary>A linear stretch of luma from the darkest to the brightest level present onto 0..1.</summary>
    AutoLevel,
}

/// <summary>Everything a histogram equalisation can be told.</summary>
public sealed record HistogramOptions
{
    /// <summary>The method. Default <see cref="HistogramMethod.Global"/>.</summary>
    public HistogramMethod Method { get; init; } = HistogramMethod.Global;

    /// <summary>
    /// The number of luma levels the histogram distinguishes, 2..65536. Default 256, which is exact
    /// for 8-bit images; 65536 suits 16-bit and float images.
    /// </summary>
    public int LuminanceLevels { get; init; } = 256;

    /// <summary>
    /// Limit the height of every histogram bin to <see cref="ClipLimit"/> and spread what was cut
    /// off evenly over all bins. Limits how much contrast the equalisation can add. Default false.
    /// </summary>
    public bool ClipHistogram { get; init; }

    /// <summary>
    /// The clip limit as a multiple of the mean bin height (pixels ÷ levels), at least 1 pixel.
    /// 1 flattens the histogram almost completely, so the mapping tends to the identity; larger
    /// values allow more contrast. Default 3.
    /// </summary>
    public float ClipLimit { get; init; } = 3;

    /// <summary>
    /// For the adaptive methods: the number of tiles across and down. The sliding window is the
    /// size of one tile. Default 8.
    /// </summary>
    public int Tiles { get; init; } = 8;
}

internal sealed class HistogramEqualizationStep(HistogramOptions options, Rectangle? area) : PassStep
{
    internal override Pass Build() => new HistogramEqualizationPass(options, area);

    /// <inheritdoc/>
    public override string ToString() => $"HistogramEqualization({options.Method})";
}

/// <summary>
/// Histogram equalisation of BT.709 luma Y'. Chroma is kept by keeping Cb and Cr of Y'CbCr, which
/// is the same as adding the change of luma to each of R, G and B (then clamping). Alpha is
/// untouched. The change is computed per quantised level, so a level the mapping keeps is kept
/// exactly.
/// </summary>
internal sealed class HistogramEqualizationPass(HistogramOptions options, Rectangle? area) : Pass
{
    private delegate void DeltaRow(int y, ReadOnlySpan<int> levels, Span<float> deltas);

    public override PixelBuffer Run(PassContext context, PixelBuffer source, bool mayModify)
    {
        var levels = Math.Clamp(options.LuminanceLevels, 2, 65536);
        var region = ColorKernels.Clip(area, source.Width, source.Height);
        var destination = ColorKernels.Target(context, source, mayModify);
        if (region.Width == 0 || region.Height == 0)
        {
            Apply(context, source, destination, region, levels, (_, _, d) => d.Clear());
            return destination;
        }

        switch (options.Method)
        {
            case HistogramMethod.Global:
            case HistogramMethod.AutoLevel:
                {
                    var histogram = Histogram(context, source, region, levels);
                    var deltas = new float[levels];
                    var count = (long)region.Width * region.Height;
                    if (options.Method == HistogramMethod.Global)
                    {
                        Equalize(histogram, count, levels, deltas);
                    }
                    else
                    {
                        Stretch(histogram, levels, deltas);
                    }

                    Apply(context, source, destination, region, levels, (_, l, d) =>
                    {
                        for (var x = 0; x < l.Length; x++)
                        {
                            d[x] = deltas[l[x]];
                        }
                    });
                    break;
                }

            case HistogramMethod.AdaptiveTiles:
                Tiles(context, source, destination, region, levels);
                break;
            case HistogramMethod.AdaptiveSlidingWindow:
                SlidingWindow(context, source, destination, region, levels);
                break;
            default:
                throw new NotSupportedException(options.Method.ToString());
        }

        return destination;
    }

    // ---------------- mappings ----------------

    /// <summary>
    /// The change of luma per level from the cumulative histogram, optionally clipped:
    /// <c>T(v) = (cdf(v) - cdfmin) / (n - cdfmin)</c>, where cdfmin is the count at the first occupied level.
    /// </summary>
    private void Equalize(ReadOnlySpan<long> histogram, long count, int levels, Span<float> deltas)
    {
        var limit = options.ClipHistogram ? Math.Max(1, options.ClipLimit * (double)count / levels) : double.MaxValue;
        double excess = 0;
        if (options.ClipHistogram)
        {
            foreach (var h in histogram)
            {
                if (h > limit)
                {
                    excess += h - limit;
                }
            }
        }

        var share = excess / levels;
        double cdf = 0;
        double cdfMin = -1;
        var top = levels - 1;
        for (var v = 0; v < levels; v++)
        {
            var h = Math.Min(histogram[v], limit) + share;
            cdf += h;
            if (cdfMin < 0 && h > 0)
            {
                cdfMin = cdf;
            }

            var target = cdfMin < 0 || count - cdfMin <= 0 ? (double)v / top : Math.Max(0, (cdf - cdfMin) / (count - cdfMin));
            deltas[v] = (float)(target - (double)v / top);
        }
    }

    private static void Stretch(ReadOnlySpan<long> histogram, int levels, Span<float> deltas)
    {
        var low = histogram.IndexOfAnyExcept(0L);
        var high = histogram.LastIndexOfAnyExcept(0L);
        var top = levels - 1;
        for (var v = 0; v < levels; v++)
        {
            var target = high > low ? Math.Clamp((double)(v - low) / (high - low), 0, 1) : (double)v / top;
            deltas[v] = (float)(target - (double)v / top);
        }
    }

    // ---------------- CLAHE ----------------

    private void Tiles(PassContext context, PixelBuffer source, PixelBuffer destination, Rectangle region, int levels)
    {
        var w = region.Width;
        var h = region.Height;
        var tilesX = Math.Clamp(options.Tiles, 1, w);
        var tilesY = Math.Clamp(options.Tiles, 1, h);
        var histograms = new long[tilesX * tilesY][];

        // Histograms: one band of tiles per task, so no two tasks touch the same histogram.
        context.ForBands(tilesY, (long)w * (h / tilesY) * 8, (from, to) =>
        {
            var floats = ArrayPool<float>.Shared.Rent(w * 4);
            var row = ArrayPool<int>.Shared.Rent(w);
            try
            {
                for (var ty = from; ty < to; ty++)
                {
                    var bands = new long[tilesX][];
                    for (var tx = 0; tx < tilesX; tx++)
                    {
                        bands[tx] = histograms[ty * tilesX + tx] = new long[levels];
                    }

                    var y0 = ty * h / tilesY;
                    var y1 = (ty + 1) * h / tilesY;
                    for (var y = y0; y < y1; y++)
                    {
                        ReadLevels(source, region.Y + y, region, floats, row.AsSpan(0, w), levels);
                        for (var tx = 0; tx < tilesX; tx++)
                        {
                            var histogram = bands[tx];
                            var x1 = (tx + 1) * w / tilesX;
                            for (var x = tx * w / tilesX; x < x1; x++)
                            {
                                histogram[row[x]]++;
                            }
                        }
                    }
                }
            }
            finally
            {
                ArrayPool<float>.Shared.Return(floats);
                ArrayPool<int>.Shared.Return(row);
            }
        });

        var maps = new float[tilesX * tilesY][];
        context.ForBands(maps.Length, levels * 4L, (from, to) =>
        {
            for (var t = from; t < to; t++)
            {
                var tx = t % tilesX;
                var ty = t / tilesX;
                var count = (long)((tx + 1) * w / tilesX - tx * w / tilesX) * ((ty + 1) * h / tilesY - ty * h / tilesY);
                maps[t] = new float[levels];
                Equalize(histograms[t], count, levels, maps[t]);
            }
        });

        // Bilinear interpolation between the mappings of the four nearest tile centres.
        var (left, right, weightX) = Neighbours(w, tilesX);
        var (above, below, weightY) = Neighbours(h, tilesY);
        Apply(context, source, destination, region, levels, (y, l, d) =>
        {
            var wy = weightY[y];
            var rowAbove = above[y] * tilesX;
            var rowBelow = below[y] * tilesX;
            for (var x = 0; x < l.Length; x++)
            {
                var v = l[x];
                var wx = weightX[x];
                var a = maps[rowAbove + left[x]][v] + (maps[rowAbove + right[x]][v] - maps[rowAbove + left[x]][v]) * wx;
                var b = maps[rowBelow + left[x]][v] + (maps[rowBelow + right[x]][v] - maps[rowBelow + left[x]][v]) * wx;
                d[x] = a + (b - a) * wy;
            }
        });
    }

    /// <summary>For each position, the tiles whose centres lie either side and the weight of the second.</summary>
    private static (int[] First, int[] Second, float[] Weight) Neighbours(int size, int tiles)
    {
        var first = new int[size];
        var second = new int[size];
        var weight = new float[size];
        var tileSize = (float)size / tiles;
        for (var i = 0; i < size; i++)
        {
            var f = (i + 0.5f) / tileSize - 0.5f;
            var a = (int)MathF.Floor(f);
            var t = f - a;
            if (a < 0)
            {
                (a, t) = (0, 0);
            }
            else if (a >= tiles - 1)
            {
                (a, t) = (tiles - 1, 0);
            }

            first[i] = a;
            second[i] = Math.Min(a + 1, tiles - 1);
            weight[i] = t;
        }

        return (first, second, weight);
    }

    // ---------------- sliding window ----------------

    private void SlidingWindow(PassContext context, PixelBuffer source, PixelBuffer destination, Rectangle region, int levels)
    {
        var w = region.Width;
        var h = region.Height;
        var bins = Math.Min(levels, 256);
        var halfX = Math.Max(1, w / Math.Clamp(options.Tiles, 1, w)) / 2;
        var halfY = Math.Max(1, h / Math.Clamp(options.Tiles, 1, h)) / 2;

        var map = new byte[(long)w * h];
        context.ForBands(h, (long)w * 8, (from, to) =>
        {
            var floats = ArrayPool<float>.Shared.Rent(w * 4);
            var row = ArrayPool<int>.Shared.Rent(w);
            try
            {
                for (var y = from; y < to; y++)
                {
                    ReadLevels(source, region.Y + y, region, floats, row.AsSpan(0, w), bins);
                    var target = map.AsSpan(y * w, w);
                    for (var x = 0; x < w; x++)
                    {
                        target[x] = (byte)row[x];
                    }
                }
            }
            finally
            {
                ArrayPool<float>.Shared.Return(floats);
                ArrayPool<int>.Shared.Return(row);
            }
        });

        var deltas = new float[(long)w * h];
        var clip = options.ClipHistogram;
        var clipLimit = options.ClipLimit;
        context.ForBands(h, (long)w * (2 * halfY + bins), (from, to) =>
        {
            var histogram = new int[bins];
            var top = bins - 1;
            for (var y = from; y < to; y++)
            {
                Array.Clear(histogram);
                var y0 = Math.Max(0, y - halfY);
                var y1 = Math.Min(h - 1, y + halfY);
                var rows = y1 - y0 + 1;
                for (var x = 0; x <= Math.Min(w - 1, halfX); x++)
                {
                    AddColumn(map, w, x, y0, y1, histogram, 1);
                }

                for (var x = 0; x < w; x++)
                {
                    var columns = Math.Min(w - 1, x + halfX) - Math.Max(0, x - halfX) + 1;
                    var count = rows * columns;
                    var v = map[(long)y * w + x];
                    var target = clip ? ClippedTarget(histogram, v, count, clipLimit) : Target(histogram, v, count);
                    deltas[(long)y * w + x] = (float)(target - (double)v / top);

                    if (x - halfX >= 0)
                    {
                        AddColumn(map, w, x - halfX, y0, y1, histogram, -1);
                    }

                    if (x + halfX + 1 < w)
                    {
                        AddColumn(map, w, x + halfX + 1, y0, y1, histogram, 1);
                    }
                }
            }
        });

        // The window works on at most 256 bins: changes are per pixel, so the level is ignored here.
        Apply(context, source, destination, region, levels, (y, _, d) => deltas.AsSpan(y * w, w).CopyTo(d));
    }

    private static void AddColumn(byte[] map, int width, int x, int y0, int y1, int[] histogram, int sign)
    {
        for (var y = y0; y <= y1; y++)
        {
            histogram[map[(long)y * width + x]] += sign;
        }
    }

    private static double Target(int[] histogram, int v, int count)
    {
        var cdfMin = -1;
        var cdf = 0;
        for (var i = 0; i <= v; i++)
        {
            cdf += histogram[i];
            if (cdfMin < 0 && histogram[i] > 0)
            {
                cdfMin = cdf;
            }
        }

        return count - cdfMin <= 0 ? (double)v / (histogram.Length - 1) : (double)(cdf - cdfMin) / (count - cdfMin);
    }

    private static double ClippedTarget(int[] histogram, int v, int count, float clipLimit)
    {
        var bins = histogram.Length;
        var limit = Math.Max(1, clipLimit * (double)count / bins);
        double excess = 0;
        foreach (var h in histogram)
        {
            if (h > limit)
            {
                excess += h - limit;
            }
        }

        var share = excess / bins;
        double cdf = 0;
        double cdfMin = -1;
        for (var i = 0; i <= v; i++)
        {
            var h = Math.Min(histogram[i], limit) + share;
            cdf += h;
            if (cdfMin < 0 && h > 0)
            {
                cdfMin = cdf;
            }
        }

        return count - cdfMin <= 0 ? (double)v / (bins - 1) : Math.Max(0, (cdf - cdfMin) / (count - cdfMin));
    }

    // ---------------- shared ----------------

    private static long[] Histogram(PassContext context, PixelBuffer source, Rectangle region, int levels)
    {
        var w = region.Width;
        var total = new long[levels];
        var gate = new Lock();
        context.ForBands(region.Height, (long)w * 8, (from, to) =>
        {
            var local = new long[levels];
            var floats = ArrayPool<float>.Shared.Rent(w * 4);
            var row = ArrayPool<int>.Shared.Rent(w);
            try
            {
                for (var y = from; y < to; y++)
                {
                    ReadLevels(source, region.Y + y, region, floats, row.AsSpan(0, w), levels);
                    for (var x = 0; x < w; x++)
                    {
                        local[row[x]]++;
                    }
                }
            }
            finally
            {
                ArrayPool<float>.Shared.Return(floats);
                ArrayPool<int>.Shared.Return(row);
            }

            lock (gate)
            {
                for (var i = 0; i < levels; i++)
                {
                    total[i] += local[i];
                }
            }
        });
        return total;
    }

    /// <summary>The quantised luma level of every pixel of the region in row <paramref name="y"/>; leaves the straight float pixels in <paramref name="floats"/>.</summary>
    private static void ReadLevels(PixelBuffer buffer, int y, Rectangle region, float[] floats, Span<int> row, int levels)
    {
        var w = region.Width;
        FloatRows.Read(buffer, y, region.X, w, floats, premultiplied: false);
        var top = levels - 1;
        for (var x = 0; x < w; x++)
        {
            var o = x * 4;
            row[x] = (int)(ColorKernels.Clamp01(ColorKernels.Luma(floats[o], floats[o + 1], floats[o + 2])) * top + 0.5f);
        }
    }

    /// <summary>Every row: copied when not in place, and inside the region given the change of luma <paramref name="deltaRow"/> computes.</summary>
    private static void Apply(PassContext context, PixelBuffer source, PixelBuffer destination, Rectangle region, int levels, DeltaRow deltaRow)
    {
        var w = region.Width;
        context.ForBands(source.Height, (long)source.Width * 16, (from, to) =>
        {
            var floats = ArrayPool<float>.Shared.Rent(Math.Max(1, w * 4));
            var row = ArrayPool<int>.Shared.Rent(Math.Max(1, w));
            var deltas = ArrayPool<float>.Shared.Rent(Math.Max(1, w));
            try
            {
                for (var sy = from; sy < to; sy++)
                {
                    ColorKernels.BeginRow(source, destination, sy);
                    if (w == 0 || sy < region.Y || sy >= region.Bottom)
                    {
                        continue;
                    }

                    ReadLevels(destination, sy, region, floats, row.AsSpan(0, w), levels);
                    deltaRow(sy - region.Y, row.AsSpan(0, w), deltas.AsSpan(0, w));
                    var pixels = MemoryMarshal.Cast<float, RgbaF>(floats.AsSpan(0, w * 4));
                    for (var x = 0; x < w; x++)
                    {
                        var d = deltas[x];
                        if (d == 0)
                        {
                            continue;
                        }

                        ref var p = ref pixels[x];
                        p.R = ColorKernels.Clamp01(p.R + d);
                        p.G = ColorKernels.Clamp01(p.G + d);
                        p.B = ColorKernels.Clamp01(p.B + d);
                    }

                    FloatRows.Write(destination, sy, region.X, w, floats, premultiplied: false);
                }
            }
            finally
            {
                ArrayPool<float>.Shared.Return(floats);
                ArrayPool<int>.Shared.Return(row);
                ArrayPool<float>.Shared.Return(deltas);
            }
        });
    }
}
