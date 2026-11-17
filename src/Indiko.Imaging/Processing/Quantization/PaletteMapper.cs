using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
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
                Diffuse(lookup, pixels, palette, diffusion, strength, transparent, configuration, indices);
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
    private static void Diffuse<TLookup>(TLookup lookup, PixelBuffer pixels, Rgba8[] palette, ErrorDiffusion diffusion, float strength, int transparent, ImagingConfiguration configuration, byte[] indices)
        where TLookup : struct, IColorLookup
    {
        var width = pixels.Width;
        var row = new byte[width * 4];
        var scale = (int)Math.Round(strength * 256);
        var multiplier = (int)Math.Round(scale * 256.0 / diffusion.Divisor);
        if (IsFloydSteinberg(diffusion))
        {
            var threads = configuration.MaxDegreeOfParallelism;
            if (!diffusion.Serpentine && threads > 1 && pixels.Height >= 16 && (long)width * pixels.Height >= 256 * 1024)
            {
                // Beyond a few rows in flight the shared colour cache, not the rows, sets the pace;
                // and rows that spin while waiting are best kept fewer than the cores.
                FloydSteinbergWavefront(lookup, pixels, palette, multiplier, transparent, indices, Math.Min(Math.Min(threads, 8), pixels.Height / 4));
            }
            else
            {
                FloydSteinberg(lookup, pixels, palette, multiplier, diffusion.Serpentine, transparent, indices);
            }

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
    /// same arithmetic as the general loop (see <see cref="FloydSteinbergSpan"/>).
    /// </summary>
    private static void FloydSteinberg<TLookup>(TLookup lookup, PixelBuffer pixels, Rgba8[] palette, int multiplier, bool serpentine, int transparent, byte[] indices)
        where TLookup : struct, IColorLookup
    {
        var width = pixels.Width;
        var row = new byte[width * 4];
        var current = new int[(width + 2) * 4];
        var next = new int[(width + 2) * 4];
        var colors = Channels(palette);
        for (var y = 0; y < pixels.Height; y++)
        {
            PixelConverter.Convert(pixels.Format, pixels.GetRow(y), PixelFormat.Rgba8, row, width);
            var backwards = serpentine && (y & 1) == 1;
            var carry = default(FloydSteinbergCarry);
            var output = indices.AsSpan(y * width, width);
            if (backwards)
            {
                FloydSteinbergSpan(lookup, row, current, next, output, colors, width - 1, -1, -1, true, multiplier, transparent, ref carry);
            }
            else
            {
                FloydSteinbergSpan(lookup, row, current, next, output, colors, 0, width, 1, true, multiplier, transparent, ref carry);
            }

            (current, next) = (next, current);
        }
    }

    /// <summary>The palette as four ints per entry, for vector arithmetic.</summary>
    private static int[] Channels(Rgba8[] palette)
    {
        var channels = new int[palette.Length * 4];
        for (var i = 0; i < palette.Length; i++)
        {
            channels[i * 4] = palette[i].R;
            channels[i * 4 + 1] = palette[i].G;
            channels[i * 4 + 2] = palette[i].B;
            channels[i * 4 + 3] = palette[i].A;
        }

        return channels;
    }

    /// <summary>Error on its way along a row: to the next pixel, and to the next row's two pending cells.</summary>
    private struct FloydSteinbergCarry
    {
        public Vector128<int> Forward, Behind, Below;
    }

    /// <summary>
    /// Floyd–Steinberg over pixels <paramref name="from"/> up to (not including)
    /// <paramref name="to"/>, stepping by <paramref name="direction"/>. A pixel's error E goes
    /// 7E to the next pixel and 3E, 5E, E to the cells of the next row behind, below and ahead of
    /// it. Rather than adding into memory, the sums travel in registers: a next-row cell is
    /// complete once the pixel ahead of it has been done, and is then written once. The
    /// four channels are one vector. Errors are integers, so the sums are those of the
    /// add-into-memory formulation exactly; the next row is written whole and needs no clearing.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void FloydSteinbergSpan<TLookup>(
        TLookup lookup, ReadOnlySpan<byte> row, ReadOnlySpan<int> current, Span<int> next, Span<byte> output, int[] colors,
        int from, int to, int direction, bool rowEnd, int multiplier, int transparent, ref FloydSteinbergCarry carry)
        where TLookup : struct, IColorLookup
    {
        ref var src = ref MemoryMarshal.GetReference(row);
        ref var cur = ref MemoryMarshal.GetReference(current);
        ref var nxt = ref MemoryMarshal.GetReference(next);
        ref var outRef = ref MemoryMarshal.GetReference(output);
        ref var pal = ref MemoryMarshal.GetArrayDataReference(colors);
        var forward = carry.Forward;
        var behind = carry.Behind; // pending for the next-row cell behind this pixel
        var below = carry.Below; // pending for the next-row cell below it
        var scale = Vector128.Create(multiplier);
        var max = Vector128.Create(255);
        var step = direction * 4;
        for (var x = from; x != to; x += direction)
        {
            var e = (x + 1) * 4; // error rows have one padding pixel either side
            var p = x * 4;
            Vector128<int> error;
            if (transparent >= 0 && Unsafe.Add(ref src, p + 3) == 0)
            {
                Unsafe.Add(ref outRef, x) = (byte)transparent;
                error = Vector128<int>.Zero;
            }
            else
            {
                var pixel = Vector128.WidenLower(Vector128.WidenLower(Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref src, p))).AsByte())).AsInt32();
                var spread = Vector128.ShiftRightArithmetic((Vector128.LoadUnsafe(ref cur, (nuint)e) + forward) * scale, 16);
                var value = Vector128.Min(Vector128.Max(pixel + spread, Vector128<int>.Zero), max);
                var index = lookup.Find((byte)value.GetElement(0), (byte)value.GetElement(1), (byte)value.GetElement(2), (byte)value.GetElement(3));
                Unsafe.Add(ref outRef, x) = index;
                error = value - Vector128.LoadUnsafe(ref pal, (nuint)(index * 4));
            }

            forward = error * 7;
            (behind + error * 3).StoreUnsafe(ref nxt, (nuint)(e - step));
            behind = below + error * 5;
            below = error;
        }

        carry.Forward = forward;
        carry.Behind = behind;
        carry.Below = below;
        if (rowEnd)
        {
            // The row ends here: the last two cells are complete.
            var last = (to - direction + 1) * 4;
            behind.StoreUnsafe(ref nxt, (nuint)last);
            below.StoreUnsafe(ref nxt, (nuint)(last + step));
        }
    }

    /// <summary>
    /// <see cref="FloydSteinberg"/> left to right on several rows at once, with exactly the same
    /// result. A pixel takes error only from the pixel before it and from the three above it, and
    /// the cell below a pixel is complete once the pixel after it is done; so a row can run while
    /// the row above is two pixels ahead. Workers claim rows in order and each trails the one above.
    /// </summary>
    private static void FloydSteinbergWavefront<TLookup>(TLookup lookup, PixelBuffer pixels, Rgba8[] palette, int multiplier, int transparent, byte[] indices, int threads)
        where TLookup : struct, IColorLookup
    {
        const int Publish = 64;
        var width = pixels.Width;
        var height = pixels.Height;
        var colors = Channels(palette);

        // Error rows in a ring: row y reads ring[y] and writes ring[y + 1].
        var ringSize = Math.Min(height + 1, threads * 2 + 2);
        var ring = new int[ringSize][];
        for (var i = 0; i < ringSize; i++)
        {
            ring[i] = new int[(width + 2) * 4];
        }

        // Pixels finished in each row, one cache line apart so that rows do not contend.
        const int Pad = 16;
        var progress = new int[height * Pad];
        var claimed = -1;

        // Rows are claimed in order by running workers, so a row only ever waits for rows that a
        // running worker holds: however few threads the pool grants, the work completes.
        Parallel.For(0, threads, new ParallelOptions { MaxDegreeOfParallelism = threads }, _ =>
        {
            var row = new byte[width * 4];
            while (true)
            {
                var y = Interlocked.Increment(ref claimed);
                if (y >= height)
                {
                    return;
                }

                // The next row's slot was last read by row y + 1 - ringSize; it must be finished.
                if (y + 1 - ringSize >= 0)
                {
                    WaitFor(progress, (y + 1 - ringSize) * Pad, width);
                }

                PixelConverter.Convert(pixels.Format, pixels.GetRow(y), PixelFormat.Rgba8, row, width);
                var current = ring[y % ringSize];
                var next = ring[(y + 1) % ringSize];
                var output = indices.AsSpan(y * width, width);
                var carry = default(FloydSteinbergCarry);
                var x = 0;
                var spin = default(SpinWait);
                while (x < width)
                {
                    // How far the row above allows: two pixels behind it, or all of it once done.
                    var limit = width;
                    if (y > 0)
                    {
                        var above = Volatile.Read(ref progress[(y - 1) * Pad]);
                        limit = above >= width ? width : above - 1;
                        if (limit <= x)
                        {
                            // Yields now and then, so that a preempted row ahead gets to run.
                            spin.SpinOnce(sleep1Threshold: -1);
                            continue;
                        }
                    }

                    limit = Math.Min(limit, x + Publish);
                    FloydSteinbergSpan(lookup, row, current, next, output, colors, x, limit, 1, limit == width, multiplier, transparent, ref carry);
                    x = limit;
                    Volatile.Write(ref progress[y * Pad], x);
                }
            }
        });
    }

    private static void WaitFor(int[] progress, int slot, int target)
    {
        var spin = default(SpinWait);
        while (Volatile.Read(ref progress[slot]) < target)
        {
            spin.SpinOnce(sleep1Threshold: -1);
        }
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
