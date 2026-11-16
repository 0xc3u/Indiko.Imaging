using System.Runtime.InteropServices;
using Indiko.Imaging.Processing;
using Indiko.Imaging.Processing.Compositing;

namespace Indiko.Imaging.Tests;

/// <summary>DrawImage against W3C Compositing and Blending Level 1.</summary>
public sealed class CompositingTests
{
    private const float Tolerance = 1e-4f;

    public static TheoryData<BlendMode> SeparableModes => new(
        BlendMode.Normal, BlendMode.Multiply, BlendMode.Screen, BlendMode.Overlay, BlendMode.Darken, BlendMode.Lighten,
        BlendMode.ColorDodge, BlendMode.ColorBurn, BlendMode.HardLight, BlendMode.SoftLight, BlendMode.Difference,
        BlendMode.Exclusion, BlendMode.Add, BlendMode.Subtract);

    public static TheoryData<BlendMode> AllModes => new(Enum.GetValues<BlendMode>());

    public static TheoryData<BlendMode> IntegerModes => new(
        BlendMode.Normal, BlendMode.Multiply, BlendMode.Screen, BlendMode.Darken, BlendMode.Lighten,
        BlendMode.Difference, BlendMode.Exclusion, BlendMode.Add, BlendMode.Subtract);

    private static Image Pixel(float r, float g, float b, float a) =>
        Image.Create(1, 1, PixelFormat.RgbaF32, new RgbaF(r, g, b, a));

    private static float[] Floats(Image image)
    {
        var bytes = new byte[image.Width * image.Height * 16];
        image.CopyPixels(bytes, ExchangeFormat.RgbaF32);
        return MemoryMarshal.Cast<byte, float>(bytes).ToArray();
    }

    private static byte[] Rgba(Image image)
    {
        var bytes = new byte[image.Width * image.Height * 4];
        image.CopyPixels(bytes, ExchangeFormat.Rgba8);
        return bytes;
    }

    private static float[] Draw(float[] backdrop, float[] source, BlendMode mode, AlphaComposition composition = AlphaComposition.SourceOver, float opacity = 1)
    {
        using var b = Pixel(backdrop[0], backdrop[1], backdrop[2], backdrop[3]);
        using var s = Pixel(source[0], source[1], source[2], source[3]);
        using var result = b.Derive(p => p.DrawImage(s, new Point(0, 0), mode, composition, opacity));
        return Floats(result);
    }

    private static void Near(float[] expected, float[] actual, string because)
    {
        for (var i = 0; i < expected.Length; i++)
        {
            Assert.True(Math.Abs(expected[i] - actual[i]) <= Tolerance, $"{because}: channel {i} expected {expected[i]}, got {actual[i]}");
        }
    }

    // The separable functions written out from the specification, independently of the library.
    private static float Spec(BlendMode mode, float cb, float cs)
    {
        static float Hard(float b, float s) => s <= 0.5f ? b * 2 * s : b + (2 * s - 1) - b * (2 * s - 1);
        return mode switch
        {
            BlendMode.Normal => cs,
            BlendMode.Multiply => cb * cs,
            BlendMode.Screen => cb + cs - cb * cs,
            BlendMode.Overlay => Hard(cs, cb),
            BlendMode.Darken => Math.Min(cb, cs),
            BlendMode.Lighten => Math.Max(cb, cs),
            BlendMode.ColorDodge => cb == 0 ? 0 : cs == 1 ? 1 : Math.Min(1, cb / (1 - cs)),
            BlendMode.ColorBurn => cb == 1 ? 1 : cs == 0 ? 0 : 1 - Math.Min(1, (1 - cb) / cs),
            BlendMode.HardLight => Hard(cb, cs),
            BlendMode.SoftLight => cs <= 0.5f
                ? cb - (1 - 2 * cs) * cb * (1 - cb)
                : cb + (2 * cs - 1) * ((cb <= 0.25f ? ((16 * cb - 12) * cb + 4) * cb : MathF.Sqrt(cb)) - cb),
            BlendMode.Difference => Math.Abs(cb - cs),
            BlendMode.Exclusion => cb + cs - 2 * cb * cs,
            BlendMode.Add => Math.Min(1, cb + cs),
            BlendMode.Subtract => Math.Max(0, cb - cs),
            _ => throw new ArgumentOutOfRangeException(nameof(mode)),
        };
    }

    private static readonly float[] Levels = [0, 0.1f, 0.25f, 0.4f, 0.5f, 0.6f, 0.75f, 0.9f, 1];

    [Theory]
    [MemberData(nameof(SeparableModes))]
    public void SeparableModesFollowTheSpecificationOnOpaqueLayers(BlendMode mode)
    {
        foreach (var cb in Levels)
        {
            foreach (var cs in Levels)
            {
                var result = Draw([cb, 1 - cb, cb * 0.5f, 1], [cs, cs * 0.3f, 1 - cs, 1], mode);
                Near([Spec(mode, cb, cs), Spec(mode, 1 - cb, cs * 0.3f), Spec(mode, cb * 0.5f, 1 - cs), 1], result, $"{mode} cb={cb} cs={cs}");
            }
        }
    }

    [Fact]
    public void SeparableModesMatchHandWorkedValues()
    {
        // Backdrop (0.2, 0.5, 0.8), source (0.6, 0.3, 0.1), both opaque.
        float[] cb = [0.2f, 0.5f, 0.8f, 1];
        float[] cs = [0.6f, 0.3f, 0.1f, 1];
        Near([0.12f, 0.15f, 0.08f, 1], Draw(cb, cs, BlendMode.Multiply), "multiply");
        Near([0.68f, 0.65f, 0.82f, 1], Draw(cb, cs, BlendMode.Screen), "screen");
        Near([0.2f, 0.3f, 0.1f, 1], Draw(cb, cs, BlendMode.Darken), "darken");
        Near([0.4f, 0.2f, 0.7f, 1], Draw(cb, cs, BlendMode.Difference), "difference");
        Near([0.56f, 0.5f, 0.74f, 1], Draw(cb, cs, BlendMode.Exclusion), "exclusion");

        // Hard light: 0.6 > ½ screens with 0.2 → 0.2 + 0.2 − 0.04; 0.3 multiplies 0.5 by 0.6.
        Near([0.36f, 0.3f, 0.16f, 1], Draw(cb, cs, BlendMode.HardLight), "hard light");

        // Overlay is hard light with the layers swapped: 0.2 ≤ ½ → 2·0.2·0.6; 0.8 > ½ → screen(0.1, 0.6).
        Near([0.24f, 0.3f, 0.64f, 1], Draw(cb, cs, BlendMode.Overlay), "overlay");

        // Dodge: 0.2/0.4, 0.5/0.7, 0.8/0.9. Burn: 1 − 0.8/0.6 → 0, 1 − 0.5/0.3 → 0, 1 − 0.2/0.1 → 0.
        Near([0.5f, 0.5f / 0.7f, 0.8f / 0.9f, 1], Draw(cb, cs, BlendMode.ColorDodge), "dodge");
        Near([0, 0, 0, 1], Draw(cb, cs, BlendMode.ColorBurn), "burn");
        Near([0.8f, 0.8f, 0.9f, 1], Draw(cb, cs, BlendMode.Add), "add");
        Near([0, 0.2f, 0.7f, 1], Draw(cb, cs, BlendMode.Subtract), "subtract");
    }

    [Fact]
    public void NonSeparableModesMatchHandWorkedValues()
    {
        // Luminosity of blue (0.11) on red: SetLum((1,0,0), 0.11) = (0.81, −0.19, −0.19), clipped
        // towards 0.11 by 0.11/0.30.
        Near([0.11f + 0.7f * 0.11f / 0.3f, 0, 0, 1], Draw([1, 0, 0, 1], [0, 0, 1, 1], BlendMode.Luminosity), "luminosity");

        // Colour of blue on mid-grey: (0.39, 0.39, 1.39), clipped above by 0.5/0.89.
        var k = 0.5f / 0.89f;
        Near([0.5f - 0.11f * k, 0.5f - 0.11f * k, 1, 1], Draw([0.5f, 0.5f, 0.5f, 1], [0, 0, 1, 1], BlendMode.Color), "color");

        // Hue of red on (0.2, 0.6, 0.4): SetSat(red, 0.4) = (0.4, 0, 0), then luminosity 0.458.
        Near([0.738f, 0.338f, 0.338f, 1], Draw([0.2f, 0.6f, 0.4f, 1], [1, 0, 0, 1], BlendMode.Hue), "hue");

        // Saturation of red (1) on (0.2, 0.6, 0.4): SetSat → (0, 1, 0.5), luminosity 0.645 → 0.458
        // gives (−0.187, 0.813, 0.313), clipped below by 0.458/0.645.
        var c = 0.458f / 0.645f;
        Near([0, 0.458f + 0.355f * c, 0.458f - 0.145f * c, 1], Draw([0.2f, 0.6f, 0.4f, 1], [1, 0, 0, 1], BlendMode.Saturation), "saturation");

        // A grey source has no saturation: Saturation leaves only the backdrop's luminosity.
        var l = 0.3f * 0.2f + 0.59f * 0.6f + 0.11f * 0.4f;
        Near([l, l, l, 1], Draw([0.2f, 0.6f, 0.4f, 1], [0.7f, 0.7f, 0.7f, 1], BlendMode.Saturation), "grey saturation");
    }

    [Theory]
    [MemberData(nameof(AllModes))]
    public void TheGeneralFormulaMixesSourceAndBlendByBackdropAlpha(BlendMode mode)
    {
        float[] cb = [0.2f, 0.4f, 0.6f, 0.5f];
        float[] cs = [0.8f, 0.3f, 0.1f, 0.6f];
        var opacity = 0.75f;
        var aS = cs[3] * opacity;
        var blended = Draw([cb[0], cb[1], cb[2], 1], [cs[0], cs[1], cs[2], 1], mode);
        var ao = aS + cb[3] * (1 - aS);
        var expected = new float[4];
        for (var i = 0; i < 3; i++)
        {
            var mixed = (1 - cb[3]) * cs[i] + cb[3] * blended[i];
            expected[i] = (aS * mixed + cb[3] * (1 - aS) * cb[i]) / ao;
        }

        expected[3] = ao;
        Near(expected, Draw(cb, cs, mode, opacity: opacity), mode.ToString());
    }

    // ---------------- Porter–Duff ----------------

    private static readonly float[] Red = [1, 0, 0, 1];
    private static readonly float[] Blue = [0, 0, 1, 1];
    private static readonly float[] None = [0, 0, 0, 0];

    [Theory]
    [InlineData(AlphaComposition.Clear, "none", "none", "none")]
    [InlineData(AlphaComposition.Source, "red", "red", "none")]
    [InlineData(AlphaComposition.Destination, "blue", "none", "blue")]
    [InlineData(AlphaComposition.SourceOver, "red", "red", "blue")]
    [InlineData(AlphaComposition.DestinationOver, "blue", "red", "blue")]
    [InlineData(AlphaComposition.SourceIn, "red", "none", "none")]
    [InlineData(AlphaComposition.DestinationIn, "blue", "none", "none")]
    [InlineData(AlphaComposition.SourceOut, "none", "red", "none")]
    [InlineData(AlphaComposition.DestinationOut, "none", "none", "blue")]
    [InlineData(AlphaComposition.SourceAtop, "red", "none", "blue")]
    [InlineData(AlphaComposition.DestinationAtop, "blue", "red", "none")]
    [InlineData(AlphaComposition.Xor, "none", "red", "blue")]
    [InlineData(AlphaComposition.Plus, "magenta", "red", "blue")]
    public void PorterDuffOperatorsMatchTheTable(AlphaComposition composition, string bothOpaque, string onlySource, string onlyBackdrop)
    {
        static float[] Named(string name) => name switch
        {
            "red" => Red,
            "blue" => Blue,
            "magenta" => [1, 0, 1, 1],
            _ => None,
        };

        // Red source, blue backdrop: where both are, where only the source is, where only the backdrop is.
        Near(Named(bothOpaque), Draw(Blue, Red, BlendMode.Normal, composition), "both");
        Near(Named(onlySource), Draw(None, Red, BlendMode.Normal, composition), "only source");
        Near(Named(onlyBackdrop), Draw(Blue, None, BlendMode.Normal, composition), "only backdrop");
    }

    [Theory]
    [InlineData(AlphaComposition.SourceOver, 0.5f, 0, 0.5f, 1)]
    [InlineData(AlphaComposition.SourceIn, 1, 0, 0, 0.5f)]
    [InlineData(AlphaComposition.DestinationOut, 0, 0, 1, 0.5f)]
    [InlineData(AlphaComposition.Xor, 0, 0, 1, 0.5f)]
    [InlineData(AlphaComposition.Plus, 0.5f, 0, 1, 1)]
    public void PartialCoverageFollowsTheFractions(AlphaComposition composition, float r, float g, float b, float a)
    {
        // Half-covered red over opaque blue. Plus: co = (0.5, 0, 1) and αo = min(1, 1.5).
        Near([r, g, b, a], Draw(Blue, [1, 0, 0, 0.5f], BlendMode.Normal, composition), composition.ToString());
    }

    // ---------------- placement ----------------

    private static Image Noise(int width, int height, int seed, PixelFormat format)
    {
        var bytes = new byte[width * height * 4];
        new Random(seed).NextBytes(bytes);
        using var rgba = Image.FromPixels(bytes, width, height, ExchangeFormat.Rgba8);
        return rgba.ConvertTo(format);
    }

    [Theory]
    [MemberData(nameof(AllModes))]
    public void OpacityZeroLeavesTheDestinationUnchanged(BlendMode mode)
    {
        using var target = Noise(40, 30, 1, PixelFormat.Rgba8);
        using var overlay = Noise(20, 20, 2, PixelFormat.Rgba8);
        using var result = target.Derive(p => p.DrawImage(overlay, new Point(5, 5), mode, AlphaComposition.SourceOver, 0));
        Assert.Equal(Rgba(target), Rgba(result));
    }

    [Theory]
    [MemberData(nameof(IntegerModes))]
    public void TheIntegerPathAgreesWithTheFloatPath(BlendMode mode)
    {
        foreach (var opacity in new[] { 1f, 0.8f })
        {
            using var target = Noise(64, 48, 3, PixelFormat.Rgba8);
            using var overlay = Noise(32, 32, 4, PixelFormat.Rgba8);
            using var opaque = Noise(64, 48, 5, PixelFormat.Rgb8);
            using var integer = target.Derive(p => p.DrawImage(overlay, new Point(10, 7), mode, AlphaComposition.SourceOver, opacity));
            using var integerRgb = opaque.Derive(p => p.DrawImage(overlay, new Point(10, 7), mode, AlphaComposition.SourceOver, opacity));

            using var targetF = target.ConvertTo(PixelFormat.RgbaF32);
            using var opaqueF = opaque.ConvertTo(PixelFormat.RgbaF32);
            using var overlayF = overlay.ConvertTo(PixelFormat.RgbaF32);
            using var reference = targetF.Derive(p => p.DrawImage(overlayF, new Point(10, 7), mode, AlphaComposition.SourceOver, opacity));
            using var referenceRgb = opaqueF.Derive(p => p.DrawImage(overlayF, new Point(10, 7), mode, AlphaComposition.SourceOver, opacity));

            foreach (var (fast, slow) in new[] { (integer, reference), (integerRgb, referenceRgb) })
            {
                var a = Rgba(fast);
                var b = Rgba(slow);
                for (var i = 0; i < a.Length; i++)
                {
                    Assert.True(Math.Abs(a[i] - b[i]) <= 1, $"{mode} {opacity} byte {i}: {a[i]} vs {b[i]}");
                }
            }
        }
    }

    [Fact]
    public void SourceOverOnBytesMatchesHandWorkedValues()
    {
        using var target = Image.FromPixels(new byte[] { 100, 150, 200, 255, 100, 150, 200, 128 }, 2, 1, ExchangeFormat.Rgba8);
        using var overlay = Image.FromPixels(new byte[] { 200, 50, 0, 128, 200, 50, 0, 128 }, 2, 1, ExchangeFormat.Rgba8);
        using var result = target.Derive(p => p.DrawImage(overlay, new Point(0, 0)));
        var bytes = Rgba(result);

        // Opaque backdrop: (128·200 + 127·100) / 255 = 150.2; (128·50 + 127·150)/255 = 99.8; 127·200/255 = 99.6.
        Assert.Equal(new byte[] { 150, 100, 100, 255 }, bytes[..4]);

        // Half-covered backdrop: αo = 0.502 + 0.502·0.498 = 0.752 → 192; colour (αs·Cs + αb(1−αs)·Cb)/αo.
        var aS = 128 / 255.0;
        var aB = 128 / 255.0;
        var ao = aS + aB * (1 - aS);
        Assert.Equal((byte)Math.Round(ao * 255), bytes[7]);
        Assert.Equal((byte)Math.Round((aS * 200 + aB * (1 - aS) * 100) / ao), bytes[4]);
        Assert.Equal((byte)Math.Round((aS * 50 + aB * (1 - aS) * 150) / ao), bytes[5]);
        Assert.Equal((byte)Math.Round((aS * 0 + aB * (1 - aS) * 200) / ao), bytes[6]);
    }

    [Fact]
    public void PlacementIsClippedAtEveryEdge()
    {
        using var target = Noise(6, 6, 6, PixelFormat.Rgba8);
        using var overlay = Image.Create(4, 4, PixelFormat.Rgba8, new RgbaF(1, 0, 1, 1));
        var before = Rgba(target);
        foreach (var at in new[] { new Point(-2, -1), new Point(4, 3), new Point(-3, 4), new Point(-10, 2), new Point(2, 6) })
        {
            using var result = target.Derive(p => p.DrawImage(overlay, at));
            var after = Rgba(result);
            for (var y = 0; y < 6; y++)
            {
                for (var x = 0; x < 6; x++)
                {
                    var o = (y * 6 + x) * 4;
                    var inside = x >= at.X && x < at.X + 4 && y >= at.Y && y < at.Y + 4;
                    var expected = inside ? new byte[] { 255, 0, 255, 255 } : before[o..(o + 4)];
                    Assert.Equal(expected, after[o..(o + 4)]);
                }
            }
        }
    }

    [Fact]
    public void RepeatTilesTheTargetAndTheWholeImage()
    {
        var tile = new byte[] { 10, 0, 0, 255, 20, 0, 0, 255, 30, 0, 0, 255, 40, 0, 0, 255 };
        using var overlay = Image.FromPixels(tile, 2, 2, ExchangeFormat.Rgba8);
        using var target = Image.Create(9, 7, PixelFormat.Rgba8);

        using var area = target.Derive(p => p.DrawImage(overlay, new Rectangle(1, 2, 5, 4), repeat: true));
        var bytes = Rgba(area);
        for (var y = 0; y < 7; y++)
        {
            for (var x = 0; x < 9; x++)
            {
                var inside = x is >= 1 and < 6 && y is >= 2 and < 6;
                var expected = inside ? (byte)(10 * (1 + (x - 1) % 2 + 2 * ((y - 2) % 2))) : (byte)0;
                Assert.Equal(expected, bytes[(y * 9 + x) * 4]);
                Assert.Equal(inside ? 255 : 0, bytes[(y * 9 + x) * 4 + 3]);
            }
        }

        // From a point, tiles cover everything, aligned to the point (here one column and row before the image).
        using var whole = target.Derive(p => p.DrawImage(overlay, new Point(-1, 3), repeat: true));
        bytes = Rgba(whole);
        for (var y = 0; y < 7; y++)
        {
            for (var x = 0; x < 9; x++)
            {
                var tx = ((x + 1) % 2 + 2) % 2;
                var ty = (((y - 3) % 2) + 2) % 2;
                Assert.Equal((byte)(10 * (1 + tx + 2 * ty)), bytes[(y * 9 + x) * 4]);
            }
        }
    }

    [Fact]
    public void ARectangleOfAnotherSizeResamplesTheOverlay()
    {
        using var overlay = Image.Create(3, 2, PixelFormat.Rgba8, new RgbaF(0.2f, 0.6f, 1, 1));
        using var target = Image.Create(20, 20, PixelFormat.Rgb8);
        using var result = target.Derive(p => p.DrawImage(overlay, new Rectangle(4, 5, 11, 7)));
        var bytes = Rgba(result);
        for (var y = 0; y < 20; y++)
        {
            for (var x = 0; x < 20; x++)
            {
                var inside = x is >= 4 and < 15 && y is >= 5 and < 12;
                var o = (y * 20 + x) * 4;
                Assert.Equal(inside ? new byte[] { 51, 153, 255 } : new byte[] { 0, 0, 0 }, bytes[o..(o + 3)]);
            }
        }
    }

    [Fact]
    public void FormatsMayDiffer()
    {
        // A grey-and-alpha overlay, a 16-bit overlay and a float overlay onto 8-bit RGB and 16-bit RGBA targets.
        using var grey = Image.Create(4, 4, PixelFormat.GrayAlpha8, new RgbaF(0.6f, 0.6f, 0.6f, 0.5f));
        using var deep = Image.Create(4, 4, PixelFormat.Rgba16, new RgbaF(1, 0.5f, 0, 0.5f));
        using var light = Image.Create(4, 4, PixelFormat.RgbaF32Premultiplied, new RgbaF(0, 1, 0, 0.5f));
        foreach (var format in new[] { PixelFormat.Rgb8, PixelFormat.Rgba16 })
        {
            using var target = Image.Create(8, 8, format, new RgbaF(0.2f, 0.2f, 0.2f, 1));
            foreach (var (overlay, expected) in new[]
            {
                (grey, new[] { 0.4f, 0.4f, 0.4f }),
                (deep, new[] { 0.6f, 0.35f, 0.1f }),
                (light, new[] { 0.1f, 0.6f, 0.1f }),
            })
            {
                using var result = target.Derive(p => p.DrawImage(overlay, new Point(2, 2), BlendMode.Normal));
                Assert.Equal(format, result.Format);
                var f = Floats(result);
                var o = (3 * 8 + 3) * 4;
                for (var c = 0; c < 3; c++)
                {
                    Assert.True(Math.Abs(f[o + c] - expected[c]) < 2.5 / 255, $"{format} {overlay.Format} channel {c}: {f[o + c]}");
                }

                Assert.Equal(0.2f, f[0], 0.01f);
            }
        }
    }

    [Fact]
    public void ApplyDrawsInPlaceAndDeriveLeavesTheSourceAlone()
    {
        using var target = Noise(30, 20, 9, PixelFormat.Rgba8);
        using var overlay = Image.Create(5, 5, PixelFormat.Rgba8, new RgbaF(1, 1, 1, 1));
        var before = Rgba(target);
        using var derived = target.Derive(p => p.DrawImage(overlay, new Point(3, 3), BlendMode.Multiply));
        Assert.Equal(before, Rgba(target));
        target.Apply(p => p.DrawImage(overlay, new Point(3, 3), BlendMode.Multiply));
        Assert.Equal(Rgba(derived), Rgba(target));

        // Drawing an image onto itself in place reads the original pixels.
        using var self = Noise(8, 8, 10, PixelFormat.Rgba8);
        using var expected = self.Derive(p => p.DrawImage(self, new Point(2, 0), BlendMode.Difference));
        self.Apply(p => p.DrawImage(self, new Point(2, 0), BlendMode.Difference));
        Assert.Equal(Rgba(expected), Rgba(self));
    }
}
