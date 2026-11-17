using System.Buffers;
using Indiko.Imaging.Conversion;
using Indiko.Imaging.Memory;
using Indiko.Imaging.Processing.Quantization;

namespace Indiko.Imaging.Formats;

/// <summary>
/// What encoders consult when a setting is not given explicitly: whether the image still fits what
/// its metadata describes. Metadata only ever sets a default that keeps the pixels as they are; a
/// palette or a reduced depth that would change them is not used.
/// </summary>
internal static class EncodingDefaults
{
    /// <summary>
    /// Whether every pixel of every frame is a colour of <paramref name="palette"/> (fully
    /// transparent pixels match any fully transparent entry, whatever their colour).
    /// </summary>
    public static bool FitsPalette(Image image, IReadOnlyList<Rgba8>? palette) =>
        Set(palette) is { } set && image.Frames.All(frame => FitsPalette(frame.Pixels, set));

    /// <summary>Whether every pixel of <paramref name="pixels"/> is a colour of <paramref name="palette"/>.</summary>
    public static bool FitsPalette(PixelBuffer pixels, IReadOnlyList<Rgba8>? palette) =>
        Set(palette) is { } set && FitsPalette(pixels, set);

    /// <summary>Whether every entry is opaque: a palette a format without alpha in its colour table can store.</summary>
    public static bool IsOpaque(IReadOnlyList<Rgba8> palette) => palette.All(c => c.A == 255);

    private static HashSet<uint>? Set(IReadOnlyList<Rgba8>? palette)
    {
        if (palette is null || palette.Count is 0 or > 256)
        {
            return null;
        }

        var set = new HashSet<uint>(palette.Count);
        foreach (var c in palette)
        {
            set.Add(Key(c.R, c.G, c.B, c.A));
        }

        return set;
    }

    private static uint Key(byte r, byte g, byte b, byte a) => a == 0 ? 0u : r | ((uint)g << 8) | ((uint)b << 16) | ((uint)a << 24);

    private static bool FitsPalette(PixelBuffer pixels, HashSet<uint> set)
    {
        var width = pixels.Width;
        var rgba = pixels.Format == PixelFormat.Rgba8 ? null : ArrayPool<byte>.Shared.Rent(width * 4);
        var convert = rgba is null ? null : PixelConverter.Resolve(pixels.Format, PixelFormat.Rgba8);
        try
        {
            var last = uint.MaxValue; // runs of one colour are common: look each run up once
            for (var y = 0; y < pixels.Height; y++)
            {
                ReadOnlySpan<byte> row = pixels.GetRow(y);
                if (convert is not null)
                {
                    convert(row, rgba, width);
                    row = rgba.AsSpan(0, width * 4);
                }

                row = row[..(width * 4)];
                for (var i = 0; i < row.Length; i += 4)
                {
                    var key = Key(row[i], row[i + 1], row[i + 2], row[i + 3]);
                    if (key != last && !set.Contains(key))
                    {
                        return false;
                    }

                    last = key;
                }
            }

            return true;
        }
        finally
        {
            if (rgba is not null)
            {
                ArrayPool<byte>.Shared.Return(rgba);
            }
        }
    }

    /// <summary>A quantiser that maps exactly onto <paramref name="palette"/>: no dither, exact matching.</summary>
    public static ColorQuantizer ExactPalette(IReadOnlyList<Rgba8> palette) => new PaletteQuantizer(palette)
    {
        Dither = null,
        Matching = ColorMatching.Exact,
        Transparency = TransparencyHandling.Clear,
    };

    /// <summary>
    /// Whether every sample of the image, as 8-bit grey, is one of the 2^<paramref name="bits"/>
    /// levels a grey PNG, TIFF or PBM of that depth stores (0 and 255 for one bit). False for colour or alpha.
    /// </summary>
    public static bool FitsGrayDepth(Image image, int bits) => image.Frames.All(frame => FitsGrayDepth(frame.Pixels, bits));

    /// <summary>As <see cref="FitsGrayDepth(Image, int)"/>, for one frame.</summary>
    public static bool FitsGrayDepth(PixelBuffer pixels, int bits)
    {
        if (pixels.Format != PixelFormat.Gray8 || bits is < 1 or > 8)
        {
            return false;
        }

        if (bits == 8)
        {
            return true;
        }

        // A level v of b bits reads back as v * 255 / (2^b - 1); writing keeps the top b bits.
        Span<bool> allowed = stackalloc bool[256];
        var max = (1 << bits) - 1;
        for (var v = 0; v <= max; v++)
        {
            var level = v * 255 / max;
            if (level >> (8 - bits) == v)
            {
                allowed[level] = true;
            }
        }

        for (var y = 0; y < pixels.Height; y++)
        {
            foreach (var sample in pixels.GetRow(y)[..pixels.Width])
            {
                if (!allowed[sample])
                {
                    return false;
                }
            }
        }

        return true;
    }

    /// <summary>
    /// The EXIF block to write for an image of <paramref name="width"/> × <paramref name="height"/>:
    /// the block itself, or a copy with PixelXDimension and PixelYDimension (and IFD0's ImageWidth
    /// and ImageLength, if it records them) set to the size written when they say otherwise.
    /// </summary>
    public static byte[] Exif(byte[] exif, int width, int height) => ExifOrientationTag.SetDimensions(exif, width, height);
}
