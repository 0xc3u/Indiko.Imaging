using System.Runtime.CompilerServices;
using static Indiko.Imaging.Formats.Webp.Lossless.Vp8LCommon;

namespace Indiko.Imaging.Formats.Webp.Lossless;

/// <summary>The encoder's side of the transforms: choosing them and applying them forwards.</summary>
internal static class Vp8LEncoderTransforms
{
    // ----------------------------------------------------------------------------------------
    // Analysis

    /// <summary>
    /// Estimates which of plain, subtract-green, spatial prediction and both gives the smallest
    /// residual entropy, from histograms of the pixels and of their differences to the left.
    /// </summary>
    public static (bool SubtractGreen, bool Predict) Analyze(uint[] px, int width, int height, int threads)
    {
        // 4 variants × 4 channels × 256.
        var total = new long[4 * 4 * 256];
        var gate = new object();
        var step = Math.Max(1, height / 512);
        Parallel.For(0, (height + step - 1) / step, new ParallelOptions { MaxDegreeOfParallelism = threads }, () => new long[4 * 4 * 256], (r, _, h) =>
        {
            var y = r * step;
            var row = px.AsSpan(y * width, width);
            var left = y > 0 ? px[y * width - 1] : 0xFF000000u;
            foreach (var p in row)
            {
                var sg = SubGreen(p);
                Count(h, 0, p);
                Count(h, 1, SubPixels(p, left));
                Count(h, 2, sg);
                Count(h, 3, SubPixels(sg, SubGreen(left)));
                left = p;
            }

            return h;
        }, h =>
        {
            lock (gate)
            {
                for (var i = 0; i < total.Length; i++)
                {
                    total[i] += h[i];
                }
            }
        });

        Span<double> cost = stackalloc double[4];
        for (var v = 0; v < 4; v++)
        {
            for (var c = 0; c < 4; c++)
            {
                cost[v] += Entropy(total.AsSpan((v * 4 + c) * 256, 256));
            }
        }

        var best = 0;
        for (var v = 1; v < 4; v++)
        {
            if (cost[v] < cost[best])
            {
                best = v;
            }
        }

        return (best >= 2, (best & 1) != 0);

        static void Count(long[] h, int variant, uint p)
        {
            var o = variant * 1024;
            h[o + (int)(p >> 24)]++;
            h[o + 256 + (int)((p >> 16) & 0xFF)]++;
            h[o + 512 + (int)((p >> 8) & 0xFF)]++;
            h[o + 768 + (int)(p & 0xFF)]++;
        }
    }

    private static double Entropy(ReadOnlySpan<long> counts)
    {
        long total = 0;
        double sum = 0;
        foreach (var c in counts)
        {
            if (c > 0)
            {
                total += c;
                sum += Vp8LHistogram.XLog2(c);
            }
        }

        return Vp8LHistogram.XLog2(total) - sum;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint SubGreen(uint p)
    {
        var g = (p >> 8) & 0xFF;
        return (p & 0xFF00FF00u) | (((p | 0xFF00FF00u) - (g | (g << 16))) & 0x00FF00FFu);
    }

    // ----------------------------------------------------------------------------------------
    // Predictor

    /// <summary>
    /// Residuals of row y for columns [x0, x1) under a mode, exactly as the decoder predicts: the
    /// first row from the left, the first column from above, the last column's top-right from
    /// the row's first pixel.
    /// </summary>
    public static void Residuals(uint[] px, int width, int y, int mode, int x0, int x1, Span<uint> dst)
    {
        var row = y * width;
        if (y == 0)
        {
            for (var i = x0; i < x1; i++)
            {
                dst[i - x0] = SubPixels(px[row + i], i == 0 ? 0xFF000000u : px[row + i - 1]);
            }

            return;
        }

        var x = x0;
        if (x == 0)
        {
            dst[0] = SubPixels(px[row], px[row - width]);
            x = 1;
        }

        var cur = px.AsSpan(row, width);
        var above = px.AsSpan(row - width, width);
        var last = Math.Min(x1, width - 1);
        switch (mode)
        {
            case 1:
                for (; x < last; x++)
                {
                    dst[x - x0] = SubPixels(cur[x], cur[x - 1]);
                }

                break;
            case 2:
                for (; x < last; x++)
                {
                    dst[x - x0] = SubPixels(cur[x], above[x]);
                }

                break;
            case 11:
                for (; x < last; x++)
                {
                    dst[x - x0] = SubPixels(cur[x], Select(cur[x - 1], above[x], above[x - 1]));
                }

                break;
            case 12:
                for (; x < last; x++)
                {
                    dst[x - x0] = SubPixels(cur[x], ClampAddSubtractFull(cur[x - 1], above[x], above[x - 1]));
                }

                break;
            default:
                for (; x < last; x++)
                {
                    dst[x - x0] = SubPixels(cur[x], Predict(mode, cur[x - 1], above[x], above[x + 1], above[x - 1]));
                }

                break;
        }

        if (x < x1)
        {
            // The last column: its top-right is the first pixel of the row.
            dst[x - x0] = SubPixels(cur[x], Predict(mode, cur[x - 1], above[x], cur[0], above[x - 1]));
        }
    }

    /// <summary>Per-channel bit costs (alpha, red, green, blue × 256) from residual counts.</summary>
    private static float[] ChannelCosts(long[] counts)
    {
        var costs = new float[1024];
        var u = new uint[256];
        for (var c = 0; c < 4; c++)
        {
            for (var i = 0; i < 256; i++)
            {
                u[i] = (uint)Math.Min(counts[c * 256 + i], uint.MaxValue);
            }

            Vp8LHistogram.BitCosts(u, costs.AsSpan(c * 256, 256));
        }

        return costs;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float PixelCost(float[] costs, uint r) =>
        costs[(int)(r >> 24)] + costs[256 + (int)((r >> 16) & 0xFF)] + costs[512 + (int)((r >> 8) & 0xFF)] + costs[768 + (int)(r & 0xFF)];

    /// <summary>
    /// Chooses the predictor mode of every tile by the estimated cost of its residuals, refining
    /// the cost model from the chosen residuals <paramref name="passes"/> times.
    /// </summary>
    public static uint[] SelectPredictors(uint[] px, int width, int height, int bits, ReadOnlySpan<int> candidates, int passes, int threads)
    {
        var tw = DivRoundUp(width, bits);
        var th = DivRoundUp(height, bits);
        var modes = new uint[tw * th];
        var modeList = candidates.ToArray();
        var options = new ParallelOptions { MaxDegreeOfParallelism = threads };

        // Initial model: residuals against the left neighbour.
        var counts = ResidualCounts(px, width, height, bits, null, threads);
        for (var pass = 0; pass < passes; pass++)
        {
            var costs = ChannelCosts(counts);
            Parallel.For(0, th, options, () => new uint[1 << bits], (ty, _, scratch) =>
            {
                var y0 = ty << bits;
                var y1 = Math.Min(height, y0 + (1 << bits));
                for (var tx = 0; tx < tw; tx++)
                {
                    var x0 = tx << bits;
                    var x1 = Math.Min(width, x0 + (1 << bits));
                    var bestMode = 0;
                    var bestCost = float.MaxValue;
                    foreach (var mode in modeList)
                    {
                        var cost = 0f;
                        for (var y = Math.Max(1, y0); y < y1 && cost < bestCost; y++)
                        {
                            var span = scratch.AsSpan(0, x1 - x0);
                            Residuals(px, width, y, mode, x0, x1, span);
                            foreach (var r in span)
                            {
                                cost += PixelCost(costs, r);
                            }
                        }

                        if (cost < bestCost)
                        {
                            bestCost = cost;
                            bestMode = mode;
                        }
                    }

                    modes[ty * tw + tx] = 0xFF000000u | ((uint)bestMode << 8);
                }

                return scratch;
            }, _ => { });

            if (pass + 1 < passes)
            {
                counts = ResidualCounts(px, width, height, bits, modes, threads);
            }
        }

        return modes;
    }

    /// <summary>Channel counts of the residuals under the given modes (or the left neighbour when null).</summary>
    private static long[] ResidualCounts(uint[] px, int width, int height, int bits, uint[]? modes, int threads)
    {
        var total = new long[1024];
        var gate = new object();
        var tw = DivRoundUp(width, bits);
        var step = modes is null ? Math.Max(1, height / 256) : 1;
        Parallel.For(0, (height + step - 1) / step, new ParallelOptions { MaxDegreeOfParallelism = threads }, () => (new long[1024], new uint[width]), (r, _, local) =>
        {
            var y = r * step;
            var (h, row) = local;
            if (modes is null)
            {
                Residuals(px, width, y, 1, 0, width, row);
            }
            else
            {
                ModeResidualRow(px, width, y, bits, modes, row);
            }

            foreach (var v in row)
            {
                h[(int)(v >> 24)]++;
                h[256 + (int)((v >> 16) & 0xFF)]++;
                h[512 + (int)((v >> 8) & 0xFF)]++;
                h[768 + (int)(v & 0xFF)]++;
            }

            return local;
        }, local =>
        {
            lock (gate)
            {
                for (var i = 0; i < total.Length; i++)
                {
                    total[i] += local.Item1[i];
                }
            }
        });

        return total;
    }

    /// <summary>The residuals of a whole row under the chosen modes.</summary>
    private static void ModeResidualRow(uint[] px, int width, int y, int bits, uint[] modes, Span<uint> dst)
    {
        var tw = DivRoundUp(width, bits);
        for (var tx = 0; tx < tw; tx++)
        {
            var x0 = tx << bits;
            var x1 = Math.Min(width, x0 + (1 << bits));
            var mode = (int)((modes[(y >> bits) * tw + tx] >> 8) & 0xF);
            Residuals(px, width, y, mode, x0, x1, dst.Slice(x0, x1 - x0));
        }
    }

    /// <summary>The residual image under the chosen modes, row-parallel.</summary>
    public static uint[] PredictorResiduals(uint[] px, int width, int height, int bits, uint[] modes, int threads)
    {
        var residual = GC.AllocateUninitializedArray<uint>(px.Length);
        Parallel.For(0, height, new ParallelOptions { MaxDegreeOfParallelism = threads }, y =>
            ModeResidualRow(px, width, y, bits, modes, residual.AsSpan(y * width, width)));
        return residual;
    }

    /// <summary>
    /// The residual image computed in decoding order, for when what the decoder reconstructs
    /// differs from the input: near-lossless rounding of the green, red and blue residuals to
    /// multiples of 2^quantBits (the reconstruction never further than one such step from the
    /// original in any channel, measured after adding green back; alpha stays exact), and fully
    /// transparent pixels whose colour is replaced by the prediction. <paramref name="px"/>
    /// becomes the reconstruction.
    /// </summary>
    public static uint[] PredictorResidualsInOrder(uint[] px, int width, int height, int bits, uint[] modes, bool subtractGreen, int quantBits, bool replaceTransparent)
    {
        var residual = GC.AllocateUninitializedArray<uint>(px.Length);
        var tw = DivRoundUp(width, bits);
        var q = 1 << quantBits;
        var limit = quantBits == 0 ? 0 : q;
        for (var y = 0; y < height; y++)
        {
            var row = y * width;
            for (var x = 0; x < width; x++)
            {
                uint pred;
                if (y == 0)
                {
                    pred = x == 0 ? 0xFF000000u : px[row + x - 1];
                }
                else if (x == 0)
                {
                    pred = px[row - width];
                }
                else
                {
                    var mode = (int)((modes[(y >> bits) * tw + (x >> bits)] >> 8) & 0xF);
                    var tr = x == width - 1 ? px[row] : px[row - width + x + 1];
                    pred = Predict(mode, px[row + x - 1], px[row - width + x], tr, px[row - width + x - 1]);
                }

                var p = px[row + x];
                uint res;
                if (replaceTransparent && (p >> 24) == 0)
                {
                    res = SubPixels(p & 0xFF000000u, pred & 0xFF000000u);
                    p = pred & 0x00FFFFFFu;
                }
                else if (quantBits > 0)
                {
                    res = Quantize(p, pred, subtractGreen, q, limit, out p);
                }
                else
                {
                    res = SubPixels(p, pred);
                }

                px[row + x] = p;
                residual[row + x] = res;
            }
        }

        return residual;
    }

    /// <summary>
    /// Near-lossless residual of one pixel. <paramref name="p"/> and <paramref name="pred"/> are in
    /// the coded domain (after subtract-green when it is on); the error bound is checked in the
    /// original domain, falling back to the exact residual per channel.
    /// </summary>
    private static uint Quantize(uint p, uint pred, bool subtractGreen, int q, int limit, out uint reconstructed)
    {
        int pa = (int)(p >> 24), pr = (int)((p >> 16) & 0xFF), pg = (int)((p >> 8) & 0xFF), pb = (int)(p & 0xFF);
        int qa = (int)(pred >> 24), qr = (int)((pred >> 16) & 0xFF), qg = (int)((pred >> 8) & 0xFF), qb = (int)(pred & 0xFF);

        // Green first: red and blue are coded relative to it.
        var rg = QuantizeChannel(pg, qg, q, limit, 0, pg, out var g);
        int rr, rb, r, b;
        if (subtractGreen)
        {
            var red = (pr + pg) & 0xFF;
            var blue = (pb + pg) & 0xFF;
            rr = QuantizeChannel((red - g) & 0xFF, qr, q, limit, g, red, out r);
            rb = QuantizeChannel((blue - g) & 0xFF, qb, q, limit, g, blue, out b);
        }
        else
        {
            rr = QuantizeChannel(pr, qr, q, limit, 0, pr, out r);
            rb = QuantizeChannel(pb, qb, q, limit, 0, pb, out b);
        }

        var ra = (pa - qa) & 0xFF;
        reconstructed = ((uint)pa << 24) | ((uint)r << 16) | ((uint)g << 8) | (uint)b;
        return ((uint)ra << 24) | ((uint)rr << 16) | ((uint)rg << 8) | (uint)rb;
    }

    /// <summary>
    /// Rounds the residual (value - pred) to a multiple of q when the decoded channel, which is
    /// (pred + residual + addBack) mod 256, stays within the limit of the original; else keeps
    /// the exact residual. Returns the residual byte.
    /// </summary>
    private static int QuantizeChannel(int value, int pred, int q, int limit, int addBack, int original, out int reconstructed)
    {
        var exact = (value - pred) & 0xFF;
        var signed = exact >= 128 ? exact - 256 : exact;
        var half = q >> 1;
        var quantized = signed >= 0 ? (signed + half) / q * q : -((-signed + half) / q * q);
        var decoded = (pred + quantized + addBack) & 0xFF;
        if (Math.Abs(decoded - original) <= limit)
        {
            reconstructed = (pred + quantized) & 0xFF;
            return quantized & 0xFF;
        }

        reconstructed = value;
        return exact;
    }

    // ----------------------------------------------------------------------------------------
    // Cross colour

    /// <summary>
    /// Chooses the cross-colour multipliers of every tile: least-squares estimates refined by the
    /// estimated cost of the transformed red and blue residuals.
    /// </summary>
    public static uint[] SelectCrossColor(uint[] res, int width, int height, int bits, int search, int threads)
    {
        var tw = DivRoundUp(width, bits);
        var th = DivRoundUp(height, bits);
        var elements = new uint[tw * th];
        var counts = new long[1024];
        foreach (var v in res.AsSpan(0, Math.Min(res.Length, 1 << 20)))
        {
            counts[256 + (int)((v >> 16) & 0xFF)]++;
            counts[768 + (int)(v & 0xFF)]++;
        }

        var costs = ChannelCosts(counts);
        Parallel.For(0, th, new ParallelOptions { MaxDegreeOfParallelism = threads }, ty =>
        {
            var y0 = ty << bits;
            var y1 = Math.Min(height, y0 + (1 << bits));
            var size = 1 << (2 * bits);
            var gs = new int[size];
            var rs = new int[size];
            var bs = new int[size];
            for (var tx = 0; tx < tw; tx++)
            {
                var x0 = tx << bits;
                var x1 = Math.Min(width, x0 + (1 << bits));
                var n = 0;
                long gg = 0, gr = 0, rr = 0, gb = 0, rb = 0;
                for (var y = y0; y < y1; y++)
                {
                    for (var x = x0; x < x1; x++)
                    {
                        var v = res[y * width + x];
                        int g = (sbyte)(v >> 8), r = (sbyte)(v >> 16), b = (sbyte)v;
                        gs[n] = g;
                        rs[n] = r;
                        bs[n] = b;
                        n++;
                        gg += g * g;
                        gr += g * r;
                        rr += r * r;
                        gb += g * b;
                        rb += r * b;
                    }
                }

                // Only the left neighbour: the row above is being chosen in parallel.
                var left = tx > 0 ? elements[ty * tw + tx - 1] : 0u;

                // green_to_red
                var g2r = 0;
                var best = float.MaxValue;
                var estimate = gg > 0 ? (int)Math.Clamp(Math.Round(32.0 * gr / gg), -128, 127) : 0;
                Span<int> candidates = [0, estimate, (sbyte)(left & 0xFF), estimate - 1, estimate + 1, estimate - 2, estimate + 2];
                var count = search > 0 ? candidates.Length : 3;
                for (var c = 0; c < count; c++)
                {
                    var k = Math.Clamp(candidates[c], -128, 127);
                    var cost = 0f;
                    for (var i = 0; i < n; i++)
                    {
                        cost += costs[256 + ((rs[i] - ((k * gs[i]) >> 5)) & 0xFF)];
                    }

                    if (cost < best)
                    {
                        best = cost;
                        g2r = k;
                    }
                }

                // green_to_blue and red_to_blue: least squares on (g, r), then a small grid.
                var det = (double)gg * rr - (double)gr * gr;
                int e1 = 0, e2 = 0;
                if (Math.Abs(det) > 1e-9)
                {
                    e1 = (int)Math.Clamp(Math.Round(32.0 * (gb * rr - rb * gr) / det), -128, 127);
                    e2 = (int)Math.Clamp(Math.Round(32.0 * (rb * gg - gb * gr) / det), -128, 127);
                }
                else if (gg > 0)
                {
                    e1 = (int)Math.Clamp(Math.Round(32.0 * gb / gg), -128, 127);
                }

                int g2b = 0, r2b = 0;
                best = BlueCost(0, 0);
                Consider((sbyte)((left >> 8) & 0xFF), (sbyte)((left >> 16) & 0xFF));
                var radius = search;
                for (var d1 = -radius; d1 <= radius; d1++)
                {
                    for (var d2 = -radius; d2 <= radius; d2++)
                    {
                        Consider(e1 + d1, e2 + d2);
                    }
                }

                if (radius == 0)
                {
                    Consider(e1, e2);
                }

                elements[ty * tw + tx] = 0xFF000000u | ((uint)(byte)r2b << 16) | ((uint)(byte)g2b << 8) | (byte)g2r;

                void Consider(int a, int b)
                {
                    a = Math.Clamp(a, -128, 127);
                    b = Math.Clamp(b, -128, 127);
                    var cost = BlueCost(a, b);
                    if (cost < best)
                    {
                        best = cost;
                        g2b = a;
                        r2b = b;
                    }
                }

                float BlueCost(int a, int b)
                {
                    var cost = 0f;
                    for (var i = 0; i < n; i++)
                    {
                        cost += costs[768 + ((bs[i] - ((a * gs[i]) >> 5) - ((b * rs[i]) >> 5)) & 0xFF)];
                    }

                    return cost;
                }
            }
        });

        return elements;
    }

    /// <summary>Applies the forward cross-colour transform in place.</summary>
    public static void ApplyCrossColor(uint[] res, int width, int height, int bits, uint[] elements, int threads)
    {
        var tw = DivRoundUp(width, bits);
        Parallel.For(0, height, new ParallelOptions { MaxDegreeOfParallelism = threads }, y =>
        {
            var row = res.AsSpan(y * width, width);
            var line = elements.AsSpan((y >> bits) * tw, tw);
            for (var x = 0; x < width; x++)
            {
                var e = line[x >> bits];
                row[x] = Vp8LTransforms.ForwardCrossColor(row[x], (sbyte)(e & 0xFF), (sbyte)((e >> 8) & 0xFF), (sbyte)((e >> 16) & 0xFF));
            }
        });
    }

    // ----------------------------------------------------------------------------------------
    // Colour indexing

    /// <summary>The distinct colours, sorted, or null when there are more than 256.</summary>
    public static uint[]? FindPalette(uint[] px)
    {
        var keys = new uint[1024];
        var used = new bool[1024];
        var count = 0;
        var last = ~px[0];
        foreach (var p in px)
        {
            if (p == last)
            {
                continue;
            }

            last = p;
            var slot = (int)((p * 0x1E35A7BDu) >> 22);
            while (used[slot] && keys[slot] != p)
            {
                slot = (slot + 1) & 1023;
            }

            if (!used[slot])
            {
                if (++count > 256)
                {
                    return null;
                }

                used[slot] = true;
                keys[slot] = p;
            }
        }

        var palette = new uint[count];
        var k = 0;
        for (var i = 0; i < 1024; i++)
        {
            if (used[i])
            {
                palette[k++] = keys[i];
            }
        }

        Array.Sort(palette);
        return palette;
    }

    /// <summary>The bundling width for a palette size: 8, 4, 2 or 1 pixels per packed pixel.</summary>
    public static int WidthBits(int paletteSize) => paletteSize > 16 ? 0 : paletteSize > 4 ? 1 : paletteSize > 2 ? 2 : 3;

    /// <summary>Replaces every pixel by its palette index, packed into green as the decoder unpacks it.</summary>
    public static uint[] PackIndices(uint[] px, int width, int height, uint[] palette, int widthBits, int threads)
    {
        var keys = new uint[1024];
        var values = new byte[1024];
        var used = new bool[1024];
        for (var i = 0; i < palette.Length; i++)
        {
            var slot = (int)((palette[i] * 0x1E35A7BDu) >> 22);
            while (used[slot])
            {
                slot = (slot + 1) & 1023;
            }

            used[slot] = true;
            keys[slot] = palette[i];
            values[slot] = (byte)i;
        }

        var packedWidth = DivRoundUp(width, widthBits);
        var packed = new uint[packedWidth * height];
        var bitsPerPixel = 8 >> widthBits;
        var perPixel = 1 << widthBits;
        Parallel.For(0, height, new ParallelOptions { MaxDegreeOfParallelism = threads }, y =>
        {
            var row = px.AsSpan(y * width, width);
            var dst = packed.AsSpan(y * packedWidth, packedWidth);
            var last = ~row[0];
            var index = 0;
            for (var x = 0; x < width; x++)
            {
                var p = row[x];
                if (p != last)
                {
                    var slot = (int)((p * 0x1E35A7BDu) >> 22);
                    while (keys[slot] != p || !used[slot])
                    {
                        slot = (slot + 1) & 1023;
                    }

                    index = values[slot];
                    last = p;
                }

                dst[x >> widthBits] |= (uint)index << (8 + (x & (perPixel - 1)) * bitsPerPixel);
            }

            for (var x = 0; x < packedWidth; x++)
            {
                dst[x] |= 0xFF000000u;
            }
        });

        return packed;
    }
}
