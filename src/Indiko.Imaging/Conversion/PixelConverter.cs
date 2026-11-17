using System.Runtime.CompilerServices;

namespace Indiko.Imaging.Conversion;

/// <summary>Converts rows of pixels between any two layouts.</summary>
internal static class PixelConverter
{
    private const int Chunk = 256;

    private static readonly RowCodec?[] StorageCodecs = new RowCodec?[5 * 4 * 2];
    private static readonly RowCodec?[] ExchangeCodecs = new RowCodec?[Enum.GetValues<ExchangeFormat>().Length];

    /// <summary>The exchange name of a storage, if it has one.</summary>
    public static ExchangeFormat? ExchangeOf(PixelFormat format) => (format.Model, format.Component, format.Premultiplied) switch
    {
        (ColorModel.Alpha, ComponentType.U8, _) => ExchangeFormat.Alpha8,
        (ColorModel.Gray, ComponentType.U8, _) => ExchangeFormat.Gray8,
        (ColorModel.Gray, ComponentType.U16, _) => ExchangeFormat.Gray16,
        (ColorModel.GrayAlpha, ComponentType.U8, false) => ExchangeFormat.GrayAlpha8,
        (ColorModel.GrayAlpha, ComponentType.U8, true) => ExchangeFormat.GrayAlpha8Premultiplied,
        (ColorModel.GrayAlpha, ComponentType.U16, false) => ExchangeFormat.GrayAlpha16,
        (ColorModel.Rgb, ComponentType.U8, _) => ExchangeFormat.Rgb8,
        (ColorModel.Rgb, ComponentType.U16, _) => ExchangeFormat.Rgb16,
        (ColorModel.Rgb, ComponentType.F32, _) => ExchangeFormat.RgbF32,
        (ColorModel.Rgba, ComponentType.U8, false) => ExchangeFormat.Rgba8,
        (ColorModel.Rgba, ComponentType.U8, true) => ExchangeFormat.Rgba8Premultiplied,
        (ColorModel.Rgba, ComponentType.U16, false) => ExchangeFormat.Rgba16,
        (ColorModel.Rgba, ComponentType.U16, true) => ExchangeFormat.Rgba16Premultiplied,
        (ColorModel.Rgba, ComponentType.F16, false) => ExchangeFormat.RgbaF16,
        (ColorModel.Rgba, ComponentType.F16, true) => ExchangeFormat.RgbaF16Premultiplied,
        (ColorModel.Rgba, ComponentType.F32, false) => ExchangeFormat.RgbaF32,
        (ColorModel.Rgba, ComponentType.F32, true) => ExchangeFormat.RgbaF32Premultiplied,
        _ => null,
    };

    /// <summary>
    /// The storage that holds an exchange layout without loss, but for the most negative code of
    /// the signed normalised layouts, which reads as the one after it.
    /// </summary>
    public static PixelFormat StorageFor(ExchangeFormat format) => format switch
    {
        ExchangeFormat.Alpha8 => PixelFormat.Alpha8,
        ExchangeFormat.Gray8 => PixelFormat.Gray8,
        ExchangeFormat.Gray16 => PixelFormat.Gray16,
        ExchangeFormat.GrayAlpha8 => PixelFormat.GrayAlpha8,
        ExchangeFormat.GrayAlpha8Premultiplied => PixelFormat.GrayAlpha8.WithPremultiplied(true),
        ExchangeFormat.GrayAlpha16 => PixelFormat.GrayAlpha16,
        ExchangeFormat.Rgba16Premultiplied => PixelFormat.Rgba16Premultiplied,
        ExchangeFormat.SByte2 => PixelFormat.Rgb8,
        ExchangeFormat.SByte4 => PixelFormat.Rgba8,
        ExchangeFormat.Rgb8 or ExchangeFormat.Bgr8 or ExchangeFormat.Bgr565 => PixelFormat.Rgb8,
        ExchangeFormat.Rgb16 or ExchangeFormat.Rg16 => PixelFormat.Rgb16,
        ExchangeFormat.RgbF32 => PixelFormat.RgbF32,
        ExchangeFormat.Rgba8 or ExchangeFormat.Bgra8 or ExchangeFormat.Argb8 or ExchangeFormat.Abgr8
            or ExchangeFormat.Bgra4444 or ExchangeFormat.Bgra5551 => PixelFormat.Rgba8,
        ExchangeFormat.Rgba8Premultiplied or ExchangeFormat.Bgra8Premultiplied or ExchangeFormat.Argb8Premultiplied
            or ExchangeFormat.Abgr8Premultiplied => PixelFormat.Rgba8Premultiplied,
        ExchangeFormat.Rgba16 or ExchangeFormat.Rgba1010102 or ExchangeFormat.Short4 => PixelFormat.Rgba16,

        // (v / 32767 + 1) / 2 has 65535 values a half level apart from 16-bit storage's: 0 lands
        // exactly on a rounding boundary. Float storage holds every one.
        ExchangeFormat.NormalizedShort4 => PixelFormat.RgbaF32,
        ExchangeFormat.NormalizedShort2 => PixelFormat.RgbF32,
        ExchangeFormat.RgbaF16 => PixelFormat.RgbaF16,
        ExchangeFormat.RgbaF16Premultiplied => PixelFormat.RgbaF16Premultiplied,
        ExchangeFormat.RgbaF32 => PixelFormat.RgbaF32,
        ExchangeFormat.RgbaF32Premultiplied => PixelFormat.RgbaF32Premultiplied,
        ExchangeFormat.NormalizedByte4 => PixelFormat.Rgba16,
        ExchangeFormat.NormalizedByte2 or ExchangeFormat.Short2 => PixelFormat.Rgb16,
        ExchangeFormat.HalfSingle or ExchangeFormat.Half2 => new PixelFormat(ColorModel.Rgb, ComponentType.F16),
        _ => throw new ArgumentOutOfRangeException(nameof(format)),
    };

    /// <summary>Bytes per pixel of an exchange layout.</summary>
    public static int BytesPerPixel(ExchangeFormat format) => CodecFor(format).BytesPerPixel;

    public static RowCodec CodecFor(PixelFormat format)
    {
        var index = (((int)format.Model * 4) + (int)format.Component) * 2 + (format.Premultiplied ? 1 : 0);
        return StorageCodecs[index] ??= new StorageCodec(format);
    }

    public static RowCodec CodecFor(ExchangeFormat format) =>
        ExchangeCodecs[(int)format] ??= format switch
        {
            ExchangeFormat.Bgr8 => new Swizzle8Codec([2, 1, 0], false),
            ExchangeFormat.Bgra8 => new Swizzle8Codec([2, 1, 0, 3], false),
            ExchangeFormat.Bgra8Premultiplied => new Swizzle8Codec([2, 1, 0, 3], true),
            ExchangeFormat.Argb8 => new Swizzle8Codec([3, 0, 1, 2], false),
            ExchangeFormat.Argb8Premultiplied => new Swizzle8Codec([3, 0, 1, 2], true),
            ExchangeFormat.Abgr8 => new Swizzle8Codec([3, 2, 1, 0], false),
            ExchangeFormat.Abgr8Premultiplied => new Swizzle8Codec([3, 2, 1, 0], true),
            ExchangeFormat.Bgr565 or ExchangeFormat.Bgra4444 or ExchangeFormat.Bgra5551 or ExchangeFormat.Rgba1010102 => new PackedCodec(format),
            ExchangeFormat.NormalizedByte2 or ExchangeFormat.NormalizedByte4 or ExchangeFormat.NormalizedShort2
                or ExchangeFormat.NormalizedShort4 or ExchangeFormat.Short2 or ExchangeFormat.Short4
                or ExchangeFormat.SByte2 or ExchangeFormat.SByte4
                or ExchangeFormat.Rg16 or ExchangeFormat.HalfSingle or ExchangeFormat.Half2 => new VectorCodec(format),
            _ => CodecFor(StorageFor(format)),
        };

    /// <summary>
    /// The conversion between two layouts, resolved once: a fast path, a copy, or the general
    /// path. For converting many rows with the same pair.
    /// </summary>
    public static RowConversion Resolve(ExchangeFormat? fromName, RowCodec from, ExchangeFormat? toName, RowCodec to)
    {
        if (fromName is { } f && toName is { } t)
        {
            if (f == t)
            {
                var bytes = from.BytesPerPixel;
                return (s, d, n) => s[..(n * bytes)].CopyTo(d);
            }

            if (FastPaths.Find(f, t) is { } fast)
            {
                return fast;
            }
        }

        if (ReferenceEquals(from, to))
        {
            var bytes = from.BytesPerPixel;
            return (s, d, n) => s[..(n * bytes)].CopyTo(d);
        }

        return (s, d, n) => General(from, s, to, d, n);
    }

    public static RowConversion Resolve(PixelFormat from, ExchangeFormat to) => Resolve(ExchangeOf(from), CodecFor(from), to, CodecFor(to));

    public static RowConversion Resolve(ExchangeFormat from, PixelFormat to) => Resolve(from, CodecFor(from), ExchangeOf(to), CodecFor(to));

    public static RowConversion Resolve(PixelFormat from, PixelFormat to) => Resolve(ExchangeOf(from), CodecFor(from), ExchangeOf(to), CodecFor(to));

    /// <summary>Convert one row of storage to storage.</summary>
    public static void Convert(PixelFormat from, ReadOnlySpan<byte> source, PixelFormat to, Span<byte> destination, int count)
    {
        if (from == to)
        {
            source[..(count * from.BytesPerPixel)].CopyTo(destination);
            return;
        }

        if (ExchangeOf(from) is { } f && ExchangeOf(to) is { } t && FastPaths.Find(f, t) is { } fast)
        {
            fast(source, destination, count);
            return;
        }

        General(CodecFor(from), source, CodecFor(to), destination, count);
    }

    /// <summary>Convert one row of an exchange layout to storage.</summary>
    public static void Convert(ExchangeFormat from, ReadOnlySpan<byte> source, PixelFormat to, Span<byte> destination, int count)
    {
        if (ExchangeOf(to) is { } t && t == from)
        {
            source[..(count * to.BytesPerPixel)].CopyTo(destination);
            return;
        }

        if (ExchangeOf(to) is { } t2 && FastPaths.Find(from, t2) is { } fast)
        {
            fast(source, destination, count);
            return;
        }

        General(CodecFor(from), source, CodecFor(to), destination, count);
    }

    /// <summary>Convert one row of storage to an exchange layout.</summary>
    public static void Convert(PixelFormat from, ReadOnlySpan<byte> source, ExchangeFormat to, Span<byte> destination, int count)
    {
        if (ExchangeOf(from) is { } f && f == to)
        {
            source[..(count * from.BytesPerPixel)].CopyTo(destination);
            return;
        }

        if (ExchangeOf(from) is { } f2 && FastPaths.Find(f2, to) is { } fast)
        {
            fast(source, destination, count);
            return;
        }

        General(CodecFor(from), source, CodecFor(to), destination, count);
    }

    /// <summary>Through float RGBA in chunks small enough to stay in the first-level cache.</summary>
    public static void General(RowCodec from, ReadOnlySpan<byte> source, RowCodec to, Span<byte> destination, int count)
    {
        Span<float> rgba = stackalloc float[Chunk * 4];
        for (var done = 0; done < count; done += Chunk)
        {
            var n = Math.Min(Chunk, count - done);
            var chunk = rgba[..(n * 4)];
            from.ToRgbaF(source[(done * from.BytesPerPixel)..], chunk, n);

            if (from.Premultiplied && !to.Premultiplied)
            {
                Unpremultiply(chunk);
            }
            else if (!from.Premultiplied && to.Premultiplied)
            {
                Premultiply(chunk);
            }

            to.FromRgbaF(chunk, destination[(done * to.BytesPerPixel)..], n);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Premultiply(Span<float> rgba)
    {
        for (var i = 0; i < rgba.Length; i += 4)
        {
            var a = rgba[i + 3];
            rgba[i] *= a;
            rgba[i + 1] *= a;
            rgba[i + 2] *= a;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Unpremultiply(Span<float> rgba)
    {
        for (var i = 0; i < rgba.Length; i += 4)
        {
            // A division rather than a multiplication by the reciprocal: one rounding, not two,
            // so 8-bit values land on the same level as the exact integer form.
            var a = rgba[i + 3];
            if (a > 0)
            {
                rgba[i] /= a;
                rgba[i + 1] /= a;
                rgba[i + 2] /= a;
            }
            else
            {
                rgba[i] = rgba[i + 1] = rgba[i + 2] = 0;
            }
        }
    }
}
