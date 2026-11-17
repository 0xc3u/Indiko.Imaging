using System.Numerics;

namespace Indiko.Imaging.Formats.Webp.Lossy;

/// <summary>
/// What things cost to code, in 1/256 bit. Bit costs come from an integer logarithm so that the
/// encoder's decisions, and with them its output, are the same on every platform.
/// </summary>
internal static class Vp8EncCosts
{
    /// <summary>Contexts of the coefficient probabilities: 4 block types × 8 bands × 3 neighbour contexts.</summary>
    public const int Contexts = 4 * 8 * 3;

    /// <summary>Largest level with its own entry in a level-cost row; above it, cat-6 extra bits are added.</summary>
    public const int MaxTableLevel = 67;

    /// <summary>Largest codable level: DCT_CAT6 starts at 67 and has 11 extra bits.</summary>
    public const int MaxLevel = 2047;

    /// <summary>Cost of a zero bit at probability p (index p, 0 … 255); a one costs ZeroCost[256 − p].</summary>
    public static readonly ushort[] ZeroCost = BuildBitCosts();

    /// <summary>Cost of the extra bits and the sign of each level 0 … MaxLevel (zero has neither).</summary>
    public static readonly ushort[] ExtraAndSign = BuildExtraCosts();

    /// <summary>The token of each level 0 … 67: 0 … 4 literal, 5 … 10 DCT_CAT1 … DCT_CAT6.</summary>
    public static readonly byte[] TokenOfLevel = BuildTokens();

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public static int BitCost(int bit, int probability) => bit != 0 ? ZeroCost[256 - probability] : ZeroCost[probability];

    /// <summary>Cost of a level from a context's row of <see cref="BuildLevelCosts"/>.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public static int LevelCost(ReadOnlySpan<int> row, int level) =>
        level <= MaxTableLevel ? row[level] : row[MaxTableLevel] + ExtraAndSign[level] - ExtraAndSign[MaxTableLevel];

    /// <summary>Cost of n0 zeros and n1 ones at a probability.</summary>
    public static long CountCost(long n0, long n1, int probability) => n0 * ZeroCost[probability] + n1 * ZeroCost[256 - probability];

    /// <summary>
    /// For each context, the cost of each level (0 … 67) when the end-of-block branch is not coded
    /// before it (it follows a zero), and the cost of the end-of-block / not-end-of-block branch.
    /// </summary>
    public static void BuildLevelCosts(ReadOnlySpan<byte> probs, Span<int> levelCost, Span<int> levelCostWithNotEob, Span<int> eobCost)
    {
        Span<int> tokenCost = stackalloc int[11];
        for (var ctx = 0; ctx < Contexts; ctx++)
        {
            var p = probs.Slice(ctx * 11, 11);
            eobCost[ctx] = BitCost(0, p[0]);
            var notEob = BitCost(1, p[0]);

            // Token tree below the end-of-block node (RFC 6386, 13.2).
            var notZero = BitCost(1, p[1]);
            tokenCost[0] = BitCost(0, p[1]);
            tokenCost[1] = notZero + BitCost(0, p[2]);
            var big = notZero + BitCost(1, p[2]);
            var low = big + BitCost(0, p[3]);
            tokenCost[2] = low + BitCost(0, p[4]);
            tokenCost[3] = low + BitCost(1, p[4]) + BitCost(0, p[5]);
            tokenCost[4] = low + BitCost(1, p[4]) + BitCost(1, p[5]);
            var high = big + BitCost(1, p[3]);
            tokenCost[5] = high + BitCost(0, p[6]) + BitCost(0, p[7]);
            tokenCost[6] = high + BitCost(0, p[6]) + BitCost(1, p[7]);
            var cat345 = high + BitCost(1, p[6]);
            tokenCost[7] = cat345 + BitCost(0, p[8]) + BitCost(0, p[9]);
            tokenCost[8] = cat345 + BitCost(0, p[8]) + BitCost(1, p[9]);
            tokenCost[9] = cat345 + BitCost(1, p[8]) + BitCost(0, p[10]);
            tokenCost[10] = cat345 + BitCost(1, p[8]) + BitCost(1, p[10]);

            var row = levelCost.Slice(ctx * (MaxTableLevel + 1), MaxTableLevel + 1);
            var rowNe = levelCostWithNotEob.Slice(ctx * (MaxTableLevel + 1), MaxTableLevel + 1);
            for (var v = 0; v <= MaxTableLevel; v++)
            {
                row[v] = tokenCost[TokenOfLevel[v]] + ExtraAndSign[v];
                rowNe[v] = row[v] + notEob;
            }
        }
    }

    private static byte[] BuildTokens()
    {
        var tokens = new byte[MaxTableLevel + 1];
        for (var v = 0; v <= MaxTableLevel; v++)
        {
            tokens[v] = (byte)(v <= 4 ? v : v <= 6 ? 5 : v <= 10 ? 6 : v <= 18 ? 7 : v <= 34 ? 8 : v <= 66 ? 9 : 10);
        }

        return tokens;
    }

    private static ushort[] BuildExtraCosts()
    {
        var costs = new ushort[MaxLevel + 1];
        for (var v = 1; v <= MaxLevel; v++)
        {
            var cost = 256; // sign
            ReadOnlySpan<byte> probs;
            int min;
            if (v <= 4)
            {
                costs[v] = (ushort)cost;
                continue;
            }
            else if (v <= 6)
            {
                probs = Vp8EncTables.Cat1Probs;
                min = 5;
            }
            else if (v <= 10)
            {
                probs = Vp8EncTables.Cat2Probs;
                min = 7;
            }
            else if (v <= 18)
            {
                probs = Vp8EncTables.Cat3Probs;
                min = 11;
            }
            else if (v <= 34)
            {
                probs = Vp8EncTables.Cat4Probs;
                min = 19;
            }
            else if (v <= 66)
            {
                probs = Vp8EncTables.Cat5Probs;
                min = 35;
            }
            else
            {
                probs = Vp8EncTables.Cat6Probs;
                min = 67;
            }

            var extra = v - min;
            for (var i = 0; i < probs.Length; i++)
            {
                cost += BitCost((extra >> (probs.Length - 1 - i)) & 1, probs[i]);
            }

            costs[v] = (ushort)cost;
        }

        // Entry 0 serves the cat-6 row of the level tables: the cost above the row's own is
        // ExtraAndSign[v] − ExtraAndSign[0] − 256 for v ≥ 67, so store the cat-6 cost of 67 there.
        costs[0] = (ushort)(costs[MaxTableLevel] - 256);
        return costs;
    }

    private static ushort[] BuildBitCosts()
    {
        var costs = new ushort[257];
        costs[0] = costs[1]; // never used: probabilities are 1 … 255
        for (var p = 1; p <= 256; p++)
        {
            // 256 · log2(256 / p), from a fixed-point logarithm.
            var cost = ((8L << 16) - Log2Q16((uint)p)) * 256;
            costs[p] = (ushort)((cost + (1 << 15)) >> 16);
        }

        costs[0] = costs[1];
        return costs;
    }

    /// <summary>log2(x) in 16.16 fixed point, by repeated squaring.</summary>
    internal static long Log2Q16(uint x)
    {
        var integer = BitOperations.Log2(x);
        var m = (ulong)x << (30 - integer); // [2^30, 2^31)
        long fraction = 0;
        for (var i = 0; i < 16; i++)
        {
            m = (m * m) >> 30;
            fraction <<= 1;
            if (m >= 1UL << 31)
            {
                m >>= 1;
                fraction |= 1;
            }
        }

        return ((long)integer << 16) | fraction;
    }
}
