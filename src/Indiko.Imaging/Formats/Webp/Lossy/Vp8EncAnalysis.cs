namespace Indiko.Imaging.Formats.Webp.Lossy;

/// <summary>
/// Macroblock analysis before mode decision: an activity measure per macroblock, segmentation by
/// activity, and each segment's quantiser, Lagrange multipliers and loop-filter level.
/// </summary>
internal static unsafe class Vp8EncAnalysis
{
    // Rounding biases of the quantiser, in 2^-17 of a step. Luma AC rounds with a dead zone and
    // relies on the refinement to settle doubtful levels; chroma rounds to nearest, because its
    // errors weigh about four times as much once converted back to RGB (see Configure).
    private const int DcBias = 1 << 16;                    // 0.5
    private const int AcBias = (int)(0.35 * (1 << 17));
    private const int Y2Bias = (int)(0.42 * (1 << 17));
    private const int UvAcBias = 1 << 16;                  // 0.5

    /// <summary>
    /// Chroma quantiser offset from luma (the header's uv_dc_delta and uv_ac_delta): a slightly
    /// finer chroma step pays for itself in RGB error.
    /// </summary>
    public const int UvQuantDelta = -4;

    // Spatial noise shaping at full strength: a doubling of activity scales the step by 2^0.35.
    private const double SnsScale = 0.35;

    // Loop-filter level per unit of strength and luma AC step: level = strength / 100 × 0.4 × step.
    private const double FilterScale = 0.4;

    // Lagrange multipliers, as squared error per bit per squared AC step: for the 16×16 against
    // B_PRED decision, for the subblock modes, and for chroma (a quarter of luma's: a chroma
    // sample's error spreads over four pixels and three RGB channels).
    private const double Kappa16 = 0.03;
    private const double KappaI4 = 0.02;
    private const double KappaUv = 0.005;

    public static void Segment(Vp8EncFrame frame, byte[] map)
    {
        var options = frame.Options;
        var count = frame.MbW * frame.MbH;
        var wanted = options.Segments;
        var baseQuant = QualityToQuant(options.Quality);

        if (wanted <= 1 || options.SnsStrength == 0)
        {
            Array.Clear(map);
            frame.SegmentCount = 1;
            Configure(ref frame.Segments[0], baseQuant, options);
            return;
        }

        // Activity: the mean absolute AC coefficient of the macroblock's 4×4 transforms, on a log scale.
        var activity = new int[count];
        Parallel.For(0, frame.MbH, new ParallelOptions { MaxDegreeOfParallelism = frame.Threads }, mby =>
        {
            var coeffs = stackalloc short[16];
            var flat = stackalloc byte[4] { 128, 128, 128, 128 };
            for (var mbx = 0; mbx < frame.MbW; mbx++)
            {
                var src = frame.Y + mby * 16 * frame.YStride + mbx * 16;
                var sum = 0;
                for (var b = 0; b < 16; b++)
                {
                    Vp8EncDsp.ForwardTransform(src + (b >> 2) * 4 * frame.YStride + (b & 3) * 4, frame.YStride, flat, 0, coeffs);
                    for (var i = 1; i < 16; i++)
                    {
                        sum += Math.Abs((int)coeffs[i]);
                    }
                }

                activity[mby * frame.MbW + mbx] = (int)(Vp8EncCosts.Log2Q16((uint)(sum + 16) >> 4) >> 8);
            }
        });

        // One-dimensional k-means over a histogram of the activities.
        var max = 0;
        foreach (var a in activity)
        {
            max = Math.Max(max, a);
        }

        var histogram = new long[max + 1];
        foreach (var a in activity)
        {
            histogram[a]++;
        }

        var centers = new double[wanted];
        var seen = 0L;
        var k = 0;
        for (var v = 0; v <= max && k < wanted; v++)
        {
            seen += histogram[v];
            while (k < wanted && seen * wanted >= (2L * k + 1) * count / 2)
            {
                centers[k++] = v;
            }
        }

        for (; k < wanted; k++)
        {
            centers[k] = max;
        }

        var assign = new int[max + 1];
        for (var iteration = 0; iteration < 12; iteration++)
        {
            var sums = new double[wanted];
            var weights = new long[wanted];
            for (var v = 0; v <= max; v++)
            {
                var best = 0;
                for (var s = 1; s < wanted; s++)
                {
                    if (Math.Abs(v - centers[s]) < Math.Abs(v - centers[best]))
                    {
                        best = s;
                    }
                }

                assign[v] = best;
                sums[best] += (double)v * histogram[v];
                weights[best] += histogram[v];
            }

            for (var s = 0; s < wanted; s++)
            {
                if (weights[s] > 0)
                {
                    centers[s] = sums[s] / weights[s];
                }
            }
        }

        var mean = 0.0;
        var population = new long[wanted];
        for (var v = 0; v <= max; v++)
        {
            population[assign[v]] += histogram[v];
        }

        for (var s = 0; s < wanted; s++)
        {
            mean += centers[s] * population[s];
        }

        mean /= count;

        // Spatial noise shaping: busier segments get a coarser step, flatter ones a finer step.
        var strength = options.SnsStrength / 100.0 * SnsScale;
        var baseStep = (double)Vp8Tables.AcQuantizer[baseQuant];
        Span<int> quants = stackalloc int[wanted];
        for (var s = 0; s < wanted; s++)
        {
            var exponent = Math.Clamp((centers[s] - mean) / 256.0 * strength, -1.0, 1.0);
            quants[s] = StepToQuant(baseStep * Exp2(exponent));
        }

        // Merge segments that ended up with the same quantiser.
        Span<int> remap = stackalloc int[wanted];
        var distinct = 0;
        for (var s = 0; s < wanted; s++)
        {
            remap[s] = -1;
            for (var t = 0; t < s; t++)
            {
                if (quants[t] == quants[s])
                {
                    remap[s] = remap[t];
                    break;
                }
            }

            if (remap[s] < 0)
            {
                remap[s] = distinct;
                Configure(ref frame.Segments[distinct], quants[s], options);
                distinct++;
            }
        }

        frame.SegmentCount = distinct;
        for (var i = 0; i < count; i++)
        {
            map[i] = (byte)(distinct == 1 ? 0 : remap[assign[activity[i]]]);
        }
    }

    /// <summary>
    /// Quality 0 … 100 to the base quantiser index: piecewise linear through points measured so
    /// that a quality gives about the PSNR WebP files are commonly made at that quality (at the
    /// default spatial noise shaping and filter strength).
    /// </summary>
    public static int QualityToQuant(float quality)
    {
        ReadOnlySpan<byte> qualities = [0, 5, 10, 20, 30, 40, 50, 60, 70, 75, 80, 85, 90, 95, 100];
        ReadOnlySpan<byte> quants = [84, 71, 64, 55, 44, 36, 31, 27, 23, 21, 16, 12, 8, 3, 0];
        var q = Math.Clamp(quality, 0f, 100f);
        var i = 1;
        while (i < qualities.Length - 1 && q > qualities[i])
        {
            i++;
        }

        var t = (q - qualities[i - 1]) / (qualities[i] - qualities[i - 1]);
        return (int)MathF.Round(quants[i - 1] + t * (quants[i] - quants[i - 1]));
    }

    /// <summary>
    /// 2^x for |x| ≤ 1 by its power series: additions and multiplications only, so the result,
    /// and the quantisers chosen from it, are the same on every platform.
    /// </summary>
    internal static double Exp2(double x)
    {
        var y = x * 0.69314718055994531;
        var term = 1.0;
        var sum = 1.0;
        for (var k = 1; k <= 16; k++)
        {
            term *= y / k;
            sum += term;
        }

        return sum;
    }

    private static int StepToQuant(double step)
    {
        var table = Vp8Tables.AcQuantizer;
        var best = 0;
        for (var i = 1; i < 128; i++)
        {
            if (Math.Abs(table[i] - step) < Math.Abs(table[best] - step))
            {
                best = i;
            }
        }

        return best;
    }

    public static void Configure(ref Vp8EncSegment segment, int quant, in Vp8EncodeOptions options)
    {
        var dc = Vp8Tables.DcQuantizer[quant];
        var ac = Vp8Tables.AcQuantizer[quant];
        segment.Quant = quant;
        segment.Y1.Set(dc, ac, DcBias, AcBias);
        segment.Y2.Set(dc * 2, Math.Max(ac * 155 / 100, 8), Y2Bias, Y2Bias);
        var uvq = Math.Clamp(quant + UvQuantDelta, 0, 127);
        segment.Uv.Set(Math.Min((int)Vp8Tables.DcQuantizer[uvq], 132), Vp8Tables.AcQuantizer[uvq], DcBias, UvAcBias);

        // Lagrange multipliers: squared error per bit, × 16, proportional to the squared step.
        var q2 = (double)ac * ac;
        segment.Lambda16 = Math.Max(1, (int)Math.Round(16 * Kappa16 * q2));
        segment.LambdaI4 = Math.Max(1, (int)Math.Round(16 * KappaI4 * q2));
        segment.LambdaUv = Math.Max(1, (int)Math.Round(16 * KappaUv * q2));

        var level = options.FilterStrength / 100.0 * FilterScale * ac;
        segment.FilterLevel = Math.Clamp((int)Math.Round(level), 0, 63);
    }
}
