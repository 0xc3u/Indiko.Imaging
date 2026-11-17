using System.Buffers.Binary;
using Indiko.Imaging.Formats;
using Indiko.Imaging.Formats.Netpbm;
using Indiko.Imaging.Formats.Bmp;
using Indiko.Imaging.Formats.Gif;
using Indiko.Imaging.Formats.Icon;
using Indiko.Imaging.Formats.Jpeg;
using Indiko.Imaging.Formats.Png;
using Indiko.Imaging.Formats.Qoi;
using Indiko.Imaging.Formats.Tga;
using Indiko.Imaging.Formats.Tiff;
using Indiko.Imaging.Metadata;
using Indiko.Imaging.Processing;
using Indiko.Imaging.Icc;
using Indiko.Imaging.ColorSpaces;

namespace Indiko.Imaging.Tests;

/// <summary>
/// Per-format metadata read on decode and used by default on encode, and the format-neutral layer
/// that carries metadata from one format to another.
/// </summary>
public sealed class FormatMetadataTests
{
    // ---------------------------------------------------------------- helpers

    private static byte[] Encode(Image image, ImageEncoder encoder)
    {
        using var stream = new MemoryStream();
        image.Save(stream, encoder);
        return stream.ToArray();
    }

    private static Image RoundTrip(Image image, ImageEncoder encoder) => Image.Load(Encode(image, encoder));

    private static byte[] Rgba(Image image, int frame = 0)
    {
        var pixels = new byte[image.Width * image.Height * 4];
        image.CopyPixels(pixels, ExchangeFormat.Rgba8, frame);
        return pixels;
    }

    /// <summary>Sixteen colours in 4×4 blocks: few enough for any palette, distinct enough to check.</summary>
    private static readonly Rgba8[] Sixteen = [.. Enumerable.Range(0, 16).Select(i => new Rgba8((byte)(i * 17), (byte)(255 - i * 13), (byte)(i * 37 % 256), 255))];

    private static Image Blocks(int width = 32, int height = 24, Rgba8[]? colors = null, int seed = 0)
    {
        colors ??= Sixteen;
        var bytes = new byte[width * height * 3];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var c = colors[(x / 4 + y / 4 * 3 + seed) % colors.Length];
                var i = (y * width + x) * 3;
                bytes[i] = c.R;
                bytes[i + 1] = c.G;
                bytes[i + 2] = c.B;
            }
        }

        return Image.FromPixels(bytes, width, height, ExchangeFormat.Rgb8);
    }

    // ---------------------------------------------------------------- PNG

    [Fact]
    public void PngPaletteAndDepthAreReadAndWrittenBack()
    {
        using var source = Blocks(colors: Sixteen[..5]);
        using var indexed = RoundTrip(source, new PngEncoder { ColorType = PngColorType.Palette });
        var png = indexed.Metadata.GetFormatMetadata<PngMetadata>()!;
        Assert.Equal(PngColorType.Palette, png.ColorType);
        Assert.Equal(4, png.BitDepth);
        Assert.Equal(5, indexed.Metadata.Palette!.Length);

        // Written again with nothing set: still a palette, the same one, the same pixels.
        var bytes = Encode(indexed, new PngEncoder());
        Assert.Equal((byte)PngColorType.Palette, bytes[25]);
        using var again = Image.Load(bytes);
        Assert.Equal(indexed.Metadata.Palette, again.Metadata.Palette);
        Assert.Equal(Rgba(source), Rgba(again));

        // Once the pixels leave the palette, the palette is not forced on them.
        indexed.Frames.Root.GetRow<Rgb8>(0)[0] = new Rgb8(1, 2, 3);
        var changed = Encode(indexed, new PngEncoder());
        Assert.Equal((byte)PngColorType.Rgb, changed[25]);
    }

    [Fact]
    public void PngGreyDepthBelowEightIsKeptWhileTheSamplesFit()
    {
        var levels = new byte[16 * 4];
        for (var i = 0; i < levels.Length; i++)
        {
            levels[i] = (byte)(i % 4 * 85);
        }

        using var grey = Image.FromPixels(levels, 16, 4, ExchangeFormat.Gray8);
        using var two = RoundTrip(grey, new PngEncoder { BitDepth = 2 });
        Assert.Equal(2, two.Metadata.GetFormatMetadata<PngMetadata>()!.BitDepth);
        var bytes = Encode(two, new PngEncoder());
        Assert.Equal(2, bytes[24]);
        Assert.Equal((byte)PngColorType.Grayscale, bytes[25]);
        using var again = Image.Load(bytes);
        Assert.Equal(Rgba(grey), Rgba(again));
    }

    [Fact]
    public void PngAncillaryChunksRoundTrip()
    {
        using var image = Blocks();
        var png = new PngMetadata
        {
            Gamma = 0.45455,
            Chromaticities = Chromaticities.FromXy(0.64, 0.33, 0.3, 0.6, 0.15, 0.06, 0.3127, 0.329),
            SrgbIntent = IccRenderingIntent.RelativeColorimetric,
            Interlaced = true,
            ColorType = PngColorType.Rgb,
        };
        png.TextEntries.Add(new PngTextEntry("Title", "Plain", PngTextKind.Text));
        png.TextEntries.Add(new PngTextEntry("Comment", new string('z', 3000), PngTextKind.CompressedText));
        png.TextEntries.Add(new PngTextEntry("Description", "Grüße 東京", PngTextKind.InternationalText, "de", "Beschreibung"));
        image.Metadata.SetFormatMetadata(png);
        image.Metadata.BackgroundColor = new Rgba8(10, 20, 30, 255);
        image.Metadata.Cicp = new Cicp(1, 13, 0, true);

        var bytes = Encode(image, new PngEncoder());
        Assert.Equal(1, bytes[28]); // IHDR interlace
        using var read = Image.Load(bytes);
        var back = read.Metadata.GetFormatMetadata<PngMetadata>()!;
        Assert.Equal(0.45455, back.Gamma);
        Assert.Equal(png.Chromaticities, back.Chromaticities);
        Assert.Equal(IccRenderingIntent.RelativeColorimetric, back.SrgbIntent);
        Assert.True(back.Interlaced);
        Assert.Equal(png.TextEntries, back.TextEntries);
        Assert.Equal(new Rgba8(10, 20, 30, 255), read.Metadata.BackgroundColor);
        Assert.Equal(new Cicp(1, 13, 0, true), read.Metadata.Cicp);
        Assert.Equal(Rgba(image), Rgba(read));

        // An embedded profile replaces sRGB; colour chunks go with ExcludeGamma.
        image.Metadata.Icc = new byte[132];
        var withIcc = Image.Load(Encode(image, new PngEncoder()));
        Assert.Null(withIcc.Metadata.GetFormatMetadata<PngMetadata>()!.SrgbIntent);
        withIcc.Dispose();
        using var bare = Image.Load(Encode(image, new PngEncoder { ChunkFilter = PngChunkFilter.ExcludeGamma | PngChunkFilter.ExcludeText }));
        Assert.Null(bare.Metadata.GetFormatMetadata<PngMetadata>()!.Gamma);
        Assert.Null(bare.Metadata.Cicp);
        Assert.Empty(bare.Metadata.GetFormatMetadata<PngMetadata>()!.TextEntries);
    }

    [Fact]
    public void ApngFramesKeepTheirTimingDisposalAndRectangle()
    {
        using var animation = Animation();
        using var gif = Image.Load(Encode(animation, new GifEncoder()));
        Assert.Contains(gif.Frames, f => f.Metadata.EncodedBounds is not null);

        var bytes = Encode(gif, new PngEncoder());
        using var apng = Image.Load(bytes);
        Assert.Equal(gif.Frames.Count, apng.Frames.Count);
        Assert.Equal(gif.Metadata.LoopCount, apng.Metadata.LoopCount);
        for (var f = 0; f < gif.Frames.Count; f++)
        {
            Assert.Equal(gif.Frames[f].Metadata.Duration, apng.Frames[f].Metadata.Duration);
            Assert.Equal(Rgba(gif, f), Rgba(apng, f));
            Assert.Equal(gif.Frames[f].Metadata.EncodedBounds, apng.Frames[f].Metadata.EncodedBounds);
        }

        Assert.Contains(apng.Frames, f => f.Metadata.EncodedBounds is not null);
        Assert.Equal(FrameBlendMode.Source, apng.Frames[1].Metadata.BlendMode);

        // Frames that no longer agree with their rectangles are written whole.
        apng.Frames[2].GetRow<Rgba8>(0)[0] = new Rgba8(1, 2, 3, 255);
        apng.Frames[2].GetRow<Rgba8>(apng.Height - 1)[apng.Width - 1] = new Rgba8(3, 2, 1, 255);
        using var changed = Image.Load(Encode(apng, new PngEncoder()));
        for (var f = 0; f < apng.Frames.Count; f++)
        {
            Assert.Equal(Rgba(apng, f), Rgba(changed, f));
        }

        Assert.Null(changed.Frames[2].Metadata.EncodedBounds);
    }

    /// <summary>Three frames: a background, a moving square, a cleared corner; 30, 60 and 90 ms; two plays.</summary>
    private static Image Animation()
    {
        const int W = 24, H = 16;
        Image? image = null;
        for (var f = 0; f < 3; f++)
        {
            var bytes = new byte[W * H * 4];
            for (var y = 0; y < H; y++)
            {
                for (var x = 0; x < W; x++)
                {
                    var c = x >= 4 + f * 5 && x < 10 + f * 5 && y >= 4 && y < 10 ? Sixteen[3 + f]
                        : f == 2 && x < 4 && y < 4 ? default
                        : Sixteen[(x / 6 + y / 8) % 4];
                    var i = (y * W + x) * 4;
                    (bytes[i], bytes[i + 1], bytes[i + 2], bytes[i + 3]) = (c.R, c.G, c.B, c.A);
                }
            }

            var frame = Image.FromPixels(bytes, W, H, ExchangeFormat.Rgba8);
            frame.Frames.Root.Metadata.Duration = TimeSpan.FromMilliseconds(30 * (f + 1));
            if (image is null)
            {
                image = frame;
            }
            else
            {
                image.Frames.Add(frame.Frames.Root.Pixels.Clone(image.Configuration.Allocator), frame.Frames.Root.Metadata.Clone());
                frame.Dispose();
            }
        }

        image!.Metadata.LoopCount = 2;
        return image;
    }

    // ---------------------------------------------------------------- JPEG

    [Theory]
    [InlineData(1)]
    [InlineData(10)]
    [InlineData(25)]
    [InlineData(31)]
    [InlineData(50)]
    [InlineData(75)]
    [InlineData(90)]
    [InlineData(100)]
    public void JpegQualityIsEstimatedFromTheQuantisationTables(int quality)
    {
        using var image = Blocks();
        var bytes = Encode(image, new JpegEncoder { Quality = quality });
        using var read = Image.Load(bytes);
        Assert.Equal(quality, read.Metadata.Quality);
        Assert.Equal(quality, read.Metadata.GetFormatMetadata<JpegMetadata>()!.Quality);
        Assert.Equal(quality, Image.Identify(bytes).Metadata.Quality);
    }

    [Fact]
    public void JpegCodingIsReadAndReusedWhenNothingIsSet()
    {
        using var image = Blocks();
        using var read = RoundTrip(image, new JpegEncoder { Quality = 40, Subsampling = JpegSubsampling.Ratio422, Progressive = true });
        var jpeg = read.Metadata.GetFormatMetadata<JpegMetadata>()!;
        Assert.Equal(JpegSubsampling.Ratio422, jpeg.Subsampling);
        Assert.True(jpeg.Progressive);
        Assert.Equal(JpegColorType.YCbCr, jpeg.ColorType);
        jpeg.Comments.Add("a comment");

        var bytes = Encode(read, new JpegEncoder());
        var again = Image.Identify(bytes).Metadata.GetFormatMetadata<JpegMetadata>()!;
        Assert.Equal(40, again.Quality);
        Assert.Equal(JpegSubsampling.Ratio422, again.Subsampling);
        Assert.True(again.Progressive);
        Assert.Equal(["a comment"], again.Comments);

        // Explicit settings win.
        var explicitly = Image.Identify(Encode(read, new JpegEncoder { Quality = 90, Progressive = false })).Metadata.GetFormatMetadata<JpegMetadata>()!;
        Assert.Equal(90, explicitly.Quality);
        Assert.False(explicitly.Progressive);
    }

    [Fact]
    public void GreyJpegsStayGreyAndColourIsNotLost()
    {
        using var grey = Image.Create(16, 16, PixelFormat.Gray8);
        using var read = RoundTrip(grey, new JpegEncoder { ColorType = JpegColorType.Luminance });
        Assert.Equal(JpegColorType.Luminance, read.Metadata.GetFormatMetadata<JpegMetadata>()!.ColorType);
        Assert.Equal(JpegColorType.Luminance, Image.Identify(Encode(read, new JpegEncoder())).Metadata.GetFormatMetadata<JpegMetadata>()!.ColorType);

        using var colour = read.ConvertTo(PixelFormat.Rgb8);
        Assert.Equal(JpegColorType.YCbCr, Image.Identify(Encode(colour, new JpegEncoder())).Metadata.GetFormatMetadata<JpegMetadata>()!.ColorType);
    }

    // ---------------------------------------------------------------- GIF

    [Fact]
    public void GifTablesCommentsAndFramesAreRead()
    {
        using var animation = Animation();
        animation.Metadata.BackgroundColor = Sixteen[1];
        var gifMeta = new GifMetadata();
        gifMeta.Comments.Add("made for a test");
        animation.Metadata.SetFormatMetadata(gifMeta);
        using var gif = Image.Load(Encode(animation, new GifEncoder()));

        var meta = gif.Metadata.GetFormatMetadata<GifMetadata>()!;
        Assert.Equal(["made for a test"], meta.Comments);
        Assert.Equal(ColorTableMode.Global, meta.ColorTableMode);
        Assert.Equal(ColorTableMode.Global, gif.Metadata.ColorTableMode);
        Assert.NotNull(gif.Metadata.Palette);
        Assert.Equal(Sixteen[1], gif.Metadata.BackgroundColor);
        Assert.Equal(2, gif.Metadata.LoopCount);
        var frame = gif.Frames[1].Metadata.GetFormatMetadata<GifFrameMetadata>()!;
        Assert.Equal(6, frame.DelayCentiseconds);
        Assert.Equal(FrameBlendMode.Over, gif.Frames[1].Metadata.BlendMode);

        // Written again with nothing set: the same pixels, without quantising again; local tables stay local.
        using var again = RoundTrip(gif, new GifEncoder());
        for (var f = 0; f < gif.Frames.Count; f++)
        {
            Assert.Equal(Rgba(gif, f), Rgba(again, f));
        }

        Assert.Equal(["made for a test"], again.Metadata.GetFormatMetadata<GifMetadata>()!.Comments);
        using var local = RoundTrip(gif, new GifEncoder { ColorTableMode = ColorTableMode.Local });
        Assert.Equal(ColorTableMode.Local, local.Metadata.GetFormatMetadata<GifMetadata>()!.ColorTableMode);
        Assert.NotNull(local.Frames[0].Metadata.Palette);
        using var stillLocal = RoundTrip(local, new GifEncoder());
        Assert.Equal(ColorTableMode.Local, stillLocal.Metadata.GetFormatMetadata<GifMetadata>()!.ColorTableMode);
    }

    // ---------------------------------------------------------------- TIFF

    [Fact]
    public void TiffCodingIsReadPerPageAndReused()
    {
        using var image = Blocks();
        using var read = RoundTrip(image, new TiffEncoder { Compression = TiffCompression.Deflate, Predictor = TiffPredictor.Horizontal });
        var tiff = read.Frames.Root.Metadata.GetFormatMetadata<TiffFrameMetadata>()!;
        Assert.Equal(TiffCompression.Deflate, tiff.Compression);
        Assert.Equal(TiffPredictor.Horizontal, tiff.Predictor);
        Assert.Equal(TiffPhotometric.Rgb, tiff.Photometric);
        Assert.Equal(8, tiff.BitsPerSample);
        Assert.Equal(3, tiff.SamplesPerPixel);
        Assert.False(read.Metadata.GetFormatMetadata<TiffMetadata>()!.BigEndian);

        using var again = RoundTrip(read, new TiffEncoder());
        var reused = again.Frames.Root.Metadata.GetFormatMetadata<TiffFrameMetadata>()!;
        Assert.Equal(TiffCompression.Deflate, reused.Compression);
        Assert.Equal(TiffPredictor.Horizontal, reused.Predictor);
        Assert.Equal(Rgba(image), Rgba(again));
    }

    [Fact]
    public void BilevelTiffStaysCcittWhileItIsBlackAndWhite()
    {
        var bytes = new byte[64 * 8];
        for (var i = 0; i < bytes.Length; i++)
        {
            bytes[i] = (byte)((i / 8 + i / 64) % 2 * 255);
        }

        using var bilevel = Image.FromPixels(bytes, 64, 8, ExchangeFormat.Gray8);
        using var read = RoundTrip(bilevel, new TiffEncoder { Compression = TiffCompression.CcittT6 });
        Assert.Equal(TiffCompression.CcittT6, read.Frames.Root.Metadata.GetFormatMetadata<TiffFrameMetadata>()!.Compression);
        using var again = RoundTrip(read, new TiffEncoder());
        Assert.Equal(TiffCompression.CcittT6, again.Frames.Root.Metadata.GetFormatMetadata<TiffFrameMetadata>()!.Compression);
        Assert.Equal(Rgba(bilevel), Rgba(again));

        // Grey levels: not bilevel any more, so not CCITT.
        read.Frames.Root.GetRow(0)[0] = 128;
        using var grey = RoundTrip(read, new TiffEncoder());
        Assert.Equal(TiffCompression.Lzw, grey.Frames.Root.Metadata.GetFormatMetadata<TiffFrameMetadata>()!.Compression);
        Assert.Equal(128, grey.Frames.Root.GetRow(0)[0]);
    }

    // ---------------------------------------------------------------- BMP, TGA, QOI, Netpbm, icons

    [Fact]
    public void BmpDepthPaletteAndRowOrderAreReused()
    {
        using var image = Blocks();
        using var indexed = RoundTrip(image, new BmpEncoder { BitsPerPixel = 8, TopDown = true, Quantizer = EncodingQuantizer(Sixteen) });
        var bmp = indexed.Metadata.GetFormatMetadata<BmpMetadata>()!;
        Assert.Equal(8, bmp.BitsPerPixel);
        Assert.True(bmp.TopDown);
        Assert.Equal(40, bmp.InfoHeaderSize);
        Assert.Equal(16, indexed.Metadata.Palette!.Length);

        var bytes = Encode(indexed, new BmpEncoder());
        Assert.Equal(8, BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(28)));
        Assert.True(BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(22)) < 0);
        using var again = Image.Load(bytes);
        Assert.Equal(Rgba(image), Rgba(again));

        using var sixteen = RoundTrip(image, new BmpEncoder { BitsPerPixel = 16, SixteenBitLayout = BmpSixteenBitLayout.Rgb565 });
        var reencoded = Encode(sixteen, new BmpEncoder());
        Assert.Equal(16, BinaryPrimitives.ReadUInt16LittleEndian(reencoded.AsSpan(28)));
        using var sixteenAgain = Image.Load(reencoded);
        Assert.Equal(Rgba(sixteen), Rgba(sixteenAgain));
    }

    private static Processing.Quantization.PaletteQuantizer EncodingQuantizer(Rgba8[] palette) =>
        new Processing.Quantization.PaletteQuantizer(palette) { Dither = null, Matching = Processing.Quantization.ColorMatching.Exact };

    [Fact]
    public void TgaCompressionAndOriginAreReused()
    {
        using var image = Blocks();
        using var read = RoundTrip(image, new TgaEncoder { Compression = TgaCompression.RunLength, Origin = TgaOrigin.TopLeft });
        var tga = read.Metadata.GetFormatMetadata<TgaMetadata>()!;
        Assert.Equal(TgaCompression.RunLength, tga.Compression);
        Assert.Equal(TgaOrigin.TopLeft, tga.Origin);
        Assert.Equal(24, tga.BitsPerPixel);

        var bytes = Encode(read, new TgaEncoder());
        Assert.Equal(10, bytes[2]); // RLE true-colour
        Assert.Equal(0x20, bytes[17] & 0x20);
        using var again = Image.Load(bytes);
        Assert.Equal(Rgba(image), Rgba(again));
    }

    [Fact]
    public void QoiChannelsAndColourSpaceAreReused()
    {
        using var image = Blocks();
        var bytes = Encode(image, new QoiEncoder { Channels = QoiChannels.Rgba, ColorSpace = QoiColorSpace.Linear });
        using var read = Image.Load(bytes);
        var qoi = read.Metadata.GetFormatMetadata<QoiMetadata>()!;
        Assert.Equal(QoiChannels.Rgba, qoi.Channels);
        Assert.Equal(QoiColorSpace.Linear, qoi.ColorSpace);
        Assert.Equal(bytes, Encode(read, new QoiEncoder()));
        Assert.Equal(QoiColorSpace.Srgb, (QoiColorSpace)Encode(read, new QoiEncoder { ColorSpace = QoiColorSpace.Srgb })[13]);
    }

    [Theory]
    [InlineData(NetpbmEncoding.Plain, 100)]
    [InlineData(NetpbmEncoding.Binary, 31)]
    [InlineData(NetpbmEncoding.Binary, 1000)]
    [InlineData(NetpbmEncoding.Plain, 255)]
    public void NetpbmFilesAreWrittenBackAsTheyWereRead(NetpbmEncoding encoding, int maxValue)
    {
        var random = new Random(maxValue);
        var magic = encoding == NetpbmEncoding.Plain ? "P3" : "P6";
        var wide = maxValue > 255;
        var header = System.Text.Encoding.ASCII.GetBytes($"{magic}\n5 3\n{maxValue}\n");
        var samples = Enumerable.Range(0, 45).Select(_ => random.Next(maxValue + 1)).ToArray();
        byte[] body = encoding == NetpbmEncoding.Plain
            ? System.Text.Encoding.ASCII.GetBytes(string.Join(" ", samples) + "\n")
            : [.. samples.SelectMany(s => wide ? new[] { (byte)(s >> 8), (byte)s } : [(byte)s])];
        byte[] file = [.. header, .. body];

        using var read = Image.Load(file);
        var pnm = read.Metadata.GetFormatMetadata<NetpbmMetadata>()!;
        Assert.Equal(encoding, pnm.Encoding);
        Assert.Equal(maxValue, pnm.MaxValue);
        Assert.Equal(NetpbmColor.Rgb, pnm.Color);

        using var again = Image.Load(Encode(read, new NetpbmEncoder()));
        Assert.Equal(maxValue, again.Metadata.GetFormatMetadata<NetpbmMetadata>()!.MaxValue);
        Assert.Equal(encoding, again.Metadata.GetFormatMetadata<NetpbmMetadata>()!.Encoding);
        Assert.Equal(Rgba(read), Rgba(again));
        if (encoding == NetpbmEncoding.Binary)
        {
            Assert.Equal(file, Encode(read, new NetpbmEncoder()));
        }
    }

    [Fact]
    public void PbmStaysPbm()
    {
        byte[] file = [.. "P1\n4 2\n"u8, .. "0 1 0 1\n1 1 0 0\n"u8];
        using var read = Image.Load(file);
        Assert.Equal(NetpbmColor.BlackAndWhite, read.Metadata.GetFormatMetadata<NetpbmMetadata>()!.Color);
        var bytes = Encode(read, new NetpbmEncoder());
        Assert.Equal("P1", System.Text.Encoding.ASCII.GetString(bytes, 0, 2));
        using var again = Image.Load(bytes);
        Assert.Equal(Rgba(read), Rgba(again));
    }

    [Fact]
    public void IconEntriesAndCursorHotspotsAreReadAndReused()
    {
        using var image = Image.Create(48, 48, PixelFormat.Rgba8, new RgbaF(0.2f, 0.4f, 0.6f, 1));
        var bytes = Encode(image, new CursorEncoder { Sizes = [16, 32, 48], Compression = IconCompression.Bitmap, Hotspot = new Point(24, 12) });
        using var read = Image.Load(bytes);
        var icon = read.Metadata.GetFormatMetadata<IconMetadata>()!;
        Assert.True(icon.IsCursor);
        Assert.Equal([16, 32, 48], icon.Entries.Select(e => e.Width));
        Assert.All(icon.Entries, e => Assert.False(e.IsPng));
        Assert.Equal(new Point(24, 12), icon.Entries[2].Hotspot);

        using var again = IconFile.Load(Encode(read, new CursorEncoder()));
        Assert.Equal([16, 32, 48], again.Entries.Select(e => e.Width));
        Assert.All(again.Entries, e => Assert.False(e.IsPng));
        Assert.Equal(new Point(24, 12), again.Entries[2].Hotspot);
        Assert.Equal(new Point(8, 4), again.Entries[0].Hotspot);
    }

    // ---------------------------------------------------------------- conversion matrix

    /// <summary>Which of the four profile blocks a format can carry, as this library writes and reads it.</summary>
    private static (bool Exif, bool Icc, bool Xmp, bool Iptc) Carries(ImageFormat format) => format.Name switch
    {
        "JPEG" => (true, true, true, true),
        "PNG" => (true, true, true, false),
        "TIFF" => (true, true, true, true),
        "GIF" => (false, false, true, false),
        "BMP" => (false, true, false, false),
        _ => (false, false, false, false),
    };

    private static readonly ImageFormat[] Convertible =
    [
        ImageFormats.Jpeg, ImageFormats.Png, ImageFormats.Gif, ImageFormats.Tiff, ImageFormats.Bmp,
        ImageFormats.Tga, ImageFormats.Qoi, ImageFormats.Netpbm, ImageFormats.Ico, ImageFormats.Cur,
    ];

    public static TheoryData<string, string> Pairs()
    {
        var data = new TheoryData<string, string>();
        foreach (var from in Convertible)
        {
            foreach (var to in Convertible)
            {
                data.Add(from.Name, to.Name);
            }
        }

        return data;
    }

    private static ImageFormat Named(string name) => Convertible.Single(f => f.Name == name);

    private static readonly byte[] Icc = [.. Enumerable.Range(0, 200).Select(i => (byte)(i * 7))];

    /// <summary>The blocks every conversion starts with.</summary>
    private static Image Described()
    {
        var image = Blocks();
        image.Metadata.SetExifProfile(new ExifProfile { Make = "Matrix", PixelXDimension = 32, PixelYDimension = 24 });
        image.Metadata.Icc = Icc;
        image.Metadata.SetXmpProfile(new XmpProfile(System.Xml.Linq.XDocument.Parse("<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><t>matrix</t></x:xmpmeta>")));
        var iptc = new IptcProfile();
        iptc.SetValue(IptcTag.ObjectName, "Matrix");
        image.Metadata.SetIptcProfile(iptc);
        return image;
    }

    private static bool Lossless(ImageFormat format) => format != ImageFormats.Jpeg;

    [Theory]
    [MemberData(nameof(Pairs))]
    public void ConversionCarriesWhatBothFormatsHold(string fromName, string toName)
    {
        var from = Named(fromName);
        var to = Named(toName);
        using var original = Described();
        using var source = Image.Load(Encode(original, from.CreateEncoder()!));
        using var target = Image.Load(Encode(source, to.CreateEncoder()!));

        Assert.Equal(to, target.Metadata.SourceFormat);
        Assert.Equal((32, 24), (target.Width, target.Height));

        var (exifFrom, iccFrom, xmpFrom, iptcFrom) = Carries(from);
        var (exifTo, iccTo, xmpTo, iptcTo) = Carries(to);
        Assert.Equal(exifFrom && exifTo, target.Metadata.Exif is not null);
        if (exifFrom && exifTo)
        {
            var exif = target.Metadata.GetExifProfile()!;
            Assert.Equal("Matrix", exif.Make);
            Assert.Equal(32, exif.PixelXDimension);
        }

        Assert.Equal(iccFrom && iccTo, target.Metadata.Icc is not null);
        if (iccFrom && iccTo)
        {
            Assert.Equal(Icc, target.Metadata.Icc);
        }

        Assert.Equal(xmpFrom && xmpTo, target.Metadata.Xmp is not null);
        if (xmpFrom && xmpTo)
        {
            Assert.Equal("matrix", target.Metadata.GetXmpProfile()!.GetDocument().Root!.Value);
        }

        Assert.Equal(iptcFrom && iptcTo, target.Metadata.Iptc is not null);
        if (iptcFrom && iptcTo)
        {
            Assert.Equal("Matrix", target.Metadata.GetIptcProfile()!.ObjectName);
        }

        // Pixels: exact between lossless formats, near otherwise.
        if (Lossless(from) && Lossless(to))
        {
            Assert.Equal(Rgba(original), Rgba(target));
        }
        else
        {
            var a = Rgba(original);
            var b = Rgba(target);
            var mean = a.Zip(b, (x, y) => Math.Abs(x - y)).Average();
            Assert.True(mean < 24, $"mean difference {mean}"); // saturated 4-pixel blocks under 4:2:0, once or twice
        }

        // Quality carries from JPEG to JPEG.
        if (from == ImageFormats.Jpeg && to == ImageFormats.Jpeg)
        {
            Assert.Equal(source.Metadata.Quality, target.Metadata.Quality);
        }
    }

    public static TheoryData<string, string> AnimatedPairs() => new()
    {
        { "GIF", "GIF" },
        { "GIF", "PNG" },
        { "PNG", "GIF" },
        { "PNG", "PNG" },
    };

    [Theory]
    [MemberData(nameof(AnimatedPairs))]
    public void AnimationsKeepTheirFramesTimingAndLoops(string fromName, string toName)
    {
        using var animation = Animation();
        using var source = Image.Load(Encode(animation, Named(fromName).CreateEncoder()!));
        using var target = Image.Load(Encode(source, Named(toName).CreateEncoder()!));
        Assert.Equal(3, target.Frames.Count);
        Assert.Equal(2, target.Metadata.LoopCount);
        for (var f = 0; f < 3; f++)
        {
            Assert.Equal(TimeSpan.FromMilliseconds(30 * (f + 1)), target.Frames[f].Metadata.Duration);
            Assert.Equal(Rgba(animation, f), Rgba(target, f));
        }
    }

    [Theory]
    [InlineData("GIF")]
    [InlineData("BMP")]
    [InlineData("TIFF")]
    [InlineData("PNG")]
    public void APngPaletteIsReusedWhileTheImageFitsIt(string toName)
    {
        using var image = Blocks(colors: Sixteen[..7]);
        using var png = RoundTrip(image, new PngEncoder { ColorType = PngColorType.Palette });
        Assert.Equal(7, png.Metadata.Palette!.Length);

        using var target = Image.Load(Encode(png, Named(toName).CreateEncoder()!));
        Assert.Equal(Rgba(image), Rgba(target));
        Assert.NotNull(target.Metadata.Palette);
        Assert.Equal(png.Metadata.Palette.Select(c => (c.R, c.G, c.B)).Order(), target.Metadata.Palette!.Take(7).Select(c => (c.R, c.G, c.B)).Order());
    }

    [Fact]
    public void TheBackgroundColourCarriesBetweenGifAndPng()
    {
        using var animation = Animation();
        animation.Metadata.BackgroundColor = Sixteen[2];
        using var gif = Image.Load(Encode(animation, new GifEncoder()));
        Assert.Equal(Sixteen[2], gif.Metadata.BackgroundColor);
        using var png = Image.Load(Encode(gif, new PngEncoder()));
        Assert.Equal(Sixteen[2], png.Metadata.BackgroundColor);
        using var back = Image.Load(Encode(png, new GifEncoder()));
        Assert.Equal(Sixteen[2], back.Metadata.BackgroundColor);
    }

    [Fact]
    public void CicpCarriesThroughPng()
    {
        using var image = Blocks();
        image.Metadata.Cicp = new Cicp(9, 16, 0, true);
        using var png = RoundTrip(image, new PngEncoder());
        Assert.Equal(new Cicp(9, 16, 0, true), png.Metadata.Cicp);

        // Matrix coefficients other than 0 cannot be stored in PNG.
        image.Metadata.Cicp = new Cicp(9, 16, 9, false);
        using var none = RoundTrip(image, new PngEncoder());
        Assert.Null(none.Metadata.Cicp);
    }
}
