using System.Buffers.Binary;
using Indiko.Imaging.Formats;
using Indiko.Imaging.Formats.Icon;
using Indiko.Imaging.Processing;
using Indiko.Imaging.Processing.Quantization;

namespace Indiko.Imaging.Tests;

/// <summary>Icons, cursors and animated cursors: hand-built files and encoder round trips.</summary>
public sealed class IconTests
{
    // ---------------- building files ----------------

    /// <summary>An icon directory around ready-made entries.</summary>
    private static byte[] Directory(bool cursor, params (byte[] Data, int Width, int Height, int Bits, int HotX, int HotY)[] entries)
    {
        using var stream = new MemoryStream();
        var header = new byte[6 + (16 * entries.Length)];
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(2), cursor ? (ushort)2 : (ushort)1);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(4), (ushort)entries.Length);
        var offset = header.Length;
        for (var i = 0; i < entries.Length; i++)
        {
            var e = entries[i];
            var d = header.AsSpan(6 + (16 * i));
            d[0] = (byte)e.Width;
            d[1] = (byte)e.Height;
            BinaryPrimitives.WriteUInt16LittleEndian(d[4..], (ushort)(cursor ? e.HotX : 1));
            BinaryPrimitives.WriteUInt16LittleEndian(d[6..], (ushort)(cursor ? e.HotY : e.Bits));
            BinaryPrimitives.WriteInt32LittleEndian(d[8..], e.Data.Length);
            BinaryPrimitives.WriteInt32LittleEndian(d[12..], offset);
            offset += e.Data.Length;
        }

        stream.Write(header);
        foreach (var e in entries)
        {
            stream.Write(e.Data);
        }

        return stream.ToArray();
    }

    /// <summary>
    /// A bitmap entry: BITMAPINFOHEADER with doubled height, colour table, XOR rows and AND rows,
    /// both given top row first and stored bottom up here.
    /// </summary>
    private static byte[] Dib(int width, int height, int bits, byte[][] xorRows, byte[][] andRows, byte[]? palette = null)
    {
        var xorStride = ((width * bits) + 31) / 32 * 4;
        var andStride = (width + 31) / 32 * 4;
        var data = new byte[40 + (palette?.Length ?? 0) + (xorStride * height) + (andStride * height)];
        BinaryPrimitives.WriteInt32LittleEndian(data, 40);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(4), width);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(8), height * 2);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(12), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(14), (ushort)bits);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(32), (palette?.Length ?? 0) / 4);
        var at = 40;
        palette?.CopyTo(data, at);
        at += palette?.Length ?? 0;
        for (var y = 0; y < height; y++)
        {
            xorRows[height - 1 - y].CopyTo(data, at + (y * xorStride));
            andRows[height - 1 - y].CopyTo(data, at + (xorStride * height) + (y * andStride));
        }

        return data;
    }

    private static byte[] Rgba(Image image, int frame = 0)
    {
        var bytes = new byte[image.Width * image.Height * 4];
        image.CopyPixels(bytes, ExchangeFormat.Rgba8, frame);
        return bytes;
    }

    private static Image Noise(int width, int height, int seed, bool opaque = false)
    {
        var bytes = new byte[width * height * 4];
        new Random(seed).NextBytes(bytes);
        for (var i = 3; i < bytes.Length; i += 4)
        {
            bytes[i] = opaque ? (byte)255 : (byte)Math.Max(bytes[i], (byte)1);
        }

        using var wrapped = Image.Wrap(bytes, width, height, PixelFormat.Rgba8);
        return wrapped.Clone();
    }

    private static Image Solid(int width, int height, Rgba8 color)
    {
        var bytes = new byte[width * height * 4];
        for (var i = 0; i < bytes.Length; i += 4)
        {
            (bytes[i], bytes[i + 1], bytes[i + 2], bytes[i + 3]) = (color.R, color.G, color.B, color.A);
        }

        using var wrapped = Image.Wrap(bytes, width, height, PixelFormat.Rgba8);
        return wrapped.Clone();
    }

    // ---------------- decoding ----------------

    [Fact]
    public void AnAndMaskMakesA24BitImageTransparent()
    {
        // 2 × 2, top row: red, green; bottom row: blue, white. The mask clears the top right.
        var dib = Dib(2, 2, 24,
            [[0, 0, 255, 0, 255, 0], [255, 0, 0, 255, 255, 255]],
            [[0b0100_0000], [0]]);
        using var image = Image.Load(Directory(false, (dib, 2, 2, 24, 0, 0)));
        Assert.Equal(PixelFormat.Rgba8, image.Format);
        Assert.Equal(new byte[] { 255, 0, 0, 255, 0, 255, 0, 0, 0, 0, 255, 255, 255, 255, 255, 255 }, Rgba(image));
    }

    [Fact]
    public void A32BitImageKeepsItsAlphaAndIgnoresTheMask()
    {
        var dib = Dib(1, 1, 32, [[10, 20, 30, 128]], [[0x80]]);
        using var image = Image.Load(Directory(false, (dib, 1, 1, 32, 0, 0)));
        Assert.Equal(new byte[] { 30, 20, 10, 128 }, Rgba(image));
    }

    [Fact]
    public void A32BitImageWithoutAnyAlphaUsesTheMask()
    {
        var dib = Dib(2, 1, 32, [[10, 20, 30, 0, 40, 50, 60, 0]], [[0x40]]);
        using var image = Image.Load(Directory(false, (dib, 2, 1, 32, 0, 0)));
        Assert.Equal(new byte[] { 30, 20, 10, 255, 60, 50, 40, 0 }, Rgba(image));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    [InlineData(8)]
    public void IndexedEntriesReadTheirColourTable(int bits)
    {
        byte[] palette = [0, 0, 255, 0, 0, 255, 0, 0];
        byte[] row = bits switch { 1 => [0b0100_0000], 4 => [0x01], _ => [0, 1] };
        var dib = Dib(2, 1, bits, [row], [[0]], palette);
        using var image = Image.Load(Directory(false, (dib, 2, 1, bits, 0, 0)));
        Assert.Equal(new byte[] { 255, 0, 0, 255, 0, 255, 0, 255 }, Rgba(image));
    }

    [Fact]
    public void TheLargestEntryIsLoadedAndTheDeeperOfEqualSizes()
    {
        byte[] palette = [0, 0, 255, 0];
        var eight = Dib(2, 2, 8, [[0, 0], [0, 0]], [[0], [0]], palette);
        var twentyFour = Dib(2, 2, 24, [[255, 0, 0, 255, 0, 0], [255, 0, 0, 255, 0, 0]], [[0], [0]]);
        var small = Dib(1, 1, 32, [[0, 255, 0, 255]], [[0]]);
        var data = Directory(false, (small, 1, 1, 32, 0, 0), (eight, 2, 2, 8, 0, 0), (twentyFour, 2, 2, 24, 0, 0));

        using var image = Image.Load(data);
        Assert.Equal(new Size(2, 2), image.Size);
        Assert.Equal(new byte[] { 0, 0, 255, 255 }, Rgba(image)[..4]); // blue: the 24-bit entry

        var info = Image.Identify(data);
        Assert.Equal((2, 2, 24), (info.Width, info.Height, info.BitsPerPixel));
        Assert.Same(ImageFormats.Ico, info.Format);

        using var file = IconFile.Load(data);
        Assert.Equal([1, 2, 2], file.Entries.Select(e => e.Width));
        Assert.Equal([32, 8, 24], file.Entries.Select(e => e.BitsPerPixel));
    }

    [Fact]
    public void ATruncatedEntryFollowsTheIntegrityMode()
    {
        var dib = Dib(4, 4, 32, [.. Enumerable.Repeat(new byte[16], 4)], [.. Enumerable.Repeat(new byte[4], 4)]);
        var data = Directory(false, (dib, 4, 4, 32, 0, 0))[..^40];
        Assert.Throws<InvalidImageContentException>(() => Image.Load(data, new LoadOptions { Integrity = DecodeIntegrity.Strict }));
        Assert.Throws<InvalidImageContentException>(() => Image.Load(data));
        using var image = Image.Load(data, new LoadOptions { Integrity = DecodeIntegrity.TolerateImageData });
        Assert.Equal(new Size(4, 4), image.Size);
    }

    // ---------------- encoding ----------------

    [Fact]
    public void MixedPngAndBitmapEntriesRoundTripExactly()
    {
        using var large = Noise(256, 256, 1);
        using var medium = Noise(48, 32, 2);
        using var small = Noise(16, 16, 3);
        using var stream = new MemoryStream();
        new IconEncoder().Encode([large, medium, small], stream);

        using var file = IconFile.Load(stream.ToArray());
        Assert.False(file.IsCursor);
        Assert.Equal([true, false, false], file.Entries.Select(e => e.IsPng));
        Assert.Equal([(256, 256), (48, 32), (16, 16)], file.Entries.Select(e => (e.Width, e.Height)));
        Assert.Equal(Rgba(large), Rgba(file.Entries[0].Image));
        Assert.Equal(Rgba(medium), Rgba(file.Entries[1].Image));
        Assert.Equal(Rgba(small), Rgba(file.Entries[2].Image));

        using var loaded = Image.Load(stream.ToArray());
        Assert.Equal(Rgba(large), Rgba(loaded));
    }

    [Theory]
    [InlineData(IconCompression.Png)]
    [InlineData(IconCompression.Bitmap)]
    public void EveryEntryCanBeForcedToOneStorage(IconCompression compression)
    {
        using var image = Noise(256, 256, 4);
        using var stream = new MemoryStream();
        image.Save(stream, new IconEncoder { Compression = compression, Sizes = [256, 32] });
        using var file = IconFile.Load(stream.ToArray());
        Assert.All(file.Entries, e => Assert.Equal(compression == IconCompression.Png, e.IsPng));
        Assert.Equal(Rgba(image), Rgba(file.Entries[0].Image));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    [InlineData(8)]
    [InlineData(24)]
    public void LowerDepthsKeepTheirColoursAndMaskTransparentPixels(int bits)
    {
        Rgba8[] colors = [new(255, 0, 0, 255), new(0, 0, 0, 255)];
        var bytes = new byte[8 * 4 * 4];
        for (var i = 0; i < 32; i++)
        {
            var c = colors[i % 2];
            (bytes[i * 4], bytes[(i * 4) + 1], bytes[(i * 4) + 2], bytes[(i * 4) + 3]) = (c.R, c.G, c.B, i % 5 == 0 ? (byte)0 : (byte)255);
        }

        using var image = Image.Wrap(bytes, 8, 4, PixelFormat.Rgba8);
        using var stream = new MemoryStream();
        image.Save(stream, new IconEncoder { BitsPerPixel = bits, Quantizer = new PaletteQuantizer(colors) { Dither = null } });
        using var decoded = Image.Load(stream.ToArray());

        // Masked pixels are written black, so that drawing through the mask leaves the screen.
        var expected = (byte[])bytes.Clone();
        for (var i = 0; i < expected.Length; i += 4)
        {
            if (expected[i + 3] == 0)
            {
                (expected[i], expected[i + 1], expected[i + 2]) = (0, 0, 0);
            }
        }

        Assert.Equal(expected, Rgba(decoded));
    }

    [Fact]
    public void StandardSizesAreGeneratedFromOneImage()
    {
        using var image = Noise(300, 200, 5, opaque: true);
        using var stream = new MemoryStream();
        image.Save(stream, new IconEncoder { Sizes = IconEncoder.StandardSizes });
        using var file = IconFile.Load(stream.ToArray());
        Assert.Equal(IconEncoder.StandardSizes, file.Entries.Select(e => e.Width));
        Assert.Equal(IconEncoder.StandardSizes, file.Entries.Select(e => e.Height));
        Assert.Equal([false, false, false, false, false, false, true], file.Entries.Select(e => e.IsPng));

        // A 3:2 picture fitted into a square is padded with transparency above and below.
        var top = Rgba(file.Entries[^1].Image)[..(256 * 4)];
        Assert.All(Enumerable.Range(0, 256), x => Assert.Equal(0, top[(x * 4) + 3]));
    }

    [Fact]
    public void ALargeImageWithoutSizesIsScaledToFit()
    {
        using var image = Noise(600, 300, 6, opaque: true);
        using var stream = new MemoryStream();
        image.Save(stream, new IconEncoder());
        using var decoded = Image.Load(stream.ToArray());
        Assert.Equal(new Size(256, 128), decoded.Size);
    }

    [Fact]
    public void ACursorKeepsItsHotspotScaledToEachSize()
    {
        using var image = Noise(64, 64, 7);
        using var stream = new MemoryStream();
        image.Save(stream, new CursorEncoder { Hotspot = new Point(10, 33), Sizes = [64, 32] });
        var data = stream.ToArray();
        Assert.Same(ImageFormats.Cur, Image.DetectFormat(data));

        using var file = IconFile.Load(data);
        Assert.True(file.IsCursor);
        Assert.Equal([new Point(10, 33), new Point(5, 16)], file.Entries.Select(e => e.Hotspot));
        Assert.Equal(Rgba(image), Rgba(file.Entries[0].Image));
    }

    [Fact]
    public void TheFormatsCreateTheirEncoders()
    {
        Assert.IsType<IconEncoder>(ImageFormats.Ico.CreateEncoder());
        Assert.IsType<CursorEncoder>(ImageFormats.Cur.CreateEncoder());
        Assert.IsType<AniEncoder>(ImageFormats.Ani.CreateEncoder());
        using var image = Noise(4, 4, 1);
        Assert.Throws<NotSupportedException>(() => image.Save(new MemoryStream(), new IconEncoder { BitsPerPixel = 16 }));
    }

    // ---------------- animated cursors ----------------

    private static byte[] Chunk(string id, byte[] body)
    {
        var data = new byte[8 + body.Length + (body.Length & 1)];
        System.Text.Encoding.ASCII.GetBytes(id).CopyTo(data, 0);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(4), body.Length);
        body.CopyTo(data, 8);
        return data;
    }

    private static byte[] Words(params int[] values)
    {
        var data = new byte[values.Length * 4];
        for (var i = 0; i < values.Length; i++)
        {
            BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(i * 4), values[i]);
        }

        return data;
    }

    private static byte[] Riff(params byte[][] chunks)
    {
        var body = chunks.SelectMany(c => c).ToArray();
        var data = new byte[12 + body.Length];
        "RIFF"u8.CopyTo(data);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(4), 4 + body.Length);
        "ACON"u8.CopyTo(data.AsSpan(8));
        body.CopyTo(data, 12);
        return data;
    }

    private static byte[] OnePixelCursor(byte r, byte g, byte b, int size = 1)
    {
        var row = Enumerable.Range(0, size).SelectMany(_ => new byte[] { b, g, r, 255 }).ToArray();
        var mask = new byte[4];
        var dib = Dib(size, size, 32, [.. Enumerable.Repeat(row, size)], [.. Enumerable.Repeat(mask, size)]);
        return Directory(true, (dib, size, size, 32, 0, 0));
    }

    [Fact]
    public void AnAnimatedCursorPlaysItsSequenceAtItsRates()
    {
        var data = Riff(
            Chunk("anih", Words(36, 2, 3, 0, 0, 0, 0, 6, 3)),
            Chunk("rate", Words(6, 12, 30)),
            Chunk("seq ", Words(1, 0, 1)),
            Chunk("LIST", [.. "fram"u8, .. Chunk("icon", OnePixelCursor(255, 0, 0)), .. Chunk("icon", OnePixelCursor(0, 0, 255))]));

        using var image = Image.Load(data);
        Assert.Equal(3, image.Frames.Count);
        Assert.Equal(new byte[] { 0, 0, 255, 255 }, Rgba(image, 0));
        Assert.Equal(new byte[] { 255, 0, 0, 255 }, Rgba(image, 1));
        Assert.Equal(new byte[] { 0, 0, 255, 255 }, Rgba(image, 2));
        Assert.Equal(
            [TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(500)],
            image.Frames.Select(f => f.Metadata.Duration));

        var info = Image.Identify(data);
        Assert.Equal((1, 1, 3), (info.Width, info.Height, info.FrameCount));

        using var two = Image.Load(data, new LoadOptions { MaxFrames = 2 });
        Assert.Equal(2, two.Frames.Count);
    }

    [Fact]
    public void WithoutRateOrSequenceStepsAreFramesAtTheDisplayRate()
    {
        var data = Riff(
            Chunk("LIST", [.. "INFO"u8, .. Chunk("INAM", "x\0"u8.ToArray())]),
            Chunk("anih", Words(36, 2, 2, 0, 0, 0, 0, 3, 1)),
            Chunk("LIST", [.. "fram"u8, .. Chunk("icon", OnePixelCursor(255, 0, 0, 2)), .. Chunk("icon", OnePixelCursor(0, 255, 0))]));

        using var image = Image.Load(data);
        Assert.Equal(2, image.Frames.Count);
        Assert.Equal(new Size(2, 2), image.Size);
        Assert.All(image.Frames, f => Assert.Equal(TimeSpan.FromMilliseconds(50), f.Metadata.Duration));

        // The smaller second frame sits at the top-left corner of a transparent canvas.
        Assert.Equal(new byte[] { 0, 255, 0, 255, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }, Rgba(image, 1));
    }

    [Fact]
    public void AnimatedCursorsRoundTrip()
    {
        using var image = Noise(32, 32, 1);
        image.Frames.Add(Noise(32, 32, 2).Frames.Root.Pixels.Clone(image.Configuration.Allocator), new FrameMetadata { Duration = TimeSpan.FromMilliseconds(50) });
        image.Frames.Add(Noise(32, 32, 3).Frames.Root.Pixels.Clone(image.Configuration.Allocator));
        image.Frames[0].Metadata.Duration = TimeSpan.FromMilliseconds(200);

        using var stream = new MemoryStream();
        image.Save(stream, new AniEncoder { Hotspot = new Point(3, 4) });
        var data = stream.ToArray();
        Assert.Same(ImageFormats.Ani, Image.DetectFormat(data));

        using var decoded = Image.Load(data);
        Assert.Equal(3, decoded.Frames.Count);
        for (var f = 0; f < 3; f++)
        {
            Assert.Equal(Rgba(image, f), Rgba(decoded, f));
        }

        // The third frame had no duration: it takes the default, 100 ms.
        Assert.Equal(
            [TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(100)],
            decoded.Frames.Select(f => f.Metadata.Duration));
    }
}
