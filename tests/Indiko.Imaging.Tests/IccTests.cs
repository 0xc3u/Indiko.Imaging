using System.Buffers.Binary;
using System.Diagnostics;
using Indiko.Imaging.Formats.Jpeg;
using Indiko.Imaging.Formats.Png;
using Indiko.Imaging.Formats.Tiff;
using Indiko.Imaging.Icc;
using Indiko.Imaging.ColorSpaces;

namespace Indiko.Imaging.Tests;

/// <summary>
/// ICC profiles: the object model reads and writes every tag type byte for byte, the conversion
/// engine matches the analytic definitions, damage is rejected or tolerated as asked, and decoding
/// applies <see cref="LoadOptions.ColorProfiles"/>. Every profile here is generated in code.
/// </summary>
public sealed class IccTests
{
    // ---------------- profiles built in code ----------------

    private static readonly IccXyz D65 = new(0.3127 / 0.3290, 1, (1 - 0.3127 - 0.3290) / 0.3290);

    /// <summary>An Adobe-RGB-like version 2 display profile: matrix/TRC, gamma 563/256, shared TRC.</summary>
    internal static IccProfile AdobeLike()
    {
        var p = new IccProfile(IccColorSpaces.DisplayClass, IccColorSpaces.Rgb, IccColorSpaces.Xyz, new IccVersion(2, 1, 0));
        var m = IccMath.RgbToD50(0.64, 0.33, 0.21, 0.71, 0.15, 0.06, D65);
        p.SetTag(IccTags.ProfileDescription, new IccTextDescriptionTag("Wide RGB (test)", "Wide RGB (test)", 0x656E5553));
        p.SetTag(IccTags.Copyright, new IccTextTag("No copyright"));
        p.SetTag(IccTags.MediaWhitePoint, new IccXyzTag(IccXyz.D50));
        p.SetTag(IccTags.RedColorant, new IccXyzTag(new IccXyz(m.M11, m.M21, m.M31)));
        p.SetTag(IccTags.GreenColorant, new IccXyzTag(new IccXyz(m.M12, m.M22, m.M32)));
        p.SetTag(IccTags.BlueColorant, new IccXyzTag(new IccXyz(m.M13, m.M23, m.M33)));
        var trc = IccCurveTag.FromGamma(563 / 256.0);
        p.SetTag(IccTags.RedTrc, trc);
        p.SetTag(IccTags.GreenTrc, trc);
        p.SetTag(IccTags.BlueTrc, trc);
        return p;
    }

    private static Matrix3x3 Matrix(double[] m) => new(m[0], m[1], m[2], m[3], m[4], m[5], m[6], m[7], m[8]);

    private static double[] Inverse(double[] m) => Matrix(m).Invert().ToRowMajor();

    private static double[] AdobeMatrix()
    {
        var m = IccMath.RgbToD50(0.64, 0.33, 0.21, 0.71, 0.15, 0.06, D65).ToRowMajor();
        return [.. m.Select(v => IccFixed.FromS15Fixed16(IccFixed.ToS15Fixed16(v)))];
    }

    private static double[] SrgbMatrix()
    {
        var m = IccMath.RgbToD50(0.64, 0.33, 0.30, 0.60, 0.15, 0.06, D65).ToRowMajor();
        return [.. m.Select(v => IccFixed.FromS15Fixed16(IccFixed.ToS15Fixed16(v)))];
    }

    private static double SrgbEncode(double linear) =>
        linear <= 0.0031308 ? 12.92 * linear : 1.055 * Math.Pow(linear, 1 / 2.4) - 0.055;

    /// <summary>A version 4 grey profile with a parametric gamma 1.8.</summary>
    private static IccProfile Gray18()
    {
        var p = new IccProfile(IccColorSpaces.DisplayClass, IccColorSpaces.Gray, IccColorSpaces.Xyz);
        p.SetTag(IccTags.ProfileDescription, new IccMultiLocalizedUnicodeTag("Gray 1.8"));
        p.SetTag(IccTags.Copyright, new IccMultiLocalizedUnicodeTag("CC0"));
        p.SetTag(IccTags.MediaWhitePoint, new IccXyzTag(IccXyz.D50));
        p.SetTag(IccTags.GrayTrc, new IccParametricCurveTag(0, 1.8));
        return p;
    }

    /// <summary>The device model of the CMYK test profiles: light = 0.8 (1 − ink)(1 − K), as sRGB values.</summary>
    private static void CmykModel(ReadOnlySpan<float> cmyk, Span<float> srgb)
    {
        var k = 1 - cmyk[3];
        for (var i = 0; i < 3; i++)
        {
            srgb[i] = 0.8f * (1 - cmyk[i]) * k;
        }
    }

    private static void SrgbToXyz(ReadOnlySpan<float> srgb, Span<float> xyz)
    {
        var m = SrgbMatrix();
        var lin = new double[3];
        for (var i = 0; i < 3; i++)
        {
            lin[i] = ColorSpaces.SrgbTransfer.ToLinear(Math.Clamp(srgb[i], 0, 1));
        }

        for (var r = 0; r < 3; r++)
        {
            xyz[r] = (float)(m[r * 3] * lin[0] + m[r * 3 + 1] * lin[1] + m[r * 3 + 2] * lin[2]);
        }
    }

    private static void XyzToSrgb(ReadOnlySpan<float> xyz, Span<float> srgb)
    {
        var inv = Inverse(SrgbMatrix());
        var (x, y, z) = (xyz[0], xyz[1], xyz[2]); // the spans may be the same memory
        for (var r = 0; r < 3; r++)
        {
            var lin = inv[r * 3] * x + inv[r * 3 + 1] * y + inv[r * 3 + 2] * z;
            srgb[r] = (float)SrgbEncode(Math.Clamp(lin, 0, 1));
        }
    }

    /// <summary>A version 2 output profile, CMYK to Lab through lut16 tags (A2B0 and B2A0 only).</summary>
    internal static IccProfile CmykLut16()
    {
        var p = new IccProfile(IccColorSpaces.OutputClass, IccColorSpaces.Cmyk, IccColorSpaces.Lab, new IccVersion(2, 4, 0));
        p.SetTag(IccTags.ProfileDescription, new IccTextDescriptionTag("CMYK lut16 (test)"));
        p.SetTag(IccTags.Copyright, new IccTextTag("No copyright"));
        p.SetTag(IccTags.MediaWhitePoint, new IccXyzTag(IccXyz.D50));
        float[] Ramp(int n) => [.. Enumerable.Range(0, n).Select(i => i / (float)(n - 1))];
        double[] identity = [1, 0, 0, 0, 1, 0, 0, 0, 1];

        var toLab = IccClut.Sample(4, 9, 3, (cmyk, lab) =>
        {
            Span<float> rgb = stackalloc float[3];
            CmykModel(cmyk, rgb);
            SrgbToXyz(rgb, lab);
            IccMath.XyzToLab(lab, lab);
            IccMath.EncodeLab(lab, legacy: true);
        });
        p.SetTag(IccTags.AToB0, new IccLutTag(16, identity, [Ramp(256), Ramp(256), Ramp(256), Ramp(256)], toLab, [Ramp(256), Ramp(256), Ramp(256)]));

        var fromLab = IccClut.Sample(3, 33, 4, (lab, cmyk) =>
        {
            Span<float> v = stackalloc float[3];
            lab.CopyTo(v);
            IccMath.DecodeLab(v, legacy: true);
            IccMath.LabToXyz(v, v);
            XyzToSrgb(v, v);
            var light = Math.Max(v[0], Math.Max(v[1], v[2])) / 0.8f;
            var k = 1 - Math.Clamp(light, 0, 1);
            for (var i = 0; i < 3; i++)
            {
                cmyk[i] = k >= 1 ? 0 : Math.Clamp(1 - v[i] / 0.8f / (1 - k), 0, 1);
            }

            cmyk[3] = k;
        });
        p.SetTag(IccTags.BToA0, new IccLutTag(16, identity, [Ramp(2), Ramp(2), Ramp(2)], fromLab, [Ramp(2), Ramp(2), Ramp(2), Ramp(2)]));
        return p;
    }

    /// <summary>The same device as version 4 with lutAToB/lutBToA tags and PCS XYZ.</summary>
    internal static IccProfile CmykAToB()
    {
        var p = new IccProfile(IccColorSpaces.OutputClass, IccColorSpaces.Cmyk, IccColorSpaces.Xyz);
        p.SetTag(IccTags.ProfileDescription, new IccMultiLocalizedUnicodeTag("CMYK mAB (test)"));
        p.SetTag(IccTags.Copyright, new IccMultiLocalizedUnicodeTag("CC0"));
        p.SetTag(IccTags.MediaWhitePoint, new IccXyzTag(IccXyz.D50));
        var id = new IccParametricCurveTag(0, 1.0);
        var toXyz = IccClut.Sample(4, 9, 3, (cmyk, xyz) =>
        {
            Span<float> rgb = stackalloc float[3];
            CmykModel(cmyk, rgb);
            SrgbToXyz(rgb, xyz);
            for (var i = 0; i < 3; i++)
            {
                xyz[i] /= IccMath.XyzScale;
            }
        });
        p.SetTag(IccTags.AToB0, new IccLutABTag(true, 4, 3, [id, id, id], aCurves: [id, id, id, id], clut: toXyz));

        // PCS to device: the matrix takes XYZ to linear light, M curves encode it, the CLUT finds ink.
        var inv = Inverse(SrgbMatrix());
        double[] matrix = [.. inv.Select(v => v * IccMath.XyzScale), 0, 0, 0];
        var encode = IccCurveTag.Sample(SrgbEncode, 256);
        var fromRgb = IccClut.Sample(3, 17, 4, (rgb, cmyk) =>
        {
            var light = Math.Max(rgb[0], Math.Max(rgb[1], rgb[2])) / 0.8f;
            var k = 1 - Math.Clamp(light, 0, 1);
            for (var i = 0; i < 3; i++)
            {
                cmyk[i] = k >= 1 ? 0 : Math.Clamp(1 - rgb[i] / 0.8f / (1 - k), 0, 1);
            }

            cmyk[3] = k;
        });
        p.SetTag(IccTags.BToA0, new IccLutABTag(false, 3, 4, [id, id, id], matrix, [encode, encode, encode], fromRgb, [id, id, id, id]));
        return p;
    }

    /// <summary>A version 4 sRGB profile whose D2B0/B2D0 are multi-process elements (segmented curves, matrix, CLUT).</summary>
    internal static IccProfile MpetSrgb()
    {
        var p = new IccProfile(IccColorSpaces.DisplayClass, IccColorSpaces.Rgb, IccColorSpaces.Xyz);
        p.SetTag(IccTags.ProfileDescription, new IccMultiLocalizedUnicodeTag("mpet sRGB (test)"));
        p.SetTag(IccTags.Copyright, new IccMultiLocalizedUnicodeTag("CC0"));
        p.SetTag(IccTags.MediaWhitePoint, new IccXyzTag(IccXyz.D50));

        // sRGB decoding as two formula segments, broken at 0.04045.
        var decode = new IccSegmentedCurve(
            [0.04045f],
            new IccFormulaSegment(0, 1, 1 / 12.92f, 0, 0),
            new IccFormulaSegment(0, 2.4f, 1 / 1.055f, 0.055f / 1.055f, 0));

        // Encoding with a sampled middle segment between 0.0031308 and 0.5.
        var samples = Enumerable.Range(1, 1024).Select(j => (float)SrgbEncode(0.0031308 + j * (0.5 - 0.0031308) / 1024)).ToArray();
        var encode = new IccSegmentedCurve(
            [0.0031308f, 0.5f],
            new IccFormulaSegment(0, 1, 12.92f, 0, 0),
            new IccSampledSegment(samples),
            new IccFormulaSegment(0, 1 / 2.4f, MathF.Pow(1.055f, 2.4f), 0, -0.055f));

        var m = SrgbMatrix();
        var inv = Inverse(m);
        var identityClut = new IccClutElement(IccClut.Sample(3, 2, 3, (i, o) => i.CopyTo(o), precision: 4));
        p.SetTag(IccTags.DToB0, new IccMultiProcessElementsTag(3, 3,
            new IccCurveSetElement(decode, decode, decode),
            identityClut,
            new IccMatrixElement(3, 3, [.. m.Select(v => (float)v)], [0, 0, 0])));
        p.SetTag(IccTags.BToD0, new IccMultiProcessElementsTag(3, 3,
            new IccMatrixElement(3, 3, [.. inv.Select(v => (float)v)], [0, 0, 0]),
            new IccCurveSetElement(encode, encode, encode)));
        return p;
    }

    /// <summary>A version 4 profile carrying every other tag type, for round trips.</summary>
    private static IccProfile Everything()
    {
        var p = AdobeLike();
        p.Version = IccVersion.V4;
        p.Flags = 1;
        p.Attributes = 0x0000_0001_0000_0002;
        p.RenderingIntent = IccRenderingIntent.Saturation;
        p.Creator = IccSignature.FromString("test");
        p.SetTag(IccTags.ProfileDescription, new IccMultiLocalizedUnicodeTag(new IccLocalizedString("en", "US", "Everything"), new IccLocalizedString("de", "DE", "Alles ä")));
        p.SetTag(IccTags.ChromaticAdaptation, new IccS15Fixed16ArrayTag(IccMath.BradfordAdaptation(D65, IccXyz.D50).ToRowMajor()));
        p.SetTag(IccTags.Measurement, new IccMeasurementTag(1, new IccXyz(0, 0, 0), 2, 0.01, 2));
        p.SetTag(IccTags.ViewingConditions, new IccViewingConditionsTag(new IccXyz(19.6, 20.3, 16.8), new IccXyz(3.9, 4.1, 3.4), 1));
        p.SetTag(IccTags.Technology, new IccSignatureTag(IccSignature.FromString("CRT ")));
        p.SetTag(IccTags.Chromaticity, new IccChromaticityTag(1, (0.64, 0.33), (0.30, 0.60), (0.15, 0.06)));
        p.SetTag(IccTags.CalibrationDateTime, new IccDateTimeTag(new IccDateTime(2025, 12, 31, 23, 59, 58)));
        p.SetTag(IccTags.ColorantOrder, new IccColorantOrderTag(2, 0, 1));
        p.SetTag(IccTags.ColorantTable, new IccColorantTableTag(new IccColorant("Red", 1, 2, 3), new IccColorant("Green", 4, 5, 6), new IccColorant("Blue", 7, 8, 9)));
        p.SetTag(IccTags.NamedColor2, new IccNamedColor2Tag(0, "Pre ", " Suf", 3, new IccNamedColor("One", [100, 200, 300], [1, 2, 3]), new IccNamedColor("Two", [400, 500, 600], [4, 5, 6])));
        p.SetTag(IccSignature.FromString("ui08"), new IccUIntArrayTag(8, 1, 2, 255));
        p.SetTag(IccSignature.FromString("ui16"), new IccUIntArrayTag(16, 1, 65535));
        p.SetTag(IccSignature.FromString("ui32"), new IccUIntArrayTag(32, 7, uint.MaxValue));
        p.SetTag(IccSignature.FromString("ui64"), new IccUIntArrayTag(64, ulong.MaxValue, 3));
        p.SetTag(IccSignature.FromString("uf32"), new IccU16Fixed16ArrayTag(0.5, 1.25, 65535.5));
        p.SetTag(IccSignature.FromString("dat "), new IccDataTag(1, [1, 2, 3, 4, 5]));
        p.SetTag(IccTags.Cicp, new IccCicpTag(new Cicp(1, 13, 0, true)));
        p.SetTag(IccSignature.FromString("priv"), new IccUnknownTag([.. "zzzz"u8, 0, 0, 0, 0, 9, 8, 7]));
        p.SetTag(IccSignature.FromString("lut8"), new IccLutTag(8, [1, 0, 0, 0, 1, 0, 0, 0, 1],
            [[.. Enumerable.Range(0, 256).Select(i => i / 255f)], [.. Enumerable.Range(0, 256).Select(i => i / 255f)], [.. Enumerable.Range(0, 256).Select(i => i / 255f)]],
            IccClut.Sample(3, 5, 3, (i, o) => { o[0] = i[2]; o[1] = i[1]; o[2] = i[0]; }, precision: 1),
            [[.. Enumerable.Range(0, 256).Select(i => 1 - i / 255f)], [.. Enumerable.Range(0, 256).Select(i => i / 255f)], [.. Enumerable.Range(0, 256).Select(i => i / 255f)]]));
        p.SetTag(IccSignature.FromString("para"), new IccParametricCurveTag(4, 2.2, 0.9, 0.1, 0.07, 0.05, 0.01, 0.02));
        return p;
    }

    // ---------------- number encodings ----------------

    [Theory]
    [InlineData(1.0, 0x00010000)]
    [InlineData(-1.0, unchecked((int)0xFFFF0000))]
    [InlineData(0.0, 0)]
    [InlineData(-32768.0, int.MinValue)]
    [InlineData(32767.0 + 65535.0 / 65536, int.MaxValue)]
    [InlineData(1e9, int.MaxValue)]
    [InlineData(-1e9, int.MinValue)]
    [InlineData(1.0 / 65536, 1)]
    [InlineData(0.9642, 0x0000F6D6)] // the D50 X every profile header stores
    public void S15Fixed16EncodesEdgeValues(double value, int expected)
    {
        Assert.Equal(expected, IccFixed.ToS15Fixed16(value));
        if (value is >= -32768 and < 32768)
        {
            Assert.Equal(value, IccFixed.FromS15Fixed16(expected), 1.0 / 65536);
        }
    }

    [Fact]
    public void D50IsTheEncodedPcsIlluminant()
    {
        Assert.Equal(0x0000F6D6, IccFixed.ToS15Fixed16(IccXyz.D50.X));
        Assert.Equal(0x00010000, IccFixed.ToS15Fixed16(IccXyz.D50.Y));
        Assert.Equal(0x0000D32D, IccFixed.ToS15Fixed16(IccXyz.D50.Z));
    }

    [Fact]
    public void LabEncodingsFollowVersions2And4()
    {
        // Version 4: 0..FFFF is L* 0..100, a* -128..127.
        Span<float> v = [1f, 0x8080 / 65535f, 0];
        IccMath.DecodeLab(v, legacy: false);
        Assert.Equal(100f, v[0], 4);
        Assert.Equal(0f, v[1], 4);
        Assert.Equal(-128f, v[2], 4);

        // Legacy: FF00 is L* 100 and a* 127, 8000 is a* 0, FFFF is 127 + 255/256.
        v = [0xFF00 / 65535f, 0x8000 / 65535f, 1f];
        IccMath.DecodeLab(v, legacy: true);
        Assert.Equal(100f, v[0], 4);
        Assert.Equal(0f, v[1], 4);
        Assert.Equal(127 + 255f / 256, v[2], 3);

        // Back again, and the two encodings differ by FF00/FFFF.
        v = [50, 10, -20];
        IccMath.EncodeLab(v, legacy: true);
        Span<float> w = [50, 10, -20];
        IccMath.EncodeLab(w, legacy: false);
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(w[i] * 65280f / 65535f, v[i], 6);
        }
    }

    [Fact]
    public void LabAndXyzRoundTripAroundD50()
    {
        Span<float> white = [(float)IccXyz.D50.X, 1, (float)IccXyz.D50.Z];
        Span<float> lab = stackalloc float[3];
        IccMath.XyzToLab(white, lab);
        Assert.Equal(100f, lab[0], 4);
        Assert.Equal(0f, lab[1], 4);
        Assert.Equal(0f, lab[2], 4);

        var random = new Random(5);
        for (var i = 0; i < 200; i++)
        {
            Span<float> xyz = [(float)random.NextDouble(), (float)random.NextDouble(), (float)random.NextDouble()];
            var back = new float[3];
            IccMath.XyzToLab(xyz, lab);
            IccMath.LabToXyz(lab, back);
            for (var c = 0; c < 3; c++)
            {
                Assert.Equal(xyz[c], back[c], 2e-6f);
            }
        }
    }

    // ---------------- curves ----------------

    [Fact]
    public void ParametricCurvesFollowTheirDefinitions()
    {
        var x = 0.3;
        Assert.Equal(Math.Pow(x, 2.2), new IccParametricCurveTag(0, 2.2).Evaluate(x), 1e-5);
        Assert.Equal(Math.Pow(0.9 * x + 0.1, 2.2), new IccParametricCurveTag(1, 2.2, 0.9, 0.1).Evaluate(x), 1e-5);
        Assert.Equal(0.0, new IccParametricCurveTag(1, 2.2, 1, -0.5).Evaluate(x), 1e-5); // below -b/a
        Assert.Equal(Math.Pow(0.9 * x + 0.1, 2.2) + 0.05, new IccParametricCurveTag(2, 2.2, 0.9, 0.1, 0.05).Evaluate(x), 1e-5);
        Assert.Equal(0.05, new IccParametricCurveTag(2, 2.2, 1, -0.5, 0.05).Evaluate(x), 1e-5);
        Assert.Equal(0.07 * 0.03, new IccParametricCurveTag(3, 2.2, 0.9, 0.1, 0.07, 0.04).Evaluate(0.03), 1e-5);
        Assert.Equal(Math.Pow(0.9 * x + 0.1, 2.2), new IccParametricCurveTag(3, 2.2, 0.9, 0.1, 0.07, 0.04).Evaluate(x), 1e-5);
        Assert.Equal(0.07 * 0.03 + 0.02, new IccParametricCurveTag(4, 2.2, 0.9, 0.1, 0.07, 0.04, 0.01, 0.02).Evaluate(0.03), 1e-5);
        Assert.Equal(Math.Pow(0.9 * x + 0.1, 2.2) + 0.01, new IccParametricCurveTag(4, 2.2, 0.9, 0.1, 0.07, 0.04, 0.01, 0.02).Evaluate(x), 1e-5);

        // sRGB as type 3, and every parametric inverse undoes its curve.
        for (var i = 0; i <= 100; i++)
        {
            var v = i / 100.0;
            Assert.Equal(ColorSpaces.SrgbTransfer.ToLinear(v), IccParametricCurveTag.Srgb.Evaluate(v), 1e-5);
        }

        IccParametricCurveTag[] curves =
        [
            new(0, 2.2), new(1, 2.2, 1.1, -0.1), new(2, 2.2, 1.1, -0.1, 0.05), IccParametricCurveTag.Srgb,
            new(4, 2.4, 0.9, 0.1, 0.07, 0.04, 0.0, 0.0),
        ];
        foreach (var curve in curves)
        {
            for (var i = 10; i <= 100; i++)
            {
                var v = i / 100.0;
                Assert.Equal(v, curve.EvaluateInverse(curve.Evaluate(v)), 6);
            }
        }
    }

    [Fact]
    public void TableCurvesInterpolateAndInvert()
    {
        var gamma = IccCurveTag.FromGamma(2.2);
        Assert.Equal(563 / 256.0, gamma.Gamma);
        Assert.Equal(Math.Pow(0.5, 563 / 256.0), gamma.Evaluate(0.5), 12);
        Assert.True(IccCurveTag.Identity.IsIdentity);

        var table = new IccCurveTag([0, 0, 0, 32768, 65535, 65535]);
        Assert.Equal(32768 / 65535.0, table.Evaluate(0.6), 9);
        Assert.Equal(0.5 * 32768 / 65535.0, table.Evaluate(0.5), 9);

        // Flat at the start: the highest input; flat at the end: the lowest (ICC.1 Annex F).
        Assert.Equal(0.4, table.EvaluateInverse(0), 9);
        Assert.Equal(0.8, table.EvaluateInverse(1), 9);
        Assert.Equal(0.6, table.EvaluateInverse(32768 / 65535.0), 9);
    }

    // ---------------- round trips ----------------

    public static TheoryData<string> Profiles => ["adobe", "gray", "cmyk16", "cmykAB", "mpet", "srgb", "srgb2", "everything"];

    private static IccProfile Make(string name) => name switch
    {
        "adobe" => AdobeLike(),
        "gray" => Gray18(),
        "cmyk16" => CmykLut16(),
        "cmykAB" => CmykAToB(),
        "mpet" => MpetSrgb(),
        "srgb" => IccProfile.CreateSrgb(),
        "srgb2" => IccProfile.CreateSrgbV2(),
        _ => Everything(),
    };

    [Theory]
    [MemberData(nameof(Profiles))]
    public void GeneratedProfilesRoundTripByteForByte(string name)
    {
        var bytes = Make(name).ToBytes();
        Assert.Equal((uint)bytes.Length, BinaryPrimitives.ReadUInt32BigEndian(bytes));
        Assert.Equal(0, bytes.Length % 4);

        var parsed = IccProfile.Parse(bytes, DecodeIntegrity.Strict, validateId: true);
        Assert.False(parsed.IsModified);
        Assert.Equal(bytes, parsed.ToBytes());
        Assert.DoesNotContain(parsed.Tags, t => t.Data is IccUnknownTag && t.Signature != IccSignature.FromString("priv"));

        // A change re-serialises; every tag keeps its bytes, and the result reads back the same.
        parsed.Creator = IccSignature.FromString("rtrp");
        Assert.True(parsed.IsModified);
        var again = parsed.ToBytes();
        Assert.NotEqual(bytes, again);
        var reparsed = IccProfile.Parse(again, DecodeIntegrity.Strict, validateId: true);
        Assert.Equal(parsed.Tags.Count, reparsed.Tags.Count);
        for (var i = 0; i < parsed.Tags.Count; i++)
        {
            Assert.Equal(parsed.Tags[i].Signature, reparsed.Tags[i].Signature);
            Assert.Equal(parsed.Tags[i].Data.ToBytes(), reparsed.Tags[i].Data.ToBytes());
        }

        // Serialising the parsed objects afresh gives the same encoding as the originals.
        foreach (var (signature, data) in IccProfile.Parse(bytes).Tags)
        {
            var fresh = data.ToBytes();
            var original = Make(name).GetTag(signature)!.ToBytes();
            Assert.Equal(original, fresh);
        }
    }

    [Fact]
    public void TagValuesSurviveTheRoundTrip()
    {
        var p = IccProfile.Parse(Everything().ToBytes());
        Assert.Equal(IccVersion.V4, p.Version);
        Assert.Equal(IccRenderingIntent.Saturation, p.RenderingIntent);
        Assert.Equal(1u, p.Flags);
        Assert.Equal("Everything", p.Description);
        Assert.Equal("Alles ä", p.GetTag<IccMultiLocalizedUnicodeTag>(IccTags.ProfileDescription)!.Strings[1].Text);
        Assert.Equal(new IccDateTime(2025, 12, 31, 23, 59, 58), p.GetTag<IccDateTimeTag>(IccTags.CalibrationDateTime)!.Value);
        Assert.Equal(0.01, p.GetTag<IccMeasurementTag>(IccTags.Measurement)!.Flare, 4);
        Assert.Equal(19.6, p.GetTag<IccViewingConditionsTag>(IccTags.ViewingConditions)!.Illuminant.X, 4);
        Assert.Equal("CRT ", p.GetTag<IccSignatureTag>(IccTags.Technology)!.Value.ToString());
        Assert.Equal(0.30, p.GetTag<IccChromaticityTag>(IccTags.Chromaticity)!.Colorants[1].X, 4);
        Assert.Equal(new byte[] { 2, 0, 1 }, p.GetTag<IccColorantOrderTag>(IccTags.ColorantOrder)!.Order);
        Assert.Equal("Green", p.GetTag<IccColorantTableTag>(IccTags.ColorantTable)!.Colorants[1].Name);
        var named = p.GetTag<IccNamedColor2Tag>(IccTags.NamedColor2)!;
        Assert.Equal(("Pre ", " Suf", "Two"), (named.Prefix, named.Suffix, named.Colors[1].Name));
        Assert.Equal(new ushort[] { 4, 5, 6 }, named.Colors[1].Device);
        Assert.Equal(new[] { ulong.MaxValue, 3UL }, p.GetTag<IccUIntArrayTag>(IccSignature.FromString("ui64"))!.Values);
        Assert.Equal(65535.5, p.GetTag<IccU16Fixed16ArrayTag>(IccSignature.FromString("uf32"))!.Values[2]);
        Assert.Equal(new byte[] { 1, 2, 3, 4, 5 }, p.GetTag<IccDataTag>(IccSignature.FromString("dat "))!.Data.ToArray());
        Assert.Equal(new Cicp(1, 13, 0, true), p.GetTag<IccCicpTag>(IccTags.Cicp)!.Value);
        Assert.Equal("zzzz", p.GetTag(IccSignature.FromString("priv"))!.TypeSignature.ToString());
        Assert.Equal(1f, p.GetTag<IccLutTag>(IccSignature.FromString("lut8"))!.OutputTables[0][0]);
        Assert.Equal(7, p.GetTag<IccParametricCurveTag>(IccSignature.FromString("para"))!.Parameters.Count);
        var desc = IccProfile.Parse(AdobeLike().ToBytes()).GetTag<IccTextDescriptionTag>(IccTags.ProfileDescription)!;
        Assert.Equal(("Wide RGB (test)", "Wide RGB (test)"), (desc.Ascii, desc.Unicode));
    }

    [Fact]
    public void SharedTagDataIsStoredOnce()
    {
        var bytes = AdobeLike().ToBytes();
        var p = IccProfile.Parse(bytes);
        var offsets = new Dictionary<string, uint>();
        for (var i = 0; i < p.Tags.Count; i++)
        {
            offsets[p.Tags[i].Signature.ToString()] = BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(132 + i * 12 + 4));
        }

        Assert.Equal(offsets["rTRC"], offsets["gTRC"]);
        Assert.Equal(offsets["rTRC"], offsets["bTRC"]);
        Assert.Same(p.GetTag(IccTags.RedTrc), p.GetTag(IccTags.BlueTrc));
    }

    [Fact]
    public void AnUnmodifiedProfileKeepsAnUnusualLayout()
    {
        // Rebuild the compact profile by hand: tags in reverse order, gaps of junk between them,
        // and a 'desc' with trailing bytes. Unmodified, all of it survives.
        var source = IccProfile.CreateSrgb();
        var parts = source.Tags.Select(t => (t.Signature, Bytes: t.Data.ToBytes())).Reverse().ToArray();
        var table = 132 + parts.Length * 12;
        var data = new List<byte>();
        var entries = new List<(uint, uint, uint)>();
        foreach (var (sig, tag) in parts)
        {
            data.AddRange([0xAA, 0xBB, 0xCC, 0xDD]);
            entries.Add((sig.Value, (uint)(table + data.Count), (uint)tag.Length));
            data.AddRange(tag);
        }

        var bytes = new byte[table + data.Count + 3];
        source.ToBytes().AsSpan(0, 128).CopyTo(bytes);
        BinaryPrimitives.WriteUInt32BigEndian(bytes, (uint)bytes.Length);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(128), (uint)parts.Length);
        for (var i = 0; i < entries.Count; i++)
        {
            BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(132 + i * 12), entries[i].Item1);
            BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(136 + i * 12), entries[i].Item2);
            BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(140 + i * 12), entries[i].Item3);
        }

        data.CopyTo(bytes, table);
        bytes[^1] = 0x77;
        var parsed = IccProfile.Parse(bytes, DecodeIntegrity.Strict);
        Assert.Equal(bytes, parsed.ToBytes());
        Assert.False(parsed.HasValidId()); // the header's ID belonged to the original layout
        Assert.True(parsed.IsSrgbEquivalent());

        // Modified, it is laid out afresh and gets a valid ID again.
        parsed.SetTag(IccTags.Copyright, new IccMultiLocalizedUnicodeTag("Changed"));
        var rewritten = IccProfile.Parse(parsed.ToBytes(), DecodeIntegrity.Strict, validateId: true);
        Assert.Equal("Changed", rewritten.GetTag(IccTags.Copyright)!.ToString());
        Assert.Equal(source.GetTag(IccTags.RedColorant)!.ToBytes(), rewritten.GetTag(IccTags.RedColorant)!.ToBytes());
    }

    [Fact]
    public void TheProfileIdIsTheMd5OfTheProfileWithoutFlagsIntentAndId()
    {
        var bytes = IccProfile.CreateSrgb().ToBytes();
        Assert.NotEqual(new byte[16], bytes[84..100]);
        Assert.True(IccProfile.Parse(bytes).HasValidId());

        // Flags and rendering intent are excluded from the fingerprint.
        var flagged = (byte[])bytes.Clone();
        flagged[47] = 1;
        flagged[67] = 2;
        Assert.True(IccProfile.Parse(flagged, validateId: true).HasValidId());

        // Content is not.
        var damaged = (byte[])bytes.Clone();
        damaged[^5] ^= 1;
        Assert.Throws<InvalidImageContentException>(() => IccProfile.Parse(damaged, validateId: true));
        Assert.False(IccProfile.Parse(damaged).HasValidId());

        // Version 2 profiles carry no ID.
        Assert.Equal(new byte[16], IccProfile.CreateSrgbV2().ToBytes()[84..100]);
    }

    [Fact]
    public void TheCompactSrgbProfileIsSmallAndValid()
    {
        var bytes = IccProfile.CreateSrgb().ToBytes();
        Assert.True(bytes.Length < 500, $"{bytes.Length} bytes");
        var p = IccProfile.Parse(bytes, DecodeIntegrity.Strict, validateId: true);
        Assert.Equal(IccVersion.V4, p.Version);
        Assert.Equal("mntr", p.Class.ToString());
        Assert.Equal("acsp", System.Text.Encoding.ASCII.GetString(bytes, 36, 4));
        Assert.True(p.IsSrgbEquivalent(1e-4));
        Assert.True(IccProfile.CreateSrgbV2().IsSrgbEquivalent());
        Assert.False(AdobeLike().IsSrgbEquivalent());
        Assert.False(Gray18().IsSrgbEquivalent());

        // The colorants are sRGB adapted to D50: they add up to the PCS white.
        var r = p.GetTag<IccXyzTag>(IccTags.RedColorant)!.Values[0];
        var g = p.GetTag<IccXyzTag>(IccTags.GreenColorant)!.Values[0];
        var b = p.GetTag<IccXyzTag>(IccTags.BlueColorant)!.Values[0];
        Assert.Equal(0.4361, r.X, 3);
        Assert.Equal(0.2225, r.Y, 3);
        Assert.Equal(IccXyz.D50.X, r.X + g.X + b.X, 3);
        Assert.Equal(1.0, r.Y + g.Y + b.Y, 3);
        Assert.Equal(IccXyz.D50.Z, r.Z + g.Z + b.Z, 3);
    }

    // ---------------- damage ----------------

    [Fact]
    public void DamagedProfilesAreRejectedOrToleratedAsAsked()
    {
        var good = AdobeLike().ToBytes();

        // Truncated: the size field promises more than there is.
        var truncated = good[..(good.Length - 30)];
        Assert.Throws<InvalidImageContentException>(() => IccProfile.Parse(truncated, DecodeIntegrity.Strict));
        var tolerated = IccProfile.Parse(truncated, DecodeIntegrity.TolerateAncillary);
        Assert.True(tolerated.Tags.Count < IccProfile.Parse(good).Tags.Count);
        Assert.Equal(truncated, tolerated.ToBytes());

        // A tag count far beyond the data.
        var huge = (byte[])good.Clone();
        BinaryPrimitives.WriteUInt32BigEndian(huge.AsSpan(128), 0x10000000);
        Assert.Throws<InvalidImageContentException>(() => IccProfile.Parse(huge, DecodeIntegrity.Strict));
        Assert.True(IccProfile.Parse(huge, DecodeIntegrity.TolerateAncillary).Tags.Count > 0);

        // Two tags partly overlapping.
        var overlap = (byte[])good.Clone();
        var second = BinaryPrimitives.ReadUInt32BigEndian(overlap.AsSpan(132 + 12 + 4));
        BinaryPrimitives.WriteUInt32BigEndian(overlap.AsSpan(132 + 4), second - 4);
        Assert.Throws<InvalidImageContentException>(() => IccProfile.Parse(overlap, DecodeIntegrity.Strict));
        Assert.NotNull(IccProfile.Parse(overlap, DecodeIntegrity.TolerateAncillary));

        // An offset outside the profile.
        var outside = (byte[])good.Clone();
        BinaryPrimitives.WriteUInt32BigEndian(outside.AsSpan(132 + 4), 0x7FFFFFF0);
        Assert.Throws<InvalidImageContentException>(() => IccProfile.Parse(outside, DecodeIntegrity.Strict));
        Assert.Equal(IccProfile.Parse(good).Tags.Count - 1, IccProfile.Parse(outside, DecodeIntegrity.TolerateAncillary).Tags.Count);

        // A curve claiming four billion entries: no allocation, rejected or kept raw.
        var p = AdobeLike();
        p.SetTag(IccTags.RedTrc, new IccCurveTag([1, 2, 3]));
        var curve = p.ToBytes();
        var at = (int)BinaryPrimitives.ReadUInt32BigEndian(curve.AsSpan(132 + 12 * IndexOf(p, IccTags.RedTrc) + 4));
        BinaryPrimitives.WriteUInt32BigEndian(curve.AsSpan(at + 8), uint.MaxValue);
        Assert.Throws<InvalidImageContentException>(() => IccProfile.Parse(curve, DecodeIntegrity.Strict));
        var raw = IccProfile.Parse(curve, DecodeIntegrity.TolerateAncillary);
        Assert.IsType<IccUnknownTag>(raw.GetTag(IccTags.RedTrc));
        Assert.Equal(curve, raw.ToBytes());
        Assert.Throws<InvalidImageContentException>(() => new IccTransform(raw, IccProfile.CreateSrgb()));

        // Not a profile at all.
        Assert.Throws<InvalidImageContentException>(() => IccProfile.Parse(new byte[100]));
        var noMagic = (byte[])good.Clone();
        noMagic[36] = (byte)'x';
        Assert.Throws<InvalidImageContentException>(() => IccProfile.Parse(noMagic, DecodeIntegrity.Strict));
        Assert.NotNull(IccProfile.Parse(noMagic, DecodeIntegrity.TolerateAncillary));
    }

    private static int IndexOf(IccProfile p, IccSignature signature)
    {
        for (var i = 0; i < p.Tags.Count; i++)
        {
            if (p.Tags[i].Signature == signature)
            {
                return i;
            }
        }

        return -1;
    }

    [Fact]
    public void HugeLookupTablesAreRejectedBeforeAllocating()
    {
        // lut16 with 15 inputs of 255 grid points: rejected by size, not by running out of memory.
        var tag = new byte[200];
        "mft2"u8.CopyTo(tag);
        (tag[8], tag[9], tag[10]) = (15, 3, 255);
        BinaryPrimitives.WriteUInt16BigEndian(tag.AsSpan(48), 2);
        BinaryPrimitives.WriteUInt16BigEndian(tag.AsSpan(50), 2);
        Assert.Throws<InvalidImageContentException>(() => IccTagReader.Read(tag, strict: true));

        // mpet with a billion elements.
        var mpet = new byte[32];
        "mpet"u8.CopyTo(mpet);
        BinaryPrimitives.WriteUInt32BigEndian(mpet.AsSpan(12), 1_000_000_000);
        Assert.Throws<InvalidImageContentException>(() => IccTagReader.Read(mpet, strict: true));
    }

    [Fact]
    public void RandomDamageNeverEscapesAsAnotherException()
    {
        var random = new Random(1234);
        byte[][] sources = [Make("adobe").ToBytes(), Make("gray").ToBytes(), Make("cmyk16").ToBytes(), Make("cmykAB").ToBytes(), Make("mpet").ToBytes(), Make("everything").ToBytes()];
        for (var round = 0; round < 600; round++)
        {
            var bytes = (byte[])sources[round % sources.Length].Clone();
            var changes = 1 + random.Next(8);
            for (var i = 0; i < changes; i++)
            {
                var at = random.Next(128, bytes.Length);
                bytes[at] = (byte)random.Next(256);
            }

            if (round % 7 == 0)
            {
                bytes = bytes[..random.Next(132, bytes.Length)];
            }

            foreach (var integrity in new[] { DecodeIntegrity.Strict, DecodeIntegrity.TolerateAncillary })
            {
                try
                {
                    var p = IccProfile.Parse(bytes, integrity);
                    _ = p.ToBytes();
                    if (p.ColorSpace == IccColorSpaces.Rgb || p.ColorSpace == IccColorSpaces.Cmyk || p.ColorSpace == IccColorSpaces.Gray)
                    {
                        var t = new IccTransform(p, IccProfile.CreateSrgb(), options: new IccTransformOptions { Exact = true });
                        var input = new float[t.InputChannels * 4];
                        random.NextBytes(new byte[1]);
                        t.TransformExact(input, new float[t.OutputChannels * 4], 4);
                    }
                }
                catch (InvalidImageContentException)
                {
                    // Rejected: fine.
                }
            }
        }
    }

    // ---------------- conversion accuracy ----------------

    [Fact]
    public void SrgbToItselfIsTheIdentity()
    {
        var srgb = IccProfile.CreateSrgb();
        var fast = new IccTransform(srgb, srgb);
        var exact = new IccTransform(srgb, srgb, options: new IccTransformOptions { Exact = true });
        var all = new byte[256 * 256 * 3];
        for (var i = 0; i < 256 * 256; i++)
        {
            all[i * 3] = (byte)i;
            all[i * 3 + 1] = (byte)(i >> 8);
            all[i * 3 + 2] = (byte)(i * 7 + (i >> 8));
        }

        var output = new byte[all.Length];
        fast.Transform(all, 3, output, 3, 256 * 256);
        Assert.True(MaxDifference(all, output) <= 1, $"fast {MaxDifference(all, output)}");
        exact.Transform(all, 3, output, 3, 256 * 256);
        Assert.True(MaxDifference(all, output) <= 1, $"exact {MaxDifference(all, output)}");

        // 16-bit: the table of an identity is the identity.
        var wide = all.Select(b => (ushort)(b * 257 + 3)).ToArray();
        var wideOut = new ushort[wide.Length];
        fast.Transform(wide, 3, wideOut, 3, 256 * 256);
        Assert.True(wide.Zip(wideOut).Max(p => Math.Abs(p.First - p.Second)) <= 8);
    }

    private static int MaxDifference(byte[] a, byte[] b) => a.Zip(b).Max(p => Math.Abs(p.First - p.Second));

    [Fact]
    public void MatrixTrcMatchesTheAnalyticFormula()
    {
        var t = new IccTransform(AdobeLike(), IccProfile.CreateSrgb(), IccRenderingIntent.RelativeColorimetric, new IccTransformOptions { Exact = true });
        var fast = new IccTransform(AdobeLike(), IccProfile.CreateSrgb(), IccRenderingIntent.RelativeColorimetric);
        Assert.Equal("matrix/TRC → matrix/TRC", t.Source);
        var adobe = AdobeMatrix();
        var inv = Inverse(SrgbMatrix());
        var random = new Random(3);
        var gamma = 563 / 256.0;
        var worstFast = 0.0;
        for (var i = 0; i < 500; i++)
        {
            float[] rgb = [(float)random.NextDouble(), (float)random.NextDouble(), (float)random.NextDouble()];
            var lin = rgb.Select(v => Math.Pow(v, gamma)).ToArray();
            var (x, y, z) = Matrix(adobe).Transform(lin[0], lin[1], lin[2]);
            var (r, g, b) = Matrix(inv).Transform(x, y, z);
            double[] expected = [SrgbEncode(Math.Clamp(r, 0, 1)), SrgbEncode(Math.Clamp(g, 0, 1)), SrgbEncode(Math.Clamp(b, 0, 1))];
            var actual = new float[3];
            t.TransformExact(rgb, actual, 1);
            var viaTable = new float[3];
            fast.Transform(rgb, viaTable, 1);
            for (var c = 0; c < 3; c++)
            {
                Assert.Equal(expected[c], actual[c], 1e-4);
                worstFast = Math.Max(worstFast, Math.Abs(expected[c] - viaTable[c]));
            }
        }

        Assert.True(worstFast < 1.0 / 255, $"table error {worstFast * 255:F3}/255");
    }

    [Fact]
    public void ClutInterpolationIsExactAtGridPointsAndCloseBetween()
    {
        static void F(ReadOnlySpan<float> i, Span<float> o)
        {
            o[0] = i[0] * i[0];
            o[1] = 0.5f * (i[1] + i[2] * i[2]);
            o[2] = i[0] * i[1] * i[2];
        }

        var clut = IccClut.Sample(3, 9, 3, F, precision: 4);
        var tetra = new ClutInterpolator(clut.RawGrid, 3, clut.RawValues, IccInterpolation.Tetrahedral);
        var tri = new ClutInterpolator(clut.RawGrid, 3, clut.RawValues, IccInterpolation.Trilinear);
        Span<float> a = stackalloc float[3];
        Span<float> b = stackalloc float[3];
        Span<float> e = stackalloc float[3];
        for (var n = 0; n < 9 * 9 * 9; n++)
        {
            float[] input = [n / 81 / 8f, n / 9 % 9 / 8f, n % 9 / 8f];
            tetra.Interpolate(input, a);
            tri.Interpolate(input, b);
            F(input, e);
            for (var c = 0; c < 3; c++)
            {
                Assert.Equal(e[c], a[c], 1e-6f);
                Assert.Equal(e[c], b[c], 1e-6f);
            }
        }

        var random = new Random(9);
        double tetraError = 0, triError = 0;
        for (var n = 0; n < 2000; n++)
        {
            float[] input = [(float)random.NextDouble(), (float)random.NextDouble(), (float)random.NextDouble()];
            tetra.Interpolate(input, a);
            tri.Interpolate(input, b);
            F(input, e);
            for (var c = 0; c < 3; c++)
            {
                tetraError = Math.Max(tetraError, Math.Abs(a[c] - e[c]));
                triError = Math.Max(triError, Math.Abs(b[c] - e[c]));
            }
        }

        Assert.True(tetraError < 0.02 && triError < 0.02, $"tetrahedral {tetraError}, trilinear {triError}");

        // A function linear in each input is reproduced exactly by both.
        var linear = IccClut.Sample(3, 5, 1, (i, o) => o[0] = 0.2f * i[0] + 0.3f * i[1] + 0.5f * i[2], precision: 4);
        var lt = new ClutInterpolator(linear.RawGrid, 1, linear.RawValues, IccInterpolation.Tetrahedral);
        var ll = new ClutInterpolator(linear.RawGrid, 1, linear.RawValues, IccInterpolation.Trilinear);
        for (var n = 0; n < 200; n++)
        {
            float[] input = [(float)random.NextDouble(), (float)random.NextDouble(), (float)random.NextDouble()];
            var expected = 0.2f * input[0] + 0.3f * input[1] + 0.5f * input[2];
            lt.Interpolate(input, a);
            ll.Interpolate(input, b);
            Assert.Equal(expected, a[0], 2e-5f);
            Assert.Equal(expected, b[0], 2e-5f);
        }
    }

    [Theory]
    [InlineData("cmyk16")]
    [InlineData("cmykAB")]
    public void CmykProfilesFollowTheirDeviceModel(string name)
    {
        var profile = Make(name);
        var exact = new IccTransform(profile, IccProfile.CreateSrgb(), IccRenderingIntent.RelativeColorimetric, new IccTransformOptions { Exact = true });
        var fast = new IccTransform(profile, IccProfile.CreateSrgb(), IccRenderingIntent.Saturation);
        var trilinear = new IccTransform(profile, IccProfile.CreateSrgb(), IccRenderingIntent.Perceptual, new IccTransformOptions { Exact = true, Interpolation = IccInterpolation.Trilinear });
        var random = new Random(11);
        Span<float> expected = stackalloc float[3];
        double worst = 0;
        for (var n = 0; n < 300; n++)
        {
            float[] cmyk = [(float)random.NextDouble(), (float)random.NextDouble(), (float)random.NextDouble(), (float)random.NextDouble() * 0.6f];
            CmykModel(cmyk, expected);
            var a = new float[3];
            var b = new float[3];
            var c3 = new float[3];
            exact.TransformExact(cmyk, a, 1);
            fast.Transform(cmyk, b, 1);
            trilinear.TransformExact(cmyk, c3, 1);
            for (var c = 0; c < 3; c++)
            {
                worst = Math.Max(worst, Math.Max(Math.Abs(a[c] - expected[c]), Math.Max(Math.Abs(b[c] - expected[c]), Math.Abs(c3[c] - expected[c]))));
            }
        }

        // A 9-point grid over a product of inks: a few 8-bit steps at most.
        // Lab tables (lut16) bend more between grid points than XYZ tables.
        Assert.True(worst < (name == "cmyk16" ? 6.0 : 4.0) / 255, $"{worst * 255:F2}/255");

        // And back: sRGB to CMYK and to sRGB again lands near where it started.
        var toCmyk = new IccTransform(IccProfile.CreateSrgb(), profile, IccRenderingIntent.RelativeColorimetric);
        var rgb = new float[] { 0.5f, 0.3f, 0.2f, 0.1f, 0.6f, 0.7f, 0.75f, 0.75f, 0.75f };
        var ink = new float[12];
        toCmyk.Transform(rgb, ink, 3);
        var back = new float[9];
        exact.TransformExact(ink, back, 3);
        for (var i = 0; i < 9; i++)
        {
            Assert.Equal(rgb[i], back[i], name == "cmyk16" ? 0.04f : 1.5f / 64); // two lookups, one of them in Lab
        }
    }

    [Fact]
    public void MultiProcessElementsMatchTheMatrixProfile()
    {
        var mpet = MpetSrgb();
        var t = new IccTransform(mpet, IccProfile.CreateSrgb(), options: new IccTransformOptions { Exact = true });
        Assert.Equal("mpet → matrix/TRC", t.Source);
        var back = new IccTransform(IccProfile.CreateSrgb(), mpet, options: new IccTransformOptions { Exact = true });
        Assert.Equal("matrix/TRC → mpet", back.Source);
        var random = new Random(4);
        for (var n = 0; n < 300; n++)
        {
            float[] rgb = [(float)random.NextDouble(), (float)random.NextDouble(), (float)random.NextDouble()];
            var o = new float[3];
            t.TransformExact(rgb, o, 1);
            var o2 = new float[3];
            back.TransformExact(rgb, o2, 1);
            for (var c = 0; c < 3; c++)
            {
                Assert.Equal(rgb[c], o[c], 3e-4f);
                Assert.Equal(rgb[c], o2[c], 2e-3f); // the sampled segment interpolates linearly
            }
        }

        // An element of an unknown type makes the tag unusable; the matrix fallback is absent, so the profile fails.
        var unknown = new byte[16];
        "abcd"u8.CopyTo(unknown);
        (unknown[9], unknown[11]) = (3, 3);
        var broken = MpetSrgb();
        broken.SetTag(IccTags.DToB0, new IccMultiProcessElementsTag(3, 3, new IccUnknownElement(unknown)));
        Assert.False(broken.GetTag<IccMultiProcessElementsTag>(IccTags.DToB0)!.IsSupported);
        Assert.Throws<InvalidImageContentException>(() => new IccTransform(broken, IccProfile.CreateSrgb()));
        Assert.Equal(broken.GetTag(IccTags.DToB0)!.ToBytes(), IccProfile.Parse(broken.ToBytes()).GetTag(IccTags.DToB0)!.ToBytes());
    }

    [Fact]
    public void AbsoluteColorimetricKeepsTheMediaWhite()
    {
        // An output profile on paper that is darker and yellower than D50.
        var paper = new IccXyz(0.85, 0.88, 0.62);
        var p = AdobeLike();
        p.Class = IccColorSpaces.OutputClass;
        p.SetTag(IccTags.MediaWhitePoint, new IccXyzTag(paper));
        var relative = new IccTransform(p, IccProfile.CreateSrgb(), IccRenderingIntent.RelativeColorimetric, new IccTransformOptions { Exact = true });
        var absolute = new IccTransform(p, IccProfile.CreateSrgb(), IccRenderingIntent.AbsoluteColorimetric, new IccTransformOptions { Exact = true });
        float[] white = [1, 1, 1];
        var r = new float[3];
        var a = new float[3];
        relative.TransformExact(white, r, 1);
        absolute.TransformExact(white, a, 1);
        Assert.All(r, v => Assert.Equal(1f, v, 1e-3f));

        // Absolute: paper white is (wtpt / D50) times the PCS white, so its XYZ is the wtpt itself.
        var inv = Inverse(SrgbMatrix());
        var (lr, lg, lb) = Matrix(inv).Transform(paper.X, paper.Y, paper.Z);
        Assert.Equal(SrgbEncode(lr), a[0], 3e-3);
        Assert.Equal(SrgbEncode(lg), a[1], 3e-3);
        Assert.Equal(SrgbEncode(Math.Clamp(lb, 0, 1)), a[2], 3e-3);
        Assert.True(a[2] < a[0] - 0.05, "the paper looks yellow");

        // Both directions: absolute from the paper and back to the paper is the identity again.
        var roundTrip = new IccTransform(p, p, IccRenderingIntent.AbsoluteColorimetric, new IccTransformOptions { Exact = true });
        float[] grey = [0.4f, 0.5f, 0.6f];
        var g = new float[3];
        roundTrip.TransformExact(grey, g, 1);
        Assert.Equal(grey, g, (x, y) => Math.Abs(x - y) < 1e-3);
    }

    [Fact]
    public void BlackPointCompensationLiftsBlackToTheDestinationBlack()
    {
        // A destination whose darkest colour is 5 % grey.
        var p = AdobeLike();
        p.SetTag(IccTags.RedTrc, new IccParametricCurveTag(2, 2.2, 1, 0, 0.05));
        p.SetTag(IccTags.GreenTrc, p.GetTag(IccTags.RedTrc)!);
        p.SetTag(IccTags.BlueTrc, p.GetTag(IccTags.RedTrc)!);
        var plain = new IccTransform(IccProfile.CreateSrgb(), p, IccRenderingIntent.RelativeColorimetric, new IccTransformOptions { Exact = true });
        var bpc = new IccTransform(IccProfile.CreateSrgb(), p, IccRenderingIntent.RelativeColorimetric, new IccTransformOptions { Exact = true, BlackPointCompensation = true });
        float[] black = [0, 0, 0, 0.02f, 0.02f, 0.02f];
        var a = new float[6];
        var b = new float[6];
        plain.TransformExact(black, a, 2);
        bpc.TransformExact(black, b, 2);
        Assert.Equal(0f, a[0]); // clipped: the destination cannot go that dark
        Assert.Equal(0f, a[3]);
        Assert.Equal(0f, b[0], 1e-3f); // black maps to the destination's black
        Assert.True(b[3] > 0.01f, "near-black stays distinguishable from black");
    }

    [Fact]
    public void GrayProfilesConvertThroughTheirCurve()
    {
        var t = new IccTransform(Gray18(), IccProfile.CreateSrgb(), options: new IccTransformOptions { Exact = true });
        Assert.Equal((1, 3), (t.InputChannels, t.OutputChannels));
        for (var i = 0; i <= 10; i++)
        {
            var v = i / 10f;
            var o = new float[3];
            t.TransformExact([v], o, 1);
            var expected = SrgbEncode(Math.Pow(v, 1.8));
            Assert.All(o, x => Assert.Equal(expected, x, 2e-3));
        }

        var back = new IccTransform(IccProfile.CreateSrgb(), Gray18());
        var grey = new float[1];
        back.Transform([0.5f, 0.5f, 0.5f], grey, 1);
        Assert.Equal(Math.Pow(ColorSpaces.SrgbTransfer.ToLinear(0.5), 1 / 1.8), grey[0], 2e-3);
    }

    [Fact]
    public void DeviceLinksRunTheirOwnTable()
    {
        var link = new IccProfile(IccColorSpaces.DeviceLinkClass, IccColorSpaces.Rgb, IccColorSpaces.Rgb);
        float[] Ramp(int n) => [.. Enumerable.Range(0, n).Select(i => i / (float)(n - 1))];
        link.SetTag(IccTags.AToB0, new IccLutTag(16, [1, 0, 0, 0, 1, 0, 0, 0, 1], [Ramp(2), Ramp(2), Ramp(2)],
            IccClut.Sample(3, 2, 3, (i, o) => { o[0] = 1 - i[0]; o[1] = i[2]; o[2] = i[1]; }), [Ramp(2), Ramp(2), Ramp(2)]));
        var t = IccTransform.FromDeviceLink(IccProfile.Parse(link.ToBytes()));
        var o = new byte[3];
        t.Transform([10, 20, 30], 3, o, 3, 1);
        Assert.Equal(new byte[] { 245, 30, 20 }, o);
    }

    // ---------------- images ----------------

    private static Image Picture(int width = 64, int height = 48)
    {
        var rgb = new byte[width * height * 3];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var i = (y * width + x) * 3;
                rgb[i] = (byte)(x * 255 / (width - 1));
                rgb[i + 1] = (byte)(y * 255 / (height - 1));
                rgb[i + 2] = (byte)((x * 3 + y * 5) % 256);
            }
        }

        return Image.FromPixels(rgb, width, height, ExchangeFormat.Rgb8);
    }

    private static byte[] Pixels(Image image, ExchangeFormat layout = ExchangeFormat.Rgb8)
    {
        var bytes = new byte[image.Width * image.Height * (layout == ExchangeFormat.Rgb8 ? 3 : 4)];
        image.CopyPixels(bytes, layout);
        return bytes;
    }

    [Fact]
    public void PngDecodingConvertsCompactsOrPreservesTheProfile()
    {
        using var source = Picture();
        var adobe = AdobeLike().ToBytes();
        source.Metadata.Icc = adobe;
        using var png = new MemoryStream();
        source.Save(png, new PngEncoder());
        var file = png.ToArray();

        using var preserved = Image.Load(file);
        Assert.Equal(adobe, preserved.Metadata.Icc);
        Assert.Equal(Pixels(source), Pixels(preserved));

        using var converted = Image.Load(file, new LoadOptions { ColorProfiles = ColorProfileHandling.ConvertToSrgb });
        Assert.Null(converted.Metadata.Icc);
        var expected = Pixels(source);
        new IccTransform(AdobeLike(), IccProfile.CreateSrgb()).Transform(expected, 3, expected, 3, source.Width * source.Height);
        Assert.Equal(expected, Pixels(converted));
        Assert.NotEqual(Pixels(source), Pixels(converted));

        using var compacted = Image.Load(file, new LoadOptions { ColorProfiles = ColorProfileHandling.Compact });
        Assert.Equal(adobe, compacted.Metadata.Icc); // not sRGB: kept

        // An sRGB-equivalent profile is replaced by the compact one, or dropped when converting.
        source.Metadata.Icc = IccProfile.CreateSrgbV2().ToBytes();
        using var srgbPng = new MemoryStream();
        source.Save(srgbPng, new PngEncoder());
        using var compact = Image.Load(srgbPng.ToArray(), new LoadOptions { ColorProfiles = ColorProfileHandling.Compact });
        Assert.Equal(IccProfile.CreateSrgb().ToBytes(), compact.Metadata.Icc);
        using var dropped = Image.Load(srgbPng.ToArray(), new LoadOptions { ColorProfiles = ColorProfileHandling.ConvertToSrgb });
        Assert.Null(dropped.Metadata.Icc);
        Assert.Equal(Pixels(source), Pixels(dropped));
    }

    [Fact]
    public void JpegDecodingConvertsRgbAndGrayProfiles()
    {
        using var source = Picture();
        source.Metadata.Icc = AdobeLike().ToBytes();
        using var jpeg = new MemoryStream();
        source.Save(jpeg, new JpegEncoder { Quality = 95 });
        using var preserved = Image.Load(jpeg.ToArray());
        using var converted = Image.Load(jpeg.ToArray(), new LoadOptions { ColorProfiles = ColorProfileHandling.ConvertToSrgb });
        var expected = Pixels(preserved);
        new IccTransform(AdobeLike(), IccProfile.CreateSrgb()).Transform(expected, 3, expected, 3, source.Width * source.Height);
        Assert.Equal(expected, Pixels(converted));
        Assert.Null(converted.Metadata.Icc);

        using var gray = source.ConvertTo(PixelFormat.Gray8);
        gray.Metadata.Icc = Gray18().ToBytes();
        using var grayJpeg = new MemoryStream();
        gray.Save(grayJpeg, new JpegEncoder { Quality = 95, ColorType = JpegColorType.Luminance });
        using var grayPreserved = Image.Load(grayJpeg.ToArray());
        using var grayConverted = Image.Load(grayJpeg.ToArray(), new LoadOptions { ColorProfiles = ColorProfileHandling.ConvertToSrgb });
        Assert.Equal(PixelFormat.Gray8, grayConverted.Format);
        Assert.Null(grayConverted.Metadata.Icc);
        var g = Pixels(grayPreserved, ExchangeFormat.Rgba8);
        var c = Pixels(grayConverted, ExchangeFormat.Rgba8);
        for (var i = 0; i < g.Length; i += 4)
        {
            var expectedGrey = SrgbEncode(Math.Pow(g[i] / 255.0, 1.8)) * 255;
            Assert.True(Math.Abs(expectedGrey - c[i]) <= 1, $"{g[i]} → {c[i]}, expected {expectedGrey:F1}");
        }
    }

    [Fact]
    public void JpegCmykGoesThroughItsProfile()
    {
        using var source = Picture();
        source.Metadata.Icc = CmykLut16().ToBytes();
        foreach (var color in new[] { JpegColorType.Cmyk, JpegColorType.Ycck })
        {
            using var jpeg = new MemoryStream();
            source.Save(jpeg, new JpegEncoder { Quality = 98, ColorType = color });
            using var plain = Image.Load(jpeg.ToArray());
            using var managed = Image.Load(jpeg.ToArray(), new LoadOptions { ColorProfiles = ColorProfileHandling.ConvertToSrgb });
            Assert.NotNull(plain.Metadata.Icc);
            Assert.Null(managed.Metadata.Icc);

            // The profile's device is 0.8 times the simple complement the plain decode uses.
            var a = Pixels(plain);
            var b = Pixels(managed);
            var worst = a.Zip(b).Max(p => Math.Abs(p.First * 0.8 - p.Second));
            Assert.True(worst <= 5, $"{color}: {worst}");
        }
    }

    [Fact]
    public void TiffCmykGoesThroughItsProfile()
    {
        using var source = Picture();
        source.Metadata.Icc = CmykLut16().ToBytes();
        foreach (var compression in new[] { TiffCompression.None, TiffCompression.Lzw })
        {
            using var tiff = new MemoryStream();
            source.Save(tiff, new TiffEncoder { Photometric = TiffPhotometric.Separated, Compression = compression });
            using var plain = Image.Load(tiff.ToArray());
            using var managed = Image.Load(tiff.ToArray(), new LoadOptions { ColorProfiles = ColorProfileHandling.ConvertToSrgb });
            using var page = TiffFile.Open(tiff.ToArray(), new LoadOptions { ColorProfiles = ColorProfileHandling.ConvertToSrgb });
            using var single = page.LoadPage(0);
            Assert.NotNull(plain.Metadata.Icc);
            Assert.Null(managed.Metadata.Icc);
            Assert.Null(single.Metadata.Icc);

            // The profile's device is 0.8 times the simple complement the plain decode uses.
            var a = Pixels(plain);
            var b = Pixels(managed);
            var worst = a.Zip(b).Max(p => Math.Abs(p.First * 0.8 - p.Second));
            Assert.True(worst <= 5, $"{compression}: {worst}");
            Assert.Equal(b, Pixels(single));
        }
    }

    [Fact]
    public void ADamagedEmbeddedProfileFollowsTheIntegrityMode()
    {
        using var source = Picture();
        var bytes = AdobeLike().ToBytes();
        source.Metadata.Icc = bytes[..200];
        using var png = new MemoryStream();
        source.Save(png, new PngEncoder());
        var file = png.ToArray();
        Assert.Throws<InvalidImageContentException>(() => Image.Load(file, new LoadOptions { ColorProfiles = ColorProfileHandling.ConvertToSrgb, Integrity = DecodeIntegrity.Strict }));
        using var tolerant = Image.Load(file, new LoadOptions { ColorProfiles = ColorProfileHandling.ConvertToSrgb });
        Assert.Equal(bytes[..200], tolerant.Metadata.Icc);
        Assert.Equal(Pixels(source), Pixels(tolerant));
    }

    [Fact]
    public void ImagesConvertBetweenProfilesInEveryStorage()
    {
        using var source = Picture();
        var adobe = AdobeLike();
        var expected = Pixels(source);
        new IccTransform(IccProfile.CreateSrgb(), adobe).Transform(expected, 3, expected, 3, source.Width * source.Height);

        foreach (var format in new[] { PixelFormat.Rgb8, PixelFormat.Rgba8, PixelFormat.Rgba8Premultiplied, PixelFormat.Rgb16, PixelFormat.RgbaF32 })
        {
            using var image = source.ConvertTo(format);
            image.ConvertColorProfile(adobe);
            Assert.Equal(adobe.ToBytes(), image.Metadata.Icc);
            Assert.Equal(format, image.Format);
            var worst = MaxDifference(expected, Pixels(image));
            Assert.True(worst <= 1, $"{format}: {worst}");

            // And back to sRGB: exact to an 8-bit step where the storage keeps more than 8 bits. In
            // 8 bits the dark channel of a saturated colour moves by several steps (one step of a
            // bright channel in the wider space is worth more than the whole dark channel), so
            // there only the mean is held.
            image.ConvertColorProfile(IccProfile.CreateSrgb());
            var back = Pixels(image);
            var original = Pixels(source);
            if (format.Component == ComponentType.U8)
            {
                var mean = back.Zip(original).Average(p => Math.Abs(p.First - p.Second));
                Assert.True(mean < 0.5, $"{format} back: mean {mean:F2}");
            }
            else
            {
                Assert.True(MaxDifference(original, back) <= 1, $"{format} back: {MaxDifference(original, back)}");
            }
        }

        // As a processing step, on a copy.
        using var derived = source.Derive(p => p.ColorTransform(new IccTransform(IccProfile.CreateSrgb(), adobe)));
        Assert.Equal(expected, Pixels(derived));
        Assert.NotEqual(expected, Pixels(source));

        // Channels that do not fit are refused.
        using var gray = source.ConvertTo(PixelFormat.Gray8);
        Assert.Throws<ArgumentException>(() => new IccTransform(IccProfile.CreateSrgb(), adobe).Apply(gray));
    }

    [Fact]
    public void LookupPathTiming()
    {
        // 12 MP, 8-bit RGB; timing only. Matrix/TRC to matrix/TRC runs the matrix-shaper path; a
        // profile with float multi-process elements forces the 33³ table with tetrahedral SIMD.
        const int Width = 4000, Height = 3000;
        using var image = Image.Create(Width, Height, PixelFormat.Rgb8);
        var random = new Random(1);
        for (var y = 0; y < Height; y++)
        {
            random.NextBytes(image.Frames[0].GetRow(y));
        }

        foreach (var (label, from) in new[] { ("matrix-shaper", IccProfile.CreateSrgb()), ("3D table", MpetSrgb()) })
        {
            var transform = new IccTransform(from, AdobeLike());
            transform.Apply(image); // warm up and build the tables
            var best = double.MaxValue;
            for (var i = 0; i < 5; i++)
            {
                var clock = Stopwatch.StartNew();
                transform.Apply(image);
                best = Math.Min(best, clock.Elapsed.TotalMilliseconds);
            }

            var row = new byte[Width * 3];
            random.NextBytes(row);
            transform.Transform(row, 3, row, 3, Width);
            var serial = Stopwatch.StartNew();
            for (var y = 0; y < 300; y++)
            {
                transform.Transform(row, 3, row, 3, Width);
            }

            var serialNs = serial.Elapsed.TotalMilliseconds * 1e6 / (300.0 * Width);
            var message = $"ICC 8-bit RGB→RGB {label}: {best * 1e6 / (Width * (double)Height):F2} ns/pixel parallel ({best:F1} ms for 12 MP), {serialNs:F2} ns/pixel on one thread";
            TestContext.Current.SendDiagnosticMessage(message);
            Console.WriteLine(message);
        }
    }
}
