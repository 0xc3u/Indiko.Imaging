using Indiko.Imaging.Processing;
using Indiko.Imaging.Processing.Quantization;

namespace Indiko.Imaging.Tests;

/// <summary>Quantisers, palettes, dither matrices and the steps that use them.</summary>
public sealed class QuantizationTests
{
    public static TheoryData<string> DiffusionNames => new(Diffusions.Keys);

    public static TheoryData<string> OrderedNames => new(Ordereds.Keys);

    public static TheoryData<string> AllDitherNames => new(Diffusions.Keys.Concat(Ordereds.Keys));

    private static readonly Dictionary<string, ErrorDiffusion> Diffusions = new()
    {
        ["FloydSteinberg"] = Ditherer.FloydSteinberg,
        ["JarvisJudiceNinke"] = Ditherer.JarvisJudiceNinke,
        ["Stucki"] = Ditherer.Stucki,
        ["Burkes"] = Ditherer.Burkes,
        ["Sierra3"] = Ditherer.Sierra3,
        ["Sierra2"] = Ditherer.Sierra2,
        ["SierraLite"] = Ditherer.SierraLite,
        ["Atkinson"] = Ditherer.Atkinson,
        ["StevensonArce"] = Ditherer.StevensonArce,
    };

    private static readonly Dictionary<string, OrderedDither> Ordereds = new()
    {
        ["Bayer2x2"] = Ditherer.Bayer2x2,
        ["Bayer4x4"] = Ditherer.Bayer4x4,
        ["Bayer8x8"] = Ditherer.Bayer8x8,
        ["Bayer16x16"] = Ditherer.Bayer16x16,
        ["Ordered3x3"] = Ditherer.Ordered3x3,
    };

    private static Ditherer DitherNamed(string name) =>
        Diffusions.TryGetValue(name, out var d) ? d : Ordereds[name];

    private static readonly Rgba8 Black = new(0, 0, 0, 255);
    private static readonly Rgba8 White = new(255, 255, 255, 255);

    private static Image Solid(int width, int height, byte r, byte g, byte b, byte a = 255)
    {
        var bytes = new byte[width * height * 4];
        for (var i = 0; i < bytes.Length; i += 4)
        {
            bytes[i] = r;
            bytes[i + 1] = g;
            bytes[i + 2] = b;
            bytes[i + 3] = a;
        }

        return Image.FromPixels(bytes, width, height, ExchangeFormat.Rgba8);
    }

    /// <summary>A smooth, colourful picture with every channel varying.</summary>
    private static Image Picture(int width = 160, int height = 120, bool alpha = false)
    {
        var bytes = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var o = (y * width + x) * 4;
                bytes[o] = (byte)(x * 255 / (width - 1));
                bytes[o + 1] = (byte)(y * 255 / (height - 1));
                bytes[o + 2] = (byte)((x + y) * 255 / (width + height - 2));
                bytes[o + 3] = alpha ? (byte)(255 - x * 255 / (width - 1)) : (byte)255;
            }
        }

        return Image.FromPixels(bytes, width, height, ExchangeFormat.Rgba8);
    }

    private static byte[] Rgba(Image image)
    {
        var bytes = new byte[image.Width * image.Height * 4];
        image.CopyPixels(bytes, ExchangeFormat.Rgba8);
        return bytes;
    }

    private static int Distance(Rgba8 p, byte r, byte g, byte b, byte a)
    {
        int dr = p.R - r, dg = p.G - g, db = p.B - b, da = p.A - a;
        return dr * dr + dg * dg + db * db + da * da;
    }

    // ---------------- matrices ----------------

    [Fact]
    public void ErrorDiffusionMatricesAreThePublishedOnes()
    {
        Assert.Equal(new[,] { { 0, 0, 7 }, { 3, 5, 1 } }, Ditherer.FloydSteinberg.Weights);
        Assert.Equal(16, Ditherer.FloydSteinberg.Divisor);
        Assert.Equal(new[,] { { 0, 0, 0, 7, 5 }, { 3, 5, 7, 5, 3 }, { 1, 3, 5, 3, 1 } }, Ditherer.JarvisJudiceNinke.Weights);
        Assert.Equal(48, Ditherer.JarvisJudiceNinke.Divisor);
        Assert.Equal(new[,] { { 0, 0, 0, 8, 4 }, { 2, 4, 8, 4, 2 }, { 1, 2, 4, 2, 1 } }, Ditherer.Stucki.Weights);
        Assert.Equal(42, Ditherer.Stucki.Divisor);
        Assert.Equal(new[,] { { 0, 0, 0, 8, 4 }, { 2, 4, 8, 4, 2 } }, Ditherer.Burkes.Weights);
        Assert.Equal(32, Ditherer.Burkes.Divisor);
        Assert.Equal(new[,] { { 0, 0, 0, 5, 3 }, { 2, 4, 5, 4, 2 }, { 0, 2, 3, 2, 0 } }, Ditherer.Sierra3.Weights);
        Assert.Equal(32, Ditherer.Sierra3.Divisor);
        Assert.Equal(new[,] { { 0, 0, 0, 4, 3 }, { 1, 2, 3, 2, 1 } }, Ditherer.Sierra2.Weights);
        Assert.Equal(16, Ditherer.Sierra2.Divisor);
        Assert.Equal(new[,] { { 0, 0, 2 }, { 1, 1, 0 } }, Ditherer.SierraLite.Weights);
        Assert.Equal(4, Ditherer.SierraLite.Divisor);
        Assert.Equal(new[,] { { 0, 0, 1, 1 }, { 1, 1, 1, 0 }, { 0, 1, 0, 0 } }, Ditherer.Atkinson.Weights);
        Assert.Equal(8, Ditherer.Atkinson.Divisor);
        Assert.Equal(
            new[,] { { 0, 0, 0, 0, 0, 32, 0 }, { 12, 0, 26, 0, 30, 0, 16 }, { 0, 12, 0, 26, 0, 12, 0 }, { 5, 0, 12, 0, 12, 0, 5 } },
            Ditherer.StevensonArce.Weights);
        Assert.Equal(200, Ditherer.StevensonArce.Divisor);
    }

    [Theory]
    [MemberData(nameof(DiffusionNames))]
    public void DiffusionWeightsSumToTheDivisorAndOnlyReachUnvisitedPixels(string name)
    {
        var d = Diffusions[name];
        var w = d.Weights;
        var sum = 0;
        foreach (var v in w)
        {
            sum += v;
        }

        // Atkinson spreads six eighths by design.
        Assert.Equal(name == "Atkinson" ? 6 : d.Divisor, sum);
        for (var x = 0; x <= d.Origin; x++)
        {
            Assert.Equal(0, w[0, x]);
        }
    }

    [Theory]
    [MemberData(nameof(OrderedNames))]
    public void OrderedMatricesArePermutations(string name)
    {
        var m = Ordereds[name].Matrix;
        var values = m.Cast<int>().OrderBy(v => v).ToArray();
        Assert.Equal(Enumerable.Range(0, m.Length), values);
    }

    [Fact]
    public void BayerMatricesFollowTheRecursion()
    {
        Assert.Equal(new[,] { { 0, 2 }, { 3, 1 } }, Ditherer.Bayer2x2.Matrix);
        Assert.Equal(new[,] { { 0, 8, 2, 10 }, { 12, 4, 14, 6 }, { 3, 11, 1, 9 }, { 15, 7, 13, 5 } }, Ditherer.Bayer4x4.Matrix);
        var two = Ditherer.Bayer2x2.Matrix;
        foreach (var (small, large) in new[] { (Ditherer.Bayer2x2, Ditherer.Bayer4x4), (Ditherer.Bayer4x4, Ditherer.Bayer8x8), (Ditherer.Bayer8x8, Ditherer.Bayer16x16) })
        {
            var s = small.Matrix;
            var l = large.Matrix;
            var n = small.Width;
            Assert.Equal(2 * n, large.Width);
            for (var y = 0; y < 2 * n; y++)
            {
                for (var x = 0; x < 2 * n; x++)
                {
                    Assert.Equal(4 * s[y % n, x % n] + two[y / n, x / n], l[y, x]);
                }
            }
        }
    }

    [Fact]
    public void MatricesThatSendErrorBackwardsOrRepeatRanksAreRejected()
    {
        Assert.Throws<ArgumentException>(() => new ErrorDiffusion("bad", new[,] { { 1, 0, 1 } }, 2, 1));
        Assert.Throws<ArgumentException>(() => new OrderedDither("bad", new[,] { { 0, 1 }, { 1, 2 } }));
        Assert.Throws<ArgumentOutOfRangeException>(() => OrderedDither.Bayer(6));
    }

    // ---------------- dithering ----------------

    [Theory]
    [MemberData(nameof(AllDitherNames))]
    public void MidGreyOntoBlackAndWhiteCoversHalf(string name)
    {
        using var grey = Solid(64, 64, 128, 128, 128);
        var quantizer = new PaletteQuantizer([Black, White]) { Dither = DitherNamed(name) };
        var indexed = quantizer.Quantize(grey.Frames.Root.Pixels);
        var white = indexed.Indices.Count(i => i == 1) / (double)indexed.Indices.Length;
        Assert.InRange(white, 0.44, 0.57); // 3×3 can only reach 4/9 or 5/9
    }

    [Theory]
    [MemberData(nameof(AllDitherNames))]
    public void BinaryDitherOfMidGreyCoversHalfWithTheTwoColours(string name)
    {
        using var grey = Solid(64, 64, 128, 128, 128);
        var upper = new RgbaF(1, 1, 0, 1);
        var lower = new RgbaF(0, 0, 1, 1);
        using var result = grey.Derive(p => p.BinaryDither(DitherNamed(name), upper, lower));
        var bytes = Rgba(result);
        var light = 0;
        for (var i = 0; i < bytes.Length; i += 4)
        {
            var isUpper = bytes[i] == 255 && bytes[i + 1] == 255 && bytes[i + 2] == 0;
            var isLower = bytes[i] == 0 && bytes[i + 1] == 0 && bytes[i + 2] == 255;
            Assert.True(isUpper || isLower);
            light += isUpper ? 1 : 0;
        }

        Assert.InRange(light / (bytes.Length / 4.0), 0.44, 0.57);
    }

    [Fact]
    public void BinaryDitherFollowsTheLevelAndKeepsTheFormat()
    {
        using var rgb = Picture().ConvertTo(PixelFormat.Rgb8);
        using var result = rgb.Derive(p => p.BinaryDither(Ditherer.Bayer8x8));
        Assert.Equal(PixelFormat.Rgb8, result.Format);

        using var dark = Solid(32, 32, 30, 30, 30);
        using var light = Solid(32, 32, 225, 225, 225);
        foreach (var dither in new Ditherer[] { Ditherer.Bayer4x4, Ditherer.FloydSteinberg })
        {
            using var d = dark.Derive(p => p.BinaryDither(dither));
            using var l = light.Derive(p => p.BinaryDither(dither));
            var darkCoverage = Rgba(d).Where((_, i) => i % 4 == 0).Count(v => v == 255) / 1024.0;
            var lightCoverage = Rgba(l).Where((_, i) => i % 4 == 0).Count(v => v == 255) / 1024.0;
            Assert.InRange(darkCoverage, 0.05, 0.2);
            Assert.InRange(lightCoverage, 0.8, 0.95);
        }

        // Strength 0 is a plain threshold.
        using var flat = Solid(16, 16, 120, 120, 120).Derive(p => p.BinaryDither(Ditherer.Bayer8x8, strength: 0));
        Assert.All(Rgba(flat).Where((_, i) => i % 4 == 0), v => Assert.Equal(0, v));
    }

    [Fact]
    public void SerpentineOrderDiffersAndStillAveragesRight()
    {
        using var grey = Solid(64, 64, 100, 100, 100);
        var straight = new PaletteQuantizer([Black, White]) { Dither = Ditherer.FloydSteinberg }.Quantize(grey.Frames.Root.Pixels);
        var serpentine = new PaletteQuantizer([Black, White]) { Dither = Ditherer.FloydSteinberg.WithSerpentine() }.Quantize(grey.Frames.Root.Pixels);
        Assert.NotEqual(straight.Indices, serpentine.Indices);
        Assert.InRange(serpentine.Indices.Count(i => i == 1) / 4096.0, 100 / 255.0 - 0.02, 100 / 255.0 + 0.02);
        Assert.True(Ditherer.FloydSteinberg.WithSerpentine().Serpentine);
        Assert.False(Ditherer.FloydSteinberg.Serpentine);
    }

    [Fact]
    public void FloydSteinbergIsBitIdenticalToTheIntegerReference()
    {
        using var image = Picture(97, 61, alpha: true);
        var quantizer = new WuQuantizer { MaxColors = 32 };
        var pixels = image.Frames.Root.Pixels;
        var indexed = quantizer.Quantize(pixels);
        var palette = indexed.Palette.ToArray();

        // The reference: errors in sixteenths, 7 right, 3/5/1 below, scaled by strength/4096.
        var lookup = new PaletteQuantizer(palette) { Dither = null };
        var expected = new byte[pixels.Width * pixels.Height];
        var rgba = Rgba(image);
        var width = pixels.Width;
        var current = new int[(width + 2) * 4];
        var next = new int[(width + 2) * 4];
        var single = new byte[4];
        for (var y = 0; y < pixels.Height; y++)
        {
            Array.Clear(next);
            for (var x = 0; x < width; x++)
            {
                var e = (x + 1) * 4;
                var p = (y * width + x) * 4;
                var c = new int[4];
                for (var k = 0; k < 4; k++)
                {
                    c[k] = Math.Clamp(rgba[p + k] + (current[e + k] * 256 >> 12), 0, 255);
                    single[k] = (byte)c[k];
                }

                using var one = Image.FromPixels(single, 1, 1, ExchangeFormat.Rgba8);
                var index = lookup.Map(one.Frames.Root.Pixels, palette).Indices[0];
                expected[y * width + x] = index;
                int[] chosen = [palette[index].R, palette[index].G, palette[index].B, palette[index].A];
                for (var k = 0; k < 4; k++)
                {
                    var error = c[k] - chosen[k];
                    current[e + 4 + k] += error * 7;
                    next[e - 4 + k] += error * 3;
                    next[e + k] += error * 5;
                    next[e + 4 + k] += error;
                }
            }

            (current, next) = (next, current);
        }

        Assert.Equal(expected, indexed.Indices);
    }

    // ---------------- quantisers ----------------

    [Theory]
    [InlineData(37)]
    [InlineData(255)]
    [InlineData(256)]
    public void OctreeReproducesFewDistinctColoursExactly(int count)
    {
        var random = new Random(count);
        var colors = new HashSet<Rgba8>();
        while (colors.Count < count)
        {
            colors.Add(new Rgba8((byte)random.Next(256), (byte)random.Next(256), (byte)random.Next(256), (byte)random.Next(1, 256)));
        }

        var list = colors.ToArray();
        var bytes = new byte[200 * 150 * 4];
        for (var i = 0; i < bytes.Length; i += 4)
        {
            var c = list[(i / 4) % list.Length];
            (bytes[i], bytes[i + 1], bytes[i + 2], bytes[i + 3]) = (c.R, c.G, c.B, c.A);
        }

        using var image = Image.FromPixels(bytes, 200, 150, ExchangeFormat.Rgba8);
        var indexed = new OctreeQuantizer { Dither = null }.Quantize(image.Frames.Root.Pixels);
        Assert.Equal(count, indexed.Palette.Count);
        Assert.True(colors.SetEquals(indexed.Palette));
        for (var i = 0; i < indexed.Indices.Length; i++)
        {
            Assert.Equal(list[i % list.Length], indexed.Palette[indexed.Indices[i]]);
        }
    }

    [Fact]
    public void OctreeReducesManyColoursAndSplitsOnAlpha()
    {
        using var image = Picture(256, 256, alpha: true);
        var octree = new OctreeQuantizer { MaxColors = 64, Dither = null };
        var indexed = octree.Quantize(image.Frames.Root.Pixels);
        Assert.InRange(indexed.Palette.Count, 32, 64);
        Assert.True(indexed.Palette.Select(c => c.A).Distinct().Count() > 4, "alpha is not quantised");

        var bytes = Rgba(image);
        var error = 0.0;
        for (var i = 0; i < indexed.Indices.Length; i++)
        {
            var p = indexed.Palette[indexed.Indices[i]];
            error += Math.Sqrt(Distance(p, bytes[i * 4], bytes[i * 4 + 1], bytes[i * 4 + 2], bytes[i * 4 + 3]));
        }

        Assert.True(error / indexed.Indices.Length < 40, $"mean error {error / indexed.Indices.Length}");

        // The same with parallel bands, sampling and the transparency entry.
        using var large = Picture(1200, 900, alpha: true);
        var palette = new OctreeQuantizer { MaxColors = 16, Sampling = PixelSampling.Stride(100_000), Transparency = TransparencyHandling.Clear }
            .BuildPalette(large.Frames.Root.Pixels, ImagingConfiguration.Default);
        Assert.InRange(palette.Length, 8, 16);
    }

    [Fact]
    public void WebSafePaletteHas216MultiplesOf51()
    {
        var palette = PaletteQuantizer.WebSafePalette;
        Assert.Equal(216, palette.Count);
        Assert.Equal(216, palette.Distinct().Count());
        Assert.All(palette, c =>
        {
            Assert.Equal(0, c.R % 51);
            Assert.Equal(0, c.G % 51);
            Assert.Equal(0, c.B % 51);
            Assert.Equal(255, c.A);
        });
        Assert.Equal(palette, new WebSafeQuantizer().Palette);
    }

    [Fact]
    public void WernerPaletteHas110ColoursInWernersOrder()
    {
        var palette = WernerPalette.Colors;
        Assert.Equal(110, palette.Count);
        Assert.Equal(110, WernerPalette.Names.Count);
        Assert.Equal(new Rgba8(0xF1, 0xE9, 0xCD, 255), palette[0]);
        Assert.Equal("Snow White", WernerPalette.Names[0]);
        Assert.Equal(new Rgba8(0x71, 0x15, 0x18, 255), palette[86]);
        Assert.Equal("Arterial Blood Red", WernerPalette.Names[86]);
        Assert.Equal(new Rgba8(0x45, 0x3B, 0x32, 255), palette[109]);
        Assert.Equal("Blackish Brown", WernerPalette.Names[109]);
        Assert.All(palette, c => Assert.Equal(255, c.A));

        // As a quantiser: every pixel becomes one of the colours.
        using var image = Picture(64, 48);
        var indexed = new WernerQuantizer().Quantize(image.Frames.Root.Pixels);
        Assert.Equal(palette, indexed.Palette);
        Assert.All(indexed.Indices, i => Assert.True(i < 110));
    }

    [Theory]
    [InlineData(ColorMatching.Exact)]
    [InlineData(ColorMatching.Coarse)]
    public void PaletteQuantizerMapsToTheNearestEntry(ColorMatching matching)
    {
        var random = new Random(7);
        var palette = Enumerable.Range(0, 12).Select(_ => new Rgba8((byte)random.Next(256), (byte)random.Next(256), (byte)random.Next(256), 255)).ToArray();
        var bytes = new byte[64 * 64 * 4];
        random.NextBytes(bytes);
        for (var i = 3; i < bytes.Length; i += 4)
        {
            bytes[i] = 255;
        }

        using var image = Image.FromPixels(bytes, 64, 64, ExchangeFormat.Rgba8);
        var indexed = new PaletteQuantizer(palette) { Dither = null, Matching = matching }.Quantize(image.Frames.Root.Pixels);
        var worse = 0;
        for (var i = 0; i < indexed.Indices.Length; i++)
        {
            var (r, g, b, a) = (bytes[i * 4], bytes[i * 4 + 1], bytes[i * 4 + 2], bytes[i * 4 + 3]);
            var best = palette.Min(p => Distance(p, r, g, b, a));
            var chosen = Distance(palette[indexed.Indices[i]], r, g, b, a);
            if (matching == ColorMatching.Exact)
            {
                Assert.Equal(best, chosen);
                Assert.Equal(Array.FindIndex(palette, p => Distance(p, r, g, b, a) == best), indexed.Indices[i]);
            }
            else if (chosen != best)
            {
                // The coarse grid answers for the centre of an 8-level cell: never far off.
                Assert.True(Math.Sqrt(chosen) - Math.Sqrt(best) < 16, $"{chosen} vs {best}");
                worse++;
            }
        }

        Assert.True(worse < indexed.Indices.Length / 10);
    }

    [Fact]
    public void ExactMatchingAgreesWithBruteForceOnAFullPaletteWithAlpha()
    {
        var random = new Random(11);
        var palette = Enumerable.Range(0, 256).Select(_ => new Rgba8((byte)random.Next(256), (byte)random.Next(256), (byte)random.Next(256), (byte)random.Next(256))).ToArray();
        var bytes = new byte[128 * 128 * 4];
        random.NextBytes(bytes);
        using var image = Image.FromPixels(bytes, 128, 128, ExchangeFormat.Rgba8);
        var indexed = new PaletteQuantizer(palette) { Dither = null, Matching = ColorMatching.Exact }.Quantize(image.Frames.Root.Pixels);
        for (var i = 0; i < indexed.Indices.Length; i++)
        {
            var (r, g, b, a) = (bytes[i * 4], bytes[i * 4 + 1], bytes[i * 4 + 2], bytes[i * 4 + 3]);
            var best = 0;
            for (var k = 1; k < palette.Length; k++)
            {
                if (Distance(palette[k], r, g, b, a) < Distance(palette[best], r, g, b, a))
                {
                    best = k;
                }
            }

            Assert.Equal(best, indexed.Indices[i]);
        }
    }

    [Fact]
    public void ExactAndCoarseMatchingAgreeOnPaletteColours()
    {
        var palette = PaletteQuantizer.WebSafePalette;
        var bytes = new byte[216 * 4 * 3];
        for (var i = 0; i < 216 * 3; i++)
        {
            var c = palette[i % 216];
            (bytes[i * 4], bytes[i * 4 + 1], bytes[i * 4 + 2], bytes[i * 4 + 3]) = (c.R, c.G, c.B, c.A);
        }

        using var image = Image.FromPixels(bytes, 216, 3, ExchangeFormat.Rgba8);
        var exact = new WebSafeQuantizer { Dither = null, Matching = ColorMatching.Exact }.Quantize(image.Frames.Root.Pixels);
        var coarse = new WebSafeQuantizer { Dither = null, Matching = ColorMatching.Coarse }.Quantize(image.Frames.Root.Pixels);
        Assert.Equal(exact.Indices, coarse.Indices);
        Assert.Equal(Enumerable.Range(0, 216 * 3).Select(i => (byte)(i % 216)), exact.Indices);
    }

    [Fact]
    public void ClearedTransparencyMapsToTheTransparentEntryWithoutSpreadingError()
    {
        var bytes = new byte[32 * 32 * 4];
        new Random(3).NextBytes(bytes);
        for (var i = 3; i < bytes.Length; i += 8)
        {
            bytes[i] = 0;
        }

        Rgba8[] palette = [White, new Rgba8(255, 255, 255, 0), Black, new Rgba8(128, 0, 0, 255)];
        using var image = Image.FromPixels(bytes, 32, 32, ExchangeFormat.Rgba8);
        var indexed = new PaletteQuantizer(palette) { Transparency = TransparencyHandling.Clear }.Quantize(image.Frames.Root.Pixels);
        for (var i = 0; i < indexed.Indices.Length; i++)
        {
            if (bytes[i * 4 + 3] == 0)
            {
                Assert.Equal(1, indexed.Indices[i]);
            }
        }

        var octree = new OctreeQuantizer { Transparency = TransparencyHandling.Clear, MaxColors = 8 }.Quantize(image.Frames.Root.Pixels);
        Assert.Contains(default, octree.Palette);
        Assert.Single(octree.Palette, c => c.A == 0);
        for (var i = 0; i < octree.Indices.Length; i++)
        {
            if (bytes[i * 4 + 3] == 0)
            {
                Assert.Equal(default, octree.Palette[octree.Indices[i]]);
            }
        }
    }

    [Fact]
    public void SamplingStrideIsOneUntilTheLimit()
    {
        Assert.Equal(1, PixelSampling.All.StepFor(100_000, 100_000));
        Assert.Equal(1, PixelSampling.Stride(1_000_000).StepFor(1000, 1000));
        Assert.Equal(2, PixelSampling.Stride(1_000_000).StepFor(2000, 2000));

        using var image = Picture(1000, 800);
        var all = new WuQuantizer().BuildPalette(image.Frames.Root.Pixels, ImagingConfiguration.Default);
        var sampled = new WuQuantizer { Sampling = PixelSampling.Stride(50_000) }.BuildPalette(image.Frames.Root.Pixels, ImagingConfiguration.Default);
        Assert.Equal(256, all.Length);
        Assert.InRange(sampled.Length, 200, 256);
    }

    [Fact]
    public void OrderedDitherWithAPaletteStaysParallelAndClose()
    {
        using var image = Picture(300, 200);
        var plain = new WebSafeQuantizer { Dither = null }.Quantize(image.Frames.Root.Pixels);
        var ordered = new WebSafeQuantizer { Dither = Ditherer.Bayer4x4 }.Quantize(image.Frames.Root.Pixels);
        Assert.NotEqual(plain.Indices, ordered.Indices);

        // Ordered dither keeps the local average: compare 4×4 block means of red.
        var bytes = Rgba(image);
        var palette = ordered.Palette;
        for (var by = 0; by < 200; by += 4)
        {
            for (var bx = 0; bx < 300; bx += 4)
            {
                double source = 0, dithered = 0;
                for (var y = by; y < by + 4; y++)
                {
                    for (var x = bx; x < bx + 4; x++)
                    {
                        source += bytes[(y * 300 + x) * 4];
                        dithered += palette[ordered.Indices[y * 300 + x]].R;
                    }
                }

                Assert.True(Math.Abs(source - dithered) / 16 < 14, $"block {bx},{by}: {source / 16} vs {dithered / 16}");
            }
        }
    }

    // ---------------- the step ----------------

    [Theory]
    [InlineData("wu")]
    [InlineData("octree")]
    [InlineData("websafe")]
    public void QuantizeWritesPaletteColoursInTheImagesOwnStorage(string kind)
    {
        ColorQuantizer quantizer = kind switch
        {
            "wu" => new WuQuantizer { MaxColors = 16 },
            "octree" => new OctreeQuantizer { MaxColors = 16 },
            _ => new WebSafeQuantizer(),
        };

        using var rgb = Picture().ConvertTo(PixelFormat.Rgb8);
        using var result = rgb.Derive(p => p.Quantize(quantizer));
        Assert.Equal(PixelFormat.Rgb8, result.Format);
        var colors = new HashSet<(byte, byte, byte)>();
        var bytes = Rgba(result);
        for (var i = 0; i < bytes.Length; i += 4)
        {
            colors.Add((bytes[i], bytes[i + 1], bytes[i + 2]));
        }

        Assert.InRange(colors.Count, 2, quantizer.MaxColors);
        if (kind == "websafe")
        {
            Assert.All(colors, c => Assert.True(c.Item1 % 51 == 0 && c.Item2 % 51 == 0 && c.Item3 % 51 == 0));
        }

        // Applying it again changes nothing for a fixed palette, and the source is untouched.
        Assert.NotEqual(Rgba(rgb), bytes);
        if (kind == "websafe")
        {
            using var again = result.Derive(p => p.Quantize(new WebSafeQuantizer()));
            Assert.Equal(bytes, Rgba(again));
        }
    }

    [Fact]
    public void QuantizeWorksOnFloatStorage()
    {
        using var image = Picture().ConvertTo(PixelFormat.RgbaF32);
        image.Apply(p => p.Quantize(new OctreeQuantizer { MaxColors = 8, Dither = Ditherer.Sierra3 }));
        Assert.Equal(PixelFormat.RgbaF32, image.Format);
        var bytes = Rgba(image);
        var distinct = Enumerable.Range(0, bytes.Length / 4).Select(i => BitConverter.ToInt32(bytes, i * 4)).Distinct().Count();
        Assert.InRange(distinct, 2, 8);
    }
}
