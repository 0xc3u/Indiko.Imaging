using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using Indiko.Imaging.Conversion;
using Indiko.Imaging.Memory;

namespace Indiko.Imaging.Processing.Convolution;

/// <summary>
/// A pass whose output pixels depend on a window of input pixels. It always writes a new buffer of
/// the source's storage: pixels outside the area are copied unchanged, the area is computed by
/// <see cref="Process"/>.
/// </summary>
internal abstract class NeighbourhoodPass(Rectangle? area) : Pass
{
    public sealed override PixelBuffer Run(PassContext context, PixelBuffer source, bool mayModify)
    {
        var region = Clip(area, source.Width, source.Height);
        if (region.Width <= 0 || region.Height <= 0)
        {
            return source;
        }

        var destination = context.Allocate(source.Width, source.Height, source.Format);
        try
        {
            CopyOutside(context, source, destination, region);
            Process(context, source, destination, region);
        }
        catch
        {
            destination.Dispose();
            throw;
        }

        return destination;
    }

    /// <summary>Compute every pixel of <paramref name="area"/> in <paramref name="destination"/>.</summary>
    protected abstract void Process(PassContext context, PixelBuffer source, PixelBuffer destination, Rectangle area);

    internal static Rectangle Clip(Rectangle? area, int width, int height)
    {
        if (area is not { } a)
        {
            return new Rectangle(0, 0, width, height);
        }

        var x0 = Math.Max(0, a.X);
        var y0 = Math.Max(0, a.Y);
        var x1 = Math.Min(width, (long)a.X + a.Width);
        var y1 = Math.Min(height, (long)a.Y + a.Height);
        return x1 <= x0 || y1 <= y0 ? default : new Rectangle(x0, y0, (int)x1 - x0, (int)y1 - y0);
    }

    private static void CopyOutside(PassContext context, PixelBuffer source, PixelBuffer destination, Rectangle area)
    {
        if (area.Width == source.Width && area.Height == source.Height)
        {
            return;
        }

        var bpp = source.Format.BytesPerPixel;
        context.ForBands(source.Height, source.RowBytes, (from, to) =>
        {
            for (var y = from; y < to; y++)
            {
                var input = source.GetRow(y);
                var output = destination.GetRow(y);
                if (y < area.Y || y >= area.Bottom)
                {
                    input.CopyTo(output);
                    continue;
                }

                input[..(area.X * bpp)].CopyTo(output);
                input[(area.Right * bpp)..].CopyTo(output[(area.Right * bpp)..]);
            }
        });
    }
}

/// <summary>Where a window reaching past the image reads, per <see cref="BorderMode"/>.</summary>
internal static class Border
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Map(int i, int size, BorderMode mode)
    {
        if ((uint)i < (uint)size)
        {
            return i;
        }

        switch (mode)
        {
            case BorderMode.Repeat:
                i %= size;
                return i < 0 ? i + size : i;
            case BorderMode.Mirror:
                if (size == 1)
                {
                    return 0;
                }

                var period = 2 * (size - 1);
                i %= period;
                if (i < 0)
                {
                    i += period;
                }

                return i < size ? i : period - i;
            default:
                return i < 0 ? 0 : size - 1;
        }
    }
}

/// <summary>
/// Rows of any storage as float RGBA, premultiplied, and back. The 8-bit RGBA storages take
/// vectorised paths; everything else goes through the general row codecs.
/// </summary>
internal static class PremultipliedRows
{
    /// <summary>Read <paramref name="count"/> pixels of row <paramref name="y"/> from column <paramref name="x"/>, premultiplied.</summary>
    public static void Read(PixelBuffer buffer, int y, int x, int count, Span<float> rgba)
    {
        var format = buffer.Format;
        var bpp = format.BytesPerPixel;
        var source = buffer.GetRow(y).Slice(x * bpp, count * bpp);
        var target = rgba[..(count * 4)];
        if (format.Component == ComponentType.U8 && format.Model == ColorModel.Rgba)
        {
            FastPaths.U8ToF32x4(source, MemoryMarshal.AsBytes(target), count);
        }
        else
        {
            PixelConverter.CodecFor(format).ToRgbaF(source, target, count);
        }

        if (format.HasAlpha && !format.Premultiplied)
        {
            Premultiply(target);
        }
    }

    /// <summary>Read straight (non-premultiplied) values.</summary>
    public static void ReadStraight(PixelBuffer buffer, int y, int x, int count, Span<float> rgba)
    {
        var format = buffer.Format;
        var bpp = format.BytesPerPixel;
        var source = buffer.GetRow(y).Slice(x * bpp, count * bpp);
        var target = rgba[..(count * 4)];
        if (format.Component == ComponentType.U8 && format.Model == ColorModel.Rgba)
        {
            FastPaths.U8ToF32x4(source, MemoryMarshal.AsBytes(target), count);
        }
        else
        {
            PixelConverter.CodecFor(format).ToRgbaF(source, target, count);
        }

        if (format.Premultiplied)
        {
            Unpremultiply(target);
        }
    }

    /// <summary>
    /// Read the pixels of virtual columns <paramref name="x0"/> … <paramref name="x0"/> + <paramref name="count"/>
    /// of image row <paramref name="y"/>, where columns outside the image are mapped by <paramref name="border"/>.
    /// </summary>
    public static void ReadPadded(PixelBuffer buffer, int y, int x0, int count, BorderMode border, Span<float> rgba)
    {
        var width = buffer.Width;
        var inStart = Math.Max(0, x0);
        var inEnd = Math.Min(width, x0 + count);
        if (inEnd > inStart)
        {
            Read(buffer, y, inStart, inEnd - inStart, rgba[((inStart - x0) * 4)..]);
        }

        if (inStart == x0 && inEnd == x0 + count)
        {
            return;
        }

        Span<float> one = stackalloc float[4];
        for (var v = x0; v < x0 + count; v++)
        {
            if (v >= inStart && v < inEnd)
            {
                continue;
            }

            var m = Border.Map(v, width, border);
            var target = rgba.Slice((v - x0) * 4, 4);
            if (m >= inStart && m < inEnd)
            {
                rgba.Slice((m - x0) * 4, 4).CopyTo(target);
            }
            else
            {
                Read(buffer, y, m, 1, one);
                one.CopyTo(target);
            }
        }
    }

    /// <summary>Write premultiplied values; <paramref name="rgba"/> may be changed in the process.</summary>
    public static void Write(PixelBuffer buffer, int y, int x, int count, Span<float> rgba)
    {
        var format = buffer.Format;
        var target = rgba[..(count * 4)];
        if (format.HasAlpha && !format.Premultiplied)
        {
            Unpremultiply(target);
        }

        WriteAsIs(buffer, y, x, count, target);
    }

    /// <summary>Write straight values; <paramref name="rgba"/> may be changed in the process.</summary>
    public static void WriteStraight(PixelBuffer buffer, int y, int x, int count, Span<float> rgba)
    {
        var format = buffer.Format;
        var target = rgba[..(count * 4)];
        if (format.Premultiplied)
        {
            Premultiply(target);
        }

        WriteAsIs(buffer, y, x, count, target);
    }

    private static void WriteAsIs(PixelBuffer buffer, int y, int x, int count, Span<float> rgba)
    {
        var format = buffer.Format;
        var bpp = format.BytesPerPixel;
        var output = buffer.GetRow(y).Slice(x * bpp, count * bpp);
        if (format.Component == ComponentType.U8 && format.Model == ColorModel.Rgba)
        {
            FastPaths.F32ToU8x4(MemoryMarshal.AsBytes(rgba), output, count);
        }
        else
        {
            PixelConverter.CodecFor(format).FromRgbaF(rgba, output, count);
        }
    }

    /// <summary>
    /// Give a convolved row a meaningful alpha: the alpha convolved by the kernel divided by
    /// <paramref name="kernelSum"/>, or, for a kernel summing to zero (null), the source's own alpha
    /// from <paramref name="source"/>. Either way clamped to 0..1.
    /// </summary>
    public static void NormalizeAlpha(Span<float> rgba, ReadOnlySpan<float> source, float? kernelSum)
    {
        if (kernelSum is { } sum)
        {
            var k = 1 / sum;
            for (var i = 3; i < rgba.Length; i += 4)
            {
                rgba[i] = Math.Clamp(rgba[i] * k, 0, 1);
            }
        }
        else
        {
            for (var i = 3; i < rgba.Length; i += 4)
            {
                rgba[i] = Math.Clamp(source[i], 0, 1);
            }
        }
    }

    /// <summary>The sum of a kernel's weights, or null when it is zero (to rounding).</summary>
    public static float? KernelSum(ReadOnlySpan<float> weights)
    {
        double sum = 0, magnitude = 0;
        foreach (var w in weights)
        {
            sum += w;
            magnitude += Math.Abs(w);
        }

        return Math.Abs(sum) <= 1e-6 * magnitude ? null : (float)sum;
    }

    /// <summary>Multiply colour by alpha, two pixels at a time.</summary>
    public static void Premultiply(Span<float> rgba)
    {
        ref var p = ref MemoryMarshal.GetReference(rgba);
        var n = rgba.Length;
        var i = 0;
        if (Vector256.IsHardwareAccelerated)
        {
            var alphaLanes = Vector256.Create(0, 0, 0, -1, 0, 0, 0, -1).AsSingle();
            var one = Vector256<float>.One;
            var broadcast = Vector256.Create(3, 3, 3, 3, 7, 7, 7, 7);
            for (; i + 8 <= n; i += 8)
            {
                var v = Vector256.LoadUnsafe(ref p, (nuint)i);
                var a = Vector256.Shuffle(v, broadcast);
                (v * Vector256.ConditionalSelect(alphaLanes, one, a)).StoreUnsafe(ref p, (nuint)i);
            }
        }

        for (; i < n; i += 4)
        {
            var a = Unsafe.Add(ref p, i + 3);
            Unsafe.Add(ref p, i) *= a;
            Unsafe.Add(ref p, i + 1) *= a;
            Unsafe.Add(ref p, i + 2) *= a;
        }
    }

    /// <summary>Divide colour by alpha (zero alpha gives zero colour), two pixels at a time.</summary>
    public static void Unpremultiply(Span<float> rgba)
    {
        ref var p = ref MemoryMarshal.GetReference(rgba);
        var n = rgba.Length;
        var i = 0;
        if (Vector256.IsHardwareAccelerated)
        {
            var alphaLanes = Vector256.Create(0, 0, 0, -1, 0, 0, 0, -1).AsSingle();
            var one = Vector256<float>.One;
            var broadcast = Vector256.Create(3, 3, 3, 3, 7, 7, 7, 7);
            for (; i + 8 <= n; i += 8)
            {
                var v = Vector256.LoadUnsafe(ref p, (nuint)i);
                var a = Vector256.Shuffle(v, broadcast);
                var k = Vector256.ConditionalSelect(Vector256.GreaterThan(a, Vector256<float>.Zero), one / a, Vector256<float>.Zero);
                (v * Vector256.ConditionalSelect(alphaLanes, one, k)).StoreUnsafe(ref p, (nuint)i);
            }
        }

        for (; i < n; i += 4)
        {
            var a = Unsafe.Add(ref p, i + 3);
            var k = a > 0 ? 1 / a : 0;
            Unsafe.Add(ref p, i) *= k;
            Unsafe.Add(ref p, i + 1) *= k;
            Unsafe.Add(ref p, i + 2) *= k;
        }
    }
}

/// <summary>Splits an area into tiles (vertical strips × horizontal bands) and runs them in parallel.</summary>
internal static class Tiles
{
    /// <summary>
    /// Run <paramref name="body"/> over tiles of <paramref name="area"/>. Strips are at most
    /// <paramref name="maxStripWidth"/> wide; bands are at least <paramref name="minBandRows"/> tall
    /// unless that leaves threads idle.
    /// </summary>
    public static void Run(PassContext context, Rectangle area, int maxStripWidth, int minBandRows, long workPerPixel, Action<Rectangle> body)
    {
        var threads = context.Configuration.MaxDegreeOfParallelism;
        var strips = (int)Math.Max(1, ((long)area.Width + maxStripWidth - 1) / maxStripWidth);
        var stripWidth = (area.Width + strips - 1) / strips;
        strips = (area.Width + stripWidth - 1) / stripWidth;

        var total = (long)area.Width * area.Height * workPerPixel;
        if (threads <= 1 || total < 256 * 1024)
        {
            for (var s = 0; s < strips; s++)
            {
                var x = area.X + s * stripWidth;
                body(new Rectangle(x, area.Y, Math.Min(stripWidth, area.Right - x), area.Height));
            }

            return;
        }

        // Enough tiles to keep every thread busy with some balancing slack, but bands no shorter
        // than needed to amortise the rows each band reads above and below itself.
        var wanted = threads * 3;
        var bands = Math.Max(1, (wanted + strips - 1) / strips);
        var bandRows = (area.Height + bands - 1) / bands;
        var oneTilePerThread = (int)Math.Max(1, ((long)area.Height * strips + threads - 1) / threads);
        bandRows = Math.Max(bandRows, Math.Min(minBandRows, oneTilePerThread));
        bands = (area.Height + bandRows - 1) / bandRows;
        var count = strips * bands;
        Parallel.For(0, count, new ParallelOptions { MaxDegreeOfParallelism = threads }, t =>
        {
            var s = t % strips;
            var b = t / strips;
            var x = area.X + s * stripWidth;
            var y = area.Y + b * bandRows;
            body(new Rectangle(x, y, Math.Min(stripWidth, area.Right - x), Math.Min(bandRows, area.Bottom - y)));
        });
    }
}
