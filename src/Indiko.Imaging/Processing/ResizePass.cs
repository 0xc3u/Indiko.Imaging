using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using Indiko.Imaging.Conversion;
using Indiko.Imaging.Memory;

namespace Indiko.Imaging.Processing;

/// <summary>
/// Separable resampling: horizontally over every source row in parallel, then vertically over
/// every output row in parallel. Works in float RGBA, optionally premultiplied and in linear light.
/// </summary>
internal sealed class ResizePass(ResizeOptions options) : Pass
{
    public override PixelBuffer Run(PassContext context, PixelBuffer source, bool mayModify)
    {
        var layout = ResizeLayout.Compute(options, source.Width, source.Height);
        if (layout.IsIdentity(source.Width, source.Height))
        {
            return source;
        }

        var format = source.Format;
        var destination = context.Allocate(layout.CanvasWidth, layout.CanvasHeight, format);
        try
        {
            FillPadding(context, destination, layout);
            if (options.Resampler.IsNearest)
            {
                Nearest(context, source, destination, layout);
            }
            else
            {
                Filtered(context, source, destination, layout);
            }
        }
        catch
        {
            destination.Dispose();
            throw;
        }

        return destination;
    }

    private void FillPadding(PassContext context, PixelBuffer destination, ResizeLayout layout)
    {
        if (layout.Content == new Rectangle(0, 0, layout.CanvasWidth, layout.CanvasHeight))
        {
            return;
        }

        var bpp = destination.Format.BytesPerPixel;
        Span<float> color = [options.PadColor.R, options.PadColor.G, options.PadColor.B, options.PadColor.A];
        var pixel = new byte[bpp];
        PixelConverter.Convert(ExchangeFormat.RgbaF32, MemoryMarshal.AsBytes(color), destination.Format, pixel, 1);
        var content = layout.Content;
        context.ForBands(destination.Height, destination.RowBytes, (from, to) =>
        {
            for (var y = from; y < to; y++)
            {
                var row = destination.GetRow(y);
                var inside = y >= content.Y && y < content.Bottom;
                for (var x = 0; x < destination.Width; x++)
                {
                    if (!inside || x < content.X || x >= content.Right)
                    {
                        pixel.CopyTo(row.Slice(x * bpp, bpp));
                    }
                }
            }
        });
    }

    private static void Nearest(PassContext context, PixelBuffer source, PixelBuffer destination, ResizeLayout layout)
    {
        var bpp = source.Format.BytesPerPixel;
        var content = layout.Content;
        var columns = new int[content.Width];
        for (var x = 0; x < columns.Length; x++)
        {
            columns[x] = Math.Clamp((int)(layout.SourceX + (x + 0.5) * layout.SourceWidth / content.Width), 0, source.Width - 1);
        }

        context.ForBands(content.Height, content.Width * bpp, (from, to) =>
        {
            for (var y = from; y < to; y++)
            {
                var sy = Math.Clamp((int)(layout.SourceY + (y + 0.5) * layout.SourceHeight / content.Height), 0, source.Height - 1);
                var input = source.GetRow(sy);
                var output = destination.GetRow(content.Y + y)[(content.X * bpp)..];
                switch (bpp)
                {
                    case 4:
                        var i4 = MemoryMarshal.Cast<byte, uint>(input);
                        var o4 = MemoryMarshal.Cast<byte, uint>(output);
                        for (var x = 0; x < columns.Length; x++)
                        {
                            o4[x] = i4[columns[x]];
                        }

                        break;
                    default:
                        for (var x = 0; x < columns.Length; x++)
                        {
                            input.Slice(columns[x] * bpp, bpp).CopyTo(output.Slice(x * bpp, bpp));
                        }

                        break;
                }
            }
        });
    }

    private void Filtered(PassContext context, PixelBuffer source, PixelBuffer destination, ResizeLayout layout)
    {
        var format = source.Format;
        var content = layout.Content;
        var horizontal = Kernel.Build(options.Resampler, layout.SourceX, layout.SourceWidth, source.Width, content.Width);
        var vertical = Kernel.Build(options.Resampler, layout.SourceY, layout.SourceHeight, source.Height, content.Height);
        var light = new LightTransfer(options.Linear);
        var premultiply = options.PremultiplyAlpha && format.HasAlpha;
        var codec = PixelConverter.CodecFor(format);
        var rgba8 = format == PixelFormat.Rgba8 || format == PixelFormat.Rgba8Premultiplied;

        // Only the source rows and columns some output pixel reads.
        var firstRow = vertical.First;
        var rowCount = vertical.End - firstRow;
        var firstColumn = horizontal.First;
        var columnCount = horizontal.End - firstColumn;
        var outWidth = content.Width;

        var intermediate = ArrayPool<float>.Shared.Rent(rowCount * outWidth * 4);
        try
        {
            // Horizontal: each needed source row to a row of output width.
            context.ForBands(rowCount, (long)columnCount * 16, (from, to) =>
            {
                var expanded = ArrayPool<float>.Shared.Rent(columnCount * 4);
                try
                {
                    for (var r = from; r < to; r++)
                    {
                        var input = source.GetRow(firstRow + r).Slice(firstColumn * format.BytesPerPixel, columnCount * format.BytesPerPixel);
                        var floats = expanded.AsSpan(0, columnCount * 4);
                        if (rgba8)
                        {
                            FastPaths.U8ToF32x4(input, MemoryMarshal.AsBytes(floats), columnCount);
                        }
                        else
                        {
                            codec.ToRgbaF(input, floats, columnCount);
                        }

                        if (format.Premultiplied)
                        {
                            PixelConverter.Unpremultiply(floats);
                        }

                        light.ToWorking(floats, rgba8 && !format.Premultiplied);
                        if (premultiply)
                        {
                            PixelConverter.Premultiply(floats);
                        }

                        horizontal.Apply(floats, firstColumn, intermediate.AsSpan(r * outWidth * 4, outWidth * 4));
                    }
                }
                finally
                {
                    ArrayPool<float>.Shared.Return(expanded);
                }
            });

            // Vertical: each output row from the intermediate rows.
            context.ForBands(content.Height, (long)outWidth * 16 * vertical.MaxTaps, (from, to) =>
            {
                var accumulator = ArrayPool<float>.Shared.Rent(outWidth * 4);
                try
                {
                    var acc = accumulator.AsSpan(0, outWidth * 4);
                    var bpp = format.BytesPerPixel;
                    for (var y = from; y < to; y++)
                    {
                        vertical.Accumulate(y, intermediate, firstRow, outWidth * 4, acc);
                        if (premultiply)
                        {
                            PixelConverter.Unpremultiply(acc);
                        }

                        light.FromWorking(acc);
                        if (format.Premultiplied)
                        {
                            PixelConverter.Premultiply(acc);
                        }

                        var output = destination.GetRow(content.Y + y).Slice(content.X * bpp, outWidth * bpp);
                        if (rgba8)
                        {
                            FastPaths.F32ToU8x4(MemoryMarshal.AsBytes(acc), output, outWidth);
                        }
                        else
                        {
                            codec.FromRgbaF(acc, output, outWidth);
                        }
                    }
                }
                finally
                {
                    ArrayPool<float>.Shared.Return(accumulator);
                }
            });
        }
        finally
        {
            ArrayPool<float>.Shared.Return(intermediate);
        }
    }

    /// <summary>One-dimensional filter weights for every output position.</summary>
    private sealed class Kernel
    {
        private int[] _starts = [];
        private int[] _counts = [];
        private float[] _weights = [];

        public int MaxTaps { get; private set; }

        /// <summary>The first source index any output position reads.</summary>
        public int First { get; private set; }

        /// <summary>One past the last source index any output position reads.</summary>
        public int End { get; private set; }

        public static Kernel Build(Resampler filter, double sourceStart, double sourceLength, int sourceSize, int outputLength)
        {
            var scale = sourceLength / outputLength;
            var filterScale = Math.Max(scale, 1);
            var support = filter.Radius * filterScale;
            var maxTaps = (int)Math.Ceiling(support * 2) + 2;
            var kernel = new Kernel
            {
                _starts = new int[outputLength],
                _counts = new int[outputLength],
                _weights = new float[outputLength * maxTaps],
                MaxTaps = maxTaps,
                First = int.MaxValue,
                End = 0,
            };

            Span<double> w = stackalloc double[maxTaps];
            for (var i = 0; i < outputLength; i++)
            {
                var center = sourceStart + (i + 0.5) * scale;
                var left = Math.Max(0, (int)Math.Floor(center - support));
                var right = Math.Min(sourceSize, (int)Math.Ceiling(center + support));
                var count = 0;
                double sum = 0;
                for (var s = left; s < right && count < maxTaps; s++)
                {
                    var value = filter.Evaluate((s + 0.5 - center) / filterScale);
                    w[count++] = value;
                    sum += value;
                }

                // Trim zero weights at both ends so the inner loops do no wasted work.
                var lead = 0;
                while (lead < count - 1 && w[lead] == 0)
                {
                    lead++;
                }

                while (count - 1 > lead && w[count - 1] == 0)
                {
                    count--;
                }

                if (sum == 0)
                {
                    // Narrower than one source pixel: take the nearest one.
                    var nearest = Math.Clamp((int)center, 0, sourceSize - 1);
                    kernel._starts[i] = nearest;
                    kernel._counts[i] = 1;
                    kernel._weights[i * maxTaps] = 1;
                }
                else
                {
                    kernel._starts[i] = left + lead;
                    kernel._counts[i] = count - lead;
                    for (var k = lead; k < count; k++)
                    {
                        kernel._weights[i * maxTaps + k - lead] = (float)(w[k] / sum);
                    }
                }

                kernel.First = Math.Min(kernel.First, kernel._starts[i]);
                kernel.End = Math.Max(kernel.End, kernel._starts[i] + kernel._counts[i]);
            }

            return kernel;
        }

        /// <summary>Resample one row of RGBA floats that starts at source index <paramref name="offset"/>.</summary>
        public void Apply(ReadOnlySpan<float> row, int offset, Span<float> output)
        {
            ref var source = ref MemoryMarshal.GetReference(row);
            ref var target = ref MemoryMarshal.GetReference(output);
            ref var weights = ref MemoryMarshal.GetArrayDataReference(_weights);
            var n = _starts.Length;
            for (var i = 0; i < n; i++)
            {
                ref var w = ref Unsafe.Add(ref weights, i * MaxTaps);
                var start = (_starts[i] - offset) * 4;
                var count = _counts[i];
                var acc0 = Vector128<float>.Zero;
                var acc1 = Vector128<float>.Zero;
                var k = 0;
                for (; k + 1 < count; k += 2)
                {
                    acc0 += Vector128.LoadUnsafe(ref source, (nuint)(start + k * 4)) * Unsafe.Add(ref w, k);
                    acc1 += Vector128.LoadUnsafe(ref source, (nuint)(start + k * 4 + 4)) * Unsafe.Add(ref w, k + 1);
                }

                if (k < count)
                {
                    acc0 += Vector128.LoadUnsafe(ref source, (nuint)(start + k * 4)) * Unsafe.Add(ref w, k);
                }

                (acc0 + acc1).StoreUnsafe(ref target, (nuint)(i * 4));
            }
        }

        /// <summary>Sum the weighted intermediate rows for output row <paramref name="y"/>.</summary>
        public void Accumulate(int y, float[] rows, int firstRow, int rowLength, Span<float> output)
        {
            var start = _starts[y] - firstRow;
            var count = _counts[y];
            ref var acc = ref MemoryMarshal.GetReference(output);
            ref var data = ref MemoryArrayStart(rows);
            var w0 = _weights[y * MaxTaps];
            var r0 = start * rowLength;
            var i = 0;
            for (; i + 8 <= rowLength; i += 8)
            {
                (Vector256.LoadUnsafe(ref data, (nuint)(r0 + i)) * w0).StoreUnsafe(ref acc, (nuint)i);
            }

            for (; i < rowLength; i++)
            {
                Unsafe.Add(ref acc, i) = Unsafe.Add(ref data, r0 + i) * w0;
            }

            for (var k = 1; k < count; k++)
            {
                var w = _weights[y * MaxTaps + k];
                var r = (start + k) * rowLength;
                i = 0;
                for (; i + 8 <= rowLength; i += 8)
                {
                    (Vector256.LoadUnsafe(ref acc, (nuint)i) + Vector256.LoadUnsafe(ref data, (nuint)(r + i)) * w).StoreUnsafe(ref acc, (nuint)i);
                }

                for (; i < rowLength; i++)
                {
                    Unsafe.Add(ref acc, i) += Unsafe.Add(ref data, r + i) * w;
                }
            }
        }

        private static ref float MemoryArrayStart(float[] array) => ref MemoryMarshal.GetArrayDataReference(array);
    }
}

/// <summary>Where a resize puts what.</summary>
internal readonly record struct ResizeLayout(
    int CanvasWidth,
    int CanvasHeight,
    Rectangle Content,
    double SourceX,
    double SourceY,
    double SourceWidth,
    double SourceHeight)
{
    public bool IsIdentity(int width, int height) =>
        CanvasWidth == width && CanvasHeight == height && Content == new Rectangle(0, 0, width, height)
        && SourceX == 0 && SourceY == 0 && SourceWidth == width && SourceHeight == height;

    public static ResizeLayout Compute(ResizeOptions options, int sourceWidth, int sourceHeight)
    {
        var (tw, th) = (options.Size.Width, options.Size.Height);
        if (tw < 0 || th < 0 || (tw == 0 && th == 0))
        {
            throw new ArgumentException($"A resize to {options.Size} is not possible.", nameof(options));
        }

        // One zero dimension follows the aspect ratio.
        if (tw == 0)
        {
            tw = Math.Max(1, (int)Math.Round((double)sourceWidth * th / sourceHeight));
        }
        else if (th == 0)
        {
            th = Math.Max(1, (int)Math.Round((double)sourceHeight * tw / sourceWidth));
        }

        double sw = sourceWidth, sh = sourceHeight;
        var fitInside = Math.Min(tw / sw, th / sh);
        var cover = Math.Max(tw / sw, th / sh);
        switch (options.Mode)
        {
            case FitMode.Stretch:
                return new(tw, th, new Rectangle(0, 0, tw, th), 0, 0, sw, sh);

            case FitMode.Max:
            {
                var (w, h) = Scaled(sw, sh, fitInside);
                return new(w, h, new Rectangle(0, 0, w, h), 0, 0, sw, sh);
            }

            case FitMode.Min:
            {
                var (w, h) = Scaled(sw, sh, cover);
                return new(w, h, new Rectangle(0, 0, w, h), 0, 0, sw, sh);
            }

            case FitMode.Pad:
            case FitMode.BoxPad:
            {
                var scale = options.Mode == FitMode.BoxPad ? Math.Min(1, fitInside) : fitInside;
                var (w, h) = Scaled(sw, sh, scale);
                var (x, y) = Place(options.Anchor, tw - w, th - h);
                return new(tw, th, new Rectangle(x, y, w, h), 0, 0, sw, sh);
            }

            case FitMode.Crop:
            {
                // The part of the source that, scaled to cover, fills the target exactly.
                var cw = tw / cover;
                var ch = th / cover;
                double cx, cy;
                if (options.Center is { } center)
                {
                    cx = Math.Clamp(center.X * sw - cw / 2, 0, sw - cw);
                    cy = Math.Clamp(center.Y * sh - ch / 2, 0, sh - ch);
                }
                else
                {
                    var (px, py) = PlaceFraction(options.Anchor);
                    cx = (sw - cw) * px;
                    cy = (sh - ch) * py;
                }

                return new(tw, th, new Rectangle(0, 0, tw, th), cx, cy, cw, ch);
            }

            default:
            {
                var target = options.TargetRectangle ?? throw new ArgumentException("A manual resize needs a target rectangle.", nameof(options));
                if (target.Width <= 0 || target.Height <= 0 || target.X < 0 || target.Y < 0 || target.Right > tw || target.Bottom > th)
                {
                    throw new ArgumentException($"The target rectangle {target} does not lie inside {tw}×{th}.", nameof(options));
                }

                return new(tw, th, target, 0, 0, sw, sh);
            }
        }
    }

    private static (int, int) Scaled(double w, double h, double scale) =>
        (Math.Max(1, (int)Math.Round(w * scale)), Math.Max(1, (int)Math.Round(h * scale)));

    private static (double X, double Y) PlaceFraction(Anchor anchor) => anchor switch
    {
        Anchor.Top => (0.5, 0),
        Anchor.Bottom => (0.5, 1),
        Anchor.Left => (0, 0.5),
        Anchor.Right => (1, 0.5),
        Anchor.TopLeft => (0, 0),
        Anchor.TopRight => (1, 0),
        Anchor.BottomLeft => (0, 1),
        Anchor.BottomRight => (1, 1),
        _ => (0.5, 0.5),
    };

    private static (int, int) Place(Anchor anchor, int spareX, int spareY)
    {
        var (fx, fy) = PlaceFraction(anchor);
        return ((int)(spareX * fx), (int)(spareY * fy));
    }
}

/// <summary>
/// Moves colour channels between their encoding and the working space of a resample: unchanged,
/// or to linear light by the sRGB transfer function. Values outside 0..1, as floating-point
/// images carry them, go through the function itself rather than being clipped to its range.
/// </summary>
internal sealed class LightTransfer
{
    private const int OutputTableSize = 1 << 14;
    private static readonly Lazy<float[]> ByteToLinear = new(() =>
        Enumerable.Range(0, 256).Select(i => (float)SrgbToLinear(i / 255.0)).ToArray());
    private static readonly Lazy<float[]> LinearToSrgbTable = new(() =>
        Enumerable.Range(0, OutputTableSize + 1).Select(i => (float)LinearToSrgb((double)i / OutputTableSize)).ToArray());

    private readonly bool _linear;

    public LightTransfer(bool linear) => _linear = linear;

    /// <summary>Encoded to working values. <paramref name="fromBytes"/> says the floats are exact multiples of 1/255.</summary>
    public void ToWorking(Span<float> rgba, bool fromBytes)
    {
        if (!_linear)
        {
            return;
        }

        if (fromBytes)
        {
            var table = ByteToLinear.Value;
            for (var i = 0; i < rgba.Length; i += 4)
            {
                rgba[i] = table[(int)(rgba[i] * 255f + 0.5f)];
                rgba[i + 1] = table[(int)(rgba[i + 1] * 255f + 0.5f)];
                rgba[i + 2] = table[(int)(rgba[i + 2] * 255f + 0.5f)];
            }

            return;
        }

        for (var i = 0; i < rgba.Length; i += 4)
        {
            rgba[i] = (float)SrgbToLinear(rgba[i]);
            rgba[i + 1] = (float)SrgbToLinear(rgba[i + 1]);
            rgba[i + 2] = (float)SrgbToLinear(rgba[i + 2]);
        }
    }

    /// <summary>Working values back to encoded.</summary>
    public void FromWorking(Span<float> rgba)
    {
        if (!_linear)
        {
            return;
        }

        var table = LinearToSrgbTable.Value;
        for (var i = 0; i < rgba.Length; i += 4)
        {
            rgba[i] = Lookup(table, rgba[i]);
            rgba[i + 1] = Lookup(table, rgba[i + 1]);
            rgba[i + 2] = Lookup(table, rgba[i + 2]);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float Lookup(float[] table, float v)
    {
        if (!(v >= 0 && v <= 1))
        {
            return float.IsNaN(v) ? v : (float)LinearToSrgb(v);
        }

        var x = v * OutputTableSize;
        var i = (int)x;
        if (i >= OutputTableSize)
        {
            return table[OutputTableSize];
        }

        return table[i] + (table[i + 1] - table[i]) * (x - i);
    }

    public static double SrgbToLinear(double v) =>
        v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);

    public static double LinearToSrgb(double v) =>
        v <= 0.0031308 ? v * 12.92 : 1.055 * Math.Pow(v, 1 / 2.4) - 0.055;

    // Below zero both directions continue the linear segment, so the pair stays an exact inverse.
}
