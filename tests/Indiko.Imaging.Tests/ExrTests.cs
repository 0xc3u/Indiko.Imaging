using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using Indiko.Imaging.Benchmarks;
using Indiko.Imaging.Formats;
using Indiko.Imaging.Formats.Exr;
using Indiko.Imaging.ColorSpaces;

namespace Indiko.Imaging.Tests;

/// <summary>The OpenEXR codec, against hand-built and self-encoded files (the OpenEXR file layout).</summary>
public sealed class ExrTests
{
    // ---------------- building files ----------------

    private sealed record Channel(string Name, ExrPixelType Type, bool Linear = false);

    private static void Attribute(Stream s, string name, string type, ReadOnlySpan<byte> value)
    {
        s.Write(Encoding.ASCII.GetBytes(name + "\0" + type + "\0"));
        Span<byte> size = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(size, value.Length);
        s.Write(size);
        s.Write(value);
    }

    private static byte[] Box(int x0, int y0, int x1, int y1)
    {
        var b = new byte[16];
        BinaryPrimitives.WriteInt32LittleEndian(b, x0);
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(4), y0);
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(8), x1);
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(12), y1);
        return b;
    }

    private static byte[] F32(params float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();

    /// <summary>
    /// A scanline OpenEXR file. <paramref name="line"/> gives the standard layout of data line y;
    /// <paramref name="compress"/> turns the raw bytes of a chunk (its first and last line given)
    /// into its payload. A payload that is not smaller is stored raw, as writers must.
    /// </summary>
    private static byte[] Exr(
        Channel[] channels,
        ExrCompression compression,
        (int X0, int Y0, int X1, int Y1) data,
        Func<int, byte[]> line,
        Func<byte[], int, int, byte[]>? compress = null,
        (int X0, int Y0, int X1, int Y1)? display = null,
        bool decreasing = false,
        int version = 2,
        Action<Stream>? attributes = null)
    {
        var s = new MemoryStream();
        s.Write([0x76, 0x2F, 0x31, 0x01]);
        s.Write(BitConverter.GetBytes(version));
        var list = new MemoryStream();
        foreach (var c in channels)
        {
            list.Write(Encoding.ASCII.GetBytes(c.Name + "\0"));
            list.Write(BitConverter.GetBytes((int)c.Type));
            list.Write([(byte)(c.Linear ? 1 : 0), 0, 0, 0]);
            list.Write(BitConverter.GetBytes(1));
            list.Write(BitConverter.GetBytes(1));
        }

        list.WriteByte(0);
        Attribute(s, "channels", "chlist", list.ToArray());
        Attribute(s, "compression", "compression", [(byte)compression]);
        Attribute(s, "dataWindow", "box2i", Box(data.X0, data.Y0, data.X1, data.Y1));
        var d = display ?? data;
        Attribute(s, "displayWindow", "box2i", Box(d.X0, d.Y0, d.X1, d.Y1));
        Attribute(s, "lineOrder", "lineOrder", [(byte)(decreasing ? 1 : 0)]);
        Attribute(s, "pixelAspectRatio", "float", F32(1));
        Attribute(s, "screenWindowCenter", "v2f", F32(0, 0));
        Attribute(s, "screenWindowWidth", "float", F32(1));
        attributes?.Invoke(s);
        s.WriteByte(0);

        var lines = ExrHeader.LinesPerChunk(compression);
        var chunks = new List<(int Y, byte[] Payload)>();
        for (var y0 = data.Y0; y0 <= data.Y1; y0 += lines)
        {
            var y1 = Math.Min(y0 + lines - 1, data.Y1);
            var raw = Enumerable.Range(y0, y1 - y0 + 1).SelectMany(line).ToArray();
            var payload = compress?.Invoke(raw, y0, y1) ?? raw;
            chunks.Add((y0, payload.Length < raw.Length ? payload : raw));
        }

        var tableAt = s.Position;
        s.Write(new byte[8 * chunks.Count]);
        var offsets = new long[chunks.Count];
        var order = decreasing ? Enumerable.Range(0, chunks.Count).Reverse() : Enumerable.Range(0, chunks.Count);
        foreach (var i in order)
        {
            offsets[i] = s.Position;
            s.Write(BitConverter.GetBytes(chunks[i].Y));
            s.Write(BitConverter.GetBytes(chunks[i].Payload.Length));
            s.Write(chunks[i].Payload);
        }

        s.Position = tableAt;
        foreach (var o in offsets)
        {
            s.Write(BitConverter.GetBytes(o));
        }

        return s.ToArray();
    }

    /// <summary>The ZIP and RLE preprocessing: even bytes, odd bytes, then differences.</summary>
    private static byte[] Prepared(byte[] raw)
    {
        var t = new byte[raw.Length];
        ExrCodecs.Split(raw, t);
        ExrCodecs.Predict(t);
        return t;
    }

    private static byte[] ZipCompress(byte[] raw, int y0, int y1) => ExrTestCodecs.Zlib(Prepared(raw));

    private static byte[] RleCompress(byte[] raw, int y0, int y1)
    {
        var output = new byte[ExrCodecs.RleBound(raw.Length)];
        return output.AsSpan(0, ExrCodecs.RleEncode(Prepared(raw), output)).ToArray();
    }

    private static ushort H(float v) => BitConverter.HalfToUInt16Bits((Half)v);

    /// <summary>Distinct half values for (channel, x, y), small enough to stay exact.</summary>
    private static ushort Sample(int c, int x, int y) => H((c * 64 + y * 8 + x) / 256f);

    /// <summary>A standard-layout line of half channels filled by <see cref="Sample"/>.</summary>
    private static byte[] HalfLine(int channels, int x0, int width, int y)
    {
        var line = new byte[channels * width * 2];
        for (var c = 0; c < channels; c++)
        {
            for (var x = 0; x < width; x++)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(line.AsSpan((c * width + x) * 2), Sample(c, x0 + x, y));
            }
        }

        return line;
    }

    private static ushort[] Halves(Image image, int y) => MemoryMarshal.Cast<byte, ushort>(image.Frames.Root.GetRow(y)).ToArray();

    private static float[] Floats(Image image, int y) => MemoryMarshal.Cast<byte, float>(image.Frames.Root.GetRow(y)).ToArray();

    private static readonly Channel[] Bgr = [new("B", ExrPixelType.Half), new("G", ExrPixelType.Half), new("R", ExrPixelType.Half)];

    /// <summary>Check an RGB half image built from <see cref="Sample"/>: file channel 0 is B, 2 is R.</summary>
    private static void AssertBgrSamples(Image image, int width, int height)
    {
        Assert.Equal(new PixelFormat(ColorModel.Rgb, ComponentType.F16), image.Format);
        for (var y = 0; y < height; y++)
        {
            var row = Halves(image, y);
            for (var x = 0; x < width; x++)
            {
                Assert.Equal(Sample(2, x, y), row[x * 3]);
                Assert.Equal(Sample(1, x, y), row[x * 3 + 1]);
                Assert.Equal(Sample(0, x, y), row[x * 3 + 2]);
            }
        }
    }

    // ---------------- header ----------------

    [Fact]
    public void TheHeaderIsReadWithItsAttributes()
    {
        var bytes = Exr(Bgr, ExrCompression.None, (0, 0, 4, 2), y => HalfLine(3, 0, 5, y), attributes: s =>
        {
            Attribute(s, "chromaticities", "chromaticities", F32(0.64f, 0.33f, 0.3f, 0.6f, 0.15f, 0.06f, 0.3127f, 0.329f));
            Attribute(s, "whiteLuminance", "float", F32(80));
            Attribute(s, "owner", "string", "someone"u8);
        });

        // pixelAspectRatio 2 instead of 1.
        var at = bytes.AsSpan().IndexOf("pixelAspectRatio\0float\0"u8) + 23 + 4;
        BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(at), 2f);

        var info = Image.Identify(bytes);
        Assert.Same(ImageFormats.Exr, info.Format);
        Assert.Equal(5, info.Width);
        Assert.Equal(3, info.Height);
        Assert.Equal(new PixelFormat(ColorModel.Rgb, ComponentType.F16), info.PixelFormat);
        Assert.Equal(48, info.BitsPerPixel);

        using var image = Image.Load(bytes);
        var exr = image.Metadata.GetFormatMetadata<ExrMetadata>()!;
        Assert.Equal(ExrCompression.None, exr.Compression);
        Assert.Equal(ExrLineOrder.IncreasingY, exr.LineOrder);
        Assert.Equal(new Rectangle(0, 0, 5, 3), exr.DataWindow);
        Assert.Equal(Chromaticities.FromXy(0.64f, 0.33f, 0.3f, 0.6f, 0.15f, 0.06f, 0.3127f, 0.329f), exr.Chromaticities);
        Assert.Equal(80f, exr.WhiteLuminance);
        Assert.Equal(2f, exr.PixelAspectRatio);
        Assert.Equal(["B", "G", "R"], exr.Channels.Select(c => c.Name));
        Assert.Equal(new Resolution(1, 2, ResolutionUnit.AspectRatio), image.Metadata.Resolution);
        AssertBgrSamples(image, 5, 3);
    }

    [Theory]
    [InlineData(0x202, "Tiled")]
    [InlineData(0x1002, "Multi-part")]
    [InlineData(0x802, "Deep")]
    public void TiledDeepAndMultipartFilesAreRefused(int version, string word)
    {
        var bytes = Exr(Bgr, ExrCompression.None, (0, 0, 1, 1), y => HalfLine(3, 0, 2, y), version: version);
        var e = Assert.Throws<ImageFormatNotSupportedException>(() => Image.Load(bytes));
        Assert.Contains(word, e.Message);
    }

    [Theory]
    [InlineData(ExrCompression.Piz)]
    [InlineData(ExrCompression.Dwaa)]
    [InlineData(ExrCompression.Dwab)]
    public void UnsupportedCompressionIsRefused(ExrCompression compression)
    {
        var bytes = Exr(Bgr, compression, (0, 0, 1, 1), y => HalfLine(3, 0, 2, y));
        Assert.Throws<ImageFormatNotSupportedException>(() => Image.Load(bytes));
    }

    [Fact]
    public void LuminanceChromaImagesAreRefused()
    {
        Channel[] channels = [new("BY", ExrPixelType.Half), new("RY", ExrPixelType.Half), new("Y", ExrPixelType.Half)];
        var bytes = Exr(channels, ExrCompression.None, (0, 0, 1, 1), y => HalfLine(3, 0, 2, y));
        Assert.Throws<ImageFormatNotSupportedException>(() => Image.Load(bytes));
    }

    [Fact]
    public void ChannelsArePickedByNameAndOthersIgnored()
    {
        // A, B, G, R, Z: Z is ignored and the colour is premultiplied by A.
        Channel[] channels = [new("A", ExrPixelType.Half), new("B", ExrPixelType.Half), new("G", ExrPixelType.Half), new("R", ExrPixelType.Half), new("Z", ExrPixelType.SingleFloat)];
        var bytes = Exr(channels, ExrCompression.None, (0, 0, 2, 1), y => [.. HalfLine(4, 0, 3, y), .. F32(9, 9, 9)]);
        using var image = Image.Load(bytes);
        Assert.Equal(new PixelFormat(ColorModel.Rgba, ComponentType.F16, premultiplied: true), image.Format);
        var row = Halves(image, 1);
        Assert.Equal([Sample(3, 2, 1), Sample(2, 2, 1), Sample(1, 2, 1), Sample(0, 2, 1)], row[8..12]);

        // Y alone is grey; one channel of any other name too.
        using var grey = Image.Load(Exr([new("Y", ExrPixelType.Half)], ExrCompression.None, (0, 0, 1, 0), y => HalfLine(1, 0, 2, y)));
        Assert.Equal(new PixelFormat(ColorModel.Gray, ComponentType.F16), grey.Format);
        using var depth = Image.Load(Exr([new("Z", ExrPixelType.SingleFloat)], ExrCompression.None, (0, 0, 1, 0), y => F32(0.5f, 2)));
        Assert.Equal(new PixelFormat(ColorModel.Gray, ComponentType.F32), depth.Format);
        Assert.Equal([0.5f, 2f], Floats(depth, 0));
    }

    [Fact]
    public void MixedTypesDecodeToFloatAndUintKeepsItsIntegers()
    {
        Channel[] channels = [new("B", ExrPixelType.UnsignedInt), new("G", ExrPixelType.SingleFloat), new("R", ExrPixelType.Half)];
        var line = new byte[2 * 4 + 2 * 4 + 2 * 2];
        BinaryPrimitives.WriteUInt32LittleEndian(line, 7);
        BinaryPrimitives.WriteUInt32LittleEndian(line.AsSpan(4), 70000);
        BinaryPrimitives.WriteSingleLittleEndian(line.AsSpan(8), 0.25f);
        BinaryPrimitives.WriteSingleLittleEndian(line.AsSpan(12), -3.5f);
        BinaryPrimitives.WriteUInt16LittleEndian(line.AsSpan(16), H(0.125f));
        BinaryPrimitives.WriteUInt16LittleEndian(line.AsSpan(18), H(4f));
        using var image = Image.Load(Exr(channels, ExrCompression.None, (0, 0, 1, 0), _ => line));
        Assert.Equal(new PixelFormat(ColorModel.Rgb, ComponentType.F32), image.Format);
        Assert.Equal([0.125f, 0.25f, 7f, 4f, -3.5f, 70000f], Floats(image, 0));
    }

    // ---------------- compression ----------------

    [Theory]
    [InlineData(ExrCompression.None)]
    [InlineData(ExrCompression.Rle)]
    [InlineData(ExrCompression.Zips)]
    [InlineData(ExrCompression.Zip)]
    public void LosslessCompressionsDecodeHandBuiltFiles(ExrCompression compression)
    {
        Func<byte[], int, int, byte[]>? compress = compression switch
        {
            ExrCompression.Rle => RleCompress,
            ExrCompression.Zips or ExrCompression.Zip => ZipCompress,
            _ => null,
        };

        // 37 rows: ZIP chunks of 16, 16 and 5.
        var bytes = Exr(Bgr, compression, (0, 0, 6, 36), y => HalfLine(3, 0, 7, y), compress);
        using var image = Image.Load(bytes);
        AssertBgrSamples(image, 7, 37);
    }

    [Fact]
    public void RunLengthCodingFollowsTheCountByteConvention()
    {
        // Five equal bytes are a run; two different bytes a literal.
        byte[] data = [9, 9, 9, 9, 9, 1, 2];
        var packed = new byte[ExrCodecs.RleBound(data.Length)];
        var n = ExrCodecs.RleEncode(data, packed);
        Assert.Equal(new byte[] { 4, 9, 0xFE, 1, 2 }, packed[..n]);
        var back = new byte[data.Length];
        Assert.Equal(data.Length, ExrCodecs.RleDecode(packed.AsSpan(0, n), back));
        Assert.Equal(data, back);

        // Runs longer than 128 split; overflowing the output is malformed.
        var longRun = Enumerable.Repeat((byte)5, 300).ToArray();
        n = ExrCodecs.RleEncode(longRun, packed = new byte[ExrCodecs.RleBound(300)]);
        back = new byte[300];
        Assert.Equal(300, ExrCodecs.RleDecode(packed.AsSpan(0, n), back));
        Assert.Equal(longRun, back);
        Assert.Equal(-1, ExrCodecs.RleDecode(packed.AsSpan(0, n), new byte[299]));
    }

    [Fact]
    public void ThePredictorAndSplitInvertExactly()
    {
        var random = new Random(5);
        foreach (var length in new[] { 1, 2, 15, 16, 17, 33, 64, 1001 })
        {
            var data = new byte[length];
            random.NextBytes(data);
            var t = Prepared(data);
            ExrCodecs.Unpredict(t);
            var back = new byte[length];
            ExrCodecs.Interleave(t, back);
            Assert.Equal(data, back);
        }
    }

    [Fact]
    public void Pxr24IsLosslessForHalfAndUintAndKeeps24BitsOfFloat()
    {
        (string, ExrPixelType)[] types = [("B", ExrPixelType.UnsignedInt), ("G", ExrPixelType.SingleFloat), ("R", ExrPixelType.Half)];
        var channels = types.Select(t => new Channel(t.Item1, t.Item2)).ToArray();
        const int width = 5;
        uint U(int x, int y) => (uint)(x * 1_000_003 + y * 77_777_777) ^ 0x80000001u;
        float F(int x, int y) => (x - 2) * 0.1234567f + y * 3.3333333f;
        byte[] Line(int y)
        {
            var line = new byte[width * 10];
            for (var x = 0; x < width; x++)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(line.AsSpan(4 * x), U(x, y));
                BinaryPrimitives.WriteSingleLittleEndian(line.AsSpan(20 + 4 * x), F(x, y));
                BinaryPrimitives.WriteUInt16LittleEndian(line.AsSpan(40 + 2 * x), Sample(0, x, y));
            }

            return line;
        }

        // 18 rows: chunks of 16 and 2.
        var bytes = Exr(channels, ExrCompression.Pxr24, (0, 0, width - 1, 17), Line,
            (raw, y0, y1) => ExrTestCodecs.Pxr24(raw, types, width, y1 - y0 + 1));
        using var image = Image.Load(bytes);
        Assert.Equal(new PixelFormat(ColorModel.Rgb, ComponentType.F32), image.Format);
        for (var y = 0; y < 18; y++)
        {
            var row = Floats(image, y);
            for (var x = 0; x < width; x++)
            {
                Assert.Equal((float)(Half)BitConverter.UInt16BitsToHalf(Sample(0, x, y)), row[3 * x]);
                var g = row[3 * x + 1];
                Assert.Equal(ExrTestCodecs.Float24(F(x, y)) << 8, BitConverter.SingleToUInt32Bits(g));
                Assert.True(Math.Abs(g - F(x, y)) <= Math.Abs(F(x, y)) * (1.0 / (1 << 15)));
                Assert.Equal((float)U(x, y), row[3 * x + 2]);
            }
        }
    }

    [Fact]
    public void AHandComputedB44BlockDecodes()
    {
        // First value 1.0 (0x3C00, ordered 0xBC00), shift 0, every difference 0x20 (zero) except
        // r3 = 0x21, which steps s1 and with it the rest of the top row up by one.
        byte[] block = [0xBC, 0x00, 0x02, 0x08, 0x20, 0x86, 0x08, 0x20, 0x82, 0x08, 0x20, 0x82, 0x08, 0x20];
        var bytes = Exr([new("Y", ExrPixelType.Half)], ExrCompression.B44, (0, 0, 3, 3), y => new byte[8], (_, _, _) => block);
        using var image = Image.Load(bytes);
        Assert.Equal([0x3C00, 0x3C01, 0x3C01, 0x3C01], Halves(image, 0));
        for (var y = 1; y < 4; y++)
        {
            Assert.Equal([0x3C00, 0x3C00, 0x3C00, 0x3C00], Halves(image, y));
        }

        // A flat block in three bytes, as B44A writes it.
        using var flat = Image.Load(Exr([new("Y", ExrPixelType.Half)], ExrCompression.B44A, (0, 0, 3, 3), y => new byte[8], (_, _, _) => [0xBC, 0x00, 0xFC]));
        for (var y = 0; y < 4; y++)
        {
            Assert.Equal([0x3C00, 0x3C00, 0x3C00, 0x3C00], Halves(flat, y));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void B44DecodesSmoothDataExactlyWithEdgeBlocksAndRawFloatChannels(bool flatFields)
    {
        // 6 × 37: edge blocks in both directions, chunks of 32 and 5, the left half flat. A
        // float channel is stored raw between the half channels.
        (string, ExrPixelType, bool)[] types = [("B", ExrPixelType.Half, false), ("G", ExrPixelType.SingleFloat, false), ("R", ExrPixelType.Half, false)];
        var channels = types.Select(t => new Channel(t.Item1, t.Item2)).ToArray();
        const int width = 6;
        ushort Value(int c, int x, int y) => (ushort)(x < 4 && y < 32 ? 0x3800 : 0x3800 + c + x + 2 * (y % 4));
        byte[] Line(int y)
        {
            var line = new byte[width * 8];
            for (var x = 0; x < width; x++)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(line.AsSpan(2 * x), Value(0, x, y));
                BinaryPrimitives.WriteSingleLittleEndian(line.AsSpan(12 + 4 * x), x + y * 0.5f);
                BinaryPrimitives.WriteUInt16LittleEndian(line.AsSpan(36 + 2 * x), Value(2, x, y));
            }

            return line;
        }

        var bytes = Exr(channels, flatFields ? ExrCompression.B44A : ExrCompression.B44, (0, 0, width - 1, 36), Line,
            (raw, y0, y1) => ExrTestCodecs.B44(raw, types, width, y1 - y0 + 1, flatFields));
        using var image = Image.Load(bytes);
        for (var y = 0; y < 37; y++)
        {
            var row = Floats(image, y);
            for (var x = 0; x < width; x++)
            {
                Assert.Equal((float)BitConverter.UInt16BitsToHalf(Value(2, x, y)), row[3 * x]);
                Assert.Equal(x + y * 0.5f, row[3 * x + 1]);
                Assert.Equal((float)BitConverter.UInt16BitsToHalf(Value(0, x, y)), row[3 * x + 2]);
            }
        }
    }

    [Fact]
    public void B44IsLossyWithinItsStepOnHardEdges()
    {
        // A block from 0.001 to 1000: the shift grows and values are approximated, the largest exactly.
        const int width = 4;
        var values = new ushort[16];
        for (var i = 0; i < 16; i++)
        {
            values[i] = H(i == 5 ? 1000f : 0.001f * (i + 1));
        }

        (string, ExrPixelType, bool)[] types = [("Y", ExrPixelType.Half, false)];
        byte[] Line(int y) => MemoryMarshal.AsBytes(values.AsSpan(y * 4, 4)).ToArray();
        var bytes = Exr([new("Y", ExrPixelType.Half)], ExrCompression.B44, (0, 0, width - 1, 3), Line,
            (raw, _, _) => ExrTestCodecs.B44(raw, types, width, 4, false));
        using var image = Image.Load(bytes);
        var decoded = Enumerable.Range(0, 4).SelectMany(y => Halves(image, y)).ToArray();
        Assert.Equal(values[5], decoded[5]);
        Assert.NotEqual(values, decoded);
        for (var i = 0; i < 16; i++)
        {
            // In the ordered integer form the error is at most half a step of 2^shift; here the shift is at most 9.
            Assert.True(Math.Abs(decoded[i] - values[i]) <= 1 << 9, $"value {i}: {decoded[i]:X4} against {values[i]:X4}");
        }
    }

    [Fact]
    public void PerceptuallyLinearB44ChannelsGoThroughTheExpTable()
    {
        // A flat block holding 8 ln 2 decodes to 2.
        var stored = ExrTestCodecs.Log(H(2f));
        var ordered = (ushort)(stored | 0x8000);
        var bytes = Exr([new("Y", ExrPixelType.Half, Linear: true)], ExrCompression.B44A, (0, 0, 3, 3), y => new byte[8],
            (_, _, _) => [(byte)(ordered >> 8), (byte)ordered, 0xFC]);
        using var image = Image.Load(bytes);
        var expected = BitConverter.HalfToUInt16Bits((Half)Math.Exp((float)BitConverter.UInt16BitsToHalf(stored) / 8f));
        Assert.Equal(H(2f), expected);
        Assert.All(Halves(image, 2), v => Assert.Equal(expected, v));
    }

    [Fact]
    public void AChunkThatWouldNotShrinkIsStoredRaw()
    {
        // Noise does not compress: every chunk is raw although the file says ZIP.
        var random = new Random(3);
        var noise = new byte[64 * 3 * 2 * 20];
        random.NextBytes(noise);
        for (var i = 1; i < noise.Length; i += 2)
        {
            noise[i] &= 0x3B; // finite halves
        }

        var bytes = Exr(Bgr, ExrCompression.Zip, (0, 0, 63, 19), y => noise.AsSpan(y * 384, 384).ToArray(), ZipCompress);
        using var image = Image.Load(bytes);
        var stored = MemoryMarshal.Cast<byte, ushort>(noise);
        for (var y = 0; y < 20; y++)
        {
            var row = Halves(image, y);
            for (var x = 0; x < 64; x++)
            {
                Assert.Equal(stored[y * 192 + 128 + x], row[3 * x]);
                Assert.Equal(stored[y * 192 + x], row[3 * x + 2]);
            }
        }
    }

    // ---------------- layout ----------------

    [Fact]
    public void DecreasingLineOrderDecodes()
    {
        var bytes = Exr(Bgr, ExrCompression.Zip, (0, 0, 4, 40), y => HalfLine(3, 0, 5, y), ZipCompress, decreasing: true);
        using var image = Image.Load(bytes);
        Assert.Equal(ExrLineOrder.DecreasingY, image.Metadata.GetFormatMetadata<ExrMetadata>()!.LineOrder);
        AssertBgrSamples(image, 5, 41);
    }

    [Fact]
    public void TheDataWindowIsPlacedInTheDisplayWindow()
    {
        // Data (2, 1)–(5, 3) in a display (0, 0)–(6, 4); it reaches past the display at x = 7 too.
        var bytes = Exr(Bgr, ExrCompression.Zips, (2, 1, 7, 3), y => HalfLine(3, 2, 6, y), ZipCompress, display: (0, 0, 6, 4));
        using var image = Image.Load(bytes);
        Assert.Equal(7, image.Width);
        Assert.Equal(5, image.Height);
        for (var y = 0; y < 5; y++)
        {
            var row = Halves(image, y);
            for (var x = 0; x < 7; x++)
            {
                var inside = y is >= 1 and <= 3 && x >= 2;
                Assert.Equal(inside ? Sample(2, x, y) : (ushort)0, row[3 * x]);
                Assert.Equal(inside ? Sample(0, x, y) : (ushort)0, row[3 * x + 2]);
            }
        }
    }

    [Fact]
    public void NegativeDataWindowCoordinatesWork()
    {
        var bytes = Exr(Bgr, ExrCompression.Zip, (-3, -20, 1, 2), y => HalfLine(3, -3, 5, y), ZipCompress);
        using var image = Image.Load(bytes);
        Assert.Equal(5, image.Width);
        Assert.Equal(23, image.Height);
        Assert.Equal(Sample(2, -3, -20), Halves(image, 0)[0]);
        Assert.Equal(Sample(0, 1, 2), Halves(image, 22)[14]);
    }

    // ---------------- damage ----------------

    [Theory]
    [InlineData(ExrCompression.None)]
    [InlineData(ExrCompression.Zip)]
    public void TruncatedDataFailsUnlessImageDataIsTolerated(ExrCompression compression)
    {
        var bytes = Exr(Bgr, compression, (0, 0, 9, 39), y => HalfLine(3, 0, 10, y), compression == ExrCompression.Zip ? ZipCompress : null);
        var cut = bytes[..(bytes.Length - 10)];
        Assert.Throws<InvalidImageContentException>(() => Image.Load(cut, new LoadOptions { Integrity = DecodeIntegrity.Strict }));
        Assert.Throws<InvalidImageContentException>(() => Image.Load(cut));

        using var image = Image.Load(cut, new LoadOptions { Integrity = DecodeIntegrity.TolerateImageData });
        Assert.Equal(Sample(0, 3, 0), Halves(image, 0)[3 * 3 + 2]);
        Assert.Equal(Sample(0, 9, 31), Halves(image, 31)[9 * 3 + 2]);
        Assert.All(Halves(image, 39), v => Assert.Equal(0, v));
        if (compression == ExrCompression.None)
        {
            // Uncompressed: every whole line before the cut survives.
            Assert.Equal(Sample(0, 9, 38), Halves(image, 38)[9 * 3 + 2]);
        }
    }

    [Fact]
    public void ABrokenOffsetTableIsRebuiltWhenImageDataIsTolerated()
    {
        var bytes = Exr(Bgr, ExrCompression.Zip, (0, 0, 9, 39), y => HalfLine(3, 0, 10, y), ZipCompress);
        var table = bytes.AsSpan().IndexOf("screenWindowWidth\0float\0"u8) + 24 + 4 + 4 + 1;
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(table + 8), 0);
        Assert.Throws<InvalidImageContentException>(() => Image.Load(bytes));
        using var image = Image.Load(bytes, new LoadOptions { Integrity = DecodeIntegrity.TolerateImageData });
        AssertBgrSamples(image, 10, 40);
    }

    // ---------------- encoder ----------------

    private static Image Random(PixelFormat format, int width, int height, int seed, bool wholeNumbers = false)
    {
        var image = Image.Create(width, height, format);
        var random = new Random(seed);
        for (var y = 0; y < height; y++)
        {
            var row = image.Frames.Root.GetRow(y);
            if (format.Component == ComponentType.F16)
            {
                var halves = MemoryMarshal.Cast<byte, Half>(row);
                for (var i = 0; i < halves.Length; i++)
                {
                    halves[i] = (Half)(random.NextSingle() * 4 - 1);
                }
            }
            else
            {
                var floats = MemoryMarshal.Cast<byte, float>(row);
                for (var i = 0; i < floats.Length; i++)
                {
                    floats[i] = wholeNumbers ? random.Next(0, 1 << 24) : random.NextSingle() * 4 - 1;
                }
            }
        }

        return image;
    }

    private static void AssertSamePixels(Image expected, Image actual)
    {
        Assert.Equal(expected.Format, actual.Format);
        Assert.Equal(expected.Width, actual.Width);
        Assert.Equal(expected.Height, actual.Height);
        for (var y = 0; y < expected.Height; y++)
        {
            Assert.True(expected.Frames.Root.GetRow(y).SequenceEqual(actual.Frames.Root.GetRow(y)), $"row {y} differs");
        }
    }

    public static TheoryData<ExrCompression, ColorModel, ExrPixelType> RoundTrips()
    {
        var data = new TheoryData<ExrCompression, ColorModel, ExrPixelType>();
        foreach (var compression in new[] { ExrCompression.None, ExrCompression.Rle, ExrCompression.Zips, ExrCompression.Zip })
        {
            foreach (var model in new[] { ColorModel.Rgb, ColorModel.Rgba, ColorModel.Gray, ColorModel.GrayAlpha, ColorModel.Alpha })
            {
                data.Add(compression, model, ExrPixelType.Half);
            }

            data.Add(compression, ColorModel.Rgb, ExrPixelType.SingleFloat);
            data.Add(compression, ColorModel.Rgba, ExrPixelType.SingleFloat);
            data.Add(compression, ColorModel.Gray, ExrPixelType.UnsignedInt);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(RoundTrips))]
    public void TheEncoderRoundTripsExactly(ExrCompression compression, ColorModel model, ExrPixelType type)
    {
        var component = type == ExrPixelType.Half ? ComponentType.F16 : ComponentType.F32;
        var alpha = model is ColorModel.Rgba or ColorModel.GrayAlpha;
        var format = new PixelFormat(model, component, premultiplied: alpha);
        using var source = Random(format, 67, 41, (int)compression * 10 + (int)model, wholeNumbers: type == ExrPixelType.UnsignedInt);
        using var stream = new MemoryStream();
        source.Save(stream, new ExrEncoder { Compression = compression, PixelType = type });
        var bytes = stream.ToArray();

        using var decoded = Image.Load(bytes);
        AssertSamePixels(source, decoded);
        var exr = decoded.Metadata.GetFormatMetadata<ExrMetadata>()!;
        Assert.Equal(compression, exr.Compression);
        Assert.All(exr.Channels, c => Assert.Equal(type, c.Type));
    }

    [Fact]
    public void ALargeImageRoundTripsThroughParallelChunks()
    {
        using var source = Random(new PixelFormat(ColorModel.Rgb, ComponentType.F16), 700, 500, 1);
        foreach (var compression in new[] { ExrCompression.Zip, ExrCompression.Zips })
        {
            using var stream = new MemoryStream();
            source.Save(stream, new ExrEncoder { Compression = compression });
            using var decoded = Image.Load(stream.ToArray());
            AssertSamePixels(source, decoded);
        }
    }

    [Fact]
    public void EightBitImagesAreWrittenAsHalfAndComeBackTheSame()
    {
        var pixels = Enumerable.Range(0, 16 * 16 * 4).Select(i => (byte)(i * 7)).ToArray();
        for (var i = 3; i < pixels.Length; i += 4)
        {
            pixels[i] = 255;
        }

        using var source = Image.FromPixels(pixels, 16, 16, ExchangeFormat.Rgba8);
        using var stream = new MemoryStream();
        source.Save(stream, new ExrEncoder());
        using var decoded = Image.Load(stream.ToArray());
        Assert.Equal(new PixelFormat(ColorModel.Rgba, ComponentType.F16, premultiplied: true), decoded.Format);
        var back = new byte[pixels.Length];
        decoded.CopyPixels(back, ExchangeFormat.Rgba8);
        Assert.Equal(pixels, back);
    }

    [Fact]
    public void TheEncoderWritesChromaticitiesAndAspect()
    {
        using var source = Random(new PixelFormat(ColorModel.Gray, ComponentType.F16), 3, 2, 9);
        source.Metadata.Resolution = new Resolution(2, 3, ResolutionUnit.AspectRatio);
        var chromaticities = Chromaticities.FromXy(0.7f, 0.3f, 0.2f, 0.8f, 0.1f, 0.05f, 0.32f, 0.33f);
        source.Metadata.SetFormatMetadata(new ExrMetadata { Chromaticities = chromaticities, WhiteLuminance = 100 });
        using var stream = new MemoryStream();
        source.Save(stream, new ExrEncoder { Compression = ExrCompression.None });
        using var decoded = Image.Load(stream.ToArray());
        var exr = decoded.Metadata.GetFormatMetadata<ExrMetadata>()!;
        Assert.Equal(chromaticities, exr.Chromaticities);
        Assert.Equal(100f, exr.WhiteLuminance);
        Assert.Equal(1.5f, exr.PixelAspectRatio);
        Assert.Equal(["Y"], exr.Channels.Select(c => c.Name));
    }

    [Fact]
    public void TheEncoderRefusesCompressionsItCannotWrite()
    {
        using var source = Image.Create(2, 2, PixelFormat.Rgb8);
        Assert.Throws<ArgumentOutOfRangeException>(() => source.Save(Stream.Null, new ExrEncoder { Compression = ExrCompression.Piz }));
        Assert.Throws<ArgumentOutOfRangeException>(() => source.Save(Stream.Null, new ExrEncoder { Compression = ExrCompression.B44 }));
    }

    // ---------------- corpus ----------------

    [Fact]
    public void TheCorpusFileDecodesAsHalfRgb()
    {
        Assert.SkipUnless(File.Exists(Path.Combine(BenchEnvironment.Corpus.Folder, "photo-3mp-half.exr")), "The corpus has not been generated.");
        using var image = Image.Load(BenchEnvironment.Corpus.Read("photo-3mp-half.exr"));
        Assert.Equal(new PixelFormat(ColorModel.Rgb, ComponentType.F16), image.Format);
        Assert.Equal(2000, image.Width);
        Assert.Equal(1500, image.Height);
        Assert.Equal(ExrCompression.None, image.Metadata.GetFormatMetadata<ExrMetadata>()!.Compression);
    }
}
