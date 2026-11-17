using System.Buffers.Binary;
using Indiko.Imaging.Benchmarks;
using Indiko.Imaging.Formats;
using Indiko.Imaging.Formats.Tga;

namespace Indiko.Imaging.Tests;

/// <summary>The TGA codec, against hand-built files (Truevision TGA File Format Specification 2.0).</summary>
public sealed class TgaTests
{
    // ---------------- building files ----------------

    /// <summary>A TGA file: header, image ID, colour map, data, and optionally an extension area and footer.</summary>
    private static byte[] Tga(
        int type,
        int depth,
        int width,
        int height,
        int descriptor,
        byte[] data,
        int mapFirst = 0,
        int mapLength = 0,
        int mapBits = 0,
        byte[]? map = null,
        byte[]? id = null,
        int? attributesType = null)
    {
        using var stream = new MemoryStream();
        var header = new byte[18];
        header[0] = (byte)(id?.Length ?? 0);
        header[1] = (byte)(map is null ? 0 : 1);
        header[2] = (byte)type;
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(3), (ushort)mapFirst);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(5), (ushort)mapLength);
        header[7] = (byte)mapBits;
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(12), (ushort)width);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(14), (ushort)height);
        header[16] = (byte)depth;
        header[17] = (byte)descriptor;
        stream.Write(header);
        stream.Write(id ?? []);
        stream.Write(map ?? []);
        stream.Write(data);

        if (attributesType is { } attributes)
        {
            var offset = (uint)stream.Position;
            var extension = new byte[495];
            BinaryPrimitives.WriteUInt16LittleEndian(extension, 495);
            extension[494] = (byte)attributes;
            stream.Write(extension);

            var footer = new byte[26];
            BinaryPrimitives.WriteUInt32LittleEndian(footer, offset);
            "TRUEVISION-XFILE.\0"u8.CopyTo(footer.AsSpan(8));
            stream.Write(footer);
        }

        return stream.ToArray();
    }

    private static byte[] Rgba(Image image)
    {
        var pixels = new byte[image.Width * image.Height * 4];
        image.CopyPixels(pixels, ExchangeFormat.Rgba8);
        return pixels;
    }

    private static byte[] Bytes(Image image, PixelFormat format)
    {
        Assert.Equal(format, image.Format);
        var all = new byte[image.Width * image.Height * format.BytesPerPixel];
        for (var y = 0; y < image.Height; y++)
        {
            image.Frames.Root.Pixels.GetRow(y).CopyTo(all.AsSpan(y * image.Width * format.BytesPerPixel));
        }

        return all;
    }

    /// <summary>16-bit A1R5G5B5 word, little-endian.</summary>
    private static byte[] Word(int a, int r, int g, int b)
    {
        var w = (a << 15) | (r << 10) | (g << 5) | b;
        return [(byte)w, (byte)(w >> 8)];
    }

    /// <summary>
    /// Where stored pixel (fileX, fileY) appears on screen, for each origin: the descriptor's bit 4
    /// runs pixels right to left, bit 5 runs rows top to bottom.
    /// </summary>
    private static byte[] Arrange(byte[] stored, int width, int height, int bytes, int descriptor)
    {
        var screen = new byte[stored.Length];
        var right = (descriptor & 0x10) != 0;
        var top = (descriptor & 0x20) != 0;
        for (var fy = 0; fy < height; fy++)
        {
            for (var fx = 0; fx < width; fx++)
            {
                var x = right ? width - 1 - fx : fx;
                var y = top ? fy : height - 1 - fy;
                stored.AsSpan((fy * width + fx) * bytes, bytes).CopyTo(screen.AsSpan((y * width + x) * bytes));
            }
        }

        return screen;
    }

    // ---------------- decoding ----------------

    public static TheoryData<int, int> Origins()
    {
        var data = new TheoryData<int, int>();
        foreach (var depth in new[] { 8, 15, 24, 32 })
        {
            foreach (var descriptor in new[] { 0x00, 0x10, 0x20, 0x30 })
            {
                data.Add(depth, descriptor);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Origins))]
    public void EveryOriginPutsThePixelsInTheirPlace(int depth, int descriptor)
    {
        const int width = 3, height = 2;
        var stored = (depth + 7) / 8;
        var data = new byte[width * height * stored];
        for (var i = 0; i < data.Length; i++)
        {
            data[i] = (byte)(i * 7 + 3);
        }

        // 15-bit words have no alpha; keep the unused top bit clear.
        if (depth == 15)
        {
            for (var i = 1; i < data.Length; i += 2)
            {
                data[i] &= 0x7F;
            }
        }

        var alphaBits = depth == 32 ? 8 : 0;
        var file = Tga(depth == 8 ? 3 : 2, depth, width, height, descriptor | alphaBits, data);
        using var image = Image.Load(file);

        // The same pixels stored top-left, the arrangement this library is known to read.
        using var reference = Image.Load(Tga(depth == 8 ? 3 : 2, depth, width, height, 0x20 | alphaBits, Arrange(data, width, height, stored, descriptor)));
        Assert.Equal(Rgba(reference), Rgba(image));

        // And the top-left file itself, against the specification's byte order.
        var expected = depth switch
        {
            8 => data.Select(v => new byte[] { v, v, v, 255 }).SelectMany(p => p),
            24 => data.Chunk(3).SelectMany(p => new byte[] { p[2], p[1], p[0], 255 }),
            32 => data.Chunk(4).SelectMany(p => new byte[] { p[2], p[1], p[0], p[3] }),
            _ => data.Chunk(2).SelectMany(p =>
            {
                var w = p[0] | (p[1] << 8);
                return new[] { Widen((w >> 10) & 31), Widen((w >> 5) & 31), Widen(w & 31), (byte)255 };
            }),
        };
        Assert.Equal(Arrange(expected.ToArray(), width, height, 4, descriptor), Rgba(image));
    }

    private static byte Widen(int v) => (byte)Math.Round(v * 255 / 31.0, MidpointRounding.AwayFromZero);

    [Fact]
    public void TwentyFourBitsAreBgrAndDecodeToRgb8()
    {
        using var image = Image.Load(Tga(2, 24, 2, 1, 0x20, [1, 2, 3, 4, 5, 6]));
        Assert.Equal([3, 2, 1, 6, 5, 4], Bytes(image, PixelFormat.Rgb8));
        Assert.Same(ImageFormats.Tga, image.Metadata.SourceFormat);
    }

    [Fact]
    public void ThirtyTwoBitsWithAttributeBitsHaveAlpha()
    {
        using var image = Image.Load(Tga(2, 32, 2, 1, 0x28, [1, 2, 3, 4, 5, 6, 7, 8]));
        Assert.Equal([3, 2, 1, 4, 7, 6, 5, 8], Bytes(image, PixelFormat.Rgba8));
    }

    [Fact]
    public void ThirtyTwoBitsWithoutAttributeBitsAreOpaque()
    {
        using var image = Image.Load(Tga(2, 32, 2, 1, 0x20, [1, 2, 3, 4, 5, 6, 7, 8]));
        Assert.Equal([3, 2, 1, 7, 6, 5], Bytes(image, PixelFormat.Rgb8));
    }

    [Theory]
    [InlineData(0, false)] // no alpha data
    [InlineData(1, false)] // undefined, may be ignored
    [InlineData(2, false)] // undefined, should be retained: not alpha either
    [InlineData(3, true)]  // alpha
    public void TheExtensionAreaDecidesWhetherThirtyTwoBitsHaveAlpha(int attributesType, bool alpha)
    {
        // The descriptor claims eight attribute bits; the extension area overrides it.
        using var image = Image.Load(Tga(2, 32, 2, 1, 0x28, [1, 2, 3, 4, 5, 6, 7, 8], attributesType: attributesType));
        if (alpha)
        {
            Assert.Equal([3, 2, 1, 4, 7, 6, 5, 8], Bytes(image, PixelFormat.Rgba8));
        }
        else
        {
            Assert.Equal([3, 2, 1, 7, 6, 5], Bytes(image, PixelFormat.Rgb8));
        }

        Assert.Equal(image.Format, Image.Identify(Tga(2, 32, 2, 1, 0x28, new byte[8], attributesType: attributesType)).PixelFormat);
    }

    [Fact]
    public void AttributesTypeFourIsPremultipliedAlpha()
    {
        using var image = Image.Load(Tga(2, 32, 1, 1, 0x20, [10, 20, 30, 128], attributesType: 4));
        Assert.Equal([30, 20, 10, 128], Bytes(image, PixelFormat.Rgba8Premultiplied));
    }

    [Fact]
    public void AnExtensionAreaClaimingAlphaOverridesMissingAttributeBits()
    {
        using var image = Image.Load(Tga(2, 32, 1, 1, 0x20, [10, 20, 30, 40], attributesType: 3));
        Assert.Equal([30, 20, 10, 40], Bytes(image, PixelFormat.Rgba8));
    }

    [Fact]
    public void SixteenBitsWithAnAttributeBitHaveOneBitAlpha()
    {
        var data = Word(1, 31, 16, 1).Concat(Word(0, 0, 3, 30)).ToArray();
        using var image = Image.Load(Tga(2, 16, 2, 1, 0x21, data));
        Assert.Equal([255, 132, 8, 255, 0, 25, 247, 0], Bytes(image, PixelFormat.Rgba8));
    }

    [Theory]
    [InlineData(15, 0)]
    [InlineData(16, 0)]
    public void FifteenAndSixteenBitsWithoutAttributeBitsAreOpaqueRgb(int depth, int descriptor)
    {
        var data = Word(0, 31, 16, 1).Concat(Word(1, 0, 3, 30)).ToArray();
        using var image = Image.Load(Tga(2, depth, 2, 1, descriptor | 0x20, data));
        Assert.Equal([255, 132, 8, 0, 25, 247], Bytes(image, PixelFormat.Rgb8));
    }

    [Fact]
    public void FiveBitComponentsWidenByRounding()
    {
        var data = Enumerable.Range(0, 32).SelectMany(v => Word(0, v, v, v)).ToArray();
        using var image = Image.Load(Tga(2, 15, 32, 1, 0x20, data));
        var rgb = Bytes(image, PixelFormat.Rgb8);
        for (var v = 0; v < 32; v++)
        {
            Assert.Equal((v * 255 + 15) / 31, rgb[v * 3]);
        }
    }

    [Fact]
    public void GreyDecodesToGray8()
    {
        using var image = Image.Load(Tga(3, 8, 3, 1, 0x20, [0, 128, 255]));
        Assert.Equal([0, 128, 255], Bytes(image, PixelFormat.Gray8));
    }

    [Fact]
    public void SixteenBitGreyWithAttributeBitsIsGreyAndAlpha()
    {
        using var withAlpha = Image.Load(Tga(3, 16, 2, 1, 0x28, [10, 200, 20, 100]));
        Assert.Equal([10, 200, 20, 100], Bytes(withAlpha, PixelFormat.GrayAlpha8));

        using var without = Image.Load(Tga(3, 16, 2, 1, 0x20, [10, 200, 20, 100]));
        Assert.Equal([10, 20], Bytes(without, PixelFormat.Gray8));
    }

    [Fact]
    public void TheImageIdIsSkipped()
    {
        using var image = Image.Load(Tga(2, 24, 1, 1, 0x20, [1, 2, 3], id: "hello"u8.ToArray()));
        Assert.Equal([3, 2, 1], Bytes(image, PixelFormat.Rgb8));
    }

    // ---------------- colour maps ----------------

    [Fact]
    public void ColourMapEntriesStartAtTheFirstEntryIndex()
    {
        // Entries 2, 3 and 4; index 0 lies outside the map and reads as black.
        byte[] map = [1, 2, 3, 4, 5, 6, 7, 8, 9];
        using var image = Image.Load(Tga(1, 8, 4, 1, 0x20, [2, 3, 4, 0], mapFirst: 2, mapLength: 3, mapBits: 24, map: map));
        Assert.Equal([3, 2, 1, 6, 5, 4, 9, 8, 7, 0, 0, 0], Bytes(image, PixelFormat.Rgb8));
    }

    [Fact]
    public void ThirtyTwoBitColourMapsCarryAlpha()
    {
        byte[] map = [1, 2, 3, 4, 5, 6, 7, 8];
        using var image = Image.Load(Tga(1, 8, 2, 1, 0x28, [1, 0], mapLength: 2, mapBits: 32, map: map));
        Assert.Equal([7, 6, 5, 8, 3, 2, 1, 4], Bytes(image, PixelFormat.Rgba8));
    }

    [Theory]
    [InlineData(15, 0x20)]
    [InlineData(16, 0x20)]
    [InlineData(16, 0x21)]
    public void SixteenAndFifteenBitColourMapsWiden(int mapBits, int descriptor)
    {
        var map = Word(1, 31, 16, 1).Concat(Word(0, 0, 3, 30)).ToArray();
        using var image = Image.Load(Tga(1, 8, 2, 1, descriptor, [1, 0], mapLength: 2, mapBits: mapBits, map: map));
        if (mapBits == 16 && (descriptor & 0x0F) != 0)
        {
            Assert.Equal([0, 25, 247, 0, 255, 132, 8, 255], Bytes(image, PixelFormat.Rgba8));
        }
        else
        {
            Assert.Equal([0, 25, 247, 255, 132, 8], Bytes(image, PixelFormat.Rgb8));
        }
    }

    [Fact]
    public void SixteenBitIndicesReachTheWholeMap()
    {
        var map = new byte[300 * 3];
        map[299 * 3] = 9;
        map[299 * 3 + 1] = 8;
        map[299 * 3 + 2] = 7;
        map[0] = 1;
        using var image = Image.Load(Tga(1, 16, 2, 1, 0x20, [0x2B, 0x01, 0, 0], mapLength: 300, mapBits: 24, map: map));
        Assert.Equal([7, 8, 9, 0, 0, 1], Bytes(image, PixelFormat.Rgb8));
    }

    [Fact]
    public void RunLengthColourMappedImagesDecode()
    {
        byte[] map = [10, 20, 30, 40, 50, 60];
        byte[] data = [0x82, 1, 0x00, 0];
        using var image = Image.Load(Tga(9, 8, 2, 2, 0x20, data, mapLength: 2, mapBits: 24, map: map));
        Assert.Equal([60, 50, 40, 60, 50, 40, 60, 50, 40, 30, 20, 10], Bytes(image, PixelFormat.Rgb8));
    }

    [Fact]
    public void AColourMapThatEndsEarlyIsMalformed() =>
        Assert.Throws<InvalidImageContentException>(() => Image.Load(Tga(1, 8, 1, 1, 0x20, [], mapLength: 200, mapBits: 24, map: new byte[30])));

    // ---------------- run-length encoding ----------------

    [Fact]
    public void RepeatPacketsMayRunIntoTheNextRow()
    {
        // 3×2: four of X, then raw Y, Z.
        byte[] data = [0x83, 1, 2, 3, 0x01, 4, 5, 6, 7, 8, 9];
        using var image = Image.Load(Tga(10, 24, 3, 2, 0x20, data));
        Assert.Equal([3, 2, 1, 3, 2, 1, 3, 2, 1, 3, 2, 1, 6, 5, 4, 9, 8, 7], Bytes(image, PixelFormat.Rgb8));
    }

    [Fact]
    public void RawPacketsMayRunIntoTheNextRow()
    {
        // 3×2: raw A, B, C, D, then two of E.
        byte[] data = [0x03, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 0x81, 13, 14, 15];
        using var image = Image.Load(Tga(10, 24, 3, 2, 0x20, data));
        Assert.Equal([3, 2, 1, 6, 5, 4, 9, 8, 7, 12, 11, 10, 15, 14, 13, 15, 14, 13], Bytes(image, PixelFormat.Rgb8));
    }

    [Fact]
    public void APacketMaySpanSeveralRows()
    {
        // 2×3: five of X, then raw Y; stored bottom-up.
        byte[] data = [0x84, 1, 0x00, 2];
        using var image = Image.Load(Tga(11, 8, 2, 3, 0x00, data));
        Assert.Equal([1, 2, 1, 1, 1, 1], Bytes(image, PixelFormat.Gray8));
    }

    [Theory]
    [InlineData(0x00)]
    [InlineData(0x10)]
    [InlineData(0x20)]
    [InlineData(0x30)]
    public void LargeRunLengthImagesWithPacketsAcrossRowsDecodeInParallel(int descriptor)
    {
        // Big enough for the parallel path, with packets of every length placed regardless of rows.
        const int width = 333, height = 1000;
        var random = new Random(11);
        var stored = new byte[width * height * 4];
        using var data = new MemoryStream();
        var pixel = 0;
        while (pixel < width * height)
        {
            var count = Math.Min(random.Next(1, 129), width * height - pixel);
            var value = new byte[4];
            if (random.Next(2) == 0)
            {
                random.NextBytes(value);
                data.WriteByte((byte)(0x80 | (count - 1)));
                data.Write(value);
                for (var i = 0; i < count; i++)
                {
                    value.CopyTo(stored, (pixel + i) * 4);
                }
            }
            else
            {
                data.WriteByte((byte)(count - 1));
                var raw = new byte[count * 4];
                random.NextBytes(raw);
                data.Write(raw);
                raw.CopyTo(stored, pixel * 4);
            }

            pixel += count;
        }

        using var image = Image.Load(Tga(10, 32, width, height, descriptor | 8, data.ToArray()));
        var expected = Arrange(stored, width, height, 4, descriptor);
        for (var i = 0; i < expected.Length; i += 4)
        {
            (expected[i], expected[i + 2]) = (expected[i + 2], expected[i]);
        }

        Assert.Equal(expected, Bytes(image, PixelFormat.Rgba8));
    }

    // ---------------- damage ----------------

    [Theory]
    [InlineData(2)]
    [InlineData(10)]
    public void TruncatedPixelDataFailsUnlessDamageIsTolerated(int type)
    {
        // 2×2 grey-free 24-bit image; three of four pixels present.
        var data = type == 2
            ? new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9 }
            : [0x02, 1, 2, 3, 4, 5, 6, 7, 8, 9, 0x81];
        var file = Tga(type, 24, 2, 2, 0x20, data);
        Assert.Throws<InvalidImageContentException>(() => Image.Load(file, new LoadOptions { Integrity = DecodeIntegrity.Strict }));
        Assert.Throws<InvalidImageContentException>(() => Image.Load(file, new LoadOptions { Integrity = DecodeIntegrity.TolerateAncillary }));

        using var partial = Image.Load(file, new LoadOptions { Integrity = DecodeIntegrity.TolerateImageData });
        Assert.Equal([3, 2, 1, 6, 5, 4, 9, 8, 7, 0, 0, 0], Bytes(partial, PixelFormat.Rgb8));
    }

    [Fact]
    public void TruncatedBottomUpDataBlanksTheTopRows()
    {
        var file = Tga(3, 8, 2, 3, 0x00, [1, 2, 3]);
        using var partial = Image.Load(file, new LoadOptions { Integrity = DecodeIntegrity.TolerateImageData });
        Assert.Equal([0, 0, 3, 0, 1, 2], Bytes(partial, PixelFormat.Gray8));
    }

    [Theory]
    [InlineData(2, 12)] // 12-bit true colour
    [InlineData(3, 24)] // 24-bit grey
    [InlineData(1, 24)] // 24-bit indices
    public void UndefinedDepthsAreMalformed(int type, int depth)
    {
        var file = Tga(type, depth, 1, 1, 0x20, new byte[4], mapLength: type == 1 ? 1 : 0, mapBits: 24, map: type == 1 ? new byte[3] : null);
        Assert.ThrowsAny<Exception>(() => Image.Load(file));
    }

    // ---------------- encoding ----------------

    public static TheoryData<TgaBitsPerPixel, TgaCompression, TgaOrigin> EncoderVariants()
    {
        var data = new TheoryData<TgaBitsPerPixel, TgaCompression, TgaOrigin>();
        foreach (var bits in new[] { TgaBitsPerPixel.Bit8, TgaBitsPerPixel.Bit16, TgaBitsPerPixel.Bit24, TgaBitsPerPixel.Bit32 })
        {
            foreach (var compression in new[] { TgaCompression.None, TgaCompression.RunLength })
            {
                foreach (var origin in new[] { TgaOrigin.BottomLeft, TgaOrigin.TopLeft })
                {
                    data.Add(bits, compression, origin);
                }
            }
        }

        return data;
    }

    /// <summary>An image whose values the given depth holds exactly, with runs and noise.</summary>
    private static Image Source(TgaBitsPerPixel bits, int width, int height)
    {
        var random = new Random(5);
        var format = bits switch
        {
            TgaBitsPerPixel.Bit8 => PixelFormat.Gray8,
            TgaBitsPerPixel.Bit24 => PixelFormat.Rgb8,
            _ => PixelFormat.Rgba8,
        };

        var bytes = new byte[width * height * format.BytesPerPixel];
        random.NextBytes(bytes);

        // Runs of equal pixels in the first rows, including whole rows.
        var pixelBytes = format.BytesPerPixel;
        for (var i = pixelBytes; i < Math.Min(bytes.Length, width * 3 * pixelBytes); i++)
        {
            bytes[i] = bytes[i % pixelBytes];
        }

        if (bits == TgaBitsPerPixel.Bit16)
        {
            for (var i = 0; i < bytes.Length; i++)
            {
                bytes[i] = i % 4 == 3 ? (bytes[i] >= 128 ? (byte)255 : (byte)0) : Widen(bytes[i] >> 3);
            }
        }

        return Image.FromPixels(bytes, width, height, PixelConverter(format));
    }

    private static ExchangeFormat PixelConverter(PixelFormat format) =>
        format == PixelFormat.Gray8 ? ExchangeFormat.Gray8 : format == PixelFormat.Rgb8 ? ExchangeFormat.Rgb8 : ExchangeFormat.Rgba8;

    [Theory]
    [MemberData(nameof(EncoderVariants))]
    public void EncodingRoundTripsExactly(TgaBitsPerPixel bits, TgaCompression compression, TgaOrigin origin)
    {
        foreach (var (width, height) in new[] { (37, 9), (700, 400) })
        {
            using var source = Source(bits, width, height);
            using var stream = new MemoryStream();
            source.Save(stream, new TgaEncoder { BitsPerPixel = bits, Compression = compression, Origin = origin });
            var file = stream.ToArray();

            Assert.Equal((byte)((bits == TgaBitsPerPixel.Bit8 ? 3 : 2) + (compression == TgaCompression.RunLength ? 8 : 0)), file[2]);
            Assert.Equal((byte)bits, file[16]);
            Assert.Equal(origin == TgaOrigin.TopLeft ? 0x20 : 0, file[17] & 0x30);
            Assert.True(file.AsSpan(file.Length - 18).SequenceEqual("TRUEVISION-XFILE.\0"u8));

            using var decoded = Image.Load(file);
            Assert.Equal(source.Format, decoded.Format);
            Assert.Equal(Rgba(source), Rgba(decoded));
            Assert.Equal(source.Format, Image.Identify(file).PixelFormat);
        }
    }

    [Fact]
    public void TheEncoderChoosesTheDepthByTheImage()
    {
        foreach (var (format, depth, alphaBits) in new[] { (PixelFormat.Gray8, 8, 0), (PixelFormat.Rgb8, 24, 0), (PixelFormat.Rgba8, 32, 8), (PixelFormat.GrayAlpha8, 32, 8), (PixelFormat.Rgb16, 24, 0) })
        {
            using var image = Image.Create(4, 2, format);
            using var stream = new MemoryStream();
            image.Save(stream, ImageFormats.Tga.CreateEncoder()!);
            var file = stream.ToArray();
            Assert.Equal(depth, file[16]);
            Assert.Equal(alphaBits, file[17] & 0x0F);
            Assert.Equal(0, file[17] & 0x30); // bottom-left by default
            Assert.Equal(18 + 4 * 2 * depth / 8 + 26, file.Length);
        }
    }

    [Fact]
    public void SixteenBitsWithoutAlphaSetTheTopBit()
    {
        using var image = Image.FromPixels([255, 0, 0], 1, 1, ExchangeFormat.Rgb8);
        using var stream = new MemoryStream();
        image.Save(stream, new TgaEncoder { BitsPerPixel = TgaBitsPerPixel.Bit16 });
        var file = stream.ToArray();
        Assert.Equal(0, file[17] & 0x0F);
        Assert.Equal(0x8000 | (31 << 10), BinaryPrimitives.ReadUInt16LittleEndian(file.AsSpan(18)));
    }

    [Fact]
    public void RunLengthPacketsNeverCrossRows()
    {
        using var image = Image.FromPixels(Enumerable.Repeat((byte)7, 4 * 2 * 3).ToArray(), 4, 2, ExchangeFormat.Rgb8);
        using var stream = new MemoryStream();
        image.Save(stream, new TgaEncoder { Compression = TgaCompression.RunLength, Origin = TgaOrigin.TopLeft });
        var file = stream.ToArray();
        Assert.Equal([0x83, 7, 7, 7, 0x83, 7, 7, 7], file.AsSpan(18, file.Length - 18 - 26).ToArray());
    }

    [Fact]
    public void RunLengthEncodingMixesRawAndRepeatPackets()
    {
        // A B B B C D: raw A, three of B, raw C D.
        byte[] grey = [1, 2, 2, 2, 3, 4];
        using var image = Image.FromPixels(grey, 6, 1, ExchangeFormat.Gray8);
        using var stream = new MemoryStream();
        image.Save(stream, new TgaEncoder { Compression = TgaCompression.RunLength });
        var file = stream.ToArray();
        Assert.Equal([0x00, 1, 0x82, 2, 0x01, 3, 4], file.AsSpan(18, file.Length - 18 - 26).ToArray());
    }

    [Fact]
    public void OneBytePixelsNeedThreeEqualForARepeatPacket()
    {
        // A B B C C C: raw A B B, three of C. Two equal grey pixels save nothing as a repeat packet.
        byte[] grey = [1, 2, 2, 3, 3, 3];
        using var image = Image.FromPixels(grey, 6, 1, ExchangeFormat.Gray8);
        using var stream = new MemoryStream();
        image.Save(stream, new TgaEncoder { Compression = TgaCompression.RunLength });
        var file = stream.ToArray();
        Assert.Equal([0x02, 1, 2, 2, 0x82, 3], file.AsSpan(18, file.Length - 18 - 26).ToArray());
    }

    [Theory]
    [InlineData(TgaBitsPerPixel.Bit8)]
    [InlineData(TgaBitsPerPixel.Bit16)]
    [InlineData(TgaBitsPerPixel.Bit24)]
    [InlineData(TgaBitsPerPixel.Bit32)]
    public void TheWorstRunLengthRowsStayWithinOneHeaderPer128Pixels(TgaBitsPerPixel bits)
    {
        // Single pixels between pairs and triples: the pattern that makes packets most expensive.
        const int width = 1000;
        var stored = (int)bits / 8;
        var format = bits == TgaBitsPerPixel.Bit8 ? ExchangeFormat.Gray8 : ExchangeFormat.Rgba8;
        var bytesPerPixel = format == ExchangeFormat.Gray8 ? 1 : 4;
        var pixels = new byte[width * bytesPerPixel];
        int[] pattern = [0, 1, 1, 2, 3, 3, 3];
        for (var x = 0; x < width; x++)
        {
            pixels.AsSpan(x * bytesPerPixel, bytesPerPixel).Fill((byte)(x / pattern.Length * 4 + pattern[x % pattern.Length]));
        }

        using var image = Image.FromPixels(pixels, width, 1, format);
        using var stream = new MemoryStream();
        image.Save(stream, new TgaEncoder { BitsPerPixel = bits, Compression = TgaCompression.RunLength });
        Assert.True(stream.Length - 18 - 26 <= width * stored + (width + 127) / 128);
        using var decoded = Image.Load(stream.ToArray());
        Assert.Equal(width, decoded.Width);
    }

    [Fact]
    public void RunLengthPacketsHoldAtMost128Pixels()
    {
        using var image = Image.FromPixels(new byte[300], 300, 1, ExchangeFormat.Gray8);
        using var stream = new MemoryStream();
        image.Save(stream, new TgaEncoder { Compression = TgaCompression.RunLength });
        var file = stream.ToArray();
        Assert.Equal([0xFF, 0, 0xFF, 0, 0xAB, 0], file.AsSpan(18, file.Length - 18 - 26).ToArray());
    }

    [Theory]
    [InlineData(TgaCompression.None)]
    [InlineData(TgaCompression.RunLength)]
    public void EveryKindOfStreamReceivesTheSameBytes(TgaCompression compression)
    {
        using var image = Source(TgaBitsPerPixel.Bit24, 640, 480);
        var encoder = new TgaEncoder { Compression = compression };

        using var memory = new MemoryStream();
        image.Save(memory, encoder);
        var expected = memory.ToArray();

        // Behind a prefix.
        using var prefixed = new MemoryStream();
        prefixed.Write("prefix"u8);
        image.Save(prefixed, encoder);
        Assert.Equal(expected, prefixed.ToArray()[6..]);

        // A stream that is not a memory stream.
        using var inner = new MemoryStream();
        using var forward = new ForwardOnlyStream(inner);
        image.Save(forward, encoder);
        Assert.Equal(expected, inner.ToArray());

        // A memory stream over a fixed array, exposed and not.
        foreach (var visible in new[] { true, false })
        {
            var array = new byte[expected.Length + 10];
            using var fixedStream = new MemoryStream(array, 0, array.Length, writable: true, publiclyVisible: visible);
            image.Save(fixedStream, encoder);
            Assert.Equal(expected.Length, fixedStream.Position);
            Assert.Equal(expected, array[..expected.Length]);
        }
    }

    [Fact]
    public void ImagesLargerThanTgaCanHoldAreRejected()
    {
        using var image = Image.Create(65536, 1, PixelFormat.Gray8);
        Assert.Throws<ArgumentException>(() => image.Save(new MemoryStream(), new TgaEncoder()));
    }

    [Fact]
    public void TheFormatEncodesAndDecodes()
    {
        Assert.True(ImageFormats.Tga.CanDecode);
        Assert.True(ImageFormats.Tga.CanEncode);
        Assert.IsType<TgaEncoder>(ImageFormats.Tga.CreateEncoder());
    }

    [Fact]
    public void TheCorpusRunLengthFileDecodesLikeTheUncompressedOne()
    {
        var corpus = BenchEnvironment.Corpus;
        Assert.SkipUnless(File.Exists(Path.Combine(corpus.Folder, "photo-3mp.tga")) && File.Exists(Path.Combine(corpus.Folder, "photo-3mp-rle.tga")), "The corpus has not been generated.");
        using var raw = Image.Load(corpus.Read("photo-3mp.tga"));
        using var rle = Image.Load(corpus.Read("photo-3mp-rle.tga"));
        Assert.Equal(PixelFormat.Rgb8, raw.Format);
        Assert.Equal(Rgba(raw), Rgba(rle));
    }

    /// <summary>Writes through to another stream and offers nothing else.</summary>
    private sealed class ForwardOnlyStream(Stream inner) : Stream
    {
        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
    }
}
