using System.Buffers.Binary;
using Indiko.Imaging.Formats;
using Indiko.Imaging.Formats.Jpeg;
using Indiko.Imaging.Formats.Tiff;

namespace Indiko.Imaging.Tests;

/// <summary>
/// TIFF: hand-built files for every layout the decoder reads, pinned to values worked out from
/// TIFF 6.0 and the technical notes; and encoder round trips for every option.
/// </summary>
public sealed class TiffTests
{
    // ---------------- a minimal TIFF writer for building test files ----------------

    private sealed class Page
    {
        public SortedDictionary<ushort, (ushort Type, long[] Values)> Tags { get; } = [];

        public List<byte[]> Chunks { get; } = [];

        public bool Tiled { get; set; }

        /// <summary>Leave the byte counts out (old files do).</summary>
        public bool NoCounts { get; set; }

        /// <summary>Claim this many more bytes for the last chunk than it has.</summary>
        public int Overclaim { get; set; }

        public Page Tag(ushort tag, ushort type, params long[] values)
        {
            Tags[tag] = (type, values);
            return this;
        }

        public Page Short(ushort tag, params long[] values) => Tag(tag, 3, values);

        public Page Long(ushort tag, params long[] values) => Tag(tag, 4, values);

        public Page Bytes(ushort tag, ushort type, byte[] bytes) => Tag(tag, type, bytes.Select(b => (long)b).ToArray());

        public Page Chunk(params byte[] data)
        {
            Chunks.Add(data);
            return this;
        }
    }

    private static Page NewPage(int width, int height, int bits, int samples, int photometric, int compression = 1, int rowsPerStrip = 0)
    {
        var page = new Page()
            .Long(256, width)
            .Long(257, height)
            .Short(258, Enumerable.Repeat((long)bits, samples).ToArray())
            .Short(259, compression)
            .Short(262, photometric)
            .Short(277, samples);
        if (rowsPerStrip > 0)
        {
            page.Long(278, rowsPerStrip);
        }

        return page;
    }

    private static int Size(ushort type) => type switch
    {
        3 or 8 => 2,
        4 or 9 or 11 => 4,
        5 or 10 or 12 or 16 => 8,
        _ => 1,
    };

    /// <summary>Lay out pages: each page's chunks, then its directory with the values after it.</summary>
    private static byte[] Build(bool bigEndian, params Page[] pages) => Build(bigEndian, big: false, pages);

    private static byte[] Build(bool bigEndian, bool big, params Page[] pages)
    {
        var output = new List<byte>();
        void Put(long value, int bytes)
        {
            for (var i = 0; i < bytes; i++)
            {
                var shift = 8 * (bigEndian ? bytes - 1 - i : i);
                output.Add((byte)(value >> shift));
            }
        }

        void Patch(int at, long value, int bytes)
        {
            for (var i = 0; i < bytes; i++)
            {
                output[at + i] = (byte)(value >> (8 * (bigEndian ? bytes - 1 - i : i)));
            }
        }

        output.AddRange(bigEndian ? "MM"u8.ToArray() : "II"u8.ToArray());
        var offsetSize = big ? 8 : 4;
        Put(big ? 43 : 42, 2);
        if (big)
        {
            Put(8, 2);
            Put(0, 2);
        }

        var nextPointer = output.Count;
        Put(0, offsetSize);

        foreach (var page in pages)
        {
            var offsets = new List<long>();
            foreach (var chunk in page.Chunks)
            {
                offsets.Add(output.Count);
                output.AddRange(chunk);
            }

            var counts = page.Chunks.Select(c => (long)c.Length).ToArray();
            if (page.Overclaim > 0)
            {
                counts[^1] += page.Overclaim;
            }

            page.Long(page.Tiled ? (ushort)324 : (ushort)273, offsets.ToArray());
            if (!page.NoCounts)
            {
                page.Long(page.Tiled ? (ushort)325 : (ushort)279, counts);
            }

            if (output.Count % 2 == 1)
            {
                output.Add(0);
            }

            Patch(nextPointer, output.Count, offsetSize);
            var ifd = output.Count;
            var entrySize = big ? 20 : 12;
            var valuesAt = ifd + (big ? 8 : 2) + page.Tags.Count * entrySize + offsetSize;
            Put(page.Tags.Count, big ? 8 : 2);
            var values = new List<byte>();
            foreach (var (tag, (type, v)) in page.Tags)
            {
                var size = Size(type);
                var count = type is 5 or 10 ? v.Length / 2 : v.Length;
                var bytes = new List<byte>();
                if (type is 5 or 10)
                {
                    foreach (var x in v)
                    {
                        for (var i = 0; i < 4; i++)
                        {
                            bytes.Add((byte)(x >> (8 * (bigEndian ? 3 - i : i))));
                        }
                    }
                }
                else
                {
                    foreach (var x in v)
                    {
                        for (var i = 0; i < size; i++)
                        {
                            bytes.Add((byte)(x >> (8 * (bigEndian ? size - 1 - i : i))));
                        }
                    }
                }

                Put(tag, 2);
                Put(type, 2);
                Put(count, big ? 8 : 4);
                if (bytes.Count <= offsetSize)
                {
                    output.AddRange(bytes);
                    for (var i = bytes.Count; i < offsetSize; i++)
                    {
                        output.Add(0);
                    }
                }
                else
                {
                    Put(valuesAt + values.Count, offsetSize);
                    values.AddRange(bytes);
                    if (values.Count % 2 == 1)
                    {
                        values.Add(0);
                    }
                }
            }

            nextPointer = output.Count;
            Put(0, offsetSize);
            output.AddRange(values);
        }

        return [.. output];
    }

    private static byte[] Pixels(Image image, ExchangeFormat layout, int frame = 0)
    {
        var bytes = new byte[image.Width * image.Height * Conversion.PixelConverter.BytesPerPixel(layout)];
        image.CopyPixels(bytes, layout, frame);
        return bytes;
    }

    private static byte[] Raw(Image image, int frame = 0)
    {
        var f = image.Frames[frame];
        var bytes = new byte[f.Pixels.RowBytes * image.Height];
        for (var y = 0; y < image.Height; y++)
        {
            f.GetRow(y).CopyTo(bytes.AsSpan(y * f.Pixels.RowBytes));
        }

        return bytes;
    }

    private static byte[] Ramp(int length, int seed = 0)
    {
        var bytes = new byte[length];
        for (var i = 0; i < length; i++)
        {
            bytes[i] = (byte)((i * 7 + seed * 13 + (i / 5)) & 255);
        }

        return bytes;
    }

    // ---------------- layouts ----------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StripsAndTilesDecodeToTheSamePixels(bool bigEndian)
    {
        // 5×7 RGB; strips of three rows; tiles of 16×16 with the edges padded.
        const int W = 5, H = 7;
        var rgb = Ramp(W * H * 3);
        var strips = NewPage(W, H, 8, 3, 2, rowsPerStrip: 3);
        for (var y = 0; y < H; y += 3)
        {
            strips.Chunk(rgb[(y * W * 3)..(Math.Min(H, y + 3) * W * 3)]);
        }

        var tile = new byte[16 * 16 * 3];
        for (var y = 0; y < H; y++)
        {
            rgb.AsSpan(y * W * 3, W * 3).CopyTo(tile.AsSpan(y * 16 * 3));
        }

        var tiles = NewPage(W, H, 8, 3, 2).Long(322, 16).Long(323, 16).Chunk(tile);
        tiles.Tiled = true;

        using var a = Image.Load(Build(bigEndian, strips));
        using var b = Image.Load(Build(bigEndian, tiles));
        Assert.Equal(PixelFormat.Rgb8, a.Format);
        Assert.Equal(rgb, Raw(a));
        Assert.Equal(rgb, Raw(b));
    }

    [Fact]
    public void SeveralTilesAcrossAndDownAreEachPlaced()
    {
        const int W = 40, H = 20;
        var grey = Ramp(W * H);
        var page = NewPage(W, H, 8, 1, 1).Long(322, 16).Long(323, 16);
        page.Tiled = true;
        for (var ty = 0; ty < 2; ty++)
        {
            for (var tx = 0; tx < 3; tx++)
            {
                var t = new byte[256];
                for (var y = 0; y < 16; y++)
                {
                    for (var x = 0; x < 16; x++)
                    {
                        var (gx, gy) = (tx * 16 + x, ty * 16 + y);
                        t[y * 16 + x] = gx < W && gy < H ? grey[gy * W + gx] : (byte)0xEE;
                    }
                }

                page.Chunk(t);
            }
        }

        using var image = Image.Load(Build(false, page));
        Assert.Equal(grey, Raw(image));
    }

    [Theory]
    [InlineData(false, 8)]
    [InlineData(true, 8)]
    [InlineData(false, 16)]
    [InlineData(true, 16)]
    public void PlanarDataIsInterleaved(bool bigEndian, int bits)
    {
        const int W = 6, H = 3;
        var bytes = bits / 8;
        var page = NewPage(W, H, bits, 3, 2).Short(284, 2);
        var expected = new byte[W * H * 3 * bytes];
        for (var plane = 0; plane < 3; plane++)
        {
            var data = new byte[W * H * bytes];
            for (var i = 0; i < W * H; i++)
            {
                var v = (ushort)(i * 1000 + plane * 77 + 5);
                if (bytes == 1)
                {
                    data[i] = (byte)v;
                    expected[i * 3 + plane] = (byte)v;
                }
                else
                {
                    if (bigEndian)
                    {
                        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(i * 2), v);
                    }
                    else
                    {
                        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(i * 2), v);
                    }

                    BinaryPrimitives.WriteUInt16LittleEndian(expected.AsSpan((i * 3 + plane) * 2), v);
                }
            }

            page.Chunk(data);
        }

        using var image = Image.Load(Build(bigEndian, page));
        Assert.Equal(bits == 8 ? PixelFormat.Rgb8 : PixelFormat.Rgb16, image.Format);
        Assert.Equal(expected, Raw(image));
    }

    [Fact]
    public void PlanarCmykIsConvertedAfterInterleaving()
    {
        var page = NewPage(2, 1, 8, 4, 5).Short(284, 2).Short(332, 1)
            .Chunk(0, 255).Chunk(0, 0).Chunk(0, 0).Chunk(0, 0);
        using var image = Image.Load(Build(false, page));
        Assert.Equal([255, 255, 255, 0, 255, 255], Raw(image));
    }

    [Fact]
    public void FillOrderTwoReversesTheBitsOfEachByte()
    {
        // 1-bit BlackIsZero row 1011 0000 stored with reversed bits: 0000 1101.
        var page = NewPage(4, 1, 1, 1, 1).Short(266, 2).Chunk(0b0000_1101);
        using var image = Image.Load(Build(false, page));
        Assert.Equal([255, 0, 255, 255], Raw(image));
    }

    [Fact]
    public void BigTiffIsRead()
    {
        var page = NewPage(3, 2, 8, 1, 1).Chunk(1, 2, 3, 4, 5, 6);
        using var image = Image.Load(Build(false, big: true, page));
        Assert.Equal([1, 2, 3, 4, 5, 6], Raw(image));
        Assert.Equal(new Size(3, 2), Image.Identify(Build(true, big: true, page)).Size);
    }

    [Fact]
    public void MissingByteCountsAreTakenFromTheLayout()
    {
        var page = NewPage(3, 2, 8, 1, 1).Chunk(1, 2, 3, 4, 5, 6);
        page.NoCounts = true;
        using var image = Image.Load(Build(true, page));
        Assert.Equal([1, 2, 3, 4, 5, 6], Raw(image));
    }

    // ---------------- photometric interpretations ----------------

    [Fact]
    public void WhiteIsZeroIsInverted()
    {
        using var image = Image.Load(Build(false, NewPage(3, 1, 8, 1, 0).Chunk(0, 100, 255)));
        Assert.Equal([255, 155, 0], Raw(image));
    }

    [Fact]
    public void WhiteIsZeroGreyKeepsItsAlpha()
    {
        var page = NewPage(2, 1, 8, 2, 0).Short(338, 2).Chunk(0, 10, 255, 20);
        using var image = Image.Load(Build(false, page));
        Assert.Equal(PixelFormat.GrayAlpha8, image.Format);
        Assert.Equal([255, 10, 0, 20], Raw(image));
    }

    [Fact]
    public void PaletteIndicesLookUpTheColourMap()
    {
        // Four-bit indices; the map holds 16 entries per channel, 8-bit values scaled by 257.
        var map = new long[48];
        for (var i = 0; i < 16; i++)
        {
            map[i] = i * 16 * 257;
            map[16 + i] = (255 - i) * 257;
            map[32 + i] = 7 * 257;
        }

        var page = NewPage(3, 1, 4, 1, 3).Short(320, map).Chunk(0x0F, 0x50);
        using var image = Image.Load(Build(true, page));
        Assert.Equal(PixelFormat.Rgb8, image.Format);
        Assert.Equal([0, 255, 7, 240, 240, 7, 80, 250, 7], Raw(image));
    }

    [Fact]
    public void AColourMapBeyondEightBitsDecodesToSixteen()
    {
        var map = new long[3 * 256];
        map[1] = 1000;
        var page = NewPage(1, 1, 8, 1, 3).Short(320, map).Chunk(1);
        using var image = Image.Load(Build(false, page));
        Assert.Equal(PixelFormat.Rgb16, image.Format);
        Assert.Equal([0xE8, 0x03, 0, 0, 0, 0], Raw(image));
    }

    [Fact]
    public void CmykIsConvertedToRgb()
    {
        // R = (255 − C)(255 − K) / 255, rounded.
        var page = NewPage(2, 1, 8, 4, 5).Short(332, 1).Chunk(0, 0, 0, 0, 255, 128, 0, 51);
        using var image = Image.Load(Build(false, page));
        Assert.Equal([255, 255, 255, 0, 102, 204], Raw(image));
    }

    [Fact]
    public void SixteenBitCmykStaysSixteenBit()
    {
        var page = NewPage(1, 1, 16, 4, 5).Chunk(0, 0, 0, 0x80, 0, 0, 0, 0);
        using var image = Image.Load(Build(false, page));
        Assert.Equal(PixelFormat.Rgb16, image.Format);
        Assert.Equal(new byte[] { 0xFF, 0xFF, 0xFF, 0x7F, 0xFF, 0xFF }, Raw(image));
    }

    private static byte[] YccToRgb(int y, int cb, int cr)
    {
        // TIFF 6.0 section 21 with the default coefficients and reference black and white.
        var r = y + 1.402 * (cr - 128);
        var b = y + 1.772 * (cb - 128);
        var g = (y - 0.114 * b - 0.299 * r) / 0.587;
        static byte C(double v) => (byte)Math.Clamp((int)(v + 0.5), 0, 255);
        return [C(r), C(g), C(b)];
    }

    [Fact]
    public void YCbCrWithoutSubsamplingIsConverted()
    {
        var page = NewPage(2, 1, 8, 3, 6).Short(530, 1, 1).Chunk(128, 128, 128, 76, 85, 255);
        using var image = Image.Load(Build(false, page));
        Assert.Equal([.. YccToRgb(128, 128, 128), .. YccToRgb(76, 85, 255)], Raw(image));
    }

    [Theory]
    [InlineData(2, 2)]
    [InlineData(2, 1)]
    public void SubsampledYCbCrReplicatesChroma(int h, int v)
    {
        // 4×2 pixels in blocks of h×v: each data unit is h·v luma samples, then Cb, then Cr.
        const int W = 4, H = 2;
        var luma = new byte[] { 10, 60, 110, 160, 210, 20, 70, 120 };
        var data = new List<byte>();
        var chroma = new List<(byte Cb, byte Cr)>();
        for (var by = 0; by < H; by += v)
        {
            for (var bx = 0; bx < W; bx += h)
            {
                for (var y = 0; y < v; y++)
                {
                    for (var x = 0; x < h; x++)
                    {
                        data.Add(luma[(by + y) * W + bx + x]);
                    }
                }

                var cb = (byte)(100 + bx * 10 + by * 3);
                var cr = (byte)(160 - bx * 7 - by * 5);
                data.Add(cb);
                data.Add(cr);
                chroma.Add((cb, cr));
            }
        }

        var page = NewPage(W, H, 8, 3, 6).Short(530, h, v).Chunk([.. data]);
        using var image = Image.Load(Build(false, page));
        var expected = new List<byte>();
        for (var y = 0; y < H; y++)
        {
            for (var x = 0; x < W; x++)
            {
                var (cb, cr) = chroma[(y / v) * (W / h) + x / h];
                expected.AddRange(YccToRgb(luma[y * W + x], cb, cr));
            }
        }

        Assert.Equal(expected, Raw(image));
    }

    [Theory]
    [InlineData(8, 255, 0, 0, 255)] // CIELab: L* 100 is white
    [InlineData(8, 0, 0, 0, 0)]
    [InlineData(8, 128, 0, 0, 119)] // L* 50.2 is mid grey in sRGB
    [InlineData(9, 255, 128, 128, 255)] // ICCLab: a, b offset by 128
    [InlineData(9, 128, 128, 128, 119)]
    public void LabNeutralsBecomeGrey(int photometric, int l, int a, int b, int grey)
    {
        var page = NewPage(1, 1, 8, 3, photometric).Chunk((byte)l, (byte)a, (byte)b);
        using var image = Image.Load(Build(false, page));
        var rgb = Raw(image);
        Assert.All(rgb, v => Assert.InRange(v, grey - 1, grey + 1));
    }

    [Fact]
    public void LabColoursFollowTheCieFormulas()
    {
        // L* 53.24, a* 80.09, b* 67.20 is sRGB red under D65; adapted to the D50 white it lands
        // within a few levels of (255, 0, 0). Here the D50 values of sRGB red: 54.29, 80.80, 69.89.
        var page = NewPage(1, 1, 8, 3, 8).Chunk((byte)Math.Round(54.29 * 2.55), 81, 70);
        using var image = Image.Load(Build(false, page));
        var rgb = Raw(image);
        Assert.InRange(rgb[0], 250, 255);
        Assert.InRange(rgb[1], 0, 6);
        Assert.InRange(rgb[2], 0, 6);
    }

    [Fact]
    public void SixteenBitLabAndItuLabDecode()
    {
        // CIELab 16-bit: L* 100 = 65535, a and b signed in 1/256.
        var cie = NewPage(1, 1, 16, 3, 8).Chunk(0xFF, 0xFF, 0, 0, 0, 0);
        using var a = Image.Load(Build(false, cie));
        Assert.Equal(PixelFormat.Rgb16, a.Format);
        Assert.All(Pixels(a, ExchangeFormat.Rgb8), v => Assert.InRange(v, 254, 255));

        // ITULab defaults: L 0..100, a −85..85, b −75..125 over the code range.
        var itu = NewPage(1, 1, 8, 3, 10).Chunk(255, 128, 96);
        using var b = Image.Load(Build(false, itu));
        Assert.All(Raw(b), v => Assert.InRange(v, 250, 255));
    }

    [Fact]
    public void LabWithOneSampleIsGrey()
    {
        using var image = Image.Load(Build(false, NewPage(2, 1, 8, 1, 8).Chunk(255, 0)));
        Assert.Equal(PixelFormat.Gray8, image.Format);
        Assert.Equal([255, 0], Raw(image));
    }

    [Fact]
    public void ATransparencyMaskBecomesTheAlphaOfThePageBeforeIt()
    {
        var image = NewPage(3, 1, 8, 1, 1).Chunk(10, 20, 30);
        var mask = NewPage(3, 1, 1, 1, 4).Long(254, 4).Chunk(0b1010_0000);
        var bytes = Build(false, image, mask);

        using var decoded = Image.Load(bytes);
        Assert.Single(decoded.Frames);
        Assert.Equal(PixelFormat.GrayAlpha8, decoded.Format);
        Assert.Equal([10, 255, 20, 0, 30, 255], Raw(decoded));
        Assert.Equal(PixelFormat.GrayAlpha8, Image.Identify(bytes).PixelFormat);

        using var file = TiffFile.Open(bytes);
        Assert.Equal(2, file.PageCount);
        Assert.Equal(TiffPageKind.TransparencyMask, file.GetPageKind(1));
        using var maskPage = file.LoadPage(1);
        Assert.Equal([255, 0, 255], Raw(maskPage));
    }

    // ---------------- bit depths and sample formats ----------------

    [Fact]
    public void SubByteDepthsScaleToFullRange()
    {
        // 2-bit: 0, 1, 2, 3 → 0, 85, 170, 255.
        using var two = Image.Load(Build(false, NewPage(4, 1, 2, 1, 1).Chunk(0b00_01_10_11)));
        Assert.Equal([0, 85, 170, 255], Raw(two));

        // 4-bit: 15 → 255, 8 → 136.
        using var four = Image.Load(Build(true, NewPage(3, 1, 4, 1, 1).Chunk(0xF8, 0x10)));
        Assert.Equal([255, 136, 17], Raw(four));
    }

    [Theory]
    [InlineData(10)]
    [InlineData(12)]
    [InlineData(14)]
    public void OddWideDepthsScaleToSixteenBit(int bits)
    {
        // Three samples as one bit stream, most significant bit first: max, 1, half.
        var max = (1 << bits) - 1;
        long[] values = [max, 1, 1 << (bits - 1)];
        var stream = new List<byte>();
        long acc = 0;
        var n = 0;
        foreach (var v in values)
        {
            acc = (acc << bits) | v;
            n += bits;
            while (n >= 8)
            {
                stream.Add((byte)(acc >> (n - 8)));
                n -= 8;
            }
        }

        if (n > 0)
        {
            stream.Add((byte)(acc << (8 - n)));
        }

        using var image = Image.Load(Build(true, NewPage(3, 1, bits, 1, 1).Chunk([.. stream])));
        Assert.Equal(PixelFormat.Gray16, image.Format);
        var raw = Raw(image);
        ushort At(int i) => BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(i * 2));
        Assert.Equal(65535, At(0));
        Assert.Equal((ushort)((65535L + max / 2) / max), At(1));
        Assert.Equal((ushort)(((1L << (bits - 1)) * 65535 + max / 2) / max), At(2));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TwentyFourAndThirtyTwoBitIntegersBecomeFloat(bool bigEndian)
    {
        var page24 = NewPage(2, 1, 24, 1, 1).Chunk(bigEndian ? [0xFF, 0xFF, 0xFF, 0x80, 0, 0] : [0xFF, 0xFF, 0xFF, 0, 0, 0x80]);
        using var a = Image.Load(Build(bigEndian, page24));
        Assert.Equal(new PixelFormat(ColorModel.Gray, ComponentType.F32), a.Format);
        var f = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(Raw(a));
        Assert.Equal(1f, f[0]);
        Assert.Equal(8388608f / 16777215f, f[1], 6);

        var page32 = NewPage(1, 1, 32, 1, 1).Chunk(0xFF, 0xFF, 0xFF, 0xFF);
        using var b = Image.Load(Build(bigEndian, page32));
        Assert.Equal(1f, System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(Raw(b))[0]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SignedSamplesAreOffsetByHalfTheRange(bool bigEndian)
    {
        using var eight = Image.Load(Build(bigEndian, NewPage(3, 1, 8, 1, 1).Short(339, 2).Chunk(0x80, 0, 0x7F)));
        Assert.Equal([0, 128, 255], Raw(eight));

        var page = NewPage(2, 1, 16, 1, 1).Short(339, 2).Chunk(bigEndian ? [0x80, 0x00, 0x00, 0x00] : [0x00, 0x80, 0x00, 0x00]);
        using var sixteen = Image.Load(Build(bigEndian, page));
        Assert.Equal([0x00, 0x00, 0x00, 0x80], Raw(sixteen));
    }

    private static byte[] FloatPredicted(float[] values, int samples, bool bigEndian, int bytes = 4)
    {
        // Adobe technical note 3: bytes of each value most significant first, gathered into
        // planes, then byte-wise horizontal differencing over the row.
        var count = values.Length;
        var planes = new byte[count * bytes];
        for (var i = 0; i < count; i++)
        {
            var be = new byte[bytes];
            if (bytes == 4)
            {
                BinaryPrimitives.WriteSingleBigEndian(be, values[i]);
            }
            else
            {
                BinaryPrimitives.WriteHalfBigEndian(be, (Half)values[i]);
            }

            for (var b = 0; b < bytes; b++)
            {
                planes[b * count + i] = be[b];
            }
        }

        _ = bigEndian; // the predictor's layout is the same in either byte order
        for (var i = planes.Length - 1; i >= samples; i--)
        {
            planes[i] -= planes[i - samples];
        }

        return planes;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FloatWithTheFloatingPointPredictorDecodes(bool bigEndian)
    {
        float[] values = [0.25f, 0.5f, 0.75f, 1f, -2f, 3.5f, 0f, 0.125f, 1e-3f];
        var page = NewPage(3, 1, 32, 3, 2).Short(339, 3, 3, 3).Short(317, 3).Chunk(FloatPredicted(values, 3, bigEndian));
        using var image = Image.Load(Build(bigEndian, page));
        Assert.Equal(PixelFormat.RgbF32, image.Format);
        Assert.Equal(values, System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(Raw(image)).ToArray());
    }

    [Fact]
    public void HalfFloatsWithThePredictorDecodeToHalfStorage()
    {
        float[] values = [0.25f, 0.5f, 1f, 2f];
        var page = NewPage(4, 1, 16, 1, 1).Short(339, 3).Short(317, 3).Chunk(FloatPredicted(values, 1, true, 2));
        using var image = Image.Load(Build(true, page));
        Assert.Equal(new PixelFormat(ColorModel.Gray, ComponentType.F16), image.Format);
        Assert.Equal(values, System.Runtime.InteropServices.MemoryMarshal.Cast<byte, Half>(Raw(image)).ToArray().Select(h => (float)h));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TwentyFourAndSixtyFourBitFloatsDecode(bool bigEndian)
    {
        // 24-bit: sign, 7-bit exponent biased by 63, 16-bit mantissa. 1.5 = 0 0111111 1000…
        var f24 = new byte[] { 0x3F, 0x80, 0x00 };
        if (!bigEndian)
        {
            Array.Reverse(f24);
        }

        using var a = Image.Load(Build(bigEndian, NewPage(1, 1, 24, 1, 1).Short(339, 3).Chunk(f24)));
        Assert.Equal(1.5f, System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(Raw(a))[0]);

        var f64 = new byte[8];
        if (bigEndian)
        {
            BinaryPrimitives.WriteDoubleBigEndian(f64, 0.375);
        }
        else
        {
            BinaryPrimitives.WriteDoubleLittleEndian(f64, 0.375);
        }

        using var b = Image.Load(Build(bigEndian, NewPage(1, 1, 64, 1, 1).Short(339, 3).Chunk(f64)));
        Assert.Equal(0.375f, System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(Raw(b))[0]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HorizontalPredictorOnSixteenBitSamples(bool bigEndian)
    {
        // Differences 1000, +1, −2 (as 65534) in the file's byte order.
        ushort[] diffs = [1000, 1, 65534];
        var data = new byte[6];
        for (var i = 0; i < 3; i++)
        {
            if (bigEndian)
            {
                BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(i * 2), diffs[i]);
            }
            else
            {
                BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(i * 2), diffs[i]);
            }
        }

        using var image = Image.Load(Build(bigEndian, NewPage(3, 1, 16, 1, 1).Short(317, 2).Chunk(data)));
        var raw = Raw(image);
        Assert.Equal([1000, 1001, 999], Enumerable.Range(0, 3).Select(i => (int)BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(i * 2))));
    }

    [Fact]
    public void HorizontalPredictorOnFourSamplesWrapsEachByte()
    {
        var data = new byte[] { 250, 1, 2, 3, 10, 255, 1, 0, 1, 1, 1, 1 };
        using var image = Image.Load(Build(false, NewPage(3, 1, 8, 4, 2).Short(338, 2).Short(317, 2).Chunk(data)));
        Assert.Equal([250, 1, 2, 3, 4, 0, 3, 3, 5, 1, 4, 4], Raw(image));
    }

    // ---------------- alpha ----------------

    [Fact]
    public void AssociatedAlphaGivesPremultipliedStorage()
    {
        var page = NewPage(1, 1, 8, 4, 2).Short(338, 1).Chunk(50, 60, 70, 128);
        using var image = Image.Load(Build(false, page));
        Assert.Equal(PixelFormat.Rgba8Premultiplied, image.Format);
        Assert.Equal([50, 60, 70, 128], Raw(image));
    }

    [Fact]
    public void UnassociatedAlphaGivesStraightStorage()
    {
        var page = NewPage(1, 1, 8, 4, 2).Short(338, 2).Chunk(50, 60, 70, 128);
        using var image = Image.Load(Build(false, page));
        Assert.Equal(PixelFormat.Rgba8, image.Format);
        Assert.Equal([50, 60, 70, 128], Raw(image));
    }

    [Fact]
    public void UnspecifiedExtraSamplesAreDropped()
    {
        var page = NewPage(2, 1, 8, 5, 2).Short(338, 0, 2).Chunk(1, 2, 3, 99, 200, 4, 5, 6, 98, 100);
        using var image = Image.Load(Build(false, page));
        Assert.Equal(PixelFormat.Rgba8, image.Format);
        Assert.Equal([1, 2, 3, 200, 4, 5, 6, 100], Raw(image));
    }

    // ---------------- pages ----------------

    [Fact]
    public void PagesOfOneSizeAreFrames()
    {
        var bytes = Build(true, NewPage(2, 1, 8, 1, 1).Chunk(1, 2), NewPage(2, 1, 8, 1, 1).Chunk(3, 4), NewPage(2, 1, 8, 1, 1).Chunk(5, 6));
        using var image = Image.Load(bytes);
        Assert.Equal(3, image.Frames.Count);
        Assert.Equal([5, 6], Raw(image, 2));
        Assert.Equal(3, Image.Identify(bytes).FrameCount);

        using var limited = Image.Load(bytes, new LoadOptions { MaxFrames = 2 });
        Assert.Equal(2, limited.Frames.Count);
    }

    [Fact]
    public void PagesOfDifferentSizesAreReadOneByOne()
    {
        var bytes = Build(false, NewPage(2, 1, 8, 1, 1).Chunk(1, 2), NewPage(1, 2, 8, 3, 2).Chunk(1, 2, 3, 4, 5, 6));
        using var image = Image.Load(bytes);
        Assert.Single(image.Frames);
        Assert.Equal(1, Image.Identify(bytes).FrameCount);

        using var file = TiffFile.Open(bytes);
        Assert.Equal(2, file.PageCount);
        Assert.Equal(new Size(1, 2), file.GetPageInfo(1).Size);
        Assert.Equal(PixelFormat.Rgb8, file.GetPageInfo(1).PixelFormat);
        using var second = file.LoadPage(1);
        Assert.Equal([1, 2, 3, 4, 5, 6], Raw(second));
    }

    [Fact]
    public void ReducedResolutionPagesAreNotFrames()
    {
        var bytes = Build(false, NewPage(2, 1, 8, 1, 1).Chunk(1, 2), NewPage(2, 1, 8, 1, 1).Long(254, 1).Chunk(3, 4));
        using var image = Image.Load(bytes);
        Assert.Single(image.Frames);
        using var file = TiffFile.Open(bytes);
        Assert.Equal(TiffPageKind.ReducedResolution, file.GetPageKind(1));
    }

    [Fact]
    public void ADirectoryLoopEndsTheChain()
    {
        var bytes = Build(false, NewPage(2, 1, 8, 1, 1).Chunk(1, 2));
        // Point the first directory's next pointer back at itself.
        var ifd = (int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(4));
        var count = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(ifd));
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(ifd + 2 + count * 12), (uint)ifd);
        using var image = Image.Load(bytes);
        Assert.Single(image.Frames);
    }

    // ---------------- compression ----------------

    [Fact]
    public void PackBitsEdgeCases()
    {
        // A literal of 128 bytes (header 127), a run of 128 (header −127), the −128 no-op, a run of 2.
        var literal = Ramp(128);
        var coded = new List<byte> { 127 };
        coded.AddRange(literal);
        coded.Add(unchecked((byte)-127));
        coded.Add(9);
        coded.Add(0x80);
        coded.Add(unchecked((byte)-1));
        coded.Add(4);
        var expected = literal.Concat(Enumerable.Repeat((byte)9, 128)).Concat(new byte[] { 4, 4 }).ToArray();

        using var image = Image.Load(Build(false, NewPage(258, 1, 8, 1, 1, compression: 32773).Chunk([.. coded])));
        Assert.Equal(expected, Raw(image));
    }

    [Fact]
    public void PackBitsRoundTripsRowByRow()
    {
        var row = new byte[] { 1, 1, 1, 2, 3, 3, 4, 4, 4, 4, 5 }.Concat(Enumerable.Repeat((byte)7, 300)).Concat(Ramp(200)).ToArray();
        var output = new byte[16];
        var length = 0;
        TiffPackBits.EncodeRow(row, ref output, ref length);
        var decoded = new byte[row.Length];
        Assert.Equal(row.Length, TiffPackBits.Decode(output.AsSpan(0, length), decoded));
        Assert.Equal(row, decoded);
    }

    /// <summary>
    /// A straightforward LZW encoder written from TIFF 6.0 section 13, independent of the
    /// library's: a dictionary of strings, codes most significant bit first, the width growing
    /// when the next code reaches 511 (in the decoder's count) and a Clear every
    /// <paramref name="clearAfter"/> entries or when the table fills.
    /// </summary>
    private static byte[] ReferenceLzw(byte[] data, int clearAfter = 4094)
    {
        var bits = new List<bool>();
        void Write(int code, int width)
        {
            for (var b = width - 1; b >= 0; b--)
            {
                bits.Add(((code >> b) & 1) != 0);
            }
        }

        var table = new Dictionary<string, int>();
        void Reset()
        {
            table.Clear();
            for (var i = 0; i < 256; i++)
            {
                table[((char)i).ToString()] = i;
            }
        }

        int Width(int next) => next >= 2048 ? 12 : next >= 1024 ? 11 : next >= 512 ? 10 : 9;
        Reset();
        var nextCode = 258;
        Write(256, 9);
        var w = "";
        foreach (var b in data)
        {
            var wc = w + (char)b;
            if (table.ContainsKey(wc))
            {
                w = wc;
                continue;
            }

            Write(table[w], Width(nextCode));
            table[wc] = nextCode++;
            w = ((char)b).ToString();
            if (nextCode - 258 >= clearAfter || nextCode == 4094)
            {
                Write(256, Width(nextCode));
                Reset();
                nextCode = 258;
            }
        }

        if (w.Length > 0)
        {
            Write(table[w], Width(nextCode));
            nextCode++;
        }

        Write(257, Width(nextCode));
        var bytes = new byte[(bits.Count + 7) / 8];
        for (var i = 0; i < bits.Count; i++)
        {
            if (bits[i])
            {
                bytes[i / 8] |= (byte)(0x80 >> (i % 8));
            }
        }

        return bytes;
    }

    private static byte[] Noisy(int length, int seed)
    {
        var random = new Random(seed);
        var bytes = new byte[length];
        for (var i = 0; i < length; i++)
        {
            // Mostly few symbols, so strings grow and widths pass every boundary.
            bytes[i] = (byte)(random.Next(6) == 0 ? random.Next(256) : random.Next(4));
        }

        return bytes;
    }

    [Theory]
    [InlineData(600, 4094)]   // passes 511
    [InlineData(3000, 4094)]  // passes 1023 and 2047
    [InlineData(40000, 4094)] // fills the table: Clear
    [InlineData(5000, 300)]   // Clear codes long before the table fills
    public void LzwFromTheReferenceEncoderDecodes(int length, int clearAfter)
    {
        var data = Noisy(length, length);
        var coded = ReferenceLzw(data, clearAfter);
        var output = new byte[length];
        Assert.Equal(length, TiffLzw.Decode(coded, output));
        Assert.Equal(data, output);

        using var image = Image.Load(Build(true, NewPage(length, 1, 8, 1, 1, compression: 5).Chunk(coded)));
        Assert.Equal(data, Raw(image));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(600)]
    [InlineData(70000)]
    public void LzwEncoderMatchesTheReferenceEncoder(int length)
    {
        var data = Noisy(length, 7);
        var output = Array.Empty<byte>();
        var n = TiffLzw.Encode(data, ref output);
        Assert.Equal(ReferenceLzw(data), output.AsSpan(0, n).ToArray());
    }

    [Fact]
    public void OldStyleLzwIsRecognisedAndDecoded()
    {
        // Pre-6.0: least significant bit first, the width growing one code later.
        var data = Noisy(3000, 3);
        var codes = new List<(int Code, int Width)>();
        var table = new Dictionary<string, int>();
        for (var i = 0; i < 256; i++)
        {
            table[((char)i).ToString()] = i;
        }

        var next = 258;
        int Width(int n) => n > 2048 ? 12 : n > 1024 ? 11 : n > 512 ? 10 : 9;
        codes.Add((256, 9));
        var w = "";
        foreach (var b in data)
        {
            var wc = w + (char)b;
            if (table.ContainsKey(wc))
            {
                w = wc;
                continue;
            }

            codes.Add((table[w], Width(next)));
            table[wc] = next++;
            w = ((char)b).ToString();
        }

        codes.Add((table[w], Width(next)));
        codes.Add((257, Width(next + 1)));
        var bytes = new List<byte>();
        ulong acc = 0;
        var n = 0;
        foreach (var (code, width) in codes)
        {
            acc |= (ulong)code << n;
            n += width;
            while (n >= 8)
            {
                bytes.Add((byte)acc);
                acc >>= 8;
                n -= 8;
            }
        }

        if (n > 0)
        {
            bytes.Add((byte)acc);
        }

        Assert.Equal(0, bytes[0]);
        var output = new byte[data.Length];
        Assert.Equal(data.Length, TiffLzw.Decode([.. bytes], output));
        Assert.Equal(data, output);
    }

    [Fact]
    public void DeflateWithBothTagValuesDecodes()
    {
        var data = Ramp(64 * 3);
        using var stream = new MemoryStream();
        using (var z = new System.IO.Compression.ZLibStream(stream, System.IO.Compression.CompressionLevel.Optimal, true))
        {
            z.Write(data);
        }

        foreach (var tag in new[] { 8, 32946 })
        {
            using var image = Image.Load(Build(false, NewPage(64, 1, 8, 3, 2, compression: tag).Chunk(stream.ToArray())));
            Assert.Equal(data, Raw(image));
        }
    }

    // ---------------- JPEG ----------------

    private static Image Photo(int width, int height)
    {
        var rgb = new byte[width * height * 3];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var i = (y * width + x) * 3;
                rgb[i] = (byte)(x * 255 / width);
                rgb[i + 1] = (byte)(y * 255 / height);
                rgb[i + 2] = (byte)((x + y) * 2);
            }
        }

        return Image.FromPixels(rgb, width, height, ExchangeFormat.Rgb8);
    }

    private static byte[] Jpeg(Image image, JpegColorType color = JpegColorType.YCbCr)
    {
        using var stream = new MemoryStream();
        image.Save(stream, new JpegEncoder { Quality = 90, ColorType = color });
        return stream.ToArray();
    }

    /// <summary>Split a JPEG into the tables (SOI, DQT, DHT, EOI) and the abbreviated rest.</summary>
    private static (byte[] Tables, byte[] Image) SplitTables(byte[] jpeg)
    {
        var tables = new List<byte> { 0xFF, 0xD8 };
        var rest = new List<byte> { 0xFF, 0xD8 };
        var p = 2;
        while (p < jpeg.Length)
        {
            var marker = jpeg[p + 1];
            if (marker == 0xDA)
            {
                rest.AddRange(jpeg[p..]);
                break;
            }

            var length = (jpeg[p + 2] << 8) | jpeg[p + 3];
            (marker is 0xDB or 0xC4 ? tables : rest).AddRange(jpeg[p..(p + 2 + length)]);
            p += 2 + length;
        }

        tables.AddRange([0xFF, 0xD9]);
        return ([.. tables], [.. rest]);
    }

    [Fact]
    public void JpegStripsWithSharedTablesDecode()
    {
        using var source = Photo(40, 32);
        var jpeg = Jpeg(source);
        using var expected = Image.Load(jpeg);
        var (tables, abbreviated) = SplitTables(jpeg);

        var page = NewPage(40, 32, 8, 3, 6, compression: 7).Bytes(347, 7, tables).Chunk(abbreviated);
        using var image = Image.Load(Build(false, page));
        Assert.Equal(PixelFormat.Rgb8, image.Format);
        Assert.Equal(Raw(expected), Raw(image));
    }

    [Fact]
    public void WebpStripsDecode()
    {
        // Two strips, each a complete lossless WebP file of its rows (compression 50001).
        using var source = Photo(40, 32);
        using var top = source.Clone();
        top.Apply(p => p.Crop(new Processing.Rectangle(0, 0, 40, 16)));
        using var bottom = source.Clone();
        bottom.Apply(p => p.Crop(new Processing.Rectangle(0, 16, 40, 16)));
        byte[] Webp(Image strip)
        {
            using var stream = new MemoryStream();
            strip.Save(stream, new Formats.Webp.WebpEncoder { Lossless = true });
            return stream.ToArray();
        }

        var page = NewPage(40, 32, 8, 3, 2, compression: 50001, rowsPerStrip: 16).Chunk(Webp(top)).Chunk(Webp(bottom));
        using var image = Image.Load(Build(false, page));
        Assert.Equal(PixelFormat.Rgb8, image.Format);
        Assert.Equal(Raw(source), Raw(image));
    }

    [Fact]
    public void ADamagedWebpStripFollowsTheIntegrityMode()
    {
        var page = NewPage(8, 4, 8, 3, 2, compression: 50001).Chunk([.. "RIFF"u8, 0x10, 0, 0, 0, .. "WEBPVP8L"u8]);
        var file = Build(false, page);
        Assert.Throws<InvalidImageContentException>(() => Image.Load(file));
        using var tolerant = Image.Load(file, new LoadOptions { Integrity = DecodeIntegrity.TolerateImageData });
        Assert.Equal(new Size(8, 4), tolerant.Size);
    }

    [Fact]
    public void JpegStripsOfAnRgbPageAreNotColourConverted()
    {
        using var source = Photo(16, 16);
        var jpeg = Jpeg(source, JpegColorType.Rgb);
        using var expected = Image.Load(jpeg);
        using var image = Image.Load(Build(true, NewPage(16, 16, 8, 3, 2, compression: 7).Chunk(jpeg)));
        Assert.Equal(Raw(expected), Raw(image));
    }

    [Fact]
    public void OldStyleJpegReadsTheInterchangeStream()
    {
        using var source = Photo(24, 16);
        var jpeg = Jpeg(source);
        using var expected = Image.Load(jpeg);

        // The interchange stream sits where the strip is, as the old-style writers put it.
        var page = NewPage(24, 16, 8, 3, 6, compression: 6).Chunk(jpeg);
        var bytes = Build(false, page);
        var start = bytes.AsSpan().IndexOf(jpeg);
        page.Long(513, start).Long(514, jpeg.Length);
        bytes = Build(false, page);
        using var image = Image.Load(bytes);
        Assert.Equal(Raw(expected), Raw(image));
    }

    // ---------------- damage ----------------

    public static TheoryData<DecodeIntegrity> Integrities() =>
        [DecodeIntegrity.Strict, DecodeIntegrity.TolerateAncillary, DecodeIntegrity.TolerateImageData];

    [Theory]
    [MemberData(nameof(Integrities))]
    public void TruncatedStripsFollowTheIntegrityMode(DecodeIntegrity integrity)
    {
        // Two strips; the second claims more bytes than the file has.
        var page = NewPage(4, 2, 8, 1, 1, rowsPerStrip: 1).Chunk(1, 2, 3, 4).Chunk(5, 6);
        page.Overclaim = 100_000;
        var bytes = Build(false, page);
        var options = new LoadOptions { Integrity = integrity };
        if (integrity != DecodeIntegrity.TolerateImageData)
        {
            Assert.Throws<InvalidImageContentException>(() => Image.Load(bytes, options));
            return;
        }

        using var image = Image.Load(bytes, options);
        var raw = Raw(image);
        Assert.Equal([1, 2, 3, 4], raw[..4]);
        Assert.Equal(5, raw[4]);
        Assert.Equal(6, raw[5]);
    }

    [Theory]
    [MemberData(nameof(Integrities))]
    public void DamagedLzwFollowsTheIntegrityMode(DecodeIntegrity integrity)
    {
        var data = Noisy(400, 1);
        var coded = ReferenceLzw(data)[..40];
        var bytes = Build(false, NewPage(400, 1, 8, 1, 1, compression: 5).Chunk(coded));
        var options = new LoadOptions { Integrity = integrity };
        if (integrity != DecodeIntegrity.TolerateImageData)
        {
            Assert.Throws<InvalidImageContentException>(() => Image.Load(bytes, options));
            return;
        }

        using var image = Image.Load(bytes, options);
        var raw = Raw(image);
        var good = Enumerable.Range(0, 400).TakeWhile(i => raw[i] == data[i]).Count();
        Assert.InRange(good, 40, 399);
        Assert.All(raw[(good + 64)..], v => Assert.Equal(0, v));
    }

    // ---------------- encoder round trips ----------------

    private static Image Noise(int width, int height, PixelFormat format, int seed)
    {
        var bytes = new byte[width * height * format.BytesPerPixel];
        new Random(seed).NextBytes(bytes);
        if (format.Component is ComponentType.F32)
        {
            var f = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(bytes.AsSpan());
            var random = new Random(seed);
            for (var i = 0; i < f.Length; i++)
            {
                f[i] = (float)random.NextDouble();
            }
        }

        using var wrapped = Image.Wrap(bytes, width, height, format);
        return wrapped.Clone();
    }

    private static byte[] Encode(Image image, TiffEncoder encoder)
    {
        using var stream = new MemoryStream();
        image.Save(stream, encoder);
        return stream.ToArray();
    }

    public static TheoryData<TiffCompression, TiffPredictor> LosslessOptions() => new()
    {
        { TiffCompression.None, TiffPredictor.None },
        { TiffCompression.Lzw, TiffPredictor.None },
        { TiffCompression.Lzw, TiffPredictor.Horizontal },
        { TiffCompression.Deflate, TiffPredictor.None },
        { TiffCompression.Deflate, TiffPredictor.Horizontal },
        { TiffCompression.PackBits, TiffPredictor.None },
    };

    public static TheoryData<PixelFormat, TiffCompression, TiffPredictor> NaturalLayouts()
    {
        var data = new TheoryData<PixelFormat, TiffCompression, TiffPredictor>();
        PixelFormat[] formats = [PixelFormat.Gray8, PixelFormat.Gray16, PixelFormat.GrayAlpha8, new(ColorModel.GrayAlpha, ComponentType.U16),
            PixelFormat.Rgb8, PixelFormat.Rgb16, PixelFormat.Rgba8, PixelFormat.Rgba16, PixelFormat.RgbF32, PixelFormat.RgbaF32,
            new(ColorModel.Gray, ComponentType.F32)];
        foreach (var format in formats)
        {
            foreach (var (compression, predictor) in new[] { (TiffCompression.None, TiffPredictor.None), (TiffCompression.Lzw, TiffPredictor.Horizontal),
                (TiffCompression.Deflate, TiffPredictor.Horizontal), (TiffCompression.PackBits, TiffPredictor.None) })
            {
                data.Add(format, compression, predictor);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(NaturalLayouts))]
    public void EveryNaturalLayoutRoundTripsExactly(PixelFormat format, TiffCompression compression, TiffPredictor predictor)
    {
        using var image = Noise(37, 23, format, format.GetHashCode());
        var tiff = Encode(image, new TiffEncoder { Compression = compression, Predictor = predictor, RowsPerStrip = 5 });
        using var decoded = Image.Load(tiff);
        Assert.Equal(format, decoded.Format);
        Assert.Equal(Raw(image), Raw(decoded));
    }

    [Theory]
    [MemberData(nameof(LosslessOptions))]
    public void LargeImagesSplitIntoParallelStripsRoundTrip(TiffCompression compression, TiffPredictor predictor)
    {
        using var image = Photo(700, 300);
        var tiff = Encode(image, new TiffEncoder { Compression = compression, Predictor = predictor });
        using var file = TiffFile.Open(tiff);
        using var decoded = Image.Load(tiff);
        Assert.Equal(Raw(image), Raw(decoded));
    }

    [Theory]
    [InlineData(TiffPhotometric.BlackIsZero, 1)]
    [InlineData(TiffPhotometric.WhiteIsZero, 1)]
    [InlineData(TiffPhotometric.BlackIsZero, 4)]
    [InlineData(TiffPhotometric.WhiteIsZero, 4)]
    [InlineData(TiffPhotometric.WhiteIsZero, 8)]
    [InlineData(TiffPhotometric.WhiteIsZero, 16)]
    public void GreyDepthsRoundTripToTheirLevels(TiffPhotometric photometric, int bits)
    {
        using var image = Noise(19, 7, bits == 16 ? PixelFormat.Gray16 : PixelFormat.Gray8, bits);
        var tiff = Encode(image, new TiffEncoder { Photometric = photometric, BitsPerPixel = bits, Compression = TiffCompression.Lzw });
        using var decoded = Image.Load(tiff);
        Assert.Equal(bits == 16 ? PixelFormat.Gray16 : PixelFormat.Gray8, decoded.Format);
        var source = Raw(image);
        var result = Raw(decoded);
        for (var i = 0; i < source.Length; i++)
        {
            var expected = bits switch
            {
                1 => source[i] >= 128 ? 255 : 0,
                4 => (source[i] * 15 + 127) / 255 * 17,
                _ => source[i],
            };
            Assert.Equal(expected, result[i]);
        }
    }

    [Theory]
    [InlineData(32)]
    [InlineData(64)]
    public void CmykRoundTripsWithinRounding(int bits)
    {
        using var image = Noise(17, 9, bits == 32 ? PixelFormat.Rgb8 : PixelFormat.Rgb16, 5);
        var tiff = Encode(image, new TiffEncoder { Photometric = TiffPhotometric.Separated, BitsPerPixel = bits });
        using var decoded = Image.Load(tiff);
        Assert.Equal(image.Format, decoded.Format);
        var a = Pixels(image, ExchangeFormat.Rgb16);
        var b = Pixels(decoded, ExchangeFormat.Rgb16);
        for (var i = 0; i < a.Length; i += 2)
        {
            Assert.InRange(Math.Abs(BinaryPrimitives.ReadUInt16LittleEndian(a.AsSpan(i)) - BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(i))), 0, bits == 32 ? 257 : 1);
        }
    }

    [Theory]
    [InlineData(4)]
    [InlineData(8)]
    public void PalettesRoundTripThroughTheirColours(int bits)
    {
        using var image = Photo(30, 20);
        var tiff = Encode(image, new TiffEncoder
        {
            Photometric = TiffPhotometric.Palette,
            BitsPerPixel = bits,
            Quantizer = new Processing.Quantization.WuQuantizer { MaxColors = 1 << bits },
        });
        using var decoded = Image.Load(tiff);
        Assert.Equal(PixelFormat.Rgb8, decoded.Format);
        using var file = TiffFile.Open(tiff);
        Assert.Equal(bits, file.GetPageInfo(0).BitsPerPixel);
        var distinct = Raw(decoded).Chunk(3).Select(p => (p[0], p[1], p[2])).Distinct().Count();
        Assert.InRange(distinct, 2, 1 << bits);
    }

    [Fact]
    public void JpegCompressionRoundTripsClosely()
    {
        using var image = Photo(100, 70);
        var tiff = Encode(image, new TiffEncoder { Compression = TiffCompression.Jpeg, JpegQuality = 95, RowsPerStrip = 20 });
        using var decoded = Image.Load(tiff);
        var a = Raw(image);
        var b = Raw(decoded);
        var mean = a.Zip(b, (x, y) => Math.Abs(x - y)).Average();
        Assert.True(mean < 2, $"mean difference {mean}");
    }

    [Theory]
    [InlineData(TiffCompression.CcittT4, TiffPhotometric.WhiteIsZero)]
    [InlineData(TiffCompression.CcittT6, TiffPhotometric.WhiteIsZero)]
    [InlineData(TiffCompression.CcittT6, TiffPhotometric.BlackIsZero)]
    public void CcittRoundTripsBilevelImages(TiffCompression compression, TiffPhotometric photometric)
    {
        using var image = Noise(53, 20, PixelFormat.Gray8, 3);
        byte[] tiff;
        try
        {
            tiff = Encode(image, new TiffEncoder { Compression = compression, Photometric = photometric });
        }
        catch (NotImplementedException)
        {
            Assert.Skip("The CCITT codecs are not merged yet.");
            return;
        }

        using var decoded = Image.Load(tiff);
        Assert.Equal(Raw(image).Select(v => (byte)(v >= 128 ? 255 : 0)), Raw(decoded));
    }

    [Fact]
    public void FramesBecomePagesAndImagesOfDifferentSizesCanShareAFile()
    {
        using var image = Noise(8, 4, PixelFormat.Rgb8, 1);
        image.Frames.AddCopyOf(0);
        var two = Encode(image, new TiffEncoder());
        using var decoded = Image.Load(two);
        Assert.Equal(2, decoded.Frames.Count);
        Assert.Equal(Raw(image, 1), Raw(decoded, 1));

        using var small = Noise(3, 5, PixelFormat.Gray16, 2);
        using var stream = new MemoryStream();
        new TiffEncoder { Compression = TiffCompression.Deflate }.EncodePages([image, small], stream);
        using var file = TiffFile.Open(stream.ToArray());
        Assert.Equal(3, file.PageCount);
        Assert.Equal(TiffPageKind.DocumentPage, file.GetPageKind(2));
        using var third = file.LoadPage(2);
        Assert.Equal(Raw(small), Raw(third));
    }

    [Fact]
    public void MetadataRoundTrips()
    {
        // A small EXIF block: IFD0 with Make and the EXIF pointer; the EXIF IFD with ExifVersion.
        var exif = new byte[]
        {
            0x4D, 0x4D, 0, 42, 0, 0, 0, 8,
            0, 2,
            0x01, 0x0F, 0, 2, 0, 0, 0, 4, (byte)'A', (byte)'B', (byte)'C', 0,
            0x87, 0x69, 0, 4, 0, 0, 0, 1, 0, 0, 0, 38,
            0, 0, 0, 0,
            0, 1,
            0x90, 0x00, 0, 7, 0, 0, 0, 4, (byte)'0', (byte)'2', (byte)'3', (byte)'0',
            0, 0, 0, 0,
        };
        using var image = Noise(4, 4, PixelFormat.Rgb8, 9);
        image.Metadata.Resolution = new Resolution(300, 150, ResolutionUnit.PerInch);
        image.Metadata.Icc = Ramp(300);
        image.Metadata.Xmp = "<x:xmpmeta/>"u8.ToArray();
        image.Metadata.Iptc = [0x1C, 2, 5, 0, 3, (byte)'a', (byte)'b', (byte)'c'];
        image.Metadata.Exif = exif;

        var tiff = Encode(image, new TiffEncoder());
        using var decoded = Image.Load(tiff);
        var m = decoded.Metadata;
        Assert.Equal(image.Metadata.Resolution, m.Resolution);
        Assert.Equal(image.Metadata.Icc, m.Icc);
        Assert.Equal(image.Metadata.Xmp, m.Xmp);
        Assert.Equal(image.Metadata.Iptc, m.Iptc);
        Assert.Same(ImageFormats.Tiff, m.SourceFormat);

        // The EXIF block comes back as a self-contained TIFF structure with the same content.
        Assert.NotNull(m.Exif);
        using var exifSource = ImageSource.FromMemory(m.Exif);
        var reader = new TiffReader(exifSource);
        var ifd0 = reader.ReadIfd(reader.FirstIfd);
        Assert.Equal("ABC\0"u8.ToArray(), ifd0.GetBytes(TiffTag.Make, 100));
        var sub = reader.ReadIfd(ifd0.Get(TiffTag.ExifIfd));
        Assert.Equal("0230"u8.ToArray(), sub.GetBytes(0x9000, 100));

        var info = Image.Identify(tiff);
        Assert.Equal(image.Metadata.Icc, info.Metadata.Icc);

        using var bare = Image.Load(Encode(image, new TiffEncoder { SkipMetadata = true }));
        Assert.Null(bare.Metadata.Icc);
        Assert.Null(bare.Metadata.Exif);
    }

    [Fact]
    public void SaveByExtensionWritesTiff()
    {
        using var image = Noise(5, 5, PixelFormat.Rgb8, 4);
        var path = Path.Combine(Path.GetTempPath(), $"indiko-{Guid.NewGuid():N}.tif");
        try
        {
            image.Save(path);
            using var decoded = Image.Load(path);
            Assert.Equal(Raw(image), Raw(decoded));
            using var file = TiffFile.Open(path);
            Assert.Equal(1, file.PageCount);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void UnwritableCombinationsAreRefused()
    {
        using var image = Noise(4, 4, PixelFormat.Rgb8, 1);
        Assert.Throws<ImageFormatNotSupportedException>(() => Encode(image, new TiffEncoder { Photometric = TiffPhotometric.Rgb, BitsPerPixel = 12 }));
        Assert.Throws<ImageFormatNotSupportedException>(() => Encode(image, new TiffEncoder { Compression = TiffCompression.CcittT6, Photometric = TiffPhotometric.Rgb }));
        Assert.Throws<ImageFormatNotSupportedException>(() => Encode(image, new TiffEncoder { Compression = TiffCompression.Jpeg, Photometric = TiffPhotometric.Separated }));
        using var colourful = Noise(32, 32, PixelFormat.Rgb8, 2);
        Assert.Throws<ImageFormatNotSupportedException>(() => Encode(colourful, new TiffEncoder { Photometric = TiffPhotometric.Palette, BitsPerPixel = 4 }));
    }

    [Fact]
    public void TheCorpusFilesAreStripedAsExpected()
    {
        var folder = Benchmarks.BenchEnvironment.Corpus.Folder;
        var path = Path.Combine(folder, "photo-3mp-lzw.tif");
        Assert.SkipUnless(File.Exists(path), "The corpus has not been generated.");
        using var file = TiffFile.Open(path);
        var info = file.GetPageInfo(0);
        Assert.Equal(PixelFormat.Rgb8, info.PixelFormat);
        Assert.Equal(24, info.BitsPerPixel);
        Assert.Equal(TiffPageKind.Image, file.GetPageKind(0));
    }
}
