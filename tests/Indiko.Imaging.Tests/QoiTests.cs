using System.Buffers.Binary;
using Indiko.Imaging.Benchmarks;
using Indiko.Imaging.Formats;
using Indiko.Imaging.Formats.Qoi;

namespace Indiko.Imaging.Tests;

/// <summary>The QOI codec, against hand-built streams (the QOI specification 1.0).</summary>
public sealed class QoiTests
{
    private static readonly byte[] End = [0, 0, 0, 0, 0, 0, 0, 1];

    /// <summary>A QOI file: header, the given ops, and the end marker unless another is given.</summary>
    private static byte[] Qoi(int width, int height, int channels, byte[] ops, byte[]? end = null, int colorSpace = 0)
    {
        var header = new byte[14];
        "qoif"u8.CopyTo(header);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(4), (uint)width);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(8), (uint)height);
        header[12] = (byte)channels;
        header[13] = (byte)colorSpace;
        return [.. header, .. ops, .. end ?? End];
    }

    private static byte[] Rgba(Image image)
    {
        var pixels = new byte[image.Width * image.Height * 4];
        image.CopyPixels(pixels, ExchangeFormat.Rgba8);
        return pixels;
    }

    private static int Hash(int r, int g, int b, int a) => (r * 3 + g * 5 + b * 7 + a * 11) % 64;

    /// <summary>One op of every kind, each chosen as an encoder following the specification would.</summary>
    private static readonly byte[] EveryOp =
    [
        0xFE, 10, 20, 30,  // RGB: (10, 20, 30, 255)
        0x47,              // DIFF -2, -1, +1: (8, 19, 31, 255)
        0xA5, 0x5A,        // LUMA dg +5, dr-dg -3, db-dg +2: (10, 24, 38, 255)
        0xFF, 1, 2, 3, 4,  // RGBA: (1, 2, 3, 4)
        0x09,              // INDEX 9: (10, 20, 30, 255), whose hash is 9
        0xC2,              // RUN 3
    ];

    private static readonly byte[] EveryOpPixels =
    [
        10, 20, 30, 255,
        8, 19, 31, 255,
        10, 24, 38, 255,
        1, 2, 3, 4,
        10, 20, 30, 255,
        10, 20, 30, 255,
        10, 20, 30, 255,
        10, 20, 30, 255,
    ];

    [Fact]
    public void EveryOpDecodes()
    {
        Assert.Equal(9, Hash(10, 20, 30, 255));
        using var image = Image.Load(Qoi(4, 2, 4, EveryOp));
        Assert.Equal(PixelFormat.Rgba8, image.Format);
        Assert.Equal(EveryOpPixels, Rgba(image));
        Assert.Same(ImageFormats.Qoi, image.Metadata.SourceFormat);
    }

    [Fact]
    public void ThreeChannelsDecodeToRgb8AndIgnoreAlpha()
    {
        using var image = Image.Load(Qoi(4, 2, 3, EveryOp));
        Assert.Equal(PixelFormat.Rgb8, image.Format);
        var rgb = new byte[4 * 2 * 3];
        image.CopyPixels(rgb, ExchangeFormat.Rgb8);
        Assert.Equal(EveryOpPixels.Chunk(4).SelectMany(p => p[..3]).ToArray(), rgb);
    }

    [Fact]
    public void TheEncoderWritesTheSameOpsTheSpecificationDescribes()
    {
        using var image = Image.FromPixels(EveryOpPixels, 4, 2, ExchangeFormat.Rgba8);
        using var stream = new MemoryStream();
        image.Save(stream, new QoiEncoder());
        Assert.Equal(Qoi(4, 2, 4, EveryOp), stream.ToArray());
    }

    [Fact]
    public void DiffAndLumaWrapAround()
    {
        // From (0, 0, 0, 255): DIFF -2, -2, -2 gives 254; LUMA dg -32, dr-dg +7, db-dg -8 from there.
        byte[] ops = [0x40, 0x80, 0xF0];
        using var image = Image.Load(Qoi(2, 1, 4, ops));
        Assert.Equal([254, 254, 254, 255, (byte)(254 - 25), (byte)(254 - 32), (byte)(254 - 40), 255], Rgba(image));

        using var stream = new MemoryStream();
        image.Save(stream, new QoiEncoder());
        Assert.Equal(Qoi(2, 1, 4, ops), stream.ToArray());
    }

    [Fact]
    public void TheLongestRunIs62AndTheTagsAboveAreNotRuns()
    {
        // RGB, RUN 62 (0xFD), RUN 7: 70 pixels.
        byte[] ops = [0xFE, 100, 6, 200, 0xFD, 0xC6];
        using var image = Image.Load(Qoi(70, 1, 3, ops));
        Assert.Equal(Enumerable.Repeat(new byte[] { 100, 6, 200, 255 }, 70).SelectMany(p => p).ToArray(), Rgba(image));

        using var stream = new MemoryStream();
        image.Save(stream, new QoiEncoder());
        Assert.Equal(Qoi(70, 1, 3, ops), stream.ToArray());
    }

    [Fact]
    public void ARunCrossesRowsAndEndsAtTheLastPixel()
    {
        byte[] ops = [0xFE, 9, 80, 7, 0xC4];
        using var image = Image.Load(Qoi(3, 2, 3, ops));
        Assert.Equal(Enumerable.Repeat(new byte[] { 9, 80, 7, 255 }, 6).SelectMany(p => p).ToArray(), Rgba(image));

        using var stream = new MemoryStream();
        image.Save(stream, new QoiEncoder());
        Assert.Equal(Qoi(3, 2, 3, ops), stream.ToArray());
    }

    [Fact]
    public void ARunIndexesThePixelItRepeats()
    {
        // The starting pixel (0, 0, 0, 255) is seen through a run, so INDEX 53 finds it later.
        Assert.Equal(53, Hash(0, 0, 0, 255));
        byte[] ops = [0xC0, 0xFE, 1, 1, 1, 0x35];
        using var image = Image.Load(Qoi(3, 1, 4, ops));
        Assert.Equal([0, 0, 0, 255, 1, 1, 1, 255, 0, 0, 0, 255], Rgba(image));
    }

    [Fact]
    public void AnUnsetIndexEntryIsTransparentBlack()
    {
        using var image = Image.Load(Qoi(1, 1, 4, [0x05]));
        Assert.Equal([0, 0, 0, 0], Rgba(image));
    }

    [Fact]
    public void AWrongEndMarkerIsDamageOnlyWhenStrict()
    {
        var file = Qoi(4, 2, 4, EveryOp, end: [0, 0, 0, 0, 0, 0, 0, 2]);
        Assert.Throws<InvalidImageContentException>(() => Image.Load(file, new LoadOptions { Integrity = DecodeIntegrity.Strict }));
        using var image = Image.Load(file);
        Assert.Equal(EveryOpPixels, Rgba(image));
    }

    [Theory]
    [InlineData(3)] // inside RGB
    [InlineData(6)] // inside LUMA
    [InlineData(9)] // inside RGBA
    [InlineData(13)] // before the run
    public void TruncatedDataFailsUnlessDamageIsTolerated(int keep)
    {
        var file = Qoi(4, 2, 4, EveryOp[..keep], end: []);
        Assert.Throws<InvalidImageContentException>(() => Image.Load(file, new LoadOptions { Integrity = DecodeIntegrity.Strict }));
        Assert.Throws<InvalidImageContentException>(() => Image.Load(file));

        using var partial = Image.Load(file, new LoadOptions { Integrity = DecodeIntegrity.TolerateImageData });
        var pixels = Rgba(partial);
        var complete = keep switch { 3 => 0, 6 => 2, 9 => 3, _ => 5 };
        Assert.Equal(EveryOpPixels[..(complete * 4)], pixels[..(complete * 4)]);
        Assert.All(pixels[(complete * 4)..].Chunk(4), p => Assert.Equal(0, p[0] | p[1] | p[2]));
    }

    [Fact]
    public void PixelsBeyondTheDataAreMissingEvenWithTheEndMarker()
    {
        var file = Qoi(4, 4, 4, EveryOp);
        Assert.Throws<InvalidImageContentException>(() => Image.Load(file));
        using var partial = Image.Load(file, new LoadOptions { Integrity = DecodeIntegrity.TolerateImageData });
        Assert.Equal(EveryOpPixels, Rgba(partial)[..32]);
        Assert.All(Rgba(partial)[32..], v => Assert.Equal(0, v));
    }

    [Theory]
    [InlineData("716F696600000000000000010300")] // zero width
    [InlineData("716F696600000001000000010500")] // five channels
    public void AnInvalidHeaderIsRejected(string hex)
    {
        var file = Convert.FromHexString(hex).Concat(End).ToArray();
        Assert.ThrowsAny<Exception>(() => Image.Load(file));
    }

    // ---------------- encoding ----------------

    /// <summary>Noise with runs, repeats from far back, small steps and alpha changes: every op.</summary>
    private static byte[] Mixed(int width, int height, bool alpha)
    {
        var random = new Random(3);
        var pixels = new byte[width * height * 4];
        var palette = new byte[16 * 4];
        random.NextBytes(palette);
        for (var i = 0; i < width * height; i++)
        {
            var p = pixels.AsSpan(i * 4, 4);
            var kind = random.Next(6);
            if (i > 0 && kind == 0)
            {
                pixels.AsSpan((i - 1) * 4, 4).CopyTo(p);
            }
            else if (kind == 1)
            {
                palette.AsSpan(random.Next(16) * 4, 4).CopyTo(p);
            }
            else if (i > 0 && kind <= 3)
            {
                var step = kind == 2 ? 2 : 20;
                for (var c = 0; c < 3; c++)
                {
                    p[c] = (byte)(pixels[(i - 1) * 4 + c] + random.Next(-step, step));
                }

                p[3] = pixels[(i - 1) * 4 + 3];
            }
            else
            {
                random.NextBytes(p);
            }

            if (!alpha)
            {
                p[3] = 255;
            }
        }

        // Long runs too, over row ends.
        if (pixels.Length >= 4 * 160)
        {
            pixels.AsSpan(4 * 10, 4 * 150).Fill(77);
        }

        if (!alpha)
        {
            for (var i = 3; i < pixels.Length; i += 4)
            {
                pixels[i] = 255;
            }
        }

        return pixels;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void EncodingRoundTripsExactly(bool alpha)
    {
        foreach (var (width, height) in new[] { (1, 1), (37, 11), (640, 480) })
        {
            var pixels = Mixed(width, height, alpha);
            using var image = alpha
                ? Image.FromPixels(pixels, width, height, ExchangeFormat.Rgba8)
                : Image.FromPixels(pixels.Chunk(4).SelectMany(p => p[..3]).ToArray(), width, height, ExchangeFormat.Rgb8);
            using var stream = new MemoryStream();
            image.Save(stream, ImageFormats.Qoi.CreateEncoder()!);
            var file = stream.ToArray();
            Assert.Equal(alpha ? 4 : 3, file[12]);
            Assert.Equal(End, file[^8..]);

            using var decoded = Image.Load(file);
            Assert.Equal(image.Format, decoded.Format);
            Assert.Equal(pixels, Rgba(decoded));
            Assert.Equal(image.Format, Image.Identify(file).PixelFormat);
        }
    }

    [Fact]
    public void TheChannelCountCanBeForced()
    {
        var pixels = Mixed(20, 5, alpha: true);
        using var image = Image.FromPixels(pixels, 20, 5, ExchangeFormat.Rgba8);

        using var rgb = new MemoryStream();
        image.Save(rgb, new QoiEncoder { Channels = QoiChannels.Rgb });
        Assert.Equal(3, rgb.ToArray()[12]);
        using var opaque = Image.Load(rgb.ToArray());
        Assert.Equal(PixelFormat.Rgb8, opaque.Format);
        var expected = pixels.ToArray();
        for (var i = 3; i < expected.Length; i += 4)
        {
            expected[i] = 255;
        }

        Assert.Equal(expected, Rgba(opaque));

        using var noAlpha = Image.FromPixels(new byte[] { 1, 2, 3, 4, 5, 6 }, 2, 1, ExchangeFormat.Rgb8);
        using var rgba = new MemoryStream();
        noAlpha.Save(rgba, new QoiEncoder { Channels = QoiChannels.Rgba });
        Assert.Equal(4, rgba.ToArray()[12]);
        using var decoded = Image.Load(rgba.ToArray());
        Assert.Equal(PixelFormat.Rgba8, decoded.Format);
        Assert.Equal([1, 2, 3, 255, 4, 5, 6, 255], Rgba(decoded));
    }

    [Fact]
    public void OtherStoragesAreConvertedOnTheWayIn()
    {
        using var grey = Image.FromPixels(new byte[] { 0, 100, 200 }, 3, 1, ExchangeFormat.Gray8);
        using var stream = new MemoryStream();
        grey.Save(stream, new QoiEncoder());
        using var decoded = Image.Load(stream.ToArray());
        Assert.Equal(PixelFormat.Rgb8, decoded.Format);
        Assert.Equal([0, 0, 0, 255, 100, 100, 100, 255, 200, 200, 200, 255], Rgba(decoded));
    }

    [Theory]
    [InlineData(QoiColorSpace.Srgb)]
    [InlineData(QoiColorSpace.Linear)]
    public void TheColourSpaceByteRoundTripsThroughTheEncoderOption(QoiColorSpace space)
    {
        var original = Qoi(4, 2, 4, EveryOp, colorSpace: (int)space);
        Assert.Equal(space, QoiEncoder.ColorSpaceOf(original));

        using var image = Image.Load(original);
        using var stream = new MemoryStream();
        image.Save(stream, new QoiEncoder { ColorSpace = QoiEncoder.ColorSpaceOf(original) ?? QoiColorSpace.Srgb });
        Assert.Equal(original, stream.ToArray());
    }

    [Fact]
    public void ColorSpaceOfRejectsWhatIsNotQoi()
    {
        Assert.Null(QoiEncoder.ColorSpaceOf("qoif"u8));
        Assert.Null(QoiEncoder.ColorSpaceOf(new byte[14]));
        Assert.Throws<InvalidOperationException>(() => Image.Create(1, 1, PixelFormat.Rgb8).Save(new MemoryStream(), new QoiEncoder { ColorSpace = (QoiColorSpace)2 }));
    }

    [Fact]
    public void TheFormatEncodesAndDecodes()
    {
        Assert.True(ImageFormats.Qoi.CanDecode);
        Assert.True(ImageFormats.Qoi.CanEncode);
        Assert.IsType<QoiEncoder>(ImageFormats.Qoi.CreateEncoder());
    }

    [Fact]
    public void ReEncodingTheCorpusFileReproducesItByteForByte()
    {
        // The corpus file comes from an established encoder that follows the specification's
        // encoding order; an encoder doing the same writes the identical stream.
        var corpus = BenchEnvironment.Corpus;
        Assert.SkipUnless(File.Exists(Path.Combine(corpus.Folder, "photo-3mp.qoi")), "The corpus has not been generated.");
        var original = corpus.Read("photo-3mp.qoi");
        using var image = Image.Load(original);
        using var stream = new MemoryStream();
        image.Save(stream, new QoiEncoder { ColorSpace = QoiEncoder.ColorSpaceOf(original)!.Value });
        Assert.Equal(original, stream.ToArray());
    }
}
