using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace Indiko.Imaging.Formats.Webp.Lossless;

/// <summary>How hard the LZ77 stage works.</summary>
internal readonly record struct Vp8LLzParams(int Window, int Chain, int NiceLength, bool Optimal, int MaxCacheBits, int Passes);

/// <summary>
/// The tokens of one horizontal stripe of an image: literals, colour-cache hits and backward
/// references. Stripes are parsed independently and written one after another.
/// </summary>
internal sealed class Vp8LTokens(int start, int end)
{
    public const uint KindMask = 0xC0000000u;
    public const uint CacheKind = 0x40000000u;
    public const uint CopyKind = 0x80000000u;

    public readonly int Start = start;
    public readonly int End = end;
    public uint[] Items = new uint[Math.Max(16, (end - start) / 2)];
    public int Count;
    public int[] Codes = new int[16];
    public int CodeCount;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void AddLiteral()
    {
        if (Count == Items.Length)
        {
            Array.Resize(ref Items, Items.Length * 2);
        }

        Items[Count++] = 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void AddCache(int slot)
    {
        if (Count == Items.Length)
        {
            Array.Resize(ref Items, Items.Length * 2);
        }

        Items[Count++] = CacheKind | (uint)slot;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void AddCopy(int length, int planeCode)
    {
        if (Count == Items.Length)
        {
            Array.Resize(ref Items, Items.Length * 2);
        }

        if (CodeCount == Codes.Length)
        {
            Array.Resize(ref Codes, Codes.Length * 2);
        }

        Items[Count++] = CopyKind | (uint)length;
        Codes[CodeCount++] = planeCode;
    }

    /// <summary>A stripe of literals only.</summary>
    public static Vp8LTokens Literals(int start, int end)
    {
        var t = new Vp8LTokens(start, start);
        t.Items = new uint[end - start];
        t.Count = end - start;
        return new Vp8LTokens(start, end) { Items = t.Items, Count = t.Count };
    }

    public void Reset()
    {
        Count = 0;
        CodeCount = 0;
    }
}

/// <summary>LZ77 with 2D distance codes and the colour cache (RFC 9649, sections 3.6.2 and 3.6.3).</summary>
internal static class Vp8LBackwardRefs
{
    private const int HashBits = 18;

    /// <summary>Distances to plane codes for one image width: the short code where one maps exactly.</summary>
    internal sealed class PlaneCodes
    {
        private readonly int[] _short;

        public PlaneCodes(int width)
        {
            var map = Vp8LCommon.DistanceMap;
            var max = 0;
            for (var k = 0; k < Vp8LCommon.DistanceMapSize; k++)
            {
                max = Math.Max(max, map[2 * k + 1] * width + map[2 * k]);
            }

            _short = new int[max + 1];
            for (var k = Vp8LCommon.DistanceMapSize; k >= 1; k--)
            {
                var d = map[2 * k - 1] * width + map[2 * k - 2];
                if (d >= 1)
                {
                    _short[d] = k;
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Code(int distance) =>
            (uint)distance < (uint)_short.Length && _short[distance] != 0 ? _short[distance] : distance + Vp8LCommon.DistanceMapSize;
    }

    /// <summary>Bit costs of every symbol, for the cost-optimal parse.</summary>
    internal sealed class CostModel
    {
        public readonly float[] Green;
        public readonly float[] Red = new float[256];
        public readonly float[] Blue = new float[256];
        public readonly float[] Alpha = new float[256];
        public readonly float[] Distance = new float[Vp8LCommon.DistancePrefixCount];
        public readonly float[] Length = new float[Vp8LCommon.MaxCopyLength + 1];

        public CostModel(Vp8LHistogram h)
        {
            Green = new float[h.GreenSize];
            Vp8LHistogram.BitCosts(h.Green, Green);
            Vp8LHistogram.BitCosts(h.Red, Red);
            Vp8LHistogram.BitCosts(h.Blue, Blue);
            Vp8LHistogram.BitCosts(h.Alpha, Alpha);
            Vp8LHistogram.BitCosts(h.Distance, Distance);
            for (var l = 1; l <= Vp8LCommon.MaxCopyLength; l++)
            {
                var p = Vp8LCommon.PrefixEncode(l, out var extra, out _);
                Length[l] = Green[Vp8LCommon.LiteralCount + p] + extra;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public float Literal(uint p) =>
            Green[(int)((p >> 8) & 0xFF)] + Red[(int)((p >> 16) & 0xFF)] + Blue[(int)(p & 0xFF)] + Alpha[(int)(p >> 24)];

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public float DistanceCost(int planeCode)
        {
            var p = Vp8LCommon.PrefixEncode(planeCode, out var extra, out _);
            return Distance[p] + extra;
        }
    }

    /// <summary>Hash chains over pixel pairs: prev[i] is the last earlier position with the same pair hash.</summary>
    public static int[] BuildChain(ReadOnlySpan<uint> px)
    {
        var n = px.Length;
        var prev = GC.AllocateUninitializedArray<int>(n);
        var bits = Math.Clamp(BitOperations.Log2((uint)Math.Max(n, 2)) + 1, 8, HashBits);
        var head = new int[1 << bits];
        head.AsSpan().Fill(-1);
        var shift = 32 - bits;
        for (var i = 0; i < n - 1; i++)
        {
            var h = (int)(((px[i] * 0x1E35A7BDu) ^ (px[i + 1] * 0x9E3779B1u) ^ (px[i + 1] >> 7)) >> shift);
            prev[i] = head[h];
            head[h] = i;
        }

        if (n > 0)
        {
            prev[n - 1] = -1;
        }

        return prev;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int MatchLength(ref uint a, ref uint b, int max)
    {
        var i = 0;
        if (Vector256.IsHardwareAccelerated)
        {
            for (; i <= max - 8; i += 8)
            {
                var ne = ~Vector256.Equals(Vector256.LoadUnsafe(ref a, (nuint)i), Vector256.LoadUnsafe(ref b, (nuint)i));
                if (ne != Vector256<uint>.Zero)
                {
                    return i + BitOperations.TrailingZeroCount(ne.ExtractMostSignificantBits());
                }
            }
        }

        for (; i < max; i++)
        {
            if (Unsafe.Add(ref a, i) != Unsafe.Add(ref b, i))
            {
                return i;
            }
        }

        return max;
    }

    /// <summary>The longest match at i through the hash chain, with its distance.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int FindMatch(ref uint px, int[] prev, int i, int maxLength, int window, int chain, out int distance)
    {
        distance = 0;
        var best = 1;
        var j = prev[i];
        var cur = Unsafe.Add(ref px, i);
        while (j >= 0 && i - j <= window && chain-- > 0)
        {
            if (Unsafe.Add(ref px, j + best) == Unsafe.Add(ref px, i + best) && Unsafe.Add(ref px, j) == cur)
            {
                var len = MatchLength(ref Unsafe.Add(ref px, j), ref Unsafe.Add(ref px, i), maxLength);
                if (len > best)
                {
                    best = len;
                    distance = i - j;
                    if (len >= maxLength)
                    {
                        break;
                    }
                }
            }

            j = prev[j];
        }

        return distance == 0 ? 0 : best;
    }

    /// <summary>Splits the image into row stripes for parallel parsing.</summary>
    public static Vp8LTokens[] Stripes(int width, int height, int threads)
    {
        var count = Math.Max(1, Math.Min(height / 8, threads * 4));
        if ((long)width * height < 65536)
        {
            count = 1;
        }

        var stripes = new Vp8LTokens[count];
        for (var s = 0; s < count; s++)
        {
            var y0 = (int)((long)height * s / count);
            var y1 = (int)((long)height * (s + 1) / count);
            stripes[s] = new Vp8LTokens(y0 * width, y1 * width);
        }

        return stripes;
    }

    /// <summary>
    /// Parses the image into tokens and chooses the colour-cache size. Whole parses are compared
    /// by their estimated size, because a copy changes the statistics of the literals it removes
    /// (it takes the cheapest ones), which no fixed cost model sees: the greedy LZ77 parse and
    /// the parse into literals only, each with its best cache; then, at the higher methods, a
    /// cost-optimal parse over the model of the better one, kept only if it is smaller still.
    /// </summary>
    public static Vp8LTokens[] Parse(uint[] pixels, int width, int height, in Vp8LLzParams p, int threads, out int cacheBits)
    {
        var n = width * height;
        var prev = p.Chain > 0 && n > 1 ? BuildChain(pixels) : null;
        var codes = new PlaneCodes(width);
        var options = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, threads) };
        var lz = p;
        var greedy = Stripes(width, height, threads);
        var greedyChain = p.Optimal ? Math.Min(p.Chain, 8) : p.Chain;
        Parallel.For(0, greedy.Length, options, s => Greedy(pixels, width, prev, codes, greedy[s], lz.Window, greedyChain, lz.NiceLength));
        var (greedyBits, greedyCost) = ChooseCacheBits(pixels, greedy, p.MaxCacheBits, threads);

        var literals = Array.ConvertAll(greedy, t => Vp8LTokens.Literals(t.Start, t.End));
        var (literalBits, literalCost) = ChooseCacheBits(pixels, literals, p.MaxCacheBits, threads);

        var (best, bestCost) = greedyCost <= literalCost ? (greedy, greedyCost) : (literals, literalCost);
        cacheBits = greedyCost <= literalCost ? greedyBits : literalBits;
        var hits = cacheBits > 0 ? CacheHits(pixels, cacheBits) : null;
        if (hits is not null)
        {
            var winner = best;
            Parallel.For(0, winner.Length, options, s => ApplyCache(winner[s], hits));
        }

        // Where copies made the greedy parse clearly larger than plain literals (noisy content),
        // a better parse finds little and costs a full pass of match searching.
        if (!p.Optimal || literalCost < greedyCost * 0.98)
        {
            return best;
        }

        var model = best;
        for (var pass = 0; pass < Math.Max(1, p.Passes); pass++)
        {
            var histogram = new Vp8LHistogram(cacheBits);
            foreach (var stripe in model)
            {
                AddToHistogram(histogram, stripe, pixels, null, false);
            }

            var costs = new CostModel(histogram);
            var optimal = Stripes(width, height, threads);
            Parallel.For(0, optimal.Length, options, s => Optimal(pixels, width, prev, codes, optimal[s], costs, hits, lz));
            var cost = Estimate(pixels, optimal, cacheBits);
            if (cost >= bestCost)
            {
                break;
            }

            (best, bestCost, model) = (optimal, cost, optimal);

            // The copies have changed which pixels are literals: the best cache size may have too.
            var (bits, recached) = ChooseCacheBits(pixels, optimal, p.MaxCacheBits, threads);
            if (bits != cacheBits && recached < bestCost)
            {
                cacheBits = bits;
                hits = bits > 0 ? CacheHits(pixels, bits) : null;
                var h = hits;
                Parallel.For(0, optimal.Length, options, s => ApplyCache(optimal[s], h));
                bestCost = recached;
            }
        }

        return best;
    }

    /// <summary>The estimated size of a parse under one set of codes.</summary>
    private static double Estimate(uint[] pixels, Vp8LTokens[] stripes, int cacheBits)
    {
        var histogram = new Vp8LHistogram(cacheBits);
        foreach (var stripe in stripes)
        {
            AddToHistogram(histogram, stripe, pixels, null, false);
        }

        return histogram.Cost();
    }

    /// <summary>Counts the tokens of a stripe; with <paramref name="convertHits"/>, literals that hit the cache count as hits.</summary>
    public static void AddToHistogram(Vp8LHistogram h, Vp8LTokens t, uint[] pixels, short[]? hits, bool convertHits)
    {
        var pos = t.Start;
        var code = 0;
        for (var k = 0; k < t.Count; k++)
        {
            var item = t.Items[k];
            switch (item & Vp8LTokens.KindMask)
            {
                case 0:
                    if (convertHits && hits is not null && hits[pos] >= 0)
                    {
                        h.AddCache(hits[pos]);
                    }
                    else
                    {
                        h.AddLiteral(pixels[pos]);
                    }

                    pos++;
                    break;
                case Vp8LTokens.CacheKind:
                    h.AddCache((int)(item & 0xFFFF));
                    pos++;
                    break;
                default:
                    var length = (int)(item & 0xFFFF);
                    h.AddCopy(length, t.Codes[code++]);
                    pos += length;
                    break;
            }
        }
    }

    /// <summary>Makes every pixel that is not copied a cache hit where the cache holds it, else a literal.</summary>
    private static void ApplyCache(Vp8LTokens t, short[]? hits)
    {
        var pos = t.Start;
        for (var k = 0; k < t.Count; k++)
        {
            var item = t.Items[k];
            if ((item & Vp8LTokens.KindMask) == Vp8LTokens.CopyKind)
            {
                pos += (int)(item & 0xFFFF);
                continue;
            }

            t.Items[k] = hits is not null && hits[pos] >= 0 ? Vp8LTokens.CacheKind | (ushort)hits[pos] : 0;
            pos++;
        }
    }

    /// <summary>
    /// For every pixel, the cache slot holding it when it is decoded, or -1. Every decoded pixel
    /// enters the cache whatever token produced it, so this does not depend on the parse.
    /// </summary>
    public static short[] CacheHits(ReadOnlySpan<uint> pixels, int bits)
    {
        var hits = GC.AllocateUninitializedArray<short>(pixels.Length);
        var cache = new uint[1 << bits];
        var valid = new bool[1 << bits];
        var shift = 32 - bits;
        for (var i = 0; i < pixels.Length; i++)
        {
            var p = pixels[i];
            var slot = (int)((p * 0x1E35A7BDu) >> shift);
            hits[i] = valid[slot] && cache[slot] == p ? (short)slot : (short)-1;
            cache[slot] = p;
            valid[slot] = true;
        }

        return hits;
    }

    /// <summary>The cache size that minimises the estimated size of a parse, and that size.</summary>
    private static (int Bits, double Cost) ChooseCacheBits(uint[] pixels, Vp8LTokens[] stripes, int maxBits, int threads)
    {
        maxBits = Math.Max(0, maxBits);
        var costs = new double[maxBits + 1];
        Parallel.For(0, maxBits + 1, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, threads) }, bits =>
        {
            var h = new Vp8LHistogram(bits);
            var cache = bits > 0 ? new uint[1 << bits] : [];
            var valid = bits > 0 ? new bool[1 << bits] : [];
            var shift = 32 - bits;
            foreach (var t in stripes)
            {
                var pos = t.Start;
                var code = 0;
                for (var k = 0; k < t.Count; k++)
                {
                    var item = t.Items[k];
                    var length = 1;
                    if ((item & Vp8LTokens.KindMask) == Vp8LTokens.CopyKind)
                    {
                        length = (int)(item & 0xFFFF);
                        h.AddCopy(length, t.Codes[code++]);
                    }
                    else if (bits > 0)
                    {
                        var p = pixels[pos];
                        var slot = (int)((p * 0x1E35A7BDu) >> shift);
                        if (valid[slot] && cache[slot] == p)
                        {
                            h.AddCache(slot);
                        }
                        else
                        {
                            h.AddLiteral(p);
                        }
                    }
                    else
                    {
                        h.AddLiteral(pixels[pos]);
                    }

                    if (bits > 0)
                    {
                        for (var q = pos; q < pos + length; q++)
                        {
                            var v = pixels[q];
                            var slot = (int)((v * 0x1E35A7BDu) >> shift);
                            cache[slot] = v;
                            valid[slot] = true;
                        }
                    }

                    pos += length;
                }
            }

            costs[bits] = h.Cost();
        });

        var best = 0;
        for (var b = 1; b <= maxBits; b++)
        {
            if (costs[b] < costs[best])
            {
                best = b;
            }
        }

        return (best, costs[best]);
    }

    /// <summary>Greedy parse: at each position the longest of the chain match, the run and the copy from above.</summary>
    private static void Greedy(uint[] pixels, int width, int[]? prev, PlaneCodes codes, Vp8LTokens t, int window, int chain, int nice)
    {
        t.Reset();
        ref var px = ref MemoryMarshal.GetArrayDataReference(pixels);
        var i = t.Start;
        var end = t.End;
        while (i < end)
        {
            var max = Math.Min(Vp8LCommon.MaxCopyLength, end - i);
            var bestLength = 0;
            var bestDistance = 0;
            if (i >= width)
            {
                var len = MatchLength(ref Unsafe.Add(ref px, i - width), ref Unsafe.Add(ref px, i), max);
                if (len > bestLength)
                {
                    bestLength = len;
                    bestDistance = width;
                }
            }

            if (i >= 1 && bestLength < max)
            {
                var len = MatchLength(ref Unsafe.Add(ref px, i - 1), ref Unsafe.Add(ref px, i), max);
                if (len > bestLength)
                {
                    bestLength = len;
                    bestDistance = 1;
                }
            }

            if (prev is not null && bestLength < Math.Min(max, nice) && max >= 2)
            {
                var len = FindMatch(ref px, prev, i, max, window, chain, out var d);
                if (len > bestLength + 1 || (len > bestLength && codes.Code(d) <= Vp8LCommon.DistanceMapSize))
                {
                    bestLength = len;
                    bestDistance = d;
                }
            }

            if (bestLength >= 2)
            {
                t.AddCopy(bestLength, codes.Code(bestDistance));
                i += bestLength;
            }
            else
            {
                t.AddLiteral();
                i++;
            }
        }
    }

    /// <summary>
    /// Cost-optimal parse of one stripe (shortest path over positions): at each position a
    /// literal or cache hit, and copies from the chain match, the run and the row above, each at
    /// its full length and at the ends of the shorter length buckets.
    /// </summary>
    private static void Optimal(uint[] pixels, int width, int[]? prev, PlaneCodes codes, Vp8LTokens t, CostModel model, short[]? hits, Vp8LLzParams p)
    {
        var start = t.Start;
        var n = t.End - start;
        var cost = ArrayPool<float>.Shared.Rent(n + 1);
        var stepLength = ArrayPool<ushort>.Shared.Rent(n + 1);
        var stepCode = ArrayPool<int>.Shared.Rent(n + 1);
        try
        {
            cost.AsSpan(1, n).Fill(float.MaxValue);
            cost[0] = 0;
            ref var px = ref MemoryMarshal.GetArrayDataReference(pixels);
            var cacheBase = Vp8LCommon.LiteralCount + Vp8LCommon.LengthPrefixCount;
            var lengthCost = model.Length;
            var skipTo = 0;
            var aboveCode = codes.Code(width);
            var aboveCost = model.DistanceCost(aboveCode);
            var leftCost = model.DistanceCost(codes.Code(1));
            var leftCode = codes.Code(1);
            var runLeft = 0;
            var runAbove = 0;

            for (var i = 0; i < n; i++)
            {
                var pos = start + i;
                var here = cost[i];
                if (i < skipTo)
                {
                    continue;
                }

                var pixel = Unsafe.Add(ref px, pos);
                var literal = model.Literal(pixel);
                var code = -1;
                if (hits is not null && hits[pos] >= 0)
                {
                    var c = model.Green[cacheBase + hits[pos]];
                    if (c < literal)
                    {
                        literal = c;
                        code = -2 - hits[pos];
                    }
                }

                if (here + literal < cost[i + 1])
                {
                    cost[i + 1] = here + literal;
                    stepLength[i + 1] = 1;
                    stepCode[i + 1] = code;
                }

                var max = Math.Min(Vp8LCommon.MaxCopyLength, n - i);

                // Run and above lengths carry over from the previous position while they last.
                runLeft = runLeft > 1 ? runLeft - 1 : pos >= 1 ? MatchLength(ref Unsafe.Add(ref px, pos - 1), ref Unsafe.Add(ref px, pos), max) : 0;
                runAbove = runAbove > 1 ? runAbove - 1 : pos >= width ? MatchLength(ref Unsafe.Add(ref px, pos - width), ref Unsafe.Add(ref px, pos), max) : 0;
                runLeft = Math.Min(runLeft, max);
                runAbove = Math.Min(runAbove, max);

                var longest = Math.Max(runLeft, runAbove);
                if (longest >= p.NiceLength)
                {
                    var useAbove = runAbove >= runLeft;
                    var len = useAbove ? runAbove : runLeft;
                    Relax(cost, stepLength, stepCode, i, len, here + (useAbove ? aboveCost : leftCost) + lengthCost[len], useAbove ? aboveCode : leftCode);
                    skipTo = i + len;
                    runLeft = runAbove = 0;
                    continue;
                }

                if (runLeft > 0)
                {
                    RelaxLengths(cost, stepLength, stepCode, lengthCost, i, runLeft, here + leftCost, leftCode);
                }

                if (runAbove > 0)
                {
                    RelaxLengths(cost, stepLength, stepCode, lengthCost, i, runAbove, here + aboveCost, aboveCode);
                }

                if (prev is not null && max >= 2)
                {
                    var len = FindMatch(ref px, prev, pos, max, p.Window, p.Chain, out var d);
                    if (len > longest && d != 1 && d != width)
                    {
                        var dc = codes.Code(d);
                        if (len >= p.NiceLength)
                        {
                            Relax(cost, stepLength, stepCode, i, len, here + model.DistanceCost(dc) + lengthCost[len], dc);
                            skipTo = i + len;
                            runLeft = runAbove = 0;
                            continue;
                        }

                        RelaxLengths(cost, stepLength, stepCode, lengthCost, i, len, here + model.DistanceCost(dc), dc);
                    }
                }
            }

            // Walk back from the end, then emit forwards.
            var steps = 0;
            for (var i = n; i > 0; i -= stepLength[i])
            {
                steps++;
            }

            var order = ArrayPool<int>.Shared.Rent(steps);
            try
            {
                var k = steps;
                for (var i = n; i > 0; i -= stepLength[i])
                {
                    order[--k] = i;
                }

                t.Reset();
                for (k = 0; k < steps; k++)
                {
                    var i = order[k];
                    int len = stepLength[i];
                    var c = stepCode[i];
                    if (c == -1)
                    {
                        t.AddLiteral();
                    }
                    else if (c < -1)
                    {
                        t.AddCache(-2 - c);
                    }
                    else
                    {
                        t.AddCopy(len, c);
                    }
                }
            }
            finally
            {
                ArrayPool<int>.Shared.Return(order);
            }
        }
        finally
        {
            ArrayPool<float>.Shared.Return(cost);
            ArrayPool<ushort>.Shared.Return(stepLength);
            ArrayPool<int>.Shared.Return(stepCode);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Relax(float[] cost, ushort[] stepLength, int[] stepCode, int i, int len, float value, int code)
    {
        if (value < cost[i + len])
        {
            cost[i + len] = value;
            stepLength[i + len] = (ushort)len;
            stepCode[i + len] = code;
        }
    }

    /// <summary>Relaxes a copy at its full length and at the top of every shorter length bucket.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void RelaxLengths(float[] cost, ushort[] stepLength, int[] stepCode, float[] lengthCost, int i, int max, float baseCost, int code)
    {
        Relax(cost, stepLength, stepCode, i, max, baseCost + lengthCost[max], code);
        var limit = Math.Min(max - 1, 4);
        for (var len = 1; len <= limit; len++)
        {
            Relax(cost, stepLength, stepCode, i, len, baseCost + lengthCost[len], code);
        }

        // Bucket tops: 6, 8, 12, 16, 24, 32, ...
        for (var top = 6; top < max; top = NextBucketTop(top))
        {
            Relax(cost, stepLength, stepCode, i, top, baseCost + lengthCost[top], code);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int NextBucketTop(int top) => (top & (top - 1)) == 0 ? top + (top >> 1) : 1 << (32 - BitOperations.LeadingZeroCount((uint)top));
}
