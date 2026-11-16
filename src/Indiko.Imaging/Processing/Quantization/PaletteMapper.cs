using Indiko.Imaging.Conversion;
using Indiko.Imaging.Memory;

namespace Indiko.Imaging.Processing.Quantization;

/// <summary>Maps pixels onto a palette, nearest colour first, optionally with error diffusion.</summary>
internal static class PaletteMapper
{
    public static IndexedFrame Map(PixelBuffer pixels, Rgba8[] palette, Dithering dithering, float strength, ImagingConfiguration configuration)
    {
        var width = pixels.Width;
        var height = pixels.Height;
        var indices = new byte[width * height];
        var lookup = new NearestColor(palette);

        if (dithering == Dithering.None || strength <= 0)
        {
            new PassContext(configuration).ForBands(height, (long)width * 8, (from, to) =>
            {
                var row = new byte[width * 4];
                for (var y = from; y < to; y++)
                {
                    PixelConverter.Convert(pixels.Format, pixels.GetRow(y), PixelFormat.Rgba8, row, width);
                    var output = indices.AsSpan(y * width, width);
                    for (var x = 0; x < width; x++)
                    {
                        output[x] = lookup.Find(row[x * 4], row[x * 4 + 1], row[x * 4 + 2], row[x * 4 + 3]);
                    }
                }
            });
        }
        else
        {
            FloydSteinberg(pixels, palette, lookup, strength, indices);
        }

        return new IndexedFrame(palette, indices, width, height);
    }

    /// <summary>
    /// Error diffusion with weights 7/16 right, 3/16 below-left, 5/16 below, 1/16 below-right.
    /// Errors are carried in sixteenths, as integers.
    /// </summary>
    private static void FloydSteinberg(PixelBuffer pixels, Rgba8[] palette, NearestColor lookup, float strength, byte[] indices)
    {
        var width = pixels.Width;
        var row = new byte[width * 4];
        var scale = (int)Math.Round(Math.Clamp(strength, 0, 1) * 256);

        // Errors for this row and the next, with one spare pixel either side.
        var current = new int[(width + 2) * 4];
        var next = new int[(width + 2) * 4];
        for (var y = 0; y < pixels.Height; y++)
        {
            PixelConverter.Convert(pixels.Format, pixels.GetRow(y), PixelFormat.Rgba8, row, width);
            Array.Clear(next);
            var output = indices.AsSpan(y * width, width);
            for (var x = 0; x < width; x++)
            {
                var e = (x + 1) * 4;
                var r = Clamp(row[x * 4] + (current[e] * scale >> 12));
                var g = Clamp(row[x * 4 + 1] + (current[e + 1] * scale >> 12));
                var b = Clamp(row[x * 4 + 2] + (current[e + 2] * scale >> 12));
                var a = Clamp(row[x * 4 + 3] + (current[e + 3] * scale >> 12));
                var index = lookup.Find((byte)r, (byte)g, (byte)b, (byte)a);
                output[x] = index;
                var chosen = palette[index];
                Spread(current, next, e, r - chosen.R, 0);
                Spread(current, next, e, g - chosen.G, 1);
                Spread(current, next, e, b - chosen.B, 2);
                Spread(current, next, e, a - chosen.A, 3);
            }

            (current, next) = (next, current);
        }
    }

    private static void Spread(int[] current, int[] next, int e, int error, int channel)
    {
        current[e + 4 + channel] += error * 7;
        next[e - 4 + channel] += error * 3;
        next[e + channel] += error * 5;
        next[e + 4 + channel] += error;
    }

    private static int Clamp(int v) => v < 0 ? 0 : v > 255 ? 255 : v;
}

/// <summary>
/// The nearest palette entry to a colour, by squared RGBA distance, cached on a grid of
/// 32 levels per colour channel and 8 for alpha.
/// </summary>
internal sealed class NearestColor
{
    private readonly Rgba8[] _palette;
    private readonly short[] _cache = new short[1 << 18];

    public NearestColor(Rgba8[] palette)
    {
        _palette = palette;
        Array.Fill(_cache, (short)-1);
    }

    public byte Find(byte r, byte g, byte b, byte a)
    {
        var key = ((r >> 3) << 13) | ((g >> 3) << 8) | ((b >> 3) << 3) | (a >> 5);
        var cached = _cache[key];
        if (cached >= 0)
        {
            return (byte)cached;
        }

        // The search uses the centre of the cell, not this colour, so the answer is the same
        // whichever pixel fills the cell first; parallel races then write identical values.
        var found = Search((r & ~7) | 4, (g & ~7) | 4, (b & ~7) | 4, (a & ~31) | 16);
        _cache[key] = found;
        return (byte)found;
    }

    private short Search(int r, int g, int b, int a)
    {
        var best = 0;
        var bestDistance = int.MaxValue;
        for (var i = 0; i < _palette.Length; i++)
        {
            var p = _palette[i];
            int dr = p.R - r, dg = p.G - g, db = p.B - b, da = p.A - a;
            var d = dr * dr + dg * dg + db * db + da * da;
            if (d < bestDistance)
            {
                bestDistance = d;
                best = i;
            }
        }

        return (short)best;
    }
}
