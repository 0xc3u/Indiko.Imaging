using System.Diagnostics;
using System.Runtime.InteropServices;
using Indiko.Imaging.ColorSpaces;

namespace Indiko.Imaging.Tests;

/// <summary>
/// Colour spaces, working spaces, chromatic adaptation and CICP against published values, round trips
/// between every pair of spaces, and bulk against single conversion.
/// </summary>
public sealed class ColorSpaceTests(ITestOutputHelper output)
{
    private static readonly ColorSpaceConverter Converter = ColorSpaceConverter.Default;

    private static readonly ColorSpaceConverter Custom = new()
    {
        WhitePoint = Illuminants.D50,
        WorkingSpace = RgbWorkingSpace.AdobeRgb,
        YCbCrMatrix = YCbCrMatrix.Bt709,
        YCbCrRange = YCbCrRange.Limited,
        Adaptation = ChromaticAdaptation.VonKries,
    };

    // ---------------------------------------------------------------- published matrices

    private static void AssertMatrix(Matrix3x3 actual, double tolerance, params double[] expected)
    {
        double[] a = [actual.M11, actual.M12, actual.M13, actual.M21, actual.M22, actual.M23, actual.M31, actual.M32, actual.M33];
        for (var i = 0; i < 9; i++)
        {
            Assert.True(Math.Abs(a[i] - expected[i]) <= tolerance, $"element {i}: {a[i]} vs {expected[i]}");
        }
    }

    [Fact]
    public void SrgbMatrixIsTheOneOfIec61966()
    {
        AssertMatrix(RgbWorkingSpace.Srgb.RgbToXyz, 5e-5,
            0.4124, 0.3576, 0.1805,
            0.2126, 0.7152, 0.0722,
            0.0193, 0.1192, 0.9505);
        AssertMatrix(RgbWorkingSpace.Srgb.XyzToRgb, 5e-4,
            3.2406, -1.5372, -0.4986,
            -0.9689, 1.8758, 0.0415,
            0.0557, -0.2040, 1.0570);
    }

    [Fact]
    public void AdobeRgbMatrixIsTheOneOfItsSpecification()
    {
        AssertMatrix(RgbWorkingSpace.AdobeRgb.RgbToXyz, 2e-5,
            0.57667, 0.18556, 0.18823,
            0.29734, 0.62736, 0.07529,
            0.02703, 0.07069, 0.99134);
        Assert.Equal(563.0 / 256, ((GammaCompanding)RgbWorkingSpace.AdobeRgb.Companding).Exponent);
    }

    [Fact]
    public void ProPhotoMatrixIsTheOneOfRomm()
    {
        AssertMatrix(RgbWorkingSpace.ProPhotoRgb.RgbToXyz, 1e-4,
            0.7977, 0.1352, 0.0313,
            0.2880, 0.7119, 0.0001,
            0.0000, 0.0000, 0.8249);
    }

    [Fact]
    public void LumaRowsAreTheLumaCoefficients()
    {
        var m709 = RgbWorkingSpace.Rec709.RgbToXyz;
        Assert.Equal(0.2126, m709.M21, 4);
        Assert.Equal(0.7152, m709.M22, 4);
        Assert.Equal(0.0722, m709.M23, 4);
        var m2020 = RgbWorkingSpace.Rec2020.RgbToXyz;
        Assert.Equal(0.2627, m2020.M21, 4);
        Assert.Equal(0.6780, m2020.M22, 4);
        Assert.Equal(0.0593, m2020.M23, 4);
        AssertMatrix(m2020, 1e-4, 0.6370, 0.1446, 0.1689, 0.2627, 0.6780, 0.0593, 0, 0.0281, 1.0610);
    }

    [Fact]
    public void EveryWorkingSpaceMapsWhiteToItsWhite()
    {
        foreach (var space in RgbWorkingSpace.All)
        {
            var (x, y, z) = space.RgbToXyz.Transform(1, 1, 1);
            Assert.Equal(space.WhitePoint.X, x, 6);
            Assert.Equal(space.WhitePoint.Y, y, 6);
            Assert.Equal(space.WhitePoint.Z, z, 6);
            var product = space.RgbToXyz * space.XyzToRgb;
            Assert.True(product.IsIdentity(1e-12), space.Name);
        }
    }

    [Fact]
    public void BradfordD65ToD50IsThePublishedMatrix()
    {
        AssertMatrix(ChromaticAdaptation.Bradford.GetTransform(Illuminants.D65, Illuminants.D50), 2e-6,
            1.0478112, 0.0228866, -0.0501270,
            0.0295424, 0.9904844, -0.0170491,
            -0.0092345, 0.0150436, 0.7521316);
        AssertMatrix(ChromaticAdaptation.Bradford.GetTransform(Illuminants.D50, Illuminants.D65), 2e-6,
            0.9555766, -0.0230393, 0.0631636,
            -0.0282895, 1.0099416, 0.0210077,
            0.0122982, -0.0204830, 1.3299098);
    }

    [Fact]
    public void XyzScalingAndVonKriesAdaptWhiteToWhite()
    {
        AssertMatrix(ChromaticAdaptation.XyzScaling.GetTransform(Illuminants.D65, Illuminants.D50), 2e-6,
            1.0144665, 0, 0, 0, 1, 0, 0, 0, 0.7578869);
        AssertMatrix(ChromaticAdaptation.VonKries.GetTransform(Illuminants.D65, Illuminants.D50), 2e-6,
            1.0160803, 0.0552297, -0.0521326,
            0.0060666, 0.9955661, -0.0012235,
            0, 0, 0.7578869);
        foreach (var a in new[] { ChromaticAdaptation.Bradford, ChromaticAdaptation.VonKries, ChromaticAdaptation.XyzScaling })
        {
            foreach (var (from, to) in new[] { (Illuminants.A, Illuminants.D65), (Illuminants.F11, Illuminants.C), (Illuminants.D75, Illuminants.E) })
            {
                var w = a.Adapt(from, from, to);
                Assert.Equal(to.X, w.X, 5);
                Assert.Equal(to.Y, w.Y, 5);
                Assert.Equal(to.Z, w.Z, 5);
            }
        }

        Span<CieXyz> bulk = [new(0.2f, 0.3f, 0.4f), new(0.9f, 0.1f, 0.05f)];
        ChromaticAdaptation.Bradford.Adapt(bulk, bulk, Illuminants.D65, Illuminants.D50);
        var single = ChromaticAdaptation.Bradford.Adapt(new CieXyz(0.2f, 0.3f, 0.4f), Illuminants.D65, Illuminants.D50);
        Assert.Equal(single.X, bulk[0].X, 6);
        Assert.Equal(single.Z, bulk[0].Z, 6);
    }

    [Fact]
    public void IlluminantsHaveThePublishedChromaticities()
    {
        void Check(CieXyz w, double x, double y)
        {
            var c = Chromaticity.FromXyz(w);
            Assert.Equal(x, c.X, 3e-5);
            Assert.Equal(y, c.Y, 3e-5);
        }

        Check(Illuminants.A, 0.44757, 0.40745);
        Check(Illuminants.C, 0.31006, 0.31616);
        Check(Illuminants.D50, 0.34567, 0.35850);
        Check(Illuminants.D55, 0.33242, 0.34743);
        Check(Illuminants.D65, 0.31271, 0.32902);
        Check(Illuminants.D75, 0.29902, 0.31485);
        Check(Illuminants.E, 1.0 / 3, 1.0 / 3);
        Check(Illuminants.F2, 0.37208, 0.37529);
        Check(Illuminants.F7, 0.31292, 0.32933);
        Check(Illuminants.F11, 0.38052, 0.37713);
        Check(Illuminants.F1, 0.31310, 0.33727);
        Check(Illuminants.F12, 0.43695, 0.40441);
    }

    // ---------------------------------------------------------------- published colour values

    [Theory]
    [InlineData(1f, 0f, 0f, 53.2408, 80.0925, 67.2032)]
    [InlineData(0f, 1f, 0f, 87.7347, -86.1827, 83.1793)]
    [InlineData(0f, 0f, 1f, 32.2970, 79.1875, -107.8602)]
    [InlineData(1f, 1f, 1f, 100, 0, 0)]
    [InlineData(0f, 0f, 0f, 0, 0, 0)]
    [InlineData(0.5f, 0.5f, 0.5f, 53.3890, 0, 0)]
    public void SrgbToLabMatchesPublishedValues(float r, float g, float b, double l, double a, double bb)
    {
        var lab = Converter.ToCieLab(new Rgb(r, g, b));
        Assert.Equal(l, lab.L, 0.02);
        Assert.Equal(a, lab.A, 0.02);
        Assert.Equal(bb, lab.B, 0.02);
        Assert.Equal(Illuminants.D65, lab.WhitePoint);
    }

    [Fact]
    public void SrgbToOtherSpacesMatchesPublishedValues()
    {
        var red = new Rgb(1, 0, 0);
        var luv = Converter.Convert<Rgb, CieLuv>(red);
        Assert.Equal(53.2408, luv.L, 0.02);
        Assert.Equal(175.0151, luv.U, 0.05);
        Assert.Equal(37.7564, luv.V, 0.05);

        var lch = Converter.Convert<Rgb, CieLch>(red);
        Assert.Equal(104.5518, lch.C, 0.03);
        Assert.Equal(39.9990, lch.H, 0.02);

        var xyz = Converter.ToCieXyz(red);
        Assert.Equal(0.4124, xyz.X, 0.0003);
        Assert.Equal(0.2126, xyz.Y, 0.0003);
        Assert.Equal(0.0193, xyz.Z, 0.0003);

        var xyy = Converter.Convert<Rgb, CieXyy>(red);
        Assert.Equal(0.64, xyy.ChromaticityX, 0.0005);
        Assert.Equal(0.33, xyy.ChromaticityY, 0.0005);

        // HSL / HSV of a few landmarks.
        Assert.Equal(new Hsl(0, 1, 0.5f), Converter.Convert<Rgb, Hsl>(red));
        Assert.Equal(new Hsv(120, 1, 1), Converter.Convert<Rgb, Hsv>(new Rgb(0, 1, 0)));
        var orange = Converter.Convert<Rgb, Hsl>(new Rgb(1, 0.5f, 0));
        Assert.Equal(30, orange.H, 0.001);

        // JFIF Y'CbCr of pure red: 76.245, 84.97, 255.5.
        var ycc = Converter.Convert<Rgb, YCbCr>(red);
        Assert.Equal(76.245, ycc.Y, 0.001);
        Assert.Equal(84.972, ycc.Cb, 0.01);
        Assert.Equal(255.5, ycc.Cr, 0.001);
        var limited = new ColorSpaceConverter { YCbCrMatrix = YCbCrMatrix.Bt709, YCbCrRange = YCbCrRange.Limited };
        var white = limited.Convert<Rgb, YCbCr>(new Rgb(1, 1, 1));
        Assert.Equal(235, white.Y, 0.001);
        Assert.Equal(128, white.Cb, 0.001);
        Assert.Equal(new YCbCr(16, 128, 128), limited.Convert<Rgb, YCbCr>(new Rgb(0, 0, 0)));

        Assert.Equal(new Cmyk(0, 1, 1, 0), Converter.Convert<Rgb, Cmyk>(red));
        Assert.Equal(new Cmyk(0, 0, 0, 1), Converter.Convert<Rgb, Cmyk>(new Rgb(0, 0, 0)));
        Assert.Equal(0.299f, Converter.Convert<Rgb, Luma>(red).Y, 6);

        // Hunter Lab of the white is (100, 0, 0) and of an 18 % grey L = 100 √0.18.
        var hunter = Converter.Convert<CieXyz, HunterLab>(new CieXyz(Illuminants.D65.X * 0.18f, 0.18f, Illuminants.D65.Z * 0.18f));
        Assert.Equal(42.4264, hunter.L, 0.001);
        Assert.Equal(0, hunter.A, 0.001);
        Assert.Equal(0, hunter.B, 0.001);
    }

    [Fact]
    public void LabFromXyzFollowsCie15()
    {
        var d50 = new ColorSpaceConverter { WhitePoint = Illuminants.D50 };
        var grey = d50.ToCieLab(new CieXyz(Illuminants.D50.X * 0.18f, 0.18f, Illuminants.D50.Z * 0.18f));
        Assert.Equal(49.4961, grey.L, 0.001);
        Assert.Equal(0, grey.A, 0.001);
        Assert.Equal(0, grey.B, 0.001);

        // Below ε the linear foot: L = κ Y.
        var dark = d50.ToCieLab(new CieXyz(Illuminants.D50.X * 0.001f, 0.001f, Illuminants.D50.Z * 0.001f));
        Assert.Equal(24389.0 / 27 * 0.001, dark.L, 0.0001);

        // A Lab colour relative to D50 read by a D65 converter is adapted: D50 white becomes D65 white.
        var adapted = Converter.ToCieLab(new CieLab(100, 0, 0, Illuminants.D50));
        Assert.Equal(100, adapted.L, 0.001);
        Assert.Equal(0, adapted.A, 0.001);
        Assert.Equal(0, adapted.B, 0.001);
    }

    // ---------------------------------------------------------------- transfer functions

    [Fact]
    public void PerceptualQuantizerMatchesBt2100()
    {
        var pq = Companding.PerceptualQuantizer;
        // The ST 2084 inverse EOTF of zero is c1^m2, not quite zero.
        Assert.Equal(Math.Pow(3424.0 / 4096, 2523.0 / 4096 * 128), pq.Compress(0), 15);
        Assert.Equal(0, pq.Expand(0), 15);
        Assert.Equal(1, pq.Compress(1), 9);
        Assert.Equal(0.508078, pq.Compress(100.0 / 10000), 5);
        Assert.Equal(0.580690, pq.Compress(203.0 / 10000), 5);
        Assert.Equal(0.751827, pq.Compress(1000.0 / 10000), 5);
        Assert.Equal(100.0 / 10000, pq.Expand(0.508078), 7);
        Assert.Equal(1, pq.Expand(1), 9);
    }

    [Fact]
    public void HybridLogGammaMatchesBt2100()
    {
        var hlg = Companding.HybridLogGamma;
        Assert.Equal(0, hlg.Compress(0), 12);
        Assert.Equal(0.5, hlg.Compress(1.0 / 12), 12);
        Assert.Equal(1, hlg.Compress(1), 7);
        // ITU-R BT.2408: the 75 % HLG reference white is 26.5 % scene light.
        Assert.Equal(0.265, hlg.Expand(0.75), 3);
        Assert.Equal(1.0 / 12, hlg.Expand(0.5), 12);
    }

    [Fact]
    public void StandardCurvesMatchTheirDefinitions()
    {
        Assert.Equal(0.214041, Companding.Srgb.Expand(0.5), 6);
        Assert.Equal(0.5, Companding.Srgb.Compress(0.214041140482232), 9);
        Assert.Equal(0.04045 / 12.92, Companding.Srgb.Expand(0.04045), 12);
        Assert.Equal(4.5 * 0.01, Companding.Rec709.Compress(0.01), 12);
        Assert.Equal(1.099 * Math.Pow(0.5, 0.45) - 0.099, Companding.Rec709.Compress(0.5), 12);
        Assert.Equal(1, Companding.Rec2020.Compress(1), 12);
        Assert.Equal(1.1115 * Math.Pow(0.5, 0.45) - 0.1115, Companding.Smpte240M.Compress(0.5), 12);
        Assert.Equal(Math.Pow(0.5, 2.2), Companding.Gamma(2.2).Expand(0.5), 12);
        Assert.Equal(0.5, Companding.LStar.Compress(Companding.LStar.Expand(0.5)), 12);
        Assert.Equal(0.184187, Companding.LStar.Expand(0.5), 6);
        Assert.Same(Companding.Linear, Companding.Gamma(1));
        Assert.Equal(-Companding.Srgb.Expand(0.7), Companding.Srgb.Expand(-0.7), 15);
    }

    public static TheoryData<string> AllCurves() =>
        new(["sRGB", "Rec709", "Rec2020", "Smpte240M", "Linear", "Gamma18", "Gamma22", "LStar", "PQ", "HLG"]);

    private static Companding Curve(string name) => name switch
    {
        "sRGB" => Companding.Srgb,
        "Rec709" => Companding.Rec709,
        "Rec2020" => Companding.Rec2020,
        "Smpte240M" => Companding.Smpte240M,
        "Linear" => Companding.Linear,
        "Gamma18" => Companding.Gamma(1.8),
        "Gamma22" => Companding.Gamma(2.2),
        "LStar" => Companding.LStar,
        "PQ" => Companding.PerceptualQuantizer,
        _ => Companding.HybridLogGamma,
    };

    [Theory]
    [MemberData(nameof(AllCurves))]
    public void CurvesInvertAndSpansMatchSingleValues(string name)
    {
        var curve = Curve(name);
        var values = new float[1001];
        for (var i = 0; i < values.Length; i++)
        {
            values[i] = (i - 100) / 900f * 1.2f;
        }

        var expanded = (float[])values.Clone();
        curve.Expand(expanded);
        var compressed = (float[])values.Clone();
        curve.Compress(compressed);
        for (var i = 0; i < values.Length; i++)
        {
            double v = values[i];
            Assert.Equal(curve.Expand(v), expanded[i], Math.Max(2e-7, Math.Abs(expanded[i]) * 2e-7));
            Assert.Equal(curve.Compress(v), compressed[i], Math.Max(2e-7, Math.Abs(compressed[i]) * 2e-7));
            // PQ maps everything below c1^m2 (7.3e-7) to zero light.
            Assert.Equal(v, curve.Compress(curve.Expand(v)), name == "PQ" ? 1e-6 : 1e-9);
        }

        // 8-bit encoding through the decision thresholds is exact rounding.
        var tables = curve.ByteTables;
        var random = new Random(7);
        for (var i = 0; i < 20000; i++)
        {
            var linear = (float)curve.Expand(random.NextDouble() * 1.1 - 0.05);
            var exact = Math.Clamp(curve.Compress(linear) * 255, 0, 255);
            var code = Companding.LinearToByte(linear, tables.Thresholds, tables.BucketStart);
            if (Math.Abs(exact - Math.Floor(exact) - 0.5) > 1e-4)
            {
                Assert.Equal((int)Math.Round(exact), code);
            }
        }

        for (var c = 0; c < 256; c++)
        {
            Assert.Equal(c, Companding.LinearToByte(curve.ByteToLinear[c], tables.Thresholds, tables.BucketStart));
        }

        // The SIMD path gives the same codes, edge values included.
        Assert.True(tables.SingleStep, name);
        var linears = new float[1000];
        for (var i = 0; i < linears.Length; i++)
        {
            linears[i] = (float)curve.Expand(random.NextDouble() * 1.2 - 0.1);
        }

        (linears[3], linears[40], linears[77], linears[100]) = (float.NaN, float.PositiveInfinity, 1e-30f, 1);
        var codes = new byte[linears.Length];
        Companding.LinearToBytes(linears, codes, tables);
        for (var i = 0; i < linears.Length; i++)
        {
            Assert.Equal(Companding.LinearToByte(linears[i], tables.Thresholds, tables.BucketStart), codes[i]);
        }
    }

    // ---------------------------------------------------------------- round trips between every pair

    private interface ITypeVisitor
    {
        void Visit<T>()
            where T : struct, IColorValue;
    }

    private static readonly string[] TypeNames =
    [
        "Rgb", "CieXyz", "CieXyy", "CieLab", "CieLch", "CieLuv", "CieLchuv", "HunterLab", "Lms",
        "Hsl", "Hsv", "Cmyk", "YCbCr", "Ycck", "Luma",
    ];

    private static void Visit(string name, ITypeVisitor visitor)
    {
        switch (name)
        {
            case "Rgb": visitor.Visit<Rgb>(); break;
            case "CieXyz": visitor.Visit<CieXyz>(); break;
            case "CieXyy": visitor.Visit<CieXyy>(); break;
            case "CieLab": visitor.Visit<CieLab>(); break;
            case "CieLch": visitor.Visit<CieLch>(); break;
            case "CieLuv": visitor.Visit<CieLuv>(); break;
            case "CieLchuv": visitor.Visit<CieLchuv>(); break;
            case "HunterLab": visitor.Visit<HunterLab>(); break;
            case "Lms": visitor.Visit<Lms>(); break;
            case "Hsl": visitor.Visit<Hsl>(); break;
            case "Hsv": visitor.Visit<Hsv>(); break;
            case "Cmyk": visitor.Visit<Cmyk>(); break;
            case "YCbCr": visitor.Visit<YCbCr>(); break;
            case "Ycck": visitor.Visit<Ycck>(); break;
            case "Luma": visitor.Visit<Luma>(); break;
            default: throw new ArgumentException(name);
        }
    }

    public static TheoryData<string, string> AllPairs()
    {
        var data = new TheoryData<string, string>();
        foreach (var a in TypeNames)
        {
            foreach (var b in TypeNames)
            {
                data.Add(a, b);
            }
        }

        return data;
    }

    /// <summary>Colours inside the gamut of the converter's space; greys only when a luma is involved.</summary>
    private static Rgb[] Samples(ColorSpaceConverter converter, bool grey, int count = 200, int seed = 1)
    {
        var random = new Random(seed);
        var samples = new Rgb[count];
        for (var i = 0; i < count; i++)
        {
            var r = 0.02f + 0.96f * random.NextSingle();
            samples[i] = grey
                ? new Rgb(r, r, r, converter.WorkingSpace)
                : new Rgb(r, 0.02f + 0.96f * random.NextSingle(), 0.02f + 0.96f * random.NextSingle(), converter.WorkingSpace);
        }

        return samples;
    }

    private sealed class PairVisitor(string second, ColorSpaceConverter converter, bool bulk) : ITypeVisitor
    {
        public void Visit<TA>()
            where TA : struct, IColorValue => ColorSpaceTests.Visit(second, new Inner<TA>(converter, bulk));

        private sealed class Inner<TA>(ColorSpaceConverter converter, bool bulk) : ITypeVisitor
            where TA : struct, IColorValue
        {
            public void Visit<TB>()
                where TB : struct, IColorValue
            {
                var grey = typeof(TA) == typeof(Luma) || typeof(TB) == typeof(Luma);
                var rgb = Samples(converter, grey);
                var a = new TA[rgb.Length];
                converter.Convert<Rgb, TA>(rgb, a);
                if (bulk)
                {
                    CheckBulk<TA, TB>(converter, a);
                    return;
                }

                var b = new TB[rgb.Length];
                var back = new TA[rgb.Length];
                var result = new Rgb[rgb.Length];
                converter.Convert<TA, TB>(a, b);
                converter.Convert<TB, TA>(b, back);
                converter.Convert<TA, Rgb>(back, result);
                for (var i = 0; i < rgb.Length; i++)
                {
                    Assert.True(
                        Near(rgb[i], result[i], 2e-3f),
                        $"{typeof(TA).Name} -> {typeof(TB).Name} -> {typeof(TA).Name}: {rgb[i]} came back as {result[i]} via {b[i]}");
                }
            }

            private static void CheckBulk<TX, TY>(ColorSpaceConverter converter, TX[] source)
                where TX : struct, IColorValue
                where TY : struct, IColorValue
            {
                var bulk = new TY[source.Length];
                converter.Convert<TX, TY>(source, bulk);
                for (var i = 0; i < source.Length; i++)
                {
                    var single = converter.Convert<TX, TY>(source[i]);
                    var (s, b) = (Components(single), Components(bulk[i]));
                    for (var c = 0; c < s.Length; c++)
                    {
                        // Float rounding, amplified by the scale of the type: L*a*b* multiplies differences
                        // of cube roots by 500, hues are in degrees and Y'CbCr is on the 8-bit scale.
                        var scale = Scale<TY>();
                        var tolerance = 4e-6f * scale + 2e-5f * Math.Abs(s[c]);
                        if ((typeof(TY) == typeof(CieLch) || typeof(TY) == typeof(CieLchuv)) && c == 2 && s[1] < 1e-3)
                        {
                            // No hue on the neutral axis.
                            continue;
                        }

                        if ((typeof(TY) == typeof(CieLch) || typeof(TY) == typeof(CieLchuv)) && c == 2
                            || typeof(TY) == typeof(Hsl) || typeof(TY) == typeof(Hsv))
                        {
                            // Hue is ill-conditioned near the neutral axis.
                            tolerance = 2e-3f * Math.Max(1, Math.Abs(s[c]));
                        }

                        Assert.True(Math.Abs(s[c] - b[c]) <= tolerance, $"{typeof(TX).Name} -> {typeof(TY).Name} [{i}].{c}: single {single}, bulk {bulk[i]}");
                    }
                }
            }
        }
    }

    private static float Scale<T>() =>
        typeof(T) == typeof(Rgb) || typeof(T) == typeof(CieXyz) || typeof(T) == typeof(CieXyy) || typeof(T) == typeof(Lms)
        || typeof(T) == typeof(Cmyk) || typeof(T) == typeof(Luma)
            ? 1
            : 500;

    private static bool Near(Rgb a, Rgb b, float tolerance) =>
        ReferenceEquals(a.WorkingSpace, b.WorkingSpace)
        && Math.Abs(a.R - b.R) <= tolerance && Math.Abs(a.G - b.G) <= tolerance && Math.Abs(a.B - b.B) <= tolerance;

    private static float[] Components<T>(T value) => value switch
    {
        Rgb c => [c.R, c.G, c.B],
        CieXyz c => [c.X, c.Y, c.Z],
        CieXyy c => [c.ChromaticityX, c.ChromaticityY, c.Luminance],
        CieLab c => [c.L, c.A, c.B],
        CieLch c => [c.L, c.C, c.H],
        CieLuv c => [c.L, c.U, c.V],
        CieLchuv c => [c.L, c.C, c.H],
        HunterLab c => [c.L, c.A, c.B],
        Lms c => [c.L, c.M, c.S],
        Hsl c => [c.H, c.S, c.L],
        Hsv c => [c.H, c.S, c.V],
        Cmyk c => [c.C, c.M, c.Y, c.K],
        YCbCr c => [c.Y, c.Cb, c.Cr],
        Ycck c => [c.Y, c.Cb, c.Cr, c.K],
        Luma c => [c.Y],
        _ => throw new ArgumentException(typeof(T).Name),
    };

    [Theory]
    [MemberData(nameof(AllPairs))]
    public void EveryPairRoundTrips(string a, string b)
    {
        Visit(a, new PairVisitor(b, Converter, bulk: false));
        Visit(a, new PairVisitor(b, Custom, bulk: false));
    }

    [Theory]
    [MemberData(nameof(AllPairs))]
    public void BulkMatchesSingle(string a, string b)
    {
        Visit(a, new PairVisitor(b, Converter, bulk: true));
        Visit(a, new PairVisitor(b, Custom, bulk: true));
    }

    public static TheoryData<int, int> AllSpacePairs()
    {
        var data = new TheoryData<int, int>();
        for (var a = 0; a < RgbWorkingSpace.All.Count; a++)
        {
            for (var b = 0; b < RgbWorkingSpace.All.Count; b++)
            {
                data.Add(a, b);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(AllSpacePairs))]
    public void EveryWorkingSpacePairRoundTrips(int first, int second)
    {
        var (a, b) = (RgbWorkingSpace.All[first], RgbWorkingSpace.All[second]);
        var toA = new ColorSpaceConverter { WorkingSpace = a };
        var toB = new ColorSpaceConverter { WorkingSpace = b };
        var srgb = Samples(ColorSpaceConverter.Default, grey: false, count: 100, seed: first * 31 + second);
        var inA = new Rgb[srgb.Length];
        var inB = new Rgb[srgb.Length];
        var backA = new Rgb[srgb.Length];
        var back = new Rgb[srgb.Length];
        toA.Convert<Rgb, Rgb>(srgb, inA);
        toB.Convert<Rgb, Rgb>(inA, inB);
        toA.Convert<Rgb, Rgb>(inB, backA);
        Converter.Convert<Rgb, Rgb>(backA, back);
        for (var i = 0; i < srgb.Length; i++)
        {
            Assert.Same(b, inB[i].WorkingSpace);
            Assert.True(Near(srgb[i], back[i], 2e-3f), $"{a} -> {b}: {srgb[i]} came back as {back[i]} via {inB[i]}");
        }

        // White stays white (up to the adaptation between the spaces' whites, which maps white to white).
        var white = toB.Convert<Rgb, Rgb>(new Rgb(1, 1, 1, a));
        Assert.Equal(1, white.R, 3e-4);
        Assert.Equal(1, white.G, 3e-4);
        Assert.Equal(1, white.B, 3e-4);
    }

    [Fact]
    public void MixedWhitesInOneSpanAreEachHonoured()
    {
        var source = new CieLab[700];
        for (var i = 0; i < source.Length; i++)
        {
            var white = (i / 3 % 3) switch { 0 => Illuminants.D50, 1 => Illuminants.D65, _ => Illuminants.A };
            source[i] = new CieLab(20 + i % 70, i % 50 - 25, 30 - i % 60, white);
        }

        var bulk = new Rgb[source.Length];
        Converter.Convert<CieLab, Rgb>(source, bulk);
        for (var i = 0; i < source.Length; i++)
        {
            var single = Converter.Convert<CieLab, Rgb>(source[i]);
            Assert.True(Near(single, bulk[i], 1e-5f), $"{i}: {single} vs {bulk[i]}");
        }

        // A default (zero-white) Lab value is D65.
        Assert.Equal(Converter.ToRgb(new CieLab(50, 10, 10)), Converter.ToRgb(new CieLab(50, 10, 10, default)));
    }

    // ---------------------------------------------------------------- 8-bit

    [Fact]
    public void EightBitRoundTripsThroughLabExactly()
    {
        foreach (var space in new[] { RgbWorkingSpace.Srgb, RgbWorkingSpace.AdobeRgb, RgbWorkingSpace.EciRgbV2 })
        {
            var converter = new ColorSpaceConverter { WorkingSpace = space };
            var source = new Rgb8[256 * 256];
            var random = new Random(3);
            for (var i = 0; i < source.Length; i++)
            {
                source[i] = i < 256 ? new Rgb8((byte)i, (byte)i, (byte)i) : new Rgb8((byte)random.Next(256), (byte)random.Next(256), (byte)random.Next(256));
            }

            var lab = new CieLab[source.Length];
            var back = new Rgb8[source.Length];
            converter.Convert<CieLab>(source, lab);
            converter.Convert(lab.AsSpan(), back.AsSpan());
            Assert.Equal(source, back);

            // The 8-bit path agrees with the float path.
            for (var i = 0; i < 2000; i++)
            {
                var single = converter.Convert<CieLab>(source[i]);
                Assert.Equal(single.L, lab[i].L, 1e-3);
                Assert.Equal(single.A, lab[i].A, 1e-3);
                var viaFloat = converter.ToCieLab(new Rgb(source[i].R / 255f, source[i].G / 255f, source[i].B / 255f, space));
                Assert.Equal(viaFloat.L, lab[i].L, 1e-3);
                Assert.Equal(viaFloat.B, lab[i].B, 1e-3);
            }
        }

        var rgba = new Rgba8[] { new(255, 0, 0, 17) };
        var labs = new CieLab[1];
        Converter.Convert<CieLab>(rgba, labs);
        Assert.Equal(53.2408, labs[0].L, 0.02);
        var opaque = new Rgba8[1];
        Converter.Convert(labs.AsSpan(), opaque.AsSpan());
        Assert.Equal(new Rgba8(255, 0, 0, 255), opaque[0]);
        Assert.Equal(new Rgb8(255, 0, 0), Converter.ToRgb8(labs[0]));
    }

    [Fact]
    public void EightBitHslAvoidsXyz()
    {
        // Device spaces in the same working space convert directly: HSL to 8-bit is plain rounding.
        var hsl = new[] { new Hsl(0, 1, 0.5f), new Hsl(120, 1, 0.25f), new Hsl(240, 0, 0.5f) };
        var bytes = new Rgb8[3];
        Converter.Convert(hsl.AsSpan(), bytes.AsSpan());
        Assert.Equal([new Rgb8(255, 0, 0), new Rgb8(0, 128, 0), new Rgb8(128, 128, 128)], bytes);
    }

    // ---------------------------------------------------------------- CICP

    [Theory]
    [InlineData(1, 13, "sRGB")]
    [InlineData(1, 1, "Rec. 709")]
    [InlineData(1, 6, "Rec. 709")]
    [InlineData(9, 14, "Rec. 2020")]
    [InlineData(9, 15, "Rec. 2020")]
    [InlineData(9, 16, "Rec. 2100 PQ")]
    [InlineData(9, 18, "Rec. 2100 HLG")]
    [InlineData(12, 13, "Display P3")]
    [InlineData(6, 6, "SMPTE-C")]
    public void CicpNamesThePredefinedSpaces(byte primaries, byte transfer, string name)
    {
        var space = CicpMapping.GetWorkingSpace(new Cicp(primaries, transfer, 0, true));
        Assert.NotNull(space);
        Assert.Equal(name, space.Name);
        var back = CicpMapping.ToCicp(space)!.Value;
        Assert.Equal(primaries == 6 ? 6 : primaries, back.ColorPrimaries);
        Assert.Equal(CicpMapping.GetTransfer(transfer), CicpMapping.GetTransfer(back.TransferCharacteristics));
    }

    [Fact]
    public void CicpTableCoversTheDefinedCodePoints()
    {
        byte[] primaries = [1, 4, 5, 6, 7, 9, 10, 11, 12, 22];
        byte[] transfers = [1, 4, 5, 6, 7, 8, 13, 14, 15, 16, 18];
        for (var p = 0; p < 256; p++)
        {
            Assert.Equal(primaries.Contains((byte)p), CicpMapping.GetPrimaries((byte)p).HasValue);
        }

        for (var t = 0; t < 256; t++)
        {
            Assert.Equal(transfers.Contains((byte)t), CicpMapping.GetTransfer((byte)t) is not null);
        }

        foreach (var p in primaries)
        {
            foreach (var t in transfers)
            {
                var space = CicpMapping.GetWorkingSpace(new Cicp(p, t, 0, true));
                Assert.NotNull(space);
                var back = CicpMapping.ToCicp(space)!.Value;
                Assert.Equal(p == 7 ? 6 : p, back.ColorPrimaries);
                Assert.Same(CicpMapping.GetTransfer(t), CicpMapping.GetTransfer(back.TransferCharacteristics));
            }
        }

        Assert.Null(CicpMapping.GetWorkingSpace(new Cicp(2, 13, 0, true)));
        Assert.Null(CicpMapping.GetWorkingSpace(new Cicp(1, 2, 0, true)));
        Assert.Null(CicpMapping.GetWorkingSpace(new Cicp(1, 17, 0, true)));

        // ST 428-1 is CIE XYZ itself: the matrix is the identity.
        Assert.True(CicpMapping.GetWorkingSpace(new Cicp(10, 8, 0, true))!.RgbToXyz.IsIdentity(1e-6));

        // Specification values of a few spaces.
        Assert.Equal(new Chromaticity(0.314, 0.351), CicpMapping.GetPrimaries(11)!.Value.White);
        Assert.Equal(0.077, CicpMapping.GetPrimaries(22)!.Value.Primaries.Blue.Y);
        Assert.Equal((byte)5, CicpMapping.GetPrimariesCode(RgbWorkingSpace.PalSecamRgb));
        Assert.Equal((byte)4, CicpMapping.GetPrimariesCode(RgbWorkingSpace.NtscRgb));
        Assert.Null(CicpMapping.GetPrimariesCode(RgbWorkingSpace.AdobeRgb));
        Assert.Null(CicpMapping.ToCicp(RgbWorkingSpace.ProPhotoRgb));
        Assert.Null(CicpMapping.GetTransferCode(Companding.LStar));
    }

    [Fact]
    public void CicpMatrixCoefficients()
    {
        Assert.Same(YCbCrMatrix.Bt709, CicpMapping.GetYCbCrMatrix(1));
        Assert.Same(YCbCrMatrix.Fcc, CicpMapping.GetYCbCrMatrix(4));
        Assert.Same(YCbCrMatrix.Bt601, CicpMapping.GetYCbCrMatrix(5));
        Assert.Same(YCbCrMatrix.Bt601, CicpMapping.GetYCbCrMatrix(6));
        Assert.Same(YCbCrMatrix.Smpte240M, CicpMapping.GetYCbCrMatrix(7));
        Assert.Same(YCbCrMatrix.Bt2020, CicpMapping.GetYCbCrMatrix(9));
        Assert.Null(CicpMapping.GetYCbCrMatrix(0));
        Assert.Null(CicpMapping.GetYCbCrMatrix(10));
        Assert.Equal((byte)9, CicpMapping.GetMatrixCode(YCbCrMatrix.Bt2020));
        Assert.Equal((byte)5, CicpMapping.GetMatrixCode(new YCbCrMatrix(0.299, 0.114)));
        Assert.Null(CicpMapping.GetMatrixCode(new YCbCrMatrix(0.25, 0.25)));
        Assert.Equal(new Cicp(9, 16, 9, false), CicpMapping.ToCicp(RgbWorkingSpace.Rec2100Pq, YCbCrMatrix.Bt2020, fullRange: false));
    }

    // ---------------------------------------------------------------- the processing step

    [Fact]
    public void ConvertWorkingSpaceStepMatchesTheConverter()
    {
        const int width = 300;
        var pixels = new RgbaF[width];
        var random = new Random(11);
        for (var i = 0; i < width; i++)
        {
            pixels[i] = new RgbaF(random.NextSingle(), random.NextSingle(), random.NextSingle(), random.NextSingle());
        }

        using var image = Image.FromPixels(MemoryMarshal.AsBytes(pixels.AsSpan()), width, 1, ExchangeFormat.RgbaF32);
        image.Apply(p => p.ConvertWorkingSpace(RgbWorkingSpace.Srgb, RgbWorkingSpace.ProPhotoRgb));
        var result = new RgbaF[width];
        image.CopyPixels(MemoryMarshal.AsBytes(result.AsSpan()), ExchangeFormat.RgbaF32);
        var pro = new ColorSpaceConverter { WorkingSpace = RgbWorkingSpace.ProPhotoRgb };
        for (var i = 0; i < width; i++)
        {
            var expected = pro.ToRgb(new Rgb(pixels[i].R, pixels[i].G, pixels[i].B));
            Assert.Equal(expected.R, result[i].R, 1e-5);
            Assert.Equal(expected.G, result[i].G, 1e-5);
            Assert.Equal(expected.B, result[i].B, 1e-5);
            Assert.Equal(pixels[i].A, result[i].A);
        }

        // And back, including colours outside the sRGB gamut on the way.
        image.Apply(p => p.ConvertWorkingSpace(RgbWorkingSpace.ProPhotoRgb, RgbWorkingSpace.Srgb));
        image.CopyPixels(MemoryMarshal.AsBytes(result.AsSpan()), ExchangeFormat.RgbaF32);
        for (var i = 0; i < width; i++)
        {
            Assert.Equal(pixels[i].R, result[i].R, 1e-4);
            Assert.Equal(pixels[i].G, result[i].G, 1e-4);
            Assert.Equal(pixels[i].B, result[i].B, 1e-4);
        }

        // Same space: nothing is recorded.
        image.Apply(p => Assert.Empty(p.ConvertWorkingSpace(RgbWorkingSpace.Srgb, RgbWorkingSpace.Srgb).Steps));
    }

    [Fact]
    public void ConvertWorkingSpaceStepOnBytes()
    {
        var bytes = new byte[256 * 4];
        for (var i = 0; i < 256; i++)
        {
            (bytes[i * 4], bytes[i * 4 + 1], bytes[i * 4 + 2], bytes[i * 4 + 3]) = ((byte)i, (byte)(255 - i), (byte)(i / 2), 200);
        }

        using var image = Image.FromPixels(bytes, 256, 1, ExchangeFormat.Rgba8);
        image.Apply(p => p.ConvertWorkingSpace(RgbWorkingSpace.Srgb, RgbWorkingSpace.AdobeRgb));
        var result = new byte[bytes.Length];
        image.CopyPixels(result, ExchangeFormat.Rgba8);
        var adobe = new ColorSpaceConverter { WorkingSpace = RgbWorkingSpace.AdobeRgb };
        var source = MemoryMarshal.Cast<byte, Rgba8>(bytes.AsSpan()).ToArray();
        var expected = new Rgba8[256];
        var via = new Rgb[256];
        Converter.Convert<Rgb>(source, via);
        adobe.Convert(via.AsSpan(), expected.AsSpan());
        for (var i = 0; i < 256; i++)
        {
            Assert.InRange(result[i * 4] - expected[i].R, -1, 1);
            Assert.InRange(result[i * 4 + 1] - expected[i].G, -1, 1);
            Assert.InRange(result[i * 4 + 2] - expected[i].B, -1, 1);
            Assert.Equal(200, result[i * 4 + 3]);
        }
    }

    // ---------------------------------------------------------------- timing (no asserts)

    [Fact]
    public void TimingSrgb8ToLabAndBack()
    {
        const int pixels = 4000 * 3000;
        var source = new Rgb8[pixels];
        var random = new Random(5);
        random.NextBytes(MemoryMarshal.AsBytes(source.AsSpan()));
        var lab = new CieLab[pixels];
        var back = new Rgb8[pixels];
        var floats = new Rgb[pixels];

        double Median(Action action)
        {
            action();
            var times = new double[5];
            for (var i = 0; i < times.Length; i++)
            {
                var start = Stopwatch.GetTimestamp();
                action();
                times[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            }

            Array.Sort(times);
            return times[times.Length / 2];
        }

        var toLab = Median(() => Converter.Convert<CieLab>(source, lab));
        var fromLab = Median(() => Converter.Convert(lab.AsSpan(), back.AsSpan()));
        var toRgb = Median(() => Converter.Convert<CieLab, Rgb>(lab, floats));
        var xyz = new CieXyz[pixels];
        var toXyz = Median(() => Converter.Convert<CieLab, CieXyz>(lab, xyz));
        var xyzTo8 = Median(() => Converter.Convert(xyz.AsSpan(), back.AsSpan()));
        var singles = Median(() =>
        {
            for (var i = 0; i < 1_000_000; i++)
            {
                lab[i] = Converter.Convert<CieLab>(source[i]);
            }
        });
        output.WriteLine($"single sRGB8 -> Lab: {singles:F1} ns/call");
        output.WriteLine($"12 MP sRGB8 -> Lab: {toLab:F1} ms, {toLab * 1e6 / pixels:F2} ns/pixel");
        output.WriteLine($"12 MP Lab -> sRGB8: {fromLab:F1} ms, {fromLab * 1e6 / pixels:F2} ns/pixel");
        output.WriteLine($"12 MP Lab -> Rgb (float): {toRgb:F1} ms, {toRgb * 1e6 / pixels:F2} ns/pixel");
        output.WriteLine($"12 MP Lab -> XYZ: {toXyz:F1} ms, {toXyz * 1e6 / pixels:F2} ns/pixel");
        output.WriteLine($"12 MP XYZ -> sRGB8: {xyzTo8:F1} ms, {xyzTo8 * 1e6 / pixels:F2} ns/pixel");
    }
}
