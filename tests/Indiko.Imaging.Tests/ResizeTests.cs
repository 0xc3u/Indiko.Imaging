using Indiko.Imaging.Processing;

namespace Indiko.Imaging.Tests;

/// <summary>Resampling keeps what it must keep and puts the picture where it was asked to.</summary>
public sealed class ResizeTests
{
    private static byte[] Rgba(Image image)
    {
        var bytes = new byte[image.Width * image.Height * 4];
        image.CopyPixels(bytes, ExchangeFormat.Rgba8);
        return bytes;
    }

    public static TheoryData<string, int, int> FiltersAndSizes()
    {
        var data = new TheoryData<string, int, int>();
        foreach (var filter in Resampler.All)
        {
            data.Add(filter.Name, 13, 7);   // down
            data.Add(filter.Name, 101, 67); // up
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(FiltersAndSizes))]
    public void AFlatColourStaysFlatWithEveryFilter(string filterName, int width, int height)
    {
        var filter = Resampler.All.Single(f => f.Name == filterName);
        using var image = Image.Create(40, 30, PixelFormat.Rgba8, new RgbaF(0.2f, 0.6f, 0.9f, 0.5f));
        using var resized = image.Derive(p => p.Resize(width, height, filter));

        Assert.Equal(new Size(width, height), resized.Size);
        var expected = Rgba(image)[..4];
        var actual = Rgba(resized);
        for (var i = 0; i < actual.Length; i++)
        {
            Assert.InRange(actual[i], expected[i % 4] - 1, expected[i % 4] + 1);
        }
    }

    [Theory]
    [InlineData(ColorModel.Rgb, ComponentType.U8)]
    [InlineData(ColorModel.Gray, ComponentType.U16)]
    [InlineData(ColorModel.Rgba, ComponentType.F32)]
    [InlineData(ColorModel.GrayAlpha, ComponentType.U8)]
    public void EveryStorageResamplesAndKeepsItsFormat(ColorModel model, ComponentType component)
    {
        var format = new PixelFormat(model, component);
        using var image = Image.Create(64, 48, format, new RgbaF(0.5f, 0.5f, 0.5f, 1));
        using var resized = image.Derive(p => p.Resize(20, 15, Resampler.Lanczos3));

        Assert.Equal(format, resized.Format);
        Assert.All(Rgba(resized).Where((_, i) => i % 4 != 3), b => Assert.InRange(b, 127, 129));
    }

    [Fact]
    public void BoxAveragesExactBlocksWhenTheFactorIsWhole()
    {
        var gray = new byte[8 * 2];
        for (var i = 0; i < gray.Length; i++)
        {
            gray[i] = (byte)(i * 10);
        }

        using var image = Image.FromPixels(gray, 8, 2, ExchangeFormat.Gray8);
        using var resized = image.Derive(p => p.Resize(4, 1, Resampler.Box));
        var result = new byte[4];
        resized.CopyPixels(result, ExchangeFormat.Gray8);

        // Each output pixel is the mean of a 2×2 block: (0 + 10 + 80 + 90) / 4 = 45, and so on.
        Assert.Equal([45, 65, 85, 105], result);
    }

    [Fact]
    public void NearestNeighbourPicksSourcePixelsExactly()
    {
        var gray = Enumerable.Range(0, 16).Select(i => (byte)(i * 16)).ToArray();
        using var image = Image.FromPixels(gray, 4, 4, ExchangeFormat.Gray8);
        using var doubled = image.Derive(p => p.Resize(8, 8, Resampler.NearestNeighbor));
        var result = new byte[64];
        doubled.CopyPixels(result, ExchangeFormat.Gray8);

        for (var y = 0; y < 8; y++)
        {
            for (var x = 0; x < 8; x++)
            {
                Assert.Equal(gray[(y / 2) * 4 + x / 2], result[y * 8 + x]);
            }
        }
    }

    [Fact]
    public void LinearLightAveragesLightNotCodeValues()
    {
        // A fine black-and-white checker reduced to one pixel: half the light, which is code
        // value 188 in sRGB, not the 128 a code-value average gives.
        using var checker = Image.FromPixels([0, 255, 255, 0], 2, 2, ExchangeFormat.Gray8);
        using var encoded = checker.Derive(p => p.Resize(1, 1, Resampler.Box));
        using var linear = checker.Derive(p => p.Resize(new ResizeOptions { Size = new Size(1, 1), Resampler = Resampler.Box, Linear = true }));

        var a = new byte[1];
        var b = new byte[1];
        encoded.CopyPixels(a, ExchangeFormat.Gray8);
        linear.CopyPixels(b, ExchangeFormat.Gray8);
        Assert.InRange(a[0], 127, 128);
        Assert.InRange(b[0], 187, 189);
    }

    [Fact]
    public void TransparentPixelsDoNotBleedTheirColour()
    {
        // Invisible red next to opaque blue: the blend must stay blue.
        using var image = Image.FromPixels([255, 0, 0, 0, 0, 0, 255, 255], 2, 1, ExchangeFormat.Rgba8);
        using var resized = image.Derive(p => p.Resize(1, 1, Resampler.Box));
        var px = Rgba(resized);

        Assert.Equal(0, px[0]);
        Assert.Equal(255, px[2]);
        Assert.InRange(px[3], 127, 128);
    }

    [Theory]
    [InlineData(FitMode.Stretch, 100, 100, 100, 100)]
    [InlineData(FitMode.Max, 100, 100, 100, 50)]
    [InlineData(FitMode.Min, 100, 100, 200, 100)]
    [InlineData(FitMode.Pad, 100, 100, 100, 100)]
    [InlineData(FitMode.Crop, 100, 100, 100, 100)]
    [InlineData(FitMode.BoxPad, 500, 500, 500, 500)]
    public void EachFitModeProducesItsSize(FitMode mode, int tw, int th, int ew, int eh)
    {
        using var image = Image.Create(200, 100, PixelFormat.Rgb8);
        using var resized = image.Derive(p => p.Resize(new ResizeOptions { Size = new Size(tw, th), Mode = mode }));
        Assert.Equal(new Size(ew, eh), resized.Size);
    }

    [Fact]
    public void PaddingSitsAtTheAnchorInThePadColour()
    {
        using var image = Image.Create(200, 100, PixelFormat.Rgba8, new RgbaF(0, 0, 1, 1));
        using var padded = image.Derive(p => p.Resize(new ResizeOptions
        {
            Size = new Size(100, 100),
            Mode = FitMode.Pad,
            Anchor = Anchor.Top,
            PadColor = new RgbaF(1, 0, 0, 1),
        }));

        var row0 = padded.Frames.Root.GetRow<Rgba8>(0);
        var row99 = padded.Frames.Root.GetRow<Rgba8>(99);
        Assert.Equal(new Rgba8(0, 0, 255, 255), row0[50]);
        Assert.Equal(new Rgba8(255, 0, 0, 255), row99[50]);
    }

    [Fact]
    public void AZeroDimensionFollowsTheAspectRatio()
    {
        using var image = Image.Create(400, 300, PixelFormat.Rgb8);
        using var resized = image.Derive(p => p.Resize(200, 0));
        Assert.Equal(new Size(200, 150), resized.Size);
    }

    [Fact]
    public void CropKeepsTheRequestedCentre()
    {
        // Black left of x = 60, white from there; a square crop around the right quarter (x 100..200)
        // shows only white, even counting the filter reaching a few pixels beyond the crop window.
        var gray = new byte[200 * 100];
        for (var y = 0; y < 100; y++)
        {
            for (var x = 60; x < 200; x++)
            {
                gray[y * 200 + x] = 255;
            }
        }

        using var image = Image.FromPixels(gray, 200, 100, ExchangeFormat.Gray8);
        using var cropped = image.Derive(p => p.Resize(new ResizeOptions { Size = new Size(50, 50), Mode = FitMode.Crop, Center = (0.75f, 0.5f) }));
        var result = new byte[50 * 50];
        cropped.CopyPixels(result, ExchangeFormat.Gray8);
        Assert.All(result, b => Assert.Equal(255, b));
    }
}
