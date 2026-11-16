using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Indiko.Imaging.Memory;

namespace Indiko.Imaging.Processing;

/// <summary>What a binary threshold compares with its level.</summary>
public enum ThresholdMode
{
    /// <summary>BT.709 luma of the encoded colour: <c>0.2126 R + 0.7152 G + 0.0722 B</c>.</summary>
    Luminance,

    /// <summary>
    /// HSL saturation: <c>(max - min) / (1 - |max + min - 1|)</c> of the encoded R, G and B, 0 for grey.
    /// </summary>
    Saturation,

    /// <summary>Chroma, the largest difference between two channels: <c>max(R, G, B) - min(R, G, B)</c>.</summary>
    MaxChroma,
}

/// <summary>The binary threshold as a row function, with a pass on 8-bit storage for when it stands alone.</summary>
internal sealed class BinaryThresholdFunction
{
    private readonly float _level;
    private readonly RgbaF _upper;
    private readonly RgbaF _lower;
    private readonly ThresholdMode _mode;

    private BinaryThresholdFunction(float level, RgbaF upper, RgbaF lower, ThresholdMode mode)
    {
        if (!Enum.IsDefined(mode))
        {
            throw new ArgumentOutOfRangeException(nameof(mode));
        }

        _level = level;
        _upper = upper;
        _lower = lower;
        _mode = mode;
    }

    public static RowFunctionStep Step(string name, float level, RgbaF upper, RgbaF lower, ThresholdMode mode, Rectangle? area)
    {
        var threshold = new BinaryThresholdFunction(level, upper, lower, mode);
        PixelRowFunction function = area is { } a ? ColorKernels.Within(a, threshold.Apply) : threshold.Apply;
        RowFunctionStep? step = null;
        step = new RowFunctionStep(name, function) { Standalone = () => new BytePass(threshold, step!, area) };
        return step;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float Measure(ThresholdMode mode, float r, float g, float b)
    {
        if (mode == ThresholdMode.Luminance)
        {
            return ColorKernels.Luma(r, g, b);
        }

        var max = MathF.Max(r, MathF.Max(g, b));
        var min = MathF.Min(r, MathF.Min(g, b));
        var c = max - min;
        if (mode == ThresholdMode.MaxChroma)
        {
            return c;
        }

        var divisor = 1 - MathF.Abs(max + min - 1);
        return c <= 0 || divisor <= 0 ? 0 : c / divisor;
    }

    private void Apply(Span<RgbaF> pixels, RowPosition position)
    {
        foreach (ref var p in pixels)
        {
            Set(ref p, Measure(_mode, p.R, p.G, p.B) >= _level ? _upper : _lower);
        }
    }

    /// <summary>The threshold colour replaces colour; alpha is multiplied by the colour's alpha.</summary>
    internal static void Set(ref RgbaF p, in RgbaF color)
    {
        p.R = color.R;
        p.G = color.G;
        p.B = color.B;
        p.A *= color.A;
    }

    private sealed class BytePass(BinaryThresholdFunction t, RowFunctionStep step, Rectangle? area) : ByteRowPass(step, area)
    {
        private readonly byte[] _upper = Bytes(t._upper);
        private readonly byte[] _lower = Bytes(t._lower);

        private static byte[] Bytes(RgbaF c) => [ToByte(c.R), ToByte(c.G), ToByte(c.B)];

        private static byte ToByte(float v) => (byte)(ColorKernels.Clamp01(v) * 255f + 0.5f);

        protected override void ApplyBytes(Span<byte> pixels, int bpp, RowPosition position)
        {
            const float Scale = 1f / 255f;
            var (mode, level) = (t._mode, t._level);
            var (upperAlpha, lowerAlpha) = (t._upper.A, t._lower.A);
            var keepAlpha = bpp < 4 || (upperAlpha == 1 && lowerAlpha == 1);
            for (var o = 0; o < pixels.Length; o += bpp)
            {
                var high = Measure(mode, pixels[o] * Scale, pixels[o + 1] * Scale, pixels[o + 2] * Scale) >= level;
                var c = high ? _upper : _lower;
                pixels[o] = c[0];
                pixels[o + 1] = c[1];
                pixels[o + 2] = c[2];
                if (!keepAlpha)
                {
                    pixels[o + 3] = ToByte(pixels[o + 3] * Scale * (high ? upperAlpha : lowerAlpha));
                }
            }
        }
    }
}

/// <summary>Adaptive threshold: Bradley–Roth, on window sums of luma.</summary>
internal sealed class AdaptiveThresholdStep(int windowSize, float threshold, RgbaF upper, RgbaF lower, Rectangle? area) : PassStep
{
    internal override Pass Build() => new AdaptiveThresholdPass(windowSize, threshold, upper, lower, area);

    /// <inheritdoc/>
    public override string ToString() => $"AdaptiveThreshold({windowSize}, {threshold})";
}

/// <summary>
/// D. Bradley and G. Roth, "Adaptive Thresholding Using the Integral Image", Journal of Graphics
/// Tools 12(2), 2007: a pixel is dark when its luma is at most <c>(1 - t)</c> times the mean luma
/// of the window around it. Luma is quantised to 16 bits and summed exactly in integers. Instead
/// of a whole integral image, each band of rows keeps running column sums over the window's rows
/// and a prefix sum along the row: the same sums, with a fraction of the memory traffic.
/// </summary>
internal sealed class AdaptiveThresholdPass(int windowSize, float threshold, RgbaF upper, RgbaF lower, Rectangle? area) : Pass
{
    private const int LumaScale = 65535;

    public override PixelBuffer Run(PassContext context, PixelBuffer source, bool mayModify)
    {
        var region = ColorKernels.Clip(area, source.Width, source.Height);
        var destination = ColorKernels.Target(context, source, mayModify);
        var w = region.Width;
        var h = region.Height;

        // Rows outside the region are only copied.
        if (!ReferenceEquals(source, destination))
        {
            context.ForBands(source.Height, source.RowBytes, (from, to) =>
            {
                for (var y = from; y < to; y++)
                {
                    if (w == 0 || y < region.Y || y >= region.Bottom)
                    {
                        ColorKernels.BeginRow(source, destination, y);
                    }
                }
            });
        }

        if (w == 0 || h == 0)
        {
            return destination;
        }

        var half = (windowSize > 0 ? windowSize : Math.Max(1, w / 8)) / 2;
        var luma = new ushort[(long)w * h];
        context.ForBands(h, (long)w * 8, (from, to) =>
        {
            var floats = ArrayPool<float>.Shared.Rent(w * 4);
            try
            {
                for (var y = from; y < to; y++)
                {
                    ReadLuma(source, region.Y + y, region.X, luma.AsSpan(y * w, w), floats);
                }
            }
            finally
            {
                ArrayPool<float>.Shared.Return(floats);
            }
        });

        var factor = 1 - (double)threshold;
        var format = source.Format;
        var bytes = IsStraight8(format);
        var bpp = format.BytesPerPixel;
        byte[] upperBytes = [ToByte(upper.R), ToByte(upper.G), ToByte(upper.B)];
        byte[] lowerBytes = [ToByte(lower.R), ToByte(lower.G), ToByte(lower.B)];
        var keepAlpha = upper.A == 1 && lower.A == 1;

        // One band per thread: each band pays once for summing its first window.
        var threads = Math.Clamp(context.Configuration.MaxDegreeOfParallelism, 1, h);
        var rowsPerBand = (h + threads - 1) / threads;
        var bands = (h + rowsPerBand - 1) / rowsPerBand;
        context.ForBands(bands, (long)rowsPerBand * w * 8, (firstBand, endBand) =>
        {
            var columns = ArrayPool<int>.Shared.Rent(w);
            var prefix = ArrayPool<long>.Shared.Rent(w + 1);
            var floats = ArrayPool<float>.Shared.Rent(w * 4);
            try
            {
                for (var band = firstBand; band < endBand; band++)
                {
                    int top = -1, bottom = -1;
                    for (var y = band * rowsPerBand; y < Math.Min(h, (band + 1) * rowsPerBand); y++)
                    {
                        var newTop = Math.Max(0, y - half);
                        var newBottom = Math.Min(h - 1, y + half);
                        if (top < 0)
                        {
                            Array.Clear(columns, 0, w);
                            top = newTop;
                            bottom = top - 1;
                        }

                        for (; top < newTop; top++)
                        {
                            AddRow(columns, luma.AsSpan(top * w, w), -1);
                        }

                        for (; bottom < newBottom; bottom++)
                        {
                            AddRow(columns, luma.AsSpan((bottom + 1) * w, w), 1);
                        }

                        long sum = 0;
                        prefix[0] = 0;
                        for (var x = 0; x < w; x++)
                        {
                            sum += columns[x];
                            prefix[x + 1] = sum;
                        }

                        var rowsIn = (long)(bottom - top + 1);
                        var lumaRow = luma.AsSpan(y * w, w);
                        var sy = region.Y + y;
                        var row = ColorKernels.BeginRow(source, destination, sy).Slice(region.X * bpp, w * bpp);
                        if (!bytes)
                        {
                            FloatRows.Read(destination, sy, region.X, w, floats, premultiplied: false);
                        }

                        var pixels = MemoryMarshal.Cast<float, RgbaF>(floats.AsSpan(0, w * 4));
                        for (var x = 0; x < w; x++)
                        {
                            var left = Math.Max(0, x - half);
                            var right = Math.Min(w - 1, x + half);
                            var dark = lumaRow[x] * ((right - left + 1) * rowsIn) <= (prefix[right + 1] - prefix[left]) * factor;
                            if (!bytes)
                            {
                                BinaryThresholdFunction.Set(ref pixels[x], dark ? lower : upper);
                                continue;
                            }

                            // 8-bit straight storage: the threshold colours' bytes, directly.
                            var c = dark ? lowerBytes : upperBytes;
                            var o = x * bpp;
                            row[o] = c[0];
                            row[o + 1] = c[1];
                            row[o + 2] = c[2];
                            if (bpp == 4 && !keepAlpha)
                            {
                                row[o + 3] = (byte)(ColorKernels.Clamp01(row[o + 3] * (1f / 255f) * (dark ? lower.A : upper.A)) * 255f + 0.5f);
                            }
                        }

                        if (!bytes)
                        {
                            FloatRows.Write(destination, sy, region.X, w, floats, premultiplied: false);
                        }
                    }
                }
            }
            finally
            {
                ArrayPool<int>.Shared.Return(columns);
                ArrayPool<long>.Shared.Return(prefix);
                ArrayPool<float>.Shared.Return(floats);
            }
        });

        return destination;
    }

    private static void AddRow(int[] columns, ReadOnlySpan<ushort> row, int sign)
    {
        var c = columns.AsSpan(0, row.Length);
        if (sign > 0)
        {
            for (var x = 0; x < row.Length; x++)
            {
                c[x] += row[x];
            }
        }
        else
        {
            for (var x = 0; x < row.Length; x++)
            {
                c[x] -= row[x];
            }
        }
    }

    private static bool IsStraight8(PixelFormat format) => format == PixelFormat.Rgba8 || format == PixelFormat.Rgb8;

    private static byte ToByte(float v) => (byte)(ColorKernels.Clamp01(v) * 255f + 0.5f);

    /// <summary>16-bit BT.709 luma of <paramref name="luma"/>.Length pixels of row <paramref name="y"/> from column <paramref name="x"/>.</summary>
    private static void ReadLuma(PixelBuffer buffer, int y, int x, Span<ushort> luma, float[] scratch)
    {
        var w = luma.Length;
        var format = buffer.Format;
        if (IsStraight8(format))
        {
            // The same arithmetic as the float path: bytes scaled by 1/255, then luma.
            const float Scale = 1f / 255f;
            var bpp = format.BytesPerPixel;
            var row = buffer.GetRow(y).Slice(x * bpp, w * bpp);
            for (int i = 0, o = 0; i < w; i++, o += bpp)
            {
                luma[i] = (ushort)(ColorKernels.Clamp01(ColorKernels.Luma(row[o] * Scale, row[o + 1] * Scale, row[o + 2] * Scale)) * LumaScale + 0.5f);
            }

            return;
        }

        FloatRows.Read(buffer, y, x, w, scratch, premultiplied: false);
        for (var i = 0; i < w; i++)
        {
            var o = i * 4;
            luma[i] = (ushort)(ColorKernels.Clamp01(ColorKernels.Luma(scratch[o], scratch[o + 1], scratch[o + 2])) * LumaScale + 0.5f);
        }
    }
}
