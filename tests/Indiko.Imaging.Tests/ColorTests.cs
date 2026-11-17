using System.Runtime.InteropServices;
using Indiko.Imaging.Processing;

namespace Indiko.Imaging.Tests;

/// <summary>Colour, effects, tone, thresholds and channels do what their definitions say.</summary>
public sealed class ColorTests
{
    // ---------------- helpers ----------------

    private static Image Gradient(PixelFormat format, int width = 256, int height = 3)
    {
        var bytes = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var o = (y * width + x) * 4;
                bytes[o] = (byte)x;
                bytes[o + 1] = (byte)(255 - x + y * 40);
                bytes[o + 2] = (byte)(x * 7 + y * 13);
                bytes[o + 3] = (byte)(x ^ 0x5A | 0x80);
            }
        }

        using var rgba = Image.FromPixels(bytes, width, height, ExchangeFormat.Rgba8);
        return rgba.ConvertTo(format);
    }

    private static Image Grey(int width, int height, Func<int, int, byte> value)
    {
        var bytes = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var o = (y * width + x) * 4;
                var v = value(x, y);
                (bytes[o], bytes[o + 1], bytes[o + 2], bytes[o + 3]) = (v, v, v, 255);
            }
        }

        return Image.FromPixels(bytes, width, height, ExchangeFormat.Rgba8);
    }

    private static Image FromFloats(float[] rgba, int width, int height) =>
        Image.FromPixels(MemoryMarshal.AsBytes(rgba.AsSpan()), width, height, ExchangeFormat.RgbaF32);

    private static byte[] Rgba(Image image)
    {
        var bytes = new byte[image.Width * image.Height * 4];
        image.CopyPixels(bytes, ExchangeFormat.Rgba8);
        return bytes;
    }

    private static float[] Floats(Image image)
    {
        var floats = new float[image.Width * image.Height * 4];
        image.CopyPixels(MemoryMarshal.AsBytes(floats.AsSpan()), ExchangeFormat.RgbaF32);
        return floats;
    }

    private static void AssertClose(byte[] expected, byte[] actual, int tolerance, string what = "")
    {
        Assert.Equal(expected.Length, actual.Length);
        for (var i = 0; i < expected.Length; i++)
        {
            Assert.True(Math.Abs(expected[i] - actual[i]) <= tolerance, $"{what} byte {i}: expected {expected[i]}, got {actual[i]}");
        }
    }

    private static readonly float[][] TestColors =
    [
        [0.2f, 0.4f, 0.6f],
        [0.9f, 0.1f, 0.3f],
        [0.5f, 0.5f, 0.5f],
        [0.05f, 0.8f, 0.25f],
        [1, 1, 0],
    ];

    private static float[] ApplyTo(float[] rgb, Action<ProcessingBuilder> op)
    {
        using var image = FromFloats([rgb[0], rgb[1], rgb[2], 1], 1, 1);
        image.Apply(op);
        return Floats(image);
    }

    private static double Clamp(double v) => Math.Clamp(v, 0, 1);

    // ---------------- W3C matrices ----------------

    [Theory]
    [InlineData(0f)]
    [InlineData(0.5f)]
    [InlineData(1.3f)]
    [InlineData(2f)]
    public void SaturateIsTheW3CMatrix(float s)
    {
        foreach (var c in TestColors)
        {
            var (r, g, b) = ((double)c[0], (double)c[1], (double)c[2]);
            double[] expected =
            [
                (0.213 + 0.787 * s) * r + (0.715 - 0.715 * s) * g + (0.072 - 0.072 * s) * b,
                (0.213 - 0.213 * s) * r + (0.715 + 0.285 * s) * g + (0.072 - 0.072 * s) * b,
                (0.213 - 0.213 * s) * r + (0.715 - 0.715 * s) * g + (0.072 + 0.928 * s) * b,
            ];
            var actual = ApplyTo(c, p => p.Saturate(s));
            for (var i = 0; i < 3; i++)
            {
                Assert.Equal(Clamp(expected[i]), Clamp(actual[i]), 1e-5);
            }

            Assert.Equal(1f, actual[3]);
        }
    }

    [Theory]
    [InlineData(30f)]
    [InlineData(-75f)]
    [InlineData(180f)]
    public void HueRotateIsTheW3CMatrix(float degrees)
    {
        // Filter Effects 1: [a] = [lum] + cos θ [cosine part] + sin θ [sine part].
        double[,] lum = { { 0.213, 0.715, 0.072 }, { 0.213, 0.715, 0.072 }, { 0.213, 0.715, 0.072 } };
        double[,] cosPart = { { 0.787, -0.715, -0.072 }, { -0.213, 0.285, -0.072 }, { -0.213, -0.715, 0.928 } };
        double[,] sinPart = { { -0.213, -0.715, 0.928 }, { 0.143, 0.140, -0.283 }, { -0.787, 0.715, 0.072 } };
        var theta = degrees * Math.PI / 180;
        foreach (var c in TestColors)
        {
            var actual = ApplyTo(c, p => p.HueRotate(degrees));
            for (var i = 0; i < 3; i++)
            {
                double e = 0;
                for (var j = 0; j < 3; j++)
                {
                    e += (lum[i, j] + Math.Cos(theta) * cosPart[i, j] + Math.Sin(theta) * sinPart[i, j]) * c[j];
                }

                Assert.Equal(Clamp(e), Clamp(actual[i]), 1e-5);
            }
        }
    }

    [Theory]
    [InlineData(1f)]
    [InlineData(0.4f)]
    public void SepiaIsTheW3CMatrix(float amount)
    {
        var k = 1 - amount;
        foreach (var c in TestColors)
        {
            var (r, g, b) = ((double)c[0], (double)c[1], (double)c[2]);
            double[] expected =
            [
                (0.393 + 0.607 * k) * r + (0.769 - 0.769 * k) * g + (0.189 - 0.189 * k) * b,
                (0.349 - 0.349 * k) * r + (0.686 + 0.314 * k) * g + (0.168 - 0.168 * k) * b,
                (0.272 - 0.272 * k) * r + (0.534 - 0.534 * k) * g + (0.131 + 0.869 * k) * b,
            ];
            var actual = ApplyTo(c, p => p.Sepia(amount));
            for (var i = 0; i < 3; i++)
            {
                Assert.Equal(Clamp(expected[i]), Clamp(actual[i]), 1e-5);
            }
        }
    }

    [Fact]
    public void OpacityMultipliesAlphaAndLightnessShiftsColour()
    {
        using var image = FromFloats([0.2f, 0.5f, 0.95f, 0.8f], 1, 1);
        var opaque = image.Derive(p => p.Opacity(0.5f));
        Assert.Equal([0.2f, 0.5f, 0.95f, 0.4f], Floats(opaque));

        var lighter = Floats(image.Derive(p => p.Lightness(0.1f)));
        Assert.Equal(0.3f, lighter[0], 5);
        Assert.Equal(0.6f, lighter[1], 5);
        Assert.Equal(1f, lighter[2], 5);
        Assert.Equal(0.8f, lighter[3]);

        var darker = Floats(image.Derive(p => p.Lightness(-0.3f)));
        Assert.Equal(0f, darker[0], 5);
        Assert.Equal(0.2f, darker[1], 5);
        Assert.Equal(0.65f, darker[2], 5);
    }

    public static TheoryData<string> Identities => ["saturate 1", "hue 0", "hue 360", "sepia 0", "opacity 1", "lightness 0"];

    [Theory]
    [MemberData(nameof(Identities))]
    public void NeutralAmountsLeaveTheImageAlone(string op)
    {
        using var image = Gradient(PixelFormat.Rgba8);
        using var result = image.Derive(p => _ = op switch
        {
            "saturate 1" => p.Saturate(1),
            "hue 0" => p.HueRotate(0),
            "hue 360" => p.HueRotate(360),
            "sepia 0" => p.Sepia(0),
            "opacity 1" => p.Opacity(1),
            _ => p.Lightness(0),
        });
        AssertClose(Rgba(image), Rgba(result), 1, op);
    }

    // ---------------- presets and colour blindness ----------------

    [Theory]
    [InlineData(ColorBlindness.Protanopia)]
    [InlineData(ColorBlindness.Protanomaly)]
    [InlineData(ColorBlindness.Deuteranopia)]
    [InlineData(ColorBlindness.Deuteranomaly)]
    [InlineData(ColorBlindness.Tritanopia)]
    [InlineData(ColorBlindness.Tritanomaly)]
    [InlineData(ColorBlindness.Achromatopsia)]
    [InlineData(ColorBlindness.Achromatomaly)]
    public void ColourBlindnessKeepsGreyGreyAndChangesColour(ColorBlindness mode)
    {
        using var grey = Grey(256, 1, (x, _) => (byte)x);
        AssertClose(Rgba(grey), Rgba(grey.Derive(p => p.SimulateColorBlindness(mode))), 1, mode.ToString());

        using var colour = Gradient(PixelFormat.Rgba8);
        Assert.NotEqual(Rgba(colour), Rgba(colour.Derive(p => p.SimulateColorBlindness(mode))));
    }

    [Fact]
    public void AchromatopsiaIsLumaAndProtanopiaIsThePublishedMatrix()
    {
        var full = ColorMatrices.ColorVisionDeficiency(ColorBlindness.Achromatopsia);
        Assert.Equal(0.2126f, full.M21, 5);
        Assert.Equal(0.7152f, full.M32, 5);

        var p = ColorMatrices.ColorVisionDeficiency(ColorBlindness.Protanopia);
        Assert.Equal(0.152286f, p.M11);
        Assert.Equal(1.052583f, p.M12);
        Assert.Equal(1.051998f, p.M33);
    }

    [Fact]
    public void BlackWhiteIsGreyAndTheLooksAreDistinct()
    {
        using var image = Gradient(PixelFormat.Rgba8);
        var bw = Rgba(image.Derive(p => p.BlackWhite()));
        for (var i = 0; i < bw.Length; i += 4)
        {
            Assert.Equal(bw[i], bw[i + 1]);
            Assert.Equal(bw[i], bw[i + 2]);
        }

        var looks = new[]
        {
            Rgba(image.Derive(p => p.Kodachrome())),
            Rgba(image.Derive(p => p.ColorMatrix(ColorMatrices.Lomograph))),
            Rgba(image.Derive(p => p.ColorMatrix(ColorMatrices.Polaroid))),
            Rgba(image.Derive(p => p.Lomograph())),
            Rgba(image.Derive(p => p.Polaroid())),
        };
        for (var i = 0; i < looks.Length; i++)
        {
            Assert.NotEqual(Rgba(image), looks[i]);
            for (var j = i + 1; j < looks.Length; j++)
            {
                Assert.NotEqual(looks[i], looks[j]);
            }
        }

        // The pure matrix is what the builder method applies.
        AssertClose(Rgba(image.Derive(p => p.ColorMatrix(ColorMatrices.Polaroid))), looks[2], 0);
    }

    // ---------------- background ----------------

    [Fact]
    public void BackgroundColourCompositesTheImageOverIt()
    {
        using var image = FromFloats([1, 0, 0, 0.25f, 0.2f, 0.4f, 0.6f, 1, 0, 1, 0, 0], 3, 1);
        var opaque = Floats(image.Derive(p => p.BackgroundColor(new RgbaF(0, 0, 1, 1))));
        float[] expected = [0.25f, 0, 0.75f, 1, 0.2f, 0.4f, 0.6f, 1, 0, 0, 1, 1];
        for (var i = 0; i < expected.Length; i++)
        {
            Assert.Equal(expected[i], opaque[i], 5);
        }

        // Half-transparent background: αo = 0.25 + 0.5 × 0.75 = 0.625; R = 0.25 / 0.625, B = 0.375 / 0.625.
        var half = Floats(image.Derive(p => p.BackgroundColor(new RgbaF(0, 0, 1, 0.5f))));
        Assert.Equal(0.4f, half[0], 5);
        Assert.Equal(0.6f, half[2], 5);
        Assert.Equal(0.625f, half[3], 5);
    }

    // ---------------- vignette and glow ----------------

    [Fact]
    public void VignetteLeavesTheCentreAndDarkensTheCorners()
    {
        using var image = Grey(101, 81, (_, _) => 200);
        foreach (var (name, result) in new[]
        {
            ("lone", image.Derive(p => p.Vignette())),
            ("fused", image.Derive(p => p.Vignette().Opacity(1))),
        })
        {
            var px = Rgba(result);
            byte At(int x, int y) => px[(y * 101 + x) * 4];
            Assert.Equal(200, At(50, 40));
            Assert.Equal(200, At(60, 45));
            Assert.True(At(0, 0) < 20, $"{name}: corner {At(0, 0)}");
            Assert.True(At(100, 80) < 20, $"{name}: corner {At(100, 80)}");
            Assert.True(At(0, 40) < 200 && At(0, 40) > At(0, 0), $"{name}: edge {At(0, 40)}");
            for (var i = 3; i < px.Length; i += 4)
            {
                Assert.Equal(255, px[i]);
            }
        }
    }

    [Fact]
    public void GlowLightsTheCentreAndLeavesTheCorners()
    {
        using var image = Grey(101, 81, (_, _) => 40);
        var px = Rgba(image.Derive(p => p.Glow(new RgbaF(1, 0, 0, 1), 30)));
        byte At(int x, int y, int c) => px[(y * 101 + x) * 4 + c];
        Assert.True(At(50, 40, 0) > 250 && At(50, 40, 1) < 5, $"centre {At(50, 40, 0)} {At(50, 40, 1)}");
        Assert.Equal(40, At(0, 0, 0));
        Assert.Equal(40, At(50, 5, 0));
        Assert.True(At(65, 40, 0) > 40 && At(65, 40, 0) < 255);
    }

    [Fact]
    public void TheBytePathAgreesWithTheFloatPath()
    {
        using var image = Gradient(PixelFormat.Rgba8, 256, 64);
        void Check(Action<ProcessingBuilder> lone, string what) =>
            AssertClose(Rgba(image.Derive(lone)), Rgba(image.Derive(p => { lone(p); p.Opacity(1); })), 1, what);

        Check(p => p.Vignette(), "vignette");
        Check(p => p.Glow(), "glow");
        Check(p => p.Vignette(new RgbaF(0.2f, 0.5f, 1, 0.7f), 60, 20, new Rectangle(20, 5, 150, 40)), "vignette in area");
        Check(p => p.BinaryThreshold(0.4f, new RgbaF(1, 0.5f, 0, 0.5f), null, ThresholdMode.Saturation), "threshold");

        using var rgb = image.ConvertTo(PixelFormat.Rgb8);
        AssertClose(Rgba(rgb.Derive(p => p.Glow())), Rgba(rgb.Derive(p => p.Glow().Opacity(1))), 1, "rgb glow");
    }

    // ---------------- histogram equalisation ----------------

    [Fact]
    public void GlobalEqualisationOfARampIsTheIdentity()
    {
        using var ramp = Grey(256, 4, (x, _) => (byte)x);
        Assert.Equal(Rgba(ramp), Rgba(ramp.Derive(p => p.HistogramEqualization())));
        Assert.Equal(Rgba(ramp), Rgba(ramp.Derive(p => p.HistogramEqualization(new HistogramOptions { ClipHistogram = true, ClipLimit = 1 }))));
        Assert.Equal(Rgba(ramp), Rgba(ramp.Derive(p => p.HistogramEqualization(new HistogramOptions { Method = HistogramMethod.AutoLevel }))));
    }

    [Theory]
    [InlineData(HistogramMethod.Global)]
    [InlineData(HistogramMethod.AutoLevel)]
    public void ANarrowRangeIsSpreadOverTheWholeRange(HistogramMethod method)
    {
        using var narrow = Grey(64, 64, (x, y) => (byte)(100 + (x + y) % 32));
        var px = Rgba(narrow.Derive(p => p.HistogramEqualization(new HistogramOptions { Method = method })));
        var values = Enumerable.Range(0, px.Length / 4).Select(i => px[i * 4]).ToArray();
        Assert.Equal(0, values.Min());
        Assert.Equal(255, values.Max());
        Assert.Equal(32, values.Distinct().Count());
    }

    [Fact]
    public void EqualisationKeepsChroma()
    {
        // Luma changes; the differences between channels (Cb and Cr up to scale) do not, wherever
        // no channel is pushed past 0 or 1.
        var floats = new float[64 * 4];
        for (var i = 0; i < 64; i++)
        {
            (floats[i * 4], floats[i * 4 + 1], floats[i * 4 + 2], floats[i * 4 + 3]) = (0.45f + i / 640f, 0.4f + i / 640f, 0.35f + i / 640f, 1);
        }

        using var image = FromFloats(floats, 64, 1);
        var result = Floats(image.Derive(p => p.HistogramEqualization(new HistogramOptions { LuminanceLevels = 65536 })));
        Assert.True(result[0] < floats[0] - 0.1f);
        for (var i = 16; i < 48; i++)
        {
            Assert.Equal(floats[i * 4] - floats[i * 4 + 1], result[i * 4] - result[i * 4 + 1], 4);
            Assert.Equal(floats[i * 4 + 1] - floats[i * 4 + 2], result[i * 4 + 1] - result[i * 4 + 2], 4);
        }
    }

    [Fact]
    public void ClaheWithClipLimitOneStaysCloseToTheIdentity()
    {
        // Every tile holds the 32 levels 100..131 equally often. Clip limit 1 caps every bin at the
        // mean height and spreads the rest over all 256 levels, so the mapping is nearly the
        // identity: the range grows by under 2x instead of filling 0..255.
        using var narrow = Grey(128, 128, (x, y) => (byte)(100 + (x + y) % 32));
        static (int Min, int Max) Range(byte[] px) =>
            (Enumerable.Range(0, px.Length / 4).Min(i => px[i * 4]), Enumerable.Range(0, px.Length / 4).Max(i => px[i * 4]));

        var clipped = Range(Rgba(narrow.Derive(p => p.HistogramEqualization(new HistogramOptions
        {
            Method = HistogramMethod.AdaptiveTiles, ClipHistogram = true, ClipLimit = 1, Tiles = 4,
        }))));
        var free = Range(Rgba(narrow.Derive(p => p.HistogramEqualization(new HistogramOptions
        {
            Method = HistogramMethod.AdaptiveTiles, Tiles = 4,
        }))));

        Assert.InRange(clipped.Max - clipped.Min, 32, 64);
        Assert.InRange(clipped.Min, 80, 100);
        Assert.InRange(clipped.Max, 131, 155);
        Assert.True(free.Max - free.Min > 200, $"unclipped range {free}");
    }

    [Fact]
    public void ClaheBringsOutLocalContrastInEachHalf()
    {
        // Left half dark, right half bright, each with faint texture.
        using var image = Grey(128, 64, (x, y) => (byte)((x < 64 ? 30 : 200) + (x * 3 + y) % 8));
        var px = Rgba(image.Derive(p => p.HistogramEqualization(new HistogramOptions { Method = HistogramMethod.AdaptiveTiles, Tiles = 2 })));
        static int Spread(byte[] px, int x0, int x1)
        {
            var values = new List<int>();
            for (var y = 0; y < 64; y++)
            {
                for (var x = x0; x < x1; x++)
                {
                    values.Add(px[(y * 128 + x) * 4]);
                }
            }

            return values.Max() - values.Min();
        }

        Assert.True(Spread(px, 0, 16) > 60, $"left {Spread(px, 0, 16)}");
        Assert.True(Spread(px, 112, 128) > 60, $"right {Spread(px, 112, 128)}");
    }

    [Theory]
    [InlineData(HistogramMethod.Global)]
    [InlineData(HistogramMethod.AdaptiveTiles)]
    [InlineData(HistogramMethod.AdaptiveSlidingWindow)]
    [InlineData(HistogramMethod.AutoLevel)]
    public void AFlatImageStaysFlat(HistogramMethod method)
    {
        using var flat = Grey(40, 30, (_, _) => 77);
        // Unclipped: clipping spreads part of the single bin over all levels, which moves a flat image on purpose.
        Assert.Equal(Rgba(flat), Rgba(flat.Derive(p => p.HistogramEqualization(new HistogramOptions { Method = method }))));
    }

    [Fact]
    public void TheSlidingWindowSpreadsANarrowRange()
    {
        using var narrow = Grey(64, 64, (x, y) => (byte)(100 + (x + y) % 32));
        var px = Rgba(narrow.Derive(p => p.HistogramEqualization(new HistogramOptions { Method = HistogramMethod.AdaptiveSlidingWindow, Tiles = 4 })));
        var values = Enumerable.Range(0, px.Length / 4).Select(i => (int)px[i * 4]).ToArray();
        Assert.True(values.Max() - values.Min() > 200);
    }

    // ---------------- thresholds ----------------

    [Theory]
    [InlineData("Rgba8")]
    [InlineData("Rgba16")]
    [InlineData("RgbaF32")]
    [InlineData("fused")]
    public void BinaryThresholdSplitsExactlyAtTheLevel(string storage)
    {
        using var ramp = Grey(256, 1, (x, _) => (byte)x);
        using var image = storage switch
        {
            "Rgba16" => ramp.ConvertTo(PixelFormat.Rgba16),
            "RgbaF32" => ramp.ConvertTo(PixelFormat.RgbaF32),
            _ => ramp.Clone(),
        };
        var px = Rgba(storage == "fused"
            ? image.Derive(p => p.Opacity(1).BinaryThreshold(0.5f))
            : image.Derive(p => p.BinaryThreshold(0.5f)));
        for (var x = 0; x < 256; x++)
        {
            Assert.Equal(x >= 128 ? 255 : 0, px[x * 4]);
        }

        // A level between two values splits there too.
        var between = Rgba(ramp.Derive(p => p.BinaryThreshold(200.5f / 255)));
        Assert.Equal(0, between[200 * 4]);
        Assert.Equal(255, between[201 * 4]);
    }

    [Fact]
    public void ThresholdModesMeasureWhatTheySay()
    {
        // Saturated dark red: luma 0.106, HSL saturation 1, chroma 0.5.
        // Pale pink: luma about 0.84, saturation 1, chroma 0.2.
        using var image = FromFloats([0.5f, 0, 0, 1, 1, 0.8f, 0.8f, 1], 2, 1);
        RgbaF up = new(1, 1, 1, 1), down = new(0, 0, 0, 1);
        float[] Run(ThresholdMode mode, float level) => Floats(image.Derive(p => p.BinaryThreshold(level, up, down, mode)));

        Assert.Equal([0f, 0, 0, 1, 1, 1, 1, 1], Run(ThresholdMode.Luminance, 0.5f));
        Assert.Equal([1f, 1, 1, 1, 1, 1, 1, 1], Run(ThresholdMode.Saturation, 0.9f));
        Assert.Equal([1f, 1, 1, 1, 0, 0, 0, 1], Run(ThresholdMode.MaxChroma, 0.3f));
    }

    [Fact]
    public void AdaptiveThresholdFindsADarkMarkOnAGradient()
    {
        // A gradient a global threshold cannot split, and a dark mark on it.
        using var image = Grey(200, 100, (x, y) => x is >= 140 and < 150 && y is >= 40 and < 60 ? (byte)90 : (byte)(70 + x * 180 / 200));
        var px = Rgba(image.Derive(p => p.AdaptiveThreshold()));
        for (var y = 0; y < 100; y++)
        {
            for (var x = 0; x < 200; x++)
            {
                var mark = x is >= 140 and < 150 && y is >= 40 and < 60;
                Assert.Equal(mark ? 0 : 255, px[(y * 200 + x) * 4]);
            }
        }
    }

    // ---------------- channels ----------------

    [Fact]
    public void SwizzlingRoundTripsAndReplicates()
    {
        using var image = Gradient(PixelFormat.Rgba8);
        var before = Rgba(image);
        using var swapped = image.Derive(p => p.SwizzleChannels(ColorChannel.Blue, ColorChannel.Green, ColorChannel.Red, ColorChannel.Alpha));
        var s = Rgba(swapped);
        for (var i = 0; i < s.Length; i += 4)
        {
            Assert.Equal(before[i + 2], s[i]);
            Assert.Equal(before[i], s[i + 2]);
            Assert.Equal(before[i + 3], s[i + 3]);
        }

        Assert.Equal(before, Rgba(swapped.Derive(p => p.SwizzleChannels(ColorChannel.Blue, ColorChannel.Green, ColorChannel.Red, ColorChannel.Alpha))));

        // ARGB-style rotation four times is the identity.
        Assert.Equal(before, Rgba(image.Derive(p =>
        {
            for (var k = 0; k < 4; k++)
            {
                p.SwizzleChannels(ColorChannel.Alpha, ColorChannel.Red, ColorChannel.Green, ColorChannel.Blue);
            }
        })));

        var green = Rgba(image.Derive(p => p.SwizzleChannels(ColorChannel.Green, ColorChannel.Green, ColorChannel.Green, ColorChannel.One)));
        for (var i = 0; i < green.Length; i += 4)
        {
            Assert.Equal([before[i + 1], before[i + 1], before[i + 1], 255], green[i..(i + 4)]);
        }
    }

    [Fact]
    public void RemapMovesPixelsExactly()
    {
        using var image = Gradient(PixelFormat.Rgba16, 50, 7);
        var w = image.Width;
        using var mirrored = image.Derive(p => p.Remap((x, y) => (w - 1 - x, y), new Size(w, 7)));
        using var back = mirrored.Derive(p => p.Remap((x, y) => (w - 1 - x, y), new Size(w, 7)));
        Assert.Equal(Floats(image), Floats(back));
        Assert.NotEqual(Floats(image), Floats(mirrored));

        using var shifted = image.Derive(p => p.Remap((x, y) => (x - 10, y), new Size(20, 3), new RgbaF(0, 0, 1, 1)));
        Assert.Equal(new Size(20, 3), shifted.Size);
        var s = Rgba(shifted);
        var original = Rgba(image);
        Assert.Equal([0, 0, 255, 255], s[..4]);
        Assert.Equal(original[..4], s[40..44]);
    }

    // ---------------- areas and storages ----------------

    public static TheoryData<string> AreaOperations =>
    [
        "saturate", "sepia", "lightness", "opacity", "colorblind", "polaroid", "lomograph", "background",
        "vignette", "glow", "threshold", "adaptive", "equalize", "clahe", "sliding", "autolevel", "swizzle", "matrix",
    ];

    private static void AreaOperation(ProcessingBuilder p, string op, Rectangle? area)
    {
        _ = op switch
        {
            "saturate" => p.Saturate(1.8f, area),
            "sepia" => p.Sepia(1, area),
            "lightness" => p.Lightness(0.2f, area),
            "opacity" => p.Opacity(0.3f, area),
            "colorblind" => p.SimulateColorBlindness(ColorBlindness.Deuteranopia, area),
            "polaroid" => p.Polaroid(area),
            "lomograph" => p.Lomograph(area),
            "background" => p.BackgroundColor(new RgbaF(0, 1, 0, 1), area),
            "vignette" => p.Vignette(null, area),
            "glow" => p.Glow(new RgbaF(1, 0, 0, 1), area),
            "threshold" => p.BinaryThreshold(0.5f, area: area),
            "adaptive" => p.AdaptiveThreshold(area: area),
            "equalize" => p.HistogramEqualization(null, area),
            "clahe" => p.HistogramEqualization(new HistogramOptions { Method = HistogramMethod.AdaptiveTiles, Tiles = 2, ClipHistogram = true }, area),
            "sliding" => p.HistogramEqualization(new HistogramOptions { Method = HistogramMethod.AdaptiveSlidingWindow, Tiles = 2 }, area),
            "autolevel" => p.HistogramEqualization(new HistogramOptions { Method = HistogramMethod.AutoLevel }, area),
            "swizzle" => p.SwizzleChannels(ColorChannel.Blue, ColorChannel.Red, ColorChannel.Green, ColorChannel.Alpha, area),
            "matrix" => area is { } a ? p.ColorMatrix(ColorMatrices.Kodachrome, a) : p.ColorMatrix(ColorMatrices.Kodachrome),
            _ => throw new ArgumentException(op),
        };
    }

    [Theory]
    [MemberData(nameof(AreaOperations))]
    public void AnAreaLeavesEveryPixelOutsideItIdentical(string op)
    {
        using var image = Gradient(PixelFormat.Rgba8, 256, 40);
        var area = new Rectangle(30, 8, 150, 20);
        var before = Rgba(image);
        var after = Rgba(image.Derive(p => AreaOperation(p, op, area)));
        var changedInside = false;
        for (var y = 0; y < 40; y++)
        {
            for (var x = 0; x < 256; x++)
            {
                var inside = x >= area.X && x < area.Right && y >= area.Y && y < area.Bottom;
                for (var c = 0; c < 4; c++)
                {
                    var i = (y * 256 + x) * 4 + c;
                    if (!inside)
                    {
                        Assert.True(before[i] == after[i], $"{op}: ({x}, {y}) channel {c} changed outside the area");
                    }
                    else
                    {
                        changedInside |= before[i] != after[i];
                    }
                }
            }
        }

        Assert.True(changedInside, $"{op}: nothing changed inside the area");
    }

    [Theory]
    [MemberData(nameof(AreaOperations))]
    public void StoragesAgree(string op)
    {
        using var reference = Gradient(PixelFormat.RgbaF32, 256, 24);
        var expected = Rgba(reference.Derive(p => AreaOperation(p, op, null)));
        foreach (var format in new[] { PixelFormat.Rgba8, PixelFormat.Rgba16 })
        {
            using var image = Gradient(format, 256, 24);
            using var result = image.Derive(p => AreaOperation(p, op, null));
            Assert.Equal(format, result.Format);
            var actual = Rgba(result);

            // Thresholds may flip a pixel whose measure lies within rounding of the level.
            var flips = 0;
            for (var i = 0; i < expected.Length; i++)
            {
                if (Math.Abs(expected[i] - actual[i]) > 2)
                {
                    flips++;
                }
            }

            var allowed = op is "threshold" or "adaptive" ? expected.Length / 500 : 0;
            Assert.True(flips <= allowed, $"{op} in {format}: {flips} bytes differ by more than 2");
        }
    }

    [Fact]
    public void ColourMatricesFuseIntoOnePass()
    {
        var builder = (ProcessingBuilder)Activator.CreateInstance(typeof(ProcessingBuilder), nonPublic: true)!;
        builder.Saturate(1.2f).HueRotate(10).Sepia(0.3f).Opacity(0.9f).Lightness(0.05f).Vignette().BinaryThreshold(0.5f);
        Assert.Collection(Planner.Plan(builder.Steps), p => Assert.IsType<PointPass>(p));

        builder = (ProcessingBuilder)Activator.CreateInstance(typeof(ProcessingBuilder), nonPublic: true)!;
        builder.Vignette().ConvertTo(PixelFormat.Rgba8).HistogramEqualization().Glow();
        Assert.Collection(Planner.Plan(builder.Steps),
            p => Assert.IsAssignableFrom<ByteRowPass>(p),
            p => Assert.IsType<ConvertPass>(p),
            p => Assert.IsType<HistogramEqualizationPass>(p),
            p => Assert.IsAssignableFrom<ByteRowPass>(p));
    }

    [Fact]
    public void ProcessRowsSeesPositionsOfEveryPixel()
    {
        using var image = Image.Create(600, 5, PixelFormat.Rgba8, new RgbaF(0, 0, 0, 1));
        image.Apply(p => p.ProcessRows((pixels, at) =>
        {
            for (var i = 0; i < pixels.Length; i++)
            {
                pixels[i].R = (at.X + i) / (float)(at.Width - 1);
                pixels[i].G = at.Y / (float)(at.Height - 1);
            }
        }));
        var px = Rgba(image);
        Assert.Equal(0, px[0]);
        Assert.Equal(255, px[599 * 4]);
        Assert.Equal(255, px[(4 * 600 + 300) * 4 + 1]);
        Assert.Equal((byte)(300 / 599f * 255 + 0.5f), px[300 * 4]);
    }
}
