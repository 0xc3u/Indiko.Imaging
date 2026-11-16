using Indiko.Imaging.Formats.Png;
using Indiko.Imaging.Processing.Quantization;

namespace Indiko.Imaging.Tests;

/// <summary>The PNG encoder writes what the decoder reads back exactly.</summary>
public sealed class PngTests
{
    private static Image Noise(int width, int height, PixelFormat format, int seed)
    {
        var bytes = new byte[width * height * format.BytesPerPixel];
        new Random(seed).NextBytes(bytes);
        using var wrapped = Image.Wrap(bytes, width, height, format);
        return wrapped.Clone();
    }

    private static byte[] Encode(Image image, PngEncoder encoder)
    {
        using var stream = new MemoryStream();
        image.Save(stream, encoder);
        return stream.ToArray();
    }

    private static byte[] Pixels(Image image, ExchangeFormat layout, int frame = 0)
    {
        var bytes = new byte[image.Width * image.Height * Conversion.PixelConverter.BytesPerPixel(layout)];
        image.CopyPixels(bytes, layout, frame);
        return bytes;
    }

    public static TheoryData<PixelFormat, PngFilterChoice, bool> LosslessCases()
    {
        var data = new TheoryData<PixelFormat, PngFilterChoice, bool>();
        PixelFormat[] formats = [PixelFormat.Gray8, PixelFormat.Gray16, PixelFormat.GrayAlpha8, new(ColorModel.GrayAlpha, ComponentType.U16),
            PixelFormat.Rgb8, PixelFormat.Rgb16, PixelFormat.Rgba8, PixelFormat.Rgba16];
        foreach (var format in formats)
        {
            data.Add(format, PngFilterChoice.Adaptive, false);
            data.Add(format, PngFilterChoice.Paeth, true);
        }

        foreach (var filter in Enum.GetValues<PngFilterChoice>())
        {
            data.Add(PixelFormat.Rgb8, filter, false);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(LosslessCases))]
    public void EveryLayoutRoundTripsExactly(PixelFormat format, PngFilterChoice filter, bool interlace)
    {
        using var image = Noise(37, 23, format, format.GetHashCode());
        var png = Encode(image, new PngEncoder { Filter = filter, Interlace = interlace });
        using var decoded = Image.Load(png);

        Assert.Equal(format, decoded.Format);
        var layout = format.Component == ComponentType.U16 ? ExchangeFormat.Rgba16 : ExchangeFormat.Rgba8;
        Assert.Equal(Pixels(image, layout), Pixels(decoded, layout));
    }

    [Fact]
    public void ALargeImageCompressedInParallelSegmentsDecodesExactly()
    {
        using var image = Noise(1500, 1200, PixelFormat.Rgb8, 3);
        var png = Encode(image, new PngEncoder { CompressionLevel = 1 });
        using var decoded = Image.Load(png);
        Assert.Equal(Pixels(image, ExchangeFormat.Rgb8), Pixels(decoded, ExchangeFormat.Rgb8));
    }

    [Theory]
    [InlineData(2, 1)]
    [InlineData(4, 2)]
    [InlineData(16, 4)]
    [InlineData(200, 8)]
    public void APaletteImageUsesTheSmallestDepthAndKeepsItsColours(int colors, int expectedDepth)
    {
        var rgb = new byte[64 * 16 * 3];
        var random = new Random(colors);
        var swatches = Enumerable.Range(0, colors).Select(i => (R: (byte)random.Next(256), G: (byte)random.Next(256), B: (byte)random.Next(256))).ToArray();
        for (var p = 0; p < 64 * 16; p++)
        {
            var c = swatches[p % colors];
            (rgb[p * 3], rgb[p * 3 + 1], rgb[p * 3 + 2]) = (c.R, c.G, c.B);
        }

        using var image = Image.FromPixels(rgb, 64, 16, ExchangeFormat.Rgb8);
        var png = Encode(image, new PngEncoder { ColorType = PngColorType.Palette, Quantizer = new WuQuantizer { Dithering = Dithering.None } });

        Assert.Equal(expectedDepth, png[24]);
        using var decoded = Image.Load(png);
        if (colors <= 16)
        {
            // Few, separated colours each get their own box: exact.
            Assert.Equal(rgb, Pixels(decoded, ExchangeFormat.Rgb8));
        }
    }

    [Fact]
    public void TransparencyInAPaletteIsKept()
    {
        using var image = Image.FromPixels([255, 0, 0, 255, 0, 0, 0, 0, 0, 0, 255, 128, 255, 0, 0, 255], 4, 1, ExchangeFormat.Rgba8);
        var png = Encode(image, new PngEncoder { ColorType = PngColorType.Palette, Quantizer = new WuQuantizer { Dithering = Dithering.None } });
        using var decoded = Image.Load(png);
        var px = Pixels(decoded, ExchangeFormat.Rgba8);

        Assert.Equal(255, px[3]);
        Assert.Equal(0, px[7]);
        Assert.InRange(px[11], 120, 136);
    }

    [Fact]
    public void FramesBecomeAnAnimationAndComeBackAsFrames()
    {
        using var image = Noise(20, 10, PixelFormat.Rgba8, 1);
        image.Frames.Root.Metadata.Duration = TimeSpan.FromMilliseconds(40);
        using (var second = Noise(20, 10, PixelFormat.Rgba8, 2))
        {
            image.Frames.Add(second.Frames.Root.Pixels.Clone(image.Configuration.Allocator), new FrameMetadata { Duration = TimeSpan.FromMilliseconds(80) });
        }

        var png = Encode(image, new PngEncoder());
        using var decoded = Image.Load(png);

        Assert.Equal(2, decoded.Frames.Count);
        Assert.Equal(Pixels(image, ExchangeFormat.Rgba8, 1), Pixels(decoded, ExchangeFormat.Rgba8, 1));
        Assert.Equal(TimeSpan.FromMilliseconds(80), decoded.Frames[1].Metadata.Duration);
    }

    [Fact]
    public void MetadataSurvivesARoundTrip()
    {
        using var image = Noise(8, 8, PixelFormat.Rgb8, 5);
        image.Metadata.Exif = [0x49, 0x49, 0x2A, 0x00, 8, 0, 0, 0, 0, 0];
        image.Metadata.Icc = Enumerable.Range(0, 3000).Select(i => (byte)i).ToArray();
        image.Metadata.Xmp = System.Text.Encoding.UTF8.GetBytes("<x:xmpmeta xmlns:x='adobe:ns:meta/'/>" + new string(' ', 2000));
        image.Metadata.Resolution = new Resolution(300, 300, ResolutionUnit.PerInch);

        var png = Encode(image, new PngEncoder());
        using var decoded = Image.Load(png);

        Assert.Equal(image.Metadata.Exif, decoded.Metadata.Exif);
        Assert.Equal(image.Metadata.Icc, decoded.Metadata.Icc);
        Assert.Equal(image.Metadata.Xmp, decoded.Metadata.Xmp);
        Assert.InRange(decoded.Metadata.Resolution.PerInch!.Value.Horizontal, 299.9, 300.1);

        var bare = Encode(image, new PngEncoder { SkipMetadata = true });
        using var decodedBare = Image.Load(bare);
        Assert.Null(decodedBare.Metadata.Icc);
        Assert.True(bare.Length < png.Length);
    }

    [Fact]
    public void ADamagedChunkFailsOnlyWhenIntegrityIsStrict()
    {
        using var image = Noise(16, 16, PixelFormat.Rgb8, 9);
        image.Metadata.Exif = [1, 2, 3, 4];
        var png = Encode(image, new PngEncoder());

        // Flip a byte inside the eXIf chunk's data: its CRC no longer matches.
        var index = png.AsSpan().IndexOf("eXIf"u8) + 5;
        png[index] ^= 0xFF;

        Assert.Throws<InvalidImageContentException>(() => Image.Load(png, new LoadOptions { Integrity = DecodeIntegrity.Strict }));
        using var tolerated = Image.Load(png);
        Assert.Equal(new Size(16, 16), tolerated.Size);
    }
}
