using Indiko.Imaging.Processing;

namespace Indiko.Imaging.Tests;

/// <summary>The planner fuses point steps without changing what they mean.</summary>
public sealed class ProcessingTests
{
    private static Image Gradient(PixelFormat format, int width = 256, int height = 3)
    {
        var bytes = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var o = (y * width + x) * 4;
                bytes[o] = (byte)x;
                bytes[o + 1] = (byte)(255 - x);
                bytes[o + 2] = (byte)(x * 7);
                bytes[o + 3] = (byte)(x ^ 0x5A);
            }
        }

        using var rgba = Image.FromPixels(bytes, width, height, ExchangeFormat.Rgba8);
        return rgba.ConvertTo(format);
    }

    private static byte[] Rgba(Image image)
    {
        var bytes = new byte[image.Width * image.Height * 4];
        image.CopyPixels(bytes, ExchangeFormat.Rgba8);
        return bytes;
    }

    [Fact]
    public void DeriveLeavesTheSourceUntouchedAndApplyChangesIt()
    {
        using var image = Gradient(PixelFormat.Rgba8);
        var before = Rgba(image);

        using var derived = image.Derive(p => p.Invert());
        Assert.Equal(before, Rgba(image));
        Assert.NotEqual(before, Rgba(derived));

        image.Apply(p => p.Invert());
        Assert.Equal(Rgba(derived), Rgba(image));
    }

    [Fact]
    public void DeriveWithNoStepsIsACopy()
    {
        using var image = Gradient(PixelFormat.Rgba8);
        using var copy = image.Derive(_ => { });
        image.Apply(p => p.Invert());
        Assert.NotEqual(Rgba(image), Rgba(copy));
    }

    [Fact]
    public void InvertingTwiceRestoresEveryByteAndAlphaIsNeverTouched()
    {
        using var image = Gradient(PixelFormat.Rgba8);
        var before = Rgba(image);

        using var once = image.Derive(p => p.Invert());
        using var twice = image.Derive(p => p.Invert().Invert());

        Assert.Equal(before, Rgba(twice));
        var inverted = Rgba(once);
        for (var i = 0; i < before.Length; i++)
        {
            Assert.Equal(i % 4 == 3 ? before[i] : 255 - before[i], inverted[i]);
        }
    }

    [Theory]
    [InlineData(1.2f, 1.2f)]
    [InlineData(0.7f, 1.5f)]
    [InlineData(1.0f, 0.0f)]
    public void FusedCurvesEqualTheirDefinitionsWithClampingBetweenSteps(float brightness, float contrast)
    {
        using var image = Gradient(PixelFormat.Rgba8);
        var before = Rgba(image);
        using var result = image.Derive(p => p.Brightness(brightness).Contrast(contrast));
        var after = Rgba(result);

        for (var i = 0; i < before.Length; i++)
        {
            if (i % 4 == 3)
            {
                Assert.Equal(before[i], after[i]);
                continue;
            }

            var v = Math.Clamp(before[i] / 255f * brightness, 0, 1);
            v = Math.Clamp((v - 0.5f) * contrast + 0.5f, 0, 1);
            Assert.Equal((byte)(v * 255 + 0.5f), after[i]);
        }
    }

    [Fact]
    public void GrayscaleMakesChannelsEqualByBt709()
    {
        using var image = Image.FromPixels([255, 0, 0, 200, 0, 255, 0, 255], 2, 1, ExchangeFormat.Rgba8);
        image.Apply(p => p.Grayscale());
        var px = Rgba(image);

        Assert.Equal([54, 54, 54, 200], px[..4]);
        Assert.Equal([182, 182, 182, 255], px[4..]);
    }

    public static TheoryData<PixelFormat> Storages => new()
    {
        PixelFormat.Rgba8, PixelFormat.Rgb8, PixelFormat.Gray8, PixelFormat.GrayAlpha8, PixelFormat.Rgba16,
        PixelFormat.RgbaF16, PixelFormat.RgbaF32, PixelFormat.Rgba8Premultiplied, PixelFormat.RgbaF32Premultiplied,
    };

    [Theory]
    [MemberData(nameof(Storages))]
    public void TheSameChainGivesTheSameResultInEveryStorage(PixelFormat format)
    {
        // Grey first: a grey storage holds only luma, so steps before greyscale would see
        // different input in grey and colour storages by construction.
        static void Chain(ProcessingBuilder p) => p.Grayscale().Brightness(1.1f).Contrast(1.3f).Invert(0.5f);

        using var reference = Gradient(PixelFormat.RgbaF32);
        using var expected = reference.Derive(Chain);
        using var image = Gradient(format);
        using var actual = image.Derive(Chain);

        Assert.Equal(format, actual.Format);
        using var expectedInFormat = expected.ConvertTo(format);

        // Premultiplied storages are compared premultiplied: unpremultiplying would amplify the
        // rounding of colour where alpha is small, which is a property of the storage, not of processing.
        var layout = format.Premultiplied ? ExchangeFormat.Rgba8Premultiplied : ExchangeFormat.Rgba8;
        var e = new byte[image.Width * image.Height * 4];
        var a = new byte[e.Length];
        expectedInFormat.CopyPixels(e, layout);
        actual.CopyPixels(a, layout);

        for (var i = 0; i < e.Length; i++)
        {
            Assert.True(Math.Abs(e[i] - a[i]) <= 2, $"{format} byte {i}: expected {e[i]}, got {a[i]}");
        }
    }

    [Fact]
    public void ConsecutiveCurvesAndMatricesFuseIntoFewStages()
    {
        var builder = (ProcessingBuilder)Activator.CreateInstance(typeof(ProcessingBuilder), nonPublic: true)!;
        builder.Brightness(1.1f).Contrast(1.2f).Grayscale().Grayscale(LumaWeights.Bt601).Invert().ConvertTo(PixelFormat.Rgb8).Invert();

        var passes = Planner.Plan(builder.Steps);

        Assert.Collection(passes,
            p => Assert.IsType<PointPass>(p),
            p => Assert.IsType<ConvertPass>(p),
            p => Assert.IsType<PointPass>(p));
    }

    [Fact]
    public void ALargeImageIsProcessedInParallelBandsWithTheSameResult()
    {
        using var large = Gradient(PixelFormat.Rgba8, 256, 600);
        var serialConfiguration = new ImagingConfiguration { MaxDegreeOfParallelism = 1 };
        using var serialSource = Image.FromPixels(Rgba(large), 256, 600, ExchangeFormat.Rgba8, configuration: serialConfiguration);

        using var parallel = large.Derive(p => p.Contrast(1.4f).Grayscale());
        using var serial = serialSource.Derive(p => p.Contrast(1.4f).Grayscale());

        Assert.Equal(Rgba(serial), Rgba(parallel));
    }
}
