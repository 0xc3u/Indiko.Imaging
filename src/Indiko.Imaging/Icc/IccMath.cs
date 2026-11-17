namespace Indiko.Imaging.Icc;

/// <summary>
/// The PCS arithmetic the conversion engine needs: CIE Lab and XYZ relative to D50 (CIE 15,
/// ICC.1 Annex A), the PCS encodings of ICC.1 6.3.4, and small 3×3 matrix helpers.
/// </summary>
internal static class IccMath
{
    public static readonly double D50X = IccXyz.D50.X;
    public static readonly double D50Y = 1.0;
    public static readonly double D50Z = IccXyz.D50.Z;

    private const double Epsilon = 216.0 / 24389.0;
    private const double Kappa = 24389.0 / 27.0;

    /// <summary>CIE Lab (L 0..100) to XYZ relative to the D50 PCS white.</summary>
    public static void LabToXyz(ReadOnlySpan<float> lab, Span<float> xyz)
    {
        double l = lab[0], a = lab[1], b = lab[2];
        var fy = (l + 16) / 116;
        var fx = fy + a / 500;
        var fz = fy - b / 200;
        xyz[0] = (float)(D50X * Finv(fx));
        xyz[1] = (float)(D50Y * Finv(fy));
        xyz[2] = (float)(D50Z * Finv(fz));

        static double Finv(double t) => t * t * t > Epsilon ? t * t * t : (116 * t - 16) / Kappa;
    }

    /// <summary>XYZ relative to D50 to CIE Lab.</summary>
    public static void XyzToLab(ReadOnlySpan<float> xyz, Span<float> lab)
    {
        var fx = F(xyz[0] / D50X);
        var fy = F(xyz[1] / D50Y);
        var fz = F(xyz[2] / D50Z);
        lab[0] = (float)(116 * fy - 16);
        lab[1] = (float)(500 * (fx - fy));
        lab[2] = (float)(200 * (fy - fz));

        static double F(double t) => t > Epsilon ? Math.Cbrt(t) : (Kappa * t + 16) / 116;
    }

    // ---- PCS encodings: normalised 0..1 table values to actual values and back ----

    /// <summary>PCSXYZ in 16-bit tables: 0..1 stands for 0 .. 1 + 32767/32768 (u1Fixed15).</summary>
    public const float XyzScale = 65535f / 32768f;

    /// <summary>Legacy (version 2, lut16) PCSLAB: 0xFF00 is L* 100 and a* 127.</summary>
    public const float LegacyLab = 65535f / 65280f;

    public static void DecodeLab(Span<float> v, bool legacy)
    {
        var k = legacy ? LegacyLab : 1f;
        v[0] = v[0] * k * 100f;
        v[1] = v[1] * k * 255f - 128f;
        v[2] = v[2] * k * 255f - 128f;
    }

    public static void EncodeLab(Span<float> v, bool legacy)
    {
        var k = legacy ? 1f / LegacyLab : 1f;
        v[0] = Math.Clamp(v[0] / 100f * k, 0, 1);
        v[1] = Math.Clamp((v[1] + 128f) / 255f * k, 0, 1);
        v[2] = Math.Clamp((v[2] + 128f) / 255f * k, 0, 1);
    }

    // ---- 3×3 matrices, row by row ----

    public static double[] Multiply(double[] a, double[] b)
    {
        var r = new double[9];
        for (var i = 0; i < 3; i++)
        {
            for (var j = 0; j < 3; j++)
            {
                r[i * 3 + j] = a[i * 3] * b[j] + a[i * 3 + 1] * b[3 + j] + a[i * 3 + 2] * b[6 + j];
            }
        }

        return r;
    }

    public static (double, double, double) Apply(double[] m, double x, double y, double z) =>
        (m[0] * x + m[1] * y + m[2] * z, m[3] * x + m[4] * y + m[5] * z, m[6] * x + m[7] * y + m[8] * z);

    public static double[]? Invert(double[] m)
    {
        double a = m[0], b = m[1], c = m[2], d = m[3], e = m[4], f = m[5], g = m[6], h = m[7], i = m[8];
        var det = a * (e * i - f * h) - b * (d * i - f * g) + c * (d * h - e * g);
        if (Math.Abs(det) < 1e-12 || !double.IsFinite(det))
        {
            return null;
        }

        var k = 1 / det;
        return
        [
            (e * i - f * h) * k, (c * h - b * i) * k, (b * f - c * e) * k,
            (f * g - d * i) * k, (a * i - c * g) * k, (c * d - a * f) * k,
            (d * h - e * g) * k, (b * g - a * h) * k, (a * e - b * d) * k,
        ];
    }

    /// <summary>The linear Bradford cone response matrix.</summary>
    public static readonly double[] Bradford =
    [
        0.8951, 0.2664, -0.1614,
        -0.7502, 1.7135, 0.0367,
        0.0389, -0.0685, 1.0296,
    ];

    /// <summary>The Bradford chromatic adaptation from one white to another (ICC.1 Annex E).</summary>
    public static double[] BradfordAdaptation(IccXyz from, IccXyz to)
    {
        var (fr, fg, fb) = Apply(Bradford, from.X, from.Y, from.Z);
        var (tr, tg, tb) = Apply(Bradford, to.X, to.Y, to.Z);
        double[] scale = [tr / fr, 0, 0, 0, tg / fg, 0, 0, 0, tb / fb];
        return Multiply(Invert(Bradford)!, Multiply(scale, Bradford));
    }

    /// <summary>XYZ (Y = 1) of a chromaticity.</summary>
    public static IccXyz FromChromaticity(double x, double y) => new(x / y, 1, (1 - x - y) / y);

    /// <summary>
    /// The RGB to XYZ matrix of a set of primaries and a white, adapted to D50 by Bradford, as
    /// the colorant tags of a display profile hold it.
    /// </summary>
    public static double[] RgbToD50(double rx, double ry, double gx, double gy, double bx, double by, IccXyz white)
    {
        var r = FromChromaticity(rx, ry);
        var g = FromChromaticity(gx, gy);
        var b = FromChromaticity(bx, by);
        double[] primaries = [r.X, g.X, b.X, r.Y, g.Y, b.Y, r.Z, g.Z, b.Z];
        var inverse = Invert(primaries)!;
        var (sr, sg, sb) = Apply(inverse, white.X, white.Y, white.Z);
        double[] m = [r.X * sr, g.X * sg, b.X * sb, r.Y * sr, g.Y * sg, b.Y * sb, r.Z * sr, g.Z * sg, b.Z * sb];
        return Multiply(BradfordAdaptation(white, IccXyz.D50), m);
    }
}
