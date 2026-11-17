using System.Runtime.CompilerServices;

namespace Indiko.Imaging.Formats.Webp.Lossless;

/// <summary>
/// Symbol counts of the five alphabets of one prefix-code group: green with length prefixes and
/// cache indices, red, blue, alpha, distance prefixes. Laid out in one array.
/// </summary>
internal sealed class Vp8LHistogram
{
    public readonly int CacheSize;
    public readonly uint[] Counts;
    public readonly int GreenSize;
    public readonly int RedOffset;
    public readonly int BlueOffset;
    public readonly int AlphaOffset;
    public readonly int DistanceOffset;

    /// <summary>Extra bits of lengths and distances: the same whatever the codes are.</summary>
    public double ExtraBits;

    public Vp8LHistogram(int cacheBits)
    {
        CacheSize = cacheBits > 0 ? 1 << cacheBits : 0;
        GreenSize = Vp8LCommon.LiteralCount + Vp8LCommon.LengthPrefixCount + CacheSize;
        RedOffset = GreenSize;
        BlueOffset = RedOffset + 256;
        AlphaOffset = BlueOffset + 256;
        DistanceOffset = AlphaOffset + 256;
        Counts = new uint[DistanceOffset + Vp8LCommon.DistancePrefixCount];
    }

    public Span<uint> Green => Counts.AsSpan(0, GreenSize);

    public Span<uint> Red => Counts.AsSpan(RedOffset, 256);

    public Span<uint> Blue => Counts.AsSpan(BlueOffset, 256);

    public Span<uint> Alpha => Counts.AsSpan(AlphaOffset, 256);

    public Span<uint> Distance => Counts.AsSpan(DistanceOffset, Vp8LCommon.DistancePrefixCount);

    /// <summary>The span of alphabet k (0 green, 1 red, 2 blue, 3 alpha, 4 distance).</summary>
    public Span<uint> Alphabet(int k) => k switch
    {
        0 => Green,
        1 => Red,
        2 => Blue,
        3 => Alpha,
        _ => Distance,
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void AddLiteral(uint argb)
    {
        var c = Counts;
        c[(int)((argb >> 8) & 0xFF)]++;
        c[RedOffset + (int)((argb >> 16) & 0xFF)]++;
        c[BlueOffset + (int)(argb & 0xFF)]++;
        c[AlphaOffset + (int)(argb >> 24)]++;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void AddCache(int slot) => Counts[Vp8LCommon.LiteralCount + Vp8LCommon.LengthPrefixCount + slot]++;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void AddCopy(int length, int planeCode)
    {
        var lp = Vp8LCommon.PrefixEncode(length, out var lb, out _);
        var dp = Vp8LCommon.PrefixEncode(planeCode, out var db, out _);
        Counts[Vp8LCommon.LiteralCount + lp]++;
        Counts[DistanceOffset + dp]++;
        ExtraBits += lb + db;
    }

    public void Add(Vp8LHistogram other)
    {
        var a = Counts;
        var b = other.Counts;
        for (var i = 0; i < a.Length; i++)
        {
            a[i] += b[i];
        }

        ExtraBits += other.ExtraBits;
    }

    public void Clear()
    {
        Array.Clear(Counts);
        ExtraBits = 0;
    }

    public Vp8LHistogram Clone()
    {
        var h = new Vp8LHistogram(CacheSize == 0 ? 0 : System.Numerics.BitOperations.Log2((uint)CacheSize));
        Counts.CopyTo(h.Counts, 0);
        h.ExtraBits = ExtraBits;
        return h;
    }

    /// <summary>Estimated size in bits: entropy of every alphabet, extra bits, and the codes' headers.</summary>
    public double Cost()
    {
        var bits = ExtraBits;
        for (var k = 0; k < 5; k++)
        {
            bits += AlphabetCost(Alphabet(k));
        }

        return bits;
    }

    /// <summary>The estimated size of the union of two histograms, without forming it.</summary>
    public static double CombinedCost(Vp8LHistogram a, Vp8LHistogram b)
    {
        var bits = a.ExtraBits + b.ExtraBits;
        for (var k = 0; k < 5; k++)
        {
            bits += CombinedAlphabetCost(a.Alphabet(k), b.Alphabet(k));
        }

        return bits;
    }

    /// <summary>
    /// Estimated bits of an alphabet: its Shannon entropy, but never less than one bit per symbol
    /// when it has two or more symbols (a prefix code cannot do better), plus its code's header.
    /// </summary>
    public static double AlphabetCost(ReadOnlySpan<uint> counts)
    {
        double sum = 0;
        long total = 0;
        var used = 0;
        var gaps = 0;
        var zero = false;
        foreach (var c in counts)
        {
            if (c != 0)
            {
                sum += XLog2(c);
                total += c;
                used++;
                gaps += zero ? 1 : 0;
                zero = false;
            }
            else
            {
                zero = true;
            }
        }

        return Bits(XLog2(total) - sum, total, used, gaps);
    }

    private static double CombinedAlphabetCost(ReadOnlySpan<uint> a, ReadOnlySpan<uint> b)
    {
        double sum = 0;
        long total = 0;
        var used = 0;
        var gaps = 0;
        var zero = false;
        for (var i = 0; i < a.Length; i++)
        {
            var c = a[i] + b[i];
            if (c != 0)
            {
                sum += XLog2(c);
                total += c;
                used++;
                gaps += zero ? 1 : 0;
                zero = false;
            }
            else
            {
                zero = true;
            }
        }

        return Bits(XLog2(total) - sum, total, used, gaps);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double Bits(double entropy, long total, int used, int gaps) =>
        (used >= 2 ? Math.Max(entropy, total) : 0) + HeaderCost(used, gaps);

    /// <summary>
    /// Rough size of a code's transmission: a fixed part, a little per used symbol (code lengths
    /// change slowly and repeat), and more per run of unused symbols between used ones.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static double HeaderCost(int used, int gaps) => used switch
    {
        0 or 1 => 4,
        2 => 20,
        _ => 30 + (2.2 * used) + (7 * gaps),
    };

    private static readonly float[] XLog2Table = BuildXLog2();
    private static readonly float[] Log2Table = BuildLog2();

    private static float[] BuildXLog2()
    {
        var t = new float[4096];
        for (var i = 1; i < t.Length; i++)
        {
            t[i] = (float)(i * Math.Log2(i));
        }

        return t;
    }

    private static float[] BuildLog2()
    {
        var t = new float[4096];
        for (var i = 1; i < t.Length; i++)
        {
            t[i] = (float)Math.Log2(i);
        }

        return t;
    }

    /// <summary>v · log2(v): exact below 4096, else from the top 12 bits of v (relative error below 2^-11).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static double XLog2(long v)
    {
        if (v < 4096)
        {
            return XLog2Table[v];
        }

        var shift = 52 - System.Numerics.BitOperations.LeadingZeroCount((ulong)v);
        return v * (double)(Log2Table[(int)(v >> shift)] + shift);
    }

    /// <summary>log2(v) for v ≥ 1, as <see cref="XLog2"/> approximates it.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static double Log2(long v)
    {
        if (v < 4096)
        {
            return Log2Table[v];
        }

        var shift = 52 - System.Numerics.BitOperations.LeadingZeroCount((ulong)v);
        return Log2Table[(int)(v >> shift)] + shift;
    }

    /// <summary>
    /// Bit costs per symbol of one alphabet: -log2(p), at least one bit when the alphabet has two
    /// or more symbols, with unused symbols priced as rarer than the rarest used one.
    /// </summary>
    public static void BitCosts(ReadOnlySpan<uint> counts, Span<float> costs)
    {
        long total = 0;
        foreach (var c in counts)
        {
            total += c;
        }

        if (total == 0)
        {
            costs.Fill(8);
            return;
        }

        var log2Total = Log2(total);
        var missing = (float)(log2Total + 2);
        var used = 0;
        for (var i = 0; i < counts.Length; i++)
        {
            used += counts[i] != 0 ? 1 : 0;
        }

        for (var i = 0; i < counts.Length; i++)
        {
            costs[i] = counts[i] == 0 ? missing : used == 1 ? 0.1f : (float)Math.Max(1, log2Total - Log2(counts[i]));
        }
    }
}
