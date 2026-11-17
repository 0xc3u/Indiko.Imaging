using Indiko.Imaging.ColorSpaces;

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

    /// <summary>CIE Lab (L 0..100) to XYZ relative to the D50 PCS white.</summary>
    public static void LabToXyz(ReadOnlySpan<float> lab, Span<float> xyz)
    {
        double l = lab[0], a = lab[1], b = lab[2];
        var fy = (l + 16) / 116;
        var fx = fy + a / 500;
        var fz = fy - b / 200;
        xyz[0] = (float)(D50X * LabMath.FInverse(fx));
        xyz[1] = (float)(D50Y * LabMath.FInverse(fy));
        xyz[2] = (float)(D50Z * LabMath.FInverse(fz));
    }

    /// <summary>XYZ relative to D50 to CIE Lab.</summary>
    public static void XyzToLab(ReadOnlySpan<float> xyz, Span<float> lab)
    {
        var fx = LabMath.F(xyz[0] / D50X);
        var fy = LabMath.F(xyz[1] / D50Y);
        var fz = LabMath.F(xyz[2] / D50Z);
        lab[0] = (float)(116 * fy - 16);
        lab[1] = (float)(500 * (fx - fy));
        lab[2] = (float)(200 * (fy - fz));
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

    /// <summary>The Bradford chromatic adaptation from one white to another (ICC.1 Annex E).</summary>
    public static Matrix3x3 BradfordAdaptation(IccXyz from, IccXyz to)
    {
        var cone = ChromaticAdaptation.Bradford.ConeMatrix;
        var (fr, fg, fb) = cone.Transform(from.X, from.Y, from.Z);
        var (tr, tg, tb) = cone.Transform(to.X, to.Y, to.Z);
        return ChromaticAdaptation.Bradford.InverseConeMatrix * Matrix3x3.Diagonal(tr / fr, tg / fg, tb / fb) * cone;
    }

    /// <summary>XYZ (Y = 1) of a chromaticity.</summary>
    public static IccXyz FromChromaticity(double x, double y) => new(x / y, 1, (1 - x - y) / y);

    /// <summary>
    /// The RGB to XYZ matrix of a set of primaries and a white, adapted to D50 by Bradford, as
    /// the colorant tags of a display profile hold it.
    /// </summary>
    public static Matrix3x3 RgbToD50(double rx, double ry, double gx, double gy, double bx, double by, IccXyz white)
    {
        var r = FromChromaticity(rx, ry);
        var g = FromChromaticity(gx, gy);
        var b = FromChromaticity(bx, by);
        var primaries = new Matrix3x3(r.X, g.X, b.X, r.Y, g.Y, b.Y, r.Z, g.Z, b.Z);
        var (sr, sg, sb) = primaries.Invert().Transform(white.X, white.Y, white.Z);
        return BradfordAdaptation(white, IccXyz.D50) * primaries * Matrix3x3.Diagonal(sr, sg, sb);
    }
}
