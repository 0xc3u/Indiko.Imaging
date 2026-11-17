using Indiko.Imaging.Benchmarks;
using Indiko.Imaging.Formats;
using Indiko.Imaging.Formats.Netpbm;

namespace Indiko.Imaging.Tests;

/// <summary>Detection, identification and the Netpbm codec.</summary>
public sealed class FormatTests
{
    public static TheoryData<string, string> Signatures => new()
    {
        { "FFD8FFE0", "JPEG" },
        { "89504E470D0A1A0A", "PNG" },
        { "474946383961", "GIF" },
        { "474946383761", "GIF" },
        { "52494646000000005745425056503820", "WebP" },
        { "49492A00", "TIFF" },
        { "4D4D002A", "TIFF" },
        { "424D000000000000000000000000280000000000", "BMP" },
        { "716F69660000000100000001030000", "QOI" },
        { "50360A", "Netpbm" },
        { "50310A", "Netpbm" },
        { "00000100010010100000010020000000000016000000", "ICO" },
        { "00000200010010100000010020000000000016000000", "CUR" },
        { "524946460000000041434F4E", "ANI" },
        { "762F3101", "OpenEXR" },
        { "000002000000000000000000020002001800", "TGA" },
    };

    [Theory]
    [MemberData(nameof(Signatures))]
    public void EachFormatIsRecognisedByItsContent(string hex, string expected)
    {
        Assert.Equal(expected, Image.DetectFormat(Convert.FromHexString(hex))?.Name);
    }

    [Theory]
    [InlineData("")]
    [InlineData("00")]
    [InlineData("504B0304")] // a zip archive
    [InlineData("3C3F786D6C")] // XML
    public void ContentOfNoKnownFormatIsNotClaimed(string hex)
    {
        Assert.Null(Image.DetectFormat(Convert.FromHexString(hex)));
        Assert.Throws<UnknownImageFormatException>(() => Image.Load(Convert.FromHexString(hex.PadRight(40, '0'))));
    }

    [Fact]
    public void AFormatWithASignatureIsAlwaysTriedBeforeAWeakMatch()
    {
        var formats = ImagingConfiguration.Default.Formats.Formats;
        Assert.Same(ImageFormats.Tga, formats[^1]);
    }

    [Fact]
    public void AnUnimplementedDecoderSaysSoInsteadOfFailingOtherwise()
    {
        // A format that is detected but has no decoder.
        var registry = FormatRegistry.CreateDefault();
        registry.Add(new DetectOnlyFormat());
        var options = new LoadOptions { Configuration = new ImagingConfiguration { Formats = registry } };
        Assert.Throws<ImageFormatNotSupportedException>(() => Image.Load("DETECTONLY"u8.ToArray(), options));
    }

    private sealed class DetectOnlyFormat : ImageFormat
    {
        public override string Name => "DetectOnly";

        public override IReadOnlyList<string> MimeTypes { get; } = ["image/x-detect-only"];

        public override IReadOnlyList<string> Extensions { get; } = ["detectonly"];

        public override int HeaderSize => 10;

        public override bool IsMatch(ReadOnlySpan<byte> header) => header.StartsWith("DETECTONLY"u8);
    }

    [Fact]
    public void APngHeaderIsIdentified()
    {
        var png = Convert.FromHexString("89504E470D0A1A0A0000000D4948445200000280000001E0100600000000000000" + "0000000049454E44AE426082");
        var info = Image.Identify(png);

        Assert.Same(ImageFormats.Png, info.Format);
        Assert.Equal(new Size(640, 480), info.Size);
        Assert.Equal(PixelFormat.Rgba16, info.PixelFormat);
        Assert.Equal(64, info.BitsPerPixel);
    }

    [Fact]
    public void ATruncatedHeaderIsMalformedContent()
    {
        var png = Convert.FromHexString("89504E470D0A1A0A0000000D49484452000002");
        Assert.Throws<InvalidImageContentException>(() => Image.Identify(png));
    }

    public static TheoryData<NetpbmEncoding, NetpbmColor, PixelFormat> NetpbmVariants => new()
    {
        { NetpbmEncoding.Binary, NetpbmColor.Rgb, PixelFormat.Rgb8 },
        { NetpbmEncoding.Binary, NetpbmColor.Rgb, PixelFormat.Rgb16 },
        { NetpbmEncoding.Binary, NetpbmColor.Grayscale, PixelFormat.Gray8 },
        { NetpbmEncoding.Binary, NetpbmColor.Grayscale, PixelFormat.Gray16 },
        { NetpbmEncoding.Plain, NetpbmColor.Rgb, PixelFormat.Rgb8 },
        { NetpbmEncoding.Plain, NetpbmColor.Grayscale, PixelFormat.Gray16 },
    };

    [Theory]
    [MemberData(nameof(NetpbmVariants))]
    public void NetpbmRoundTripsExactly(NetpbmEncoding encoding, NetpbmColor color, PixelFormat format)
    {
        var bytes = new byte[33 * 7 * format.BytesPerPixel];
        new Random(7).NextBytes(bytes);
        using var image = Image.Wrap(bytes, 33, 7, format);

        using var stream = new MemoryStream();
        image.Save(stream, new NetpbmEncoder { Encoding = encoding, Color = color });
        using var decoded = Image.Load(stream.ToArray());

        Assert.Equal(format, decoded.Format);
        var copy = new byte[bytes.Length];
        decoded.CopyPixels(copy, PixelConverterExchange(format));
        Assert.Equal(bytes, copy);
        Assert.Equal(new Size(33, 7), Image.Identify(stream.ToArray()).Size);
    }

    private static ExchangeFormat PixelConverterExchange(PixelFormat format) =>
        format == PixelFormat.Rgb8 ? ExchangeFormat.Rgb8
        : format == PixelFormat.Rgb16 ? ExchangeFormat.Rgb16
        : format == PixelFormat.Gray8 ? ExchangeFormat.Gray8
        : ExchangeFormat.Gray16;

    [Theory]
    [InlineData(NetpbmEncoding.Binary)]
    [InlineData(NetpbmEncoding.Plain)]
    public void BlackAndWhiteIsThresholdedAndOneIsBlack(NetpbmEncoding encoding)
    {
        using var image = Image.FromPixels([0, 127, 128, 255, 10, 200, 90, 250, 1], 9, 1, ExchangeFormat.Gray8);
        using var stream = new MemoryStream();
        image.Save(stream, new NetpbmEncoder { Encoding = encoding, Color = NetpbmColor.BlackAndWhite });
        using var decoded = Image.Load(stream.ToArray());

        var gray = new byte[9];
        decoded.CopyPixels(gray, ExchangeFormat.Gray8);
        Assert.Equal([0, 0, 255, 255, 0, 255, 0, 255, 0], gray);
    }

    [Fact]
    public void PlainNetpbmToleratesCommentsAndScalesItsMaximum()
    {
        var text = "P2\n# a comment\n3 1 # trailing\n15\n0 15 # mid-line comment\n 7\n"u8.ToArray();
        using var image = Image.Load(text);
        var gray = new byte[3];
        image.CopyPixels(gray, ExchangeFormat.Gray8);
        Assert.Equal([0, 255, 119], gray);
    }

    [Fact]
    public void TruncatedBinaryNetpbmFailsUnlessDamageIsTolerated()
    {
        var data = "P5\n4 4\n255\n"u8.ToArray().Concat(new byte[10]).ToArray();
        Assert.Throws<InvalidImageContentException>(() => Image.Load(data, new LoadOptions { Integrity = DecodeIntegrity.Strict }));

        using var partial = Image.Load(data, new LoadOptions { Integrity = DecodeIntegrity.TolerateImageData });
        Assert.Equal(new Size(4, 4), partial.Size);
    }

    /// <summary>Every corpus file is detected as its format and identified with the manifest's size.</summary>
    [Fact]
    public void TheBenchmarkCorpusIsIdentifiedCorrectly()
    {
        var corpus = BenchEnvironment.Corpus;
        var present = corpus.Manifest.Files.Where(f => File.Exists(Path.Combine(corpus.Folder, f.Name))).ToArray();
        Assert.SkipWhen(present.Length == 0, "The corpus has not been generated.");

        foreach (var file in present)
        {
            var bytes = corpus.Read(file.Name);
            var expected = ImagingConfiguration.Default.Formats.FindByExtension(Path.GetExtension(file.Name));
            var info = Image.Identify(bytes);

            Assert.True(expected == info.Format, $"{file.Name}: detected as {info.Format}, expected {expected}");
            Assert.True(info.Width == file.Width && info.Height == file.Height,
                $"{file.Name}: identified as {info.Width}×{info.Height}, manifest says {file.Width}×{file.Height}");
        }
    }
}
