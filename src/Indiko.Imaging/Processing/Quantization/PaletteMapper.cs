using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Indiko.Imaging.Conversion;
using Indiko.Imaging.Memory;

namespace Indiko.Imaging.Processing.Quantization;

/// <summary>Maps pixels onto a palette, nearest colour first, optionally dithered.</summary>
internal static class PaletteMapper
{
    public static IndexedFrame Map(PixelBuffer pixels, Rgba8[] palette, ColorQuantizer options, ImagingConfiguration configuration) =>
        Map(pixels, palette, options.Dither, options.DitherStrength, options.Transparency, options.Matching, configuration);

    public static IndexedFrame Map(
        PixelBuffer pixels,
        Rgba8[] palette,
        Ditherer? dither,
        float strength,
        TransparencyHandling transparency,
        ColorMatching matching,
        ImagingConfiguration configuration)
    {
        var indices = new byte[pixels.Width * pixels.Height];
        if (matching == ColorMatching.Exact)
        {
            Map(new ExactLookup(new ExactColor(palette)), pixels, palette, dither, strength, transparency, configuration, indices);
        }
        else
        {
            Map(new CoarseLookup(new NearestColor(palette)), pixels, palette, dither, strength, transparency, configuration, indices);
        }

        return new IndexedFrame(palette, indices, pixels.Width, pixels.Height);
    }

    private static void Map<TLookup>(
        TLookup lookup,
        PixelBuffer pixels,
        Rgba8[] palette,
        Ditherer? dither,
        float strength,
        TransparencyHandling transparency,
        ImagingConfiguration configuration,
        byte[] indices)
        where TLookup : struct, IColorLookup
    {
        var clear = transparency == TransparencyHandling.Clear;
        var transparent = clear ? MostTransparent(palette) : -1;
        strength = Math.Clamp(strength, 0, 1);
        switch (dither)
        {
            case ErrorDiffusion diffusion when strength > 0:
                Diffuse(lookup, pixels, palette, diffusion, strength, transparent, indices);
                break;
            case OrderedDither ordered when strength > 0:
                Ordered(lookup, pixels, palette.Length, ordered, strength, transparent, configuration, indices);
                break;
            default:
                Nearest(lookup, pixels, transparent, configuration, indices);
                break;
        }
    }

    /// <summary>The entry with the least alpha, lowest index on ties.</summary>
    private static int MostTransparent(Rgba8[] palette)
    {
        var best = 0;
        for (var i = 1; i < palette.Length; i++)
        {
            if (palette[i].A < palette[best].A)
            {
                best = i;
            }
        }

        return best;
    }

    private static void Nearest<TLookup>(TLookup lookup, PixelBuffer pixels, int transparent, ImagingConfiguration configuration, byte[] indices)
        where TLookup : struct, IColorLookup
    {
        var width = pixels.Width;
        new PassContext(configuration).ForBands(pixels.Height, (long)width * 8, (from, to) =>
        {
            var row = new byte[width * 4];
            for (var y = from; y < to; y++)
            {
                PixelConverter.Convert(pixels.Format, pixels.GetRow(y), PixelFormat.Rgba8, row, width);
                var output = indices.AsSpan(y * width, width);
                for (var x = 0; x < width; x++)
                {
                    var a = row[x * 4 + 3];
                    output[x] = a == 0 && transparent >= 0
                        ? (byte)transparent
                        : lookup.Find(row[x * 4], row[x * 4 + 1], row[x * 4 + 2], a);
                }
            }
        });
    }

    /// <summary>
    /// Ordered dither: each colour channel is offset by the matrix threshold times the spacing a
    /// palette of this size has on average (255 / (∛n − 1), at most 255), times the strength.
    /// Alpha is matched as it is.
    /// </summary>
    private static void Ordered<TLookup>(TLookup lookup, PixelBuffer pixels, int colors, OrderedDither ordered, float strength, int transparent, ImagingConfiguration configuration, byte[] indices)
        where TLookup : struct, IColorLookup
    {
        var spread = Math.Min(255.0, 255.0 / Math.Max(1e-9, Math.Cbrt(colors) - 1)) * strength;
        var mw = ordered.Width;
        var mh = ordered.Height;
        var offsets = ordered.Thresholds.Select(t => (int)Math.Round(t * spread)).ToArray();
        var width = pixels.Width;
        new PassContext(configuration).ForBands(pixels.Height, (long)width * 8, (from, to) =>
        {
            var row = new byte[width * 4];
            for (var y = from; y < to; y++)
            {
                PixelConverter.Convert(pixels.Format, pixels.GetRow(y), PixelFormat.Rgba8, row, width);
                var output = indices.AsSpan(y * width, width);
                var line = (y % mh) * mw;
                for (var x = 0; x < width; x++)
                {
                    var a = row[x * 4 + 3];
                    if (a == 0 && transparent >= 0)
                    {
                        output[x] = (byte)transparent;
                        continue;
                    }

                    var o = offsets[line + x % mw];
                    output[x] = lookup.Find(
                        (byte)Clamp(row[x * 4] + o),
                        (byte)Clamp(row[x * 4 + 1] + o),
                        (byte)Clamp(row[x * 4 + 2] + o),
                        a);
                }
            }
        });
    }

    /// <summary>
    /// Error diffusion. Errors are carried as integers in units of 1/divisor and scaled by the
    /// strength in 16-bit fixed point; for Floyd–Steinberg at full strength this is exact.
    /// </summary>
    private static void Diffuse<TLookup>(TLookup lookup, PixelBuffer pixels, Rgba8[] palette, ErrorDiffusion diffusion, float strength, int transparent, byte[] indices)
        where TLookup : struct, IColorLookup
    {
        var width = pixels.Width;
        var row = new byte[width * 4];
        var scale = (int)Math.Round(strength * 256);
        var multiplier = (int)Math.Round(scale * 256.0 / diffusion.Divisor);
        if (IsFloydSteinberg(diffusion))
        {
            FloydSteinberg(lookup, pixels, palette, multiplier, diffusion.Serpentine, transparent, indices);
            return;
        }

        var taps = diffusion.Taps;
        var pad = 0;
        foreach (var (_, dx, _) in taps)
        {
            pad = Math.Max(pad, Math.Abs(dx));
        }

        // One error row per matrix row, with spare pixels either side; the first is the current row.
        var lines = new int[diffusion.Rows][];
        for (var i = 0; i < lines.Length; i++)
        {
            lines[i] = new int[(width + 2 * pad) * 4];
        }

        // Taps as an offset into the error row (for left-to-right order), a row and a weight.
        var tapRow = taps.Select(t => t.Dy).ToArray();
        var tapOffset = taps.Select(t => t.Dx * 4).ToArray();
        var tapWeight = taps.Select(t => t.W).ToArray();
        for (var y = 0; y < pixels.Height; y++)
        {
            PixelConverter.Convert(pixels.Format, pixels.GetRow(y), PixelFormat.Rgba8, row, width);
            var current = lines[0];
            var output = indices.AsSpan(y * width, width);
            var backwards = diffusion.Serpentine && (y & 1) == 1;
            var step = backwards ? -1 : 1;
            for (int i = 0, x = backwards ? width - 1 : 0; i < width; i++, x += step)
            {
                var e = (x + pad) * 4;
                var p = x * 4;
                if (transparent >= 0 && row[p + 3] == 0)
                {
                    output[x] = (byte)transparent;
                    continue;
                }

                var r = Clamp(row[p] + (current[e] * multiplier >> 16));
                var g = Clamp(row[p + 1] + (current[e + 1] * multiplier >> 16));
                var b = Clamp(row[p + 2] + (current[e + 2] * multiplier >> 16));
                var a = Clamp(row[p + 3] + (current[e + 3] * multiplier >> 16));
                var index = lookup.Find((byte)r, (byte)g, (byte)b, (byte)a);
                output[x] = index;
                var chosen = palette[index];
                int er = r - chosen.R, eg = g - chosen.G, eb = b - chosen.B, ea = a - chosen.A;
                if ((er | eg | eb | ea) == 0)
                {
                    continue;
                }

                for (var t = 0; t < tapWeight.Length; t++)
                {
                    var target = lines[tapRow[t]];
                    var o = e + (backwards ? -tapOffset[t] : tapOffset[t]);
                    var w = tapWeight[t];
                    target[o] += er * w;
                    target[o + 1] += eg * w;
                    target[o + 2] += eb * w;
                    target[o + 3] += ea * w;
                }
            }

            // Rotate: the next row's errors become current, and the freed row is cleared for the last.
            var first = lines[0];
            Array.Copy(lines, 1, lines, 0, lines.Length - 1);
            Array.Clear(first);
            lines[^1] = first;
        }
    }

    private static bool IsFloydSteinberg(ErrorDiffusion diffusion) =>
        diffusion.Divisor == 16 && diffusion.Taps.SequenceEqual([(0, 1, 7), (1, -1, 3), (1, 0, 5), (1, 1, 1)]);

    /// <summary>
    /// <see cref="Diffuse"/> for the Floyd–Steinberg matrix, written out: the common case, and the
    /// same arithmetic as the general loop.
    /// </summary>
    private static void FloydSteinberg<TLookup>(TLookup lookup, PixelBuffer pixels, Rgba8[] palette, int multiplier, bool serpentine, int transparent, byte[] indices)
        where TLookup : struct, IColorLookup
    {
        var width = pixels.Width;
        var row = new byte[width * 4];
        var current = new int[(width + 2) * 4];
        var next = new int[(width + 2) * 4];
        ref var colors = ref MemoryMarshal.GetArrayDataReference(palette);
        for (var y = 0; y < pixels.Height; y++)
        {
            PixelConverter.Convert(pixels.Format, pixels.GetRow(y), PixelFormat.Rgba8, row, width);
            Array.Clear(next);
            ref var cur = ref MemoryMarshal.GetArrayDataReference(current);
            ref var nxt = ref MemoryMarshal.GetArrayDataReference(next);
            ref var src = ref MemoryMarshal.GetArrayDataReference(row);
            ref var output = ref MemoryMarshal.GetArrayDataReference(indices);
            output = ref Unsafe.Add(ref output, y * width);
            var backwards = serpentine && (y & 1) == 1;
            var step = backwards ? -4 : 4;
            for (int i = 0, x = backwards ? width - 1 : 0; i < width; i++, x += backwards ? -1 : 1)
            {
                var e = (x + 1) * 4;
                var p = x * 4;
                int a0 = Unsafe.Add(ref src, p + 3);
                if (transparent >= 0 && a0 == 0)
                {
                    Unsafe.Add(ref output, x) = (byte)transparent;
                    continue;
                }

                var r = Clamp(Unsafe.Add(ref src, p) + (Unsafe.Add(ref cur, e) * multiplier >> 16));
                var g = Clamp(Unsafe.Add(ref src, p + 1) + (Unsafe.Add(ref cur, e + 1) * multiplier >> 16));
                var b = Clamp(Unsafe.Add(ref src, p + 2) + (Unsafe.Add(ref cur, e + 2) * multiplier >> 16));
                var a = Clamp(a0 + (Unsafe.Add(ref cur, e + 3) * multiplier >> 16));
                var index = lookup.Find((byte)r, (byte)g, (byte)b, (byte)a);
                Unsafe.Add(ref output, x) = index;
                var chosen = Unsafe.Add(ref colors, index);
                Spread(ref cur, ref nxt, e, step, r - chosen.R);
                Spread(ref cur, ref nxt, e + 1, step, g - chosen.G);
                Spread(ref cur, ref nxt, e + 2, step, b - chosen.B);
                Spread(ref cur, ref nxt, e + 3, step, a - chosen.A);
            }

            (current, next) = (next, current);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Spread(ref int current, ref int next, int e, int step, int error)
    {
        Unsafe.Add(ref current, e + step) += error * 7;
        Unsafe.Add(ref next, e - step) += error * 3;
        Unsafe.Add(ref next, e) += error * 5;
        Unsafe.Add(ref next, e + step) += error;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Clamp(int v) => v < 0 ? 0 : v > 255 ? 255 : v;
}

/// <summary>Finds the palette index for a colour.</summary>
internal interface IColorLookup
{
    byte Find(byte r, byte g, byte b, byte a);
}

internal readonly struct CoarseLookup(NearestColor lookup) : IColorLookup
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public byte Find(byte r, byte g, byte b, byte a) => lookup.Find(r, g, b, a);
}

internal readonly struct ExactLookup(ExactColor lookup) : IColorLookup
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public byte Find(byte r, byte g, byte b, byte a) => lookup.Find(r, g, b, a);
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

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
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

/// <summary>
/// The palette entry at the least squared RGBA distance from a colour, lowest index on ties.
/// </summary>
/// <remarks>
/// Entries are sorted by the sum of their channels. Since (Σ Δᵢ)² ≤ 4 Σ Δᵢ², an entry whose sum
/// differs by k cannot be closer than k²/4, so the search walks outwards from the colour's own sum
/// and stops on each side once that bound exceeds the best distance found. Answers are remembered
/// in a direct-mapped cache of whole colours; each slot is one 64-bit word, so threads racing on a
/// slot read either the old or the new answer, both correct.
/// </remarks>
internal sealed class ExactColor
{
    private const int CacheBits = 16;

    private readonly Rgba8[] _sorted;
    private readonly int[] _keys;
    private readonly byte[] _index;
    private readonly long[] _cache = new long[1 << CacheBits];

    public ExactColor(Rgba8[] palette)
    {
        var order = Enumerable.Range(0, palette.Length).OrderBy(i => Key(palette[i])).ThenBy(i => i).ToArray();
        _sorted = order.Select(i => palette[i]).ToArray();
        _keys = _sorted.Select(Key).ToArray();
        _index = order.Select(i => (byte)i).ToArray();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public byte Find(byte r, byte g, byte b, byte a)
    {
        var packed = (uint)(r | (g << 8) | (b << 16) | (a << 24));
        var slot = (int)((packed * 2654435761u) >> (32 - CacheBits));
        var cached = _cache[slot];
        if ((cached & 0x100) != 0 && (ulong)cached >> 9 == packed)
        {
            return (byte)cached;
        }

        var found = Search(r, g, b, a);
        _cache[slot] = ((long)packed << 9) | 0x100 | found;
        return found;
    }

    private byte Search(int r, int g, int b, int a)
    {
        var key = r + g + b + a;
        var keys = _keys;

        // First entry whose key is at least the colour's.
        int lo = 0, hi = keys.Length;
        while (lo < hi)
        {
            var mid = (lo + hi) >>> 1;
            if (keys[mid] < key)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid;
            }
        }

        var bestDistance = int.MaxValue;
        var best = 0;
        var up = lo;
        var down = lo - 1;
        while (true)
        {
            var progressed = false;
            if (up < keys.Length)
            {
                var k = keys[up] - key;
                if ((long)k * k <= 4L * bestDistance)
                {
                    Consider(up, r, g, b, a, ref best, ref bestDistance);
                    up++;
                    progressed = true;
                }
                else
                {
                    up = keys.Length;
                }
            }

            if (down >= 0)
            {
                var k = key - keys[down];
                if ((long)k * k <= 4L * bestDistance)
                {
                    Consider(down, r, g, b, a, ref best, ref bestDistance);
                    down--;
                    progressed = true;
                }
                else
                {
                    down = -1;
                }
            }

            if (!progressed)
            {
                return _index[best];
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Consider(int i, int r, int g, int b, int a, ref int best, ref int bestDistance)
    {
        var p = _sorted[i];
        int dr = p.R - r, dg = p.G - g, db = p.B - b, da = p.A - a;
        var d = dr * dr + dg * dg + db * db + da * da;
        if (d < bestDistance || (d == bestDistance && _index[i] < _index[best]))
        {
            bestDistance = d;
            best = i;
        }
    }

    private static int Key(Rgba8 c) => c.R + c.G + c.B + c.A;
}
