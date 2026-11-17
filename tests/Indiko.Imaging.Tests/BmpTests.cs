using System.Buffers.Binary;
using Indiko.Imaging.Formats;
using Indiko.Imaging.Formats.Bmp;
using Indiko.Imaging.Formats.Png;
using Indiko.Imaging.Processing.Quantization;

namespace Indiko.Imaging.Tests;

/// <summary>Bitmaps built by hand for every header, depth and compression; encoder round trips.</summary>
public sealed class BmpTests
{
    // ---------------- building files ----------------

    /// <summary>A BMP file: file header, information header, masks after a 40-byte header, colour table, pixels.</summary>
    private static byte[] Build(
        int headerSize, int width, int height, int bits, uint compression, byte[] pixels,
        byte[]? palette = null, uint[]? masks = null, int colorsUsed = 0, Action<Span<byte>>? patchHeader = null)
    {
        var extra = headerSize == 40 && masks is not null ? masks.Length * 4 : 0;
        var offset = 14 + headerSize + extra + (palette?.Length ?? 0);
        var data = new byte[offset + pixels.Length];
        data[0] = (byte)'B';
        data[1] = (byte)'M';
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(2), data.Length);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(10), offset);
        var h = data.AsSpan(14, headerSize);
        BinaryPrimitives.WriteInt32LittleEndian(h, headerSize);
        if (headerSize == 12)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(h[4..], (ushort)width);
            BinaryPrimitives.WriteInt16LittleEndian(h[6..], (short)height);
            BinaryPrimitives.WriteUInt16LittleEndian(h[8..], 1);
            BinaryPrimitives.WriteUInt16LittleEndian(h[10..], (ushort)bits);
        }
        else
        {
            BinaryPrimitives.WriteInt32LittleEndian(h[4..], width);
            BinaryPrimitives.WriteInt32LittleEndian(h[8..], height);
            BinaryPrimitives.WriteUInt16LittleEndian(h[12..], 1);
            BinaryPrimitives.WriteUInt16LittleEndian(h[14..], (ushort)bits);
            if (headerSize >= 20)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(h[16..], compression);
            }

            if (headerSize >= 36)
            {
                BinaryPrimitives.WriteInt32LittleEndian(h[32..], colorsUsed);
            }

            if (headerSize >= 52 && masks is not null)
            {
                for (var i = 0; i < masks.Length && 40 + (i * 4) + 4 <= headerSize; i++)
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(h[(40 + (i * 4))..], masks[i]);
                }
            }
        }

        if (extra > 0)
        {
            for (var i = 0; i < masks!.Length; i++)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(14 + headerSize + (i * 4)), masks[i]);
            }
        }

        palette?.CopyTo(data, 14 + headerSize + extra);
        pixels.CopyTo(data, offset);
        patchHeader?.Invoke(data.AsSpan(14));
        return data;
    }

    /// <summary>Rows of bytes padded to four, given bottom row first as stored.</summary>
    private static byte[] Rows(params byte[][] rows)
    {
        var stride = (rows[0].Length + 3) & ~3;
        var data = new byte[stride * rows.Length];
        for (var i = 0; i < rows.Length; i++)
        {
            rows[i].CopyTo(data, i * stride);
        }

        return data;
    }

    /// <summary>A colour table of BGR0 (or BGR for the 12-byte header) entries from RGB triples.</summary>
    private static byte[] Palette(int entrySize, params (byte R, byte G, byte B)[] colors)
    {
        var data = new byte[colors.Length * entrySize];
        for (var i = 0; i < colors.Length; i++)
        {
            data[i * entrySize] = colors[i].B;
            data[(i * entrySize) + 1] = colors[i].G;
            data[(i * entrySize) + 2] = colors[i].R;
        }

        return data;
    }

    private static byte[] Rgba(Image image)
    {
        var bytes = new byte[image.Width * image.Height * 4];
        image.CopyPixels(bytes, ExchangeFormat.Rgba8);
        return bytes;
    }

    private static byte[] Px(params (byte R, byte G, byte B, byte A)[] pixels) =>
        pixels.SelectMany(p => new[] { p.R, p.G, p.B, p.A }).ToArray();

    private static readonly (byte, byte, byte)[] Four = [(255, 0, 0), (0, 255, 0), (0, 0, 255), (10, 20, 30)];

    // ---------------- headers and depths ----------------

    [Fact]
    public void ACoreHeader24BitBitmapReadsBottomUp()
    {
        // 2 × 2: stored bottom row first, BGR.
        var data = Build(12, 2, 2, 24, 0, Rows([1, 2, 3, 4, 5, 6], [7, 8, 9, 10, 11, 12]));
        using var image = Image.Load(data);
        Assert.Equal(PixelFormat.Rgb8, image.Format);
        Assert.Equal(Px((9, 8, 7, 255), (12, 11, 10, 255), (3, 2, 1, 255), (6, 5, 4, 255)), Rgba(image));
    }

    [Fact]
    public void AnOs2Version1BitmapHasThreeBytePaletteEntries()
    {
        var data = Build(12, 3, 1, 8, 0, Rows([2, 0, 1]), Palette(3, [.. Four[..3]]));

        // The 12-byte header has no colour count: the table holds 2^8 entries; this one is short,
        // and the pixel offset says where it ends.
        using var image = Image.Load(data);
        Assert.Equal(Px((0, 0, 255, 255), (255, 0, 0, 255), (0, 255, 0, 255)), Rgba(image));
    }

    [Theory]
    [InlineData(16)]
    [InlineData(64)]
    public void AnOs2Version2BitmapReadsLikeAWindowsOne(int headerSize)
    {
        // 4-bit indices: 0x01, 0x23 → 0, 1, 2, 3.
        var data = Build(headerSize, 4, 1, 4, 0, Rows([0x01, 0x23]), Palette(4, Four));
        using var image = Image.Load(data);
        Assert.Equal(Px((255, 0, 0, 255), (0, 255, 0, 255), (0, 0, 255, 255), (10, 20, 30, 255)), Rgba(image));
    }

    [Theory]
    [InlineData(1, new byte[] { 0b1010_0000 }, new[] { 1, 0, 1 })]
    [InlineData(2, new byte[] { 0b1110_0100 }, new[] { 3, 2, 1 })]
    [InlineData(4, new byte[] { 0x30, 0x20 }, new[] { 3, 0, 2 })]
    [InlineData(8, new byte[] { 3, 1, 2 }, new[] { 3, 1, 2 })]
    public void IndexedDepthsReadTheirColourTable(int bits, byte[] row, int[] indices)
    {
        var data = Build(40, 3, 1, bits, 0, Rows(row), Palette(4, bits == 1 ? Four[..2] : Four), colorsUsed: bits == 1 ? 2 : 4);
        using var image = Image.Load(data);
        Assert.Equal(PixelFormat.Rgb8, image.Format);
        var expected = indices.SelectMany(i => new[] { Four[i].Item1, Four[i].Item2, Four[i].Item3, (byte)255 }).ToArray();
        Assert.Equal(expected, Rgba(image));
    }

    [Fact]
    public void AnIndexOutsideTheColourTableIsBlack()
    {
        var data = Build(40, 2, 1, 8, 0, Rows([1, 200]), Palette(4, Four[..2]), colorsUsed: 2);
        using var image = Image.Load(data);
        Assert.Equal(Px((0, 255, 0, 255), (0, 0, 0, 255)), Rgba(image));
    }

    [Fact]
    public void ANegativeHeightIsTopDown()
    {
        var data = Build(40, 1, 2, 24, 0, Rows([1, 2, 3], [4, 5, 6]), patchHeader: h => BinaryPrimitives.WriteInt32LittleEndian(h[8..], -2));
        using var image = Image.Load(data);
        Assert.Equal(Px((3, 2, 1, 255), (6, 5, 4, 255)), Rgba(image));
    }

    [Fact]
    public void SixteenBitsWithoutBitfieldsAreRgb555ScaledWithRounding()
    {
        // 5-bit 3 → 3 × 255 / 31 = 24.68 → 25; 31 → 255; 16 → 131.6 → 132.
        var pixel = (ushort)((3 << 10) | (31 << 5) | 16);
        var row = new byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(row, pixel);
        using var image = Image.Load(Build(40, 1, 1, 16, 0, Rows(row)));
        Assert.Equal(PixelFormat.Rgb8, image.Format);
        Assert.Equal(Px((25, 255, 132, 255)), Rgba(image));
    }

    [Fact]
    public void Rgb565BitfieldsFollowTheHeader()
    {
        var row = new byte[4];
        BinaryPrimitives.WriteUInt16LittleEndian(row, (ushort)((31 << 11) | (32 << 5) | 1));
        BinaryPrimitives.WriteUInt16LittleEndian(row.AsSpan(2), (ushort)((1 << 11) | (63 << 5)));
        using var image = Image.Load(Build(40, 2, 1, 16, 3, Rows(row), masks: [0xF800, 0x07E0, 0x001F]));
        // 32 × 255 / 63 = 129.5 → 130; 1 × 255 / 31 = 8.2 → 8.
        Assert.Equal(Px((255, 130, 8, 255), (8, 255, 0, 255)), Rgba(image));
    }

    [Fact]
    public void MasksOfOddWidthsScaleExactly()
    {
        // A V4 header: red 10 bits, green 10, blue 10, alpha 2.
        uint[] masks = [0x3FF00000, 0x000FFC00, 0x000003FF, 0xC0000000];
        var row = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(row, (2u << 30) | (513u << 20) | (1023u << 10) | 1u);
        using var image = Image.Load(Build(108, 1, 1, 32, 3, Rows(row), masks: masks));
        Assert.Equal(PixelFormat.Rgba8, image.Format);

        // 513 × 255 / 1023 = 127.87 → 128; 1 / 1023 → 0; alpha 2 × 255 / 3 = 170.
        Assert.Equal(Px((128, 255, 0, 170)), Rgba(image));
    }

    [Fact]
    public void AThreeBitMaskAndAMissingChannelInSixteenBits()
    {
        // Red 3 bits at the top, green 4 bits, no blue mask: blue reads 0.
        var row = new byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(row, (ushort)((5 << 13) | (9 << 9)));
        using var image = Image.Load(Build(56, 1, 1, 16, 3, Rows(row), masks: [0xE000, 0x1E00, 0, 0]));
        Assert.Equal(PixelFormat.Rgb8, image.Format);

        // 5 × 255 / 7 = 182.1 → 182; 9 × 255 / 15 = 153.
        Assert.Equal(Px((182, 153, 0, 255)), Rgba(image));
    }

    [Fact]
    public void AlphaBitfieldsAfterAnInfoHeaderGiveAlpha()
    {
        var row = new byte[] { 0x11, 0x22, 0x33, 0x80 };
        using var image = Image.Load(Build(40, 1, 1, 32, 6, Rows(row), masks: [0x00FF0000, 0x0000FF00, 0x000000FF, 0xFF000000]));
        Assert.Equal(PixelFormat.Rgba8, image.Format);
        Assert.Equal(Px((0x33, 0x22, 0x11, 0x80)), Rgba(image));
    }

    [Fact]
    public void ThirtyTwoBitsWithoutBitfieldsAreOpaqueWhateverTheFourthByteHolds()
    {
        var row = new byte[] { 1, 2, 3, 0, 4, 5, 6, 77 };
        using var plain = Image.Load(Build(40, 2, 1, 32, 0, Rows(row)));
        Assert.Equal(PixelFormat.Rgb8, plain.Format);
        Assert.Equal(Px((3, 2, 1, 255), (6, 5, 4, 255)), Rgba(plain));

        // A V5 header's alpha mask does not apply without bitfields.
        using var v5 = Image.Load(Build(124, 2, 1, 32, 0, Rows(row), masks: [0x00FF0000, 0x0000FF00, 0x000000FF, 0xFF000000]));
        Assert.Equal(PixelFormat.Rgb8, v5.Format);
    }

    [Fact]
    public void AV5HeaderEmbedsItsIccProfileAndALinkedOneIsIgnored()
    {
        var profile = Enumerable.Range(0, 300).Select(i => (byte)i).ToArray();
        var pixels = Rows([1, 2, 3]);
        var data = Build(124, 1, 1, 24, 0, pixels.Concat(profile).ToArray(), patchHeader: h =>
        {
            BinaryPrimitives.WriteUInt32LittleEndian(h[56..], 0x4D424544); // "MBED"
            BinaryPrimitives.WriteInt32LittleEndian(h[112..], 124 + pixels.Length);
            BinaryPrimitives.WriteInt32LittleEndian(h[116..], profile.Length);
            BinaryPrimitives.WriteInt32LittleEndian(h[24..], 3780);
            BinaryPrimitives.WriteInt32LittleEndian(h[28..], 7559);
        });

        using (var image = Image.Load(data))
        {
            Assert.Equal(profile, image.Metadata.Icc);
            Assert.Equal(new Resolution(3780, 7559, ResolutionUnit.PerMeter), image.Metadata.Resolution);
        }

        Assert.Equal(profile, Image.Identify(data).Metadata.Icc);

        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(14 + 56), 0x4C494E4B); // "LINK"
        using var linked = Image.Load(data);
        Assert.Null(linked.Metadata.Icc);
    }

    [Fact]
    public void ADamagedProfileIsSkippedUnlessIntegrityIsStrict()
    {
        var data = Build(124, 1, 1, 24, 0, Rows([1, 2, 3]), patchHeader: h =>
        {
            BinaryPrimitives.WriteUInt32LittleEndian(h[56..], 0x4D424544);
            BinaryPrimitives.WriteInt32LittleEndian(h[112..], 5000);
            BinaryPrimitives.WriteInt32LittleEndian(h[116..], 100);
        });

        using var image = Image.Load(data);
        Assert.Null(image.Metadata.Icc);
        Assert.Throws<InvalidImageContentException>(() => Image.Load(data, new LoadOptions { Integrity = DecodeIntegrity.Strict }));
    }

    [Fact]
    public void AnEmbeddedPngIsDecoded()
    {
        using var source = Image.Wrap(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12 }, 2, 2, PixelFormat.Rgb8);
        using var png = new MemoryStream();
        source.Save(png, new PngEncoder());
        var data = Build(40, 2, 2, 0, 5, png.ToArray());
        using var image = Image.Load(data);
        Assert.Equal(Rgba(source), Rgba(image));
    }

    // ---------------- run-length encoding ----------------

    /// <summary>RLE8, 5 × 3, exercising every escape. Palette: 0 red, 1 green, 2 blue, 3 (10, 20, 30).</summary>
    private static byte[] Rle8File() => Build(40, 5, 3, 8, 1,
    [
        // Row 0 (bottom): a run of two 1s, then an absolute run of three (odd: padded), end of line.
        2, 1, 0, 3, 2, 3, 0, 0, 0, 0,

        // Row 1: one 3, then delta right 2 and up 1: skips x 1..4 of row 1 and x 0..2 of row 2.
        1, 3, 0, 2, 2, 1,

        // Row 2 at x 3: one 2, end of bitmap; x 4 is skipped.
        1, 2, 0, 1,
    ], Palette(4, Four), colorsUsed: 4);

    [Fact]
    public void Rle8HandlesRunsAbsoluteRunsDeltaEndOfLineAndEndOfBitmap()
    {
        using var image = Image.Load(Rle8File());
        Assert.Equal(PixelFormat.Rgba8, image.Format);
        (byte, byte, byte, byte) r = (255, 0, 0, 255), g = (0, 255, 0, 255), b = (0, 0, 255, 255), d = (10, 20, 30, 255), t = (0, 0, 0, 0);
        Assert.Equal(Px(
            t, t, t, b, t, // top row = stored row 2
            d, t, t, t, t,
            g, g, b, d, r), Rgba(image));
    }

    [Theory]
    [InlineData(BmpSkippedPixels.Black)]
    [InlineData(BmpSkippedPixels.FirstPaletteColor)]
    public void SkippedPixelsCanBeOpaque(BmpSkippedPixels mode)
    {
        using var image = new BmpDecoder { SkippedPixels = mode }.Decode(Rle8File());
        Assert.Equal(PixelFormat.Rgb8, image.Format);
        var skipped = mode == BmpSkippedPixels.Black ? ((byte)0, (byte)0, (byte)0, (byte)255) : ((byte)255, (byte)0, (byte)0, (byte)255);
        Assert.Equal(skipped, (Rgba(image)[0], Rgba(image)[1], Rgba(image)[2], Rgba(image)[3]));
    }

    [Fact]
    public void Rle8WithoutSkipsIsOpaqueRgb()
    {
        var data = Build(40, 2, 1, 8, 1, [2, 3, 0, 1], Palette(4, Four), colorsUsed: 4);
        using var image = Image.Load(data);
        Assert.Equal(PixelFormat.Rgb8, image.Format);
        Assert.Equal(Px((10, 20, 30, 255), (10, 20, 30, 255)), Rgba(image));
    }

    [Fact]
    public void Rle4AlternatesNibblesAndPadsOddAbsoluteRuns()
    {
        // Run of 3 from 0x12: 1, 2, 1. Absolute run of 5 nibbles 3, 0, 2, 1, 0 in three bytes, padded to four.
        var data = Build(40, 8, 1, 4, 2, [3, 0x12, 0, 5, 0x30, 0x21, 0x00, 0xEE, 0, 1], Palette(4, Four), colorsUsed: 4);
        using var image = Image.Load(data);
        Assert.Equal(PixelFormat.Rgb8, image.Format);
        (byte, byte, byte, byte) r = (255, 0, 0, 255), g = (0, 255, 0, 255), b = (0, 0, 255, 255), d = (10, 20, 30, 255);
        Assert.Equal(Px(g, b, g, d, r, b, g, r), Rgba(image));
    }

    [Fact]
    public void Os2Rle24RepeatsTriplesAndPadsAbsoluteRuns()
    {
        // OS/2 2.x header, compression 4: run of 2 of BGR (1, 2, 3); absolute run of 3 (9 bytes, padded to 10); end.
        var data = Build(64, 5, 1, 24, 4, [2, 1, 2, 3, 0, 3, 7, 8, 9, 10, 11, 12, 13, 14, 15, 0xEE, 0, 1]);
        using var image = Image.Load(data);
        Assert.Equal(PixelFormat.Rgb8, image.Format);
        Assert.Equal(Px((3, 2, 1, 255), (3, 2, 1, 255), (9, 8, 7, 255), (12, 11, 10, 255), (15, 14, 13, 255)), Rgba(image));
    }

    [Fact]
    public void RunLengthDataEndingEarlyIsAnErrorUnlessImageDataIsTolerated()
    {
        var data = Build(40, 2, 2, 8, 1, [2, 1, 0, 0], Palette(4, Four), colorsUsed: 4);
        Assert.Throws<InvalidImageContentException>(() => Image.Load(data));
        using var image = Image.Load(data, new LoadOptions { Integrity = DecodeIntegrity.TolerateImageData });
        Assert.Equal(Px((0, 0, 0, 0), (0, 0, 0, 0), (0, 255, 0, 255), (0, 255, 0, 255)), Rgba(image));
    }

    // ---------------- integrity ----------------

    [Fact]
    public void TruncatedPixelsFollowTheIntegrityMode()
    {
        var full = Build(40, 2, 3, 24, 0, Rows([1, 2, 3, 4, 5, 6], [7, 8, 9, 10, 11, 12], [13, 14, 15, 16, 17, 18]));
        var data = full[..^10]; // the last stored (top) row is incomplete

        Assert.Throws<InvalidImageContentException>(() => Image.Load(data, new LoadOptions { Integrity = DecodeIntegrity.Strict }));
        Assert.Throws<InvalidImageContentException>(() => Image.Load(data, new LoadOptions { Integrity = DecodeIntegrity.TolerateAncillary }));
        using var image = Image.Load(data, new LoadOptions { Integrity = DecodeIntegrity.TolerateImageData });
        var pixels = Rgba(image);
        Assert.Equal(Px((0, 0, 0, 255), (0, 0, 0, 255)), pixels[..8]);
        Assert.Equal(Px((3, 2, 1, 255), (6, 5, 4, 255)), pixels[16..]);
    }

    [Fact]
    public void ImpossibleHeadersAreRejected()
    {
        Assert.Throws<InvalidImageContentException>(() => Image.Load(Build(40, 0, 1, 24, 0, Rows([1, 2, 3]))));
        Assert.Throws<InvalidImageContentException>(() => Image.Load(Build(40, 1, 1, 7, 0, Rows([1, 2, 3]))));
        Assert.Throws<InvalidImageContentException>(() => Image.Load(Build(40, 1, 1, 24, 1, Rows([1, 2, 3]))));
        Assert.Throws<ImageFormatNotSupportedException>(() => Image.Load(Build(64, 1, 1, 1, 3, Rows([1]))));
    }

    [Fact]
    public void IdentifyAgreesWithDecode()
    {
        var data = Build(108, 3, 2, 32, 3, Rows(new byte[12], new byte[12]), masks: [0xFF0000, 0xFF00, 0xFF, 0xFF000000]);
        var info = Image.Identify(data);
        using var image = Image.Load(data);
        Assert.Equal((image.Width, image.Height, image.Format), (info.Width, info.Height, info.PixelFormat));
        Assert.Equal(32, info.BitsPerPixel);
        Assert.Same(ImageFormats.Bmp, info.Format);
    }

    // ---------------- encoding ----------------

    private static Image Noise(int width, int height, PixelFormat format, int seed)
    {
        var bytes = new byte[width * height * format.BytesPerPixel];
        new Random(seed).NextBytes(bytes);
        using var wrapped = Image.Wrap(bytes, width, height, format);
        return wrapped.Clone();
    }

    private static byte[] Encode(Image image, BmpEncoder encoder)
    {
        using var stream = new MemoryStream();
        image.Save(stream, encoder);
        return stream.ToArray();
    }

    [Theory]
    [InlineData(24, false)]
    [InlineData(24, true)]
    [InlineData(32, false)]
    public void TrueColourRoundTripsExactly(int bits, bool topDown)
    {
        using var image = Noise(37, 23, PixelFormat.Rgb8, bits);
        var data = Encode(image, new BmpEncoder { BitsPerPixel = bits, TopDown = topDown });
        Assert.Equal(54 + (((37 * bits) + 31) / 32 * 4 * 23), data.Length);
        Assert.Equal(topDown ? -23 : 23, BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(22)));
        using var decoded = Image.Load(data);
        Assert.Equal(PixelFormat.Rgb8, decoded.Format);
        Assert.Equal(Rgba(image), Rgba(decoded));
    }

    [Fact]
    public void ALargeImageRoundTripsThroughParallelRows()
    {
        using var image = Noise(1501, 700, PixelFormat.Rgb8, 5);
        using var decoded = Image.Load(Encode(image, new BmpEncoder()));
        Assert.Equal(Rgba(image), Rgba(decoded));

        using var rgba = Noise(999, 500, PixelFormat.Rgba8, 6);
        using var decodedRgba = Image.Load(Encode(rgba, new BmpEncoder()));
        Assert.Equal(Rgba(rgba), Rgba(decodedRgba));
    }

    [Fact]
    public void AlphaIsKeptThroughAV4HeaderOrDropped()
    {
        using var image = Noise(9, 5, PixelFormat.Rgba8, 1);
        var data = Encode(image, new BmpEncoder());
        Assert.Equal(108, BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(14)));
        Assert.Equal(32, BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(28)));
        Assert.Equal(3u, BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(30)));
        using var decoded = Image.Load(data);
        Assert.Equal(PixelFormat.Rgba8, decoded.Format);
        Assert.Equal(Rgba(image), Rgba(decoded));

        using var opaque = Image.Load(Encode(image, new BmpEncoder { KeepTransparency = false }));
        Assert.Equal(PixelFormat.Rgb8, opaque.Format);
        var expected = Rgba(image);
        for (var i = 3; i < expected.Length; i += 4)
        {
            expected[i] = 255;
        }

        Assert.Equal(expected, Rgba(opaque));

        // Without a depth, an image without alpha is 24-bit.
        using var rgb = Noise(4, 4, PixelFormat.Rgb8, 2);
        Assert.Equal(24, BinaryPrimitives.ReadUInt16LittleEndian(Encode(rgb, new BmpEncoder()).AsSpan(28)));
    }

    [Theory]
    [InlineData(BmpSixteenBitLayout.Rgb555, 31, 31, 31)]
    [InlineData(BmpSixteenBitLayout.Rgb565, 31, 63, 31)]
    [InlineData(BmpSixteenBitLayout.Argb1555, 31, 31, 31)]
    public void SixteenBitLayoutsRoundTripTheirLevels(BmpSixteenBitLayout layout, int maxR, int maxG, int maxB)
    {
        // Every level the layout can hold, written and read back unchanged.
        var width = 64;
        var bytes = new byte[width * 4];
        for (var x = 0; x < width; x++)
        {
            bytes[x * 4] = (byte)(((x % (maxR + 1) * 255) + (maxR / 2)) / maxR);
            bytes[(x * 4) + 1] = (byte)(((x % (maxG + 1) * 255) + (maxG / 2)) / maxG);
            bytes[(x * 4) + 2] = (byte)(((x % (maxB + 1) * 255) + (maxB / 2)) / maxB);
            bytes[(x * 4) + 3] = layout == BmpSixteenBitLayout.Argb1555 && x % 3 == 0 ? (byte)0 : (byte)255;
        }

        using var wrapped = Image.Wrap(bytes, width, 1, PixelFormat.Rgba8);
        var data = Encode(wrapped, new BmpEncoder { BitsPerPixel = 16, SixteenBitLayout = layout });
        Assert.Equal(layout == BmpSixteenBitLayout.Rgb555 ? 0u : 3u, BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(30)));
        using var decoded = Image.Load(data);
        Assert.Equal(layout == BmpSixteenBitLayout.Argb1555 ? PixelFormat.Rgba8 : PixelFormat.Rgb8, decoded.Format);
        if (layout != BmpSixteenBitLayout.Argb1555)
        {
            for (var i = 3; i < bytes.Length; i += 4)
            {
                bytes[i] = 255;
            }
        }

        Assert.Equal(bytes, Rgba(decoded));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(4)]
    [InlineData(8)]
    public void PaletteDepthsRoundTripAnImageOfThatManyColours(int bits)
    {
        var colors = Enumerable.Range(0, 1 << bits).Select(i => new Rgba8((byte)(i * 37), (byte)(255 - i), (byte)(i * 11), 255)).ToArray();
        var random = new Random(bits);
        var bytes = new byte[19 * 7 * 3];
        for (var i = 0; i < 19 * 7; i++)
        {
            var c = colors[random.Next(colors.Length)];
            (bytes[i * 3], bytes[(i * 3) + 1], bytes[(i * 3) + 2]) = (c.R, c.G, c.B);
        }

        using var image = Image.Wrap(bytes, 19, 7, PixelFormat.Rgb8);
        var data = Encode(image, new BmpEncoder { BitsPerPixel = bits, Quantizer = new PaletteQuantizer(colors) { Dither = null, Matching = ColorMatching.Exact } });
        Assert.Equal(1 << bits, BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(46)));
        using var decoded = Image.Load(data);
        Assert.Equal(PixelFormat.Rgb8, decoded.Format);
        Assert.Equal(Rgba(image), Rgba(decoded));
    }

    [Fact]
    public void TheDefaultQuantiserFitsTheDepth()
    {
        using var image = Noise(32, 32, PixelFormat.Rgb8, 9);
        var data = Encode(image, new BmpEncoder { BitsPerPixel = 4 });
        Assert.True(BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(46)) <= 16);
        using var decoded = Image.Load(data);
        Assert.Equal(32, decoded.Width);
    }

    [Fact]
    public void GreyEightBitIsWrittenThroughAGreyTableExactly()
    {
        using var image = Noise(13, 6, PixelFormat.Gray8, 4);
        using var decoded = Image.Load(Encode(image, new BmpEncoder { BitsPerPixel = 8 }));
        Assert.Equal(Rgba(image), Rgba(decoded));
    }

    [Fact]
    public void AProfileGoesIntoAV5HeaderAndResolutionIsKept()
    {
        using var image = Noise(5, 3, PixelFormat.Rgb8, 3);
        image.Metadata.Icc = Enumerable.Range(0, 77).Select(i => (byte)i).ToArray();
        image.Metadata.Resolution = new Resolution(300, 150, ResolutionUnit.PerInch);
        var data = Encode(image, new BmpEncoder());
        Assert.Equal(124, BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(14)));
        using var decoded = Image.Load(data);
        Assert.Equal(image.Metadata.Icc, decoded.Metadata.Icc);
        Assert.Equal(11811, decoded.Metadata.Resolution.Horizontal);
        Assert.Equal(5906, decoded.Metadata.Resolution.Vertical);
        Assert.Equal(Rgba(image), Rgba(decoded));

        using var bare = Image.Load(Encode(image, new BmpEncoder { SkipMetadata = true }));
        Assert.Null(bare.Metadata.Icc);
    }

    [Fact]
    public void UnsupportedDepthsAreRefused()
    {
        using var image = Noise(2, 2, PixelFormat.Rgb8, 1);
        Assert.Throws<NotSupportedException>(() => Encode(image, new BmpEncoder { BitsPerPixel = 12 }));
    }

    [Fact]
    public void TheFormatCreatesTheEncoderAndTheDecoderReadsStreams()
    {
        Assert.IsType<BmpEncoder>(ImageFormats.Bmp.CreateEncoder());
        using var image = Noise(3, 3, PixelFormat.Rgb8, 8);
        using var stream = new MemoryStream(Encode(image, new BmpEncoder()));
        using var decoded = BmpDecoder.Default.Decode(stream);
        Assert.Equal(Rgba(image), Rgba(decoded));
        Assert.Same(ImageFormats.Bmp, decoded.Metadata.SourceFormat);
    }
}
