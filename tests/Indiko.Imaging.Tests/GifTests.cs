using System.Text;
using Indiko.Imaging.Formats.Gif;
using Indiko.Imaging.Processing.Quantization;

namespace Indiko.Imaging.Tests;

/// <summary>
/// GIF89a: hand-built files against the specification, and the encoder against the decoder.
/// </summary>
public sealed class GifTests
{
    // ---------------------------------------------------------------- a plain reference writer

    /// <summary>What the reference LZW writer does when its table is full.</summary>
    public enum FullTable
    {
        /// <summary>A clear code at once.</summary>
        Clear,

        /// <summary>Carry on with 12-bit codes and no new entries (a "deferred clear"), never clearing.</summary>
        Defer,
    }

    /// <summary>
    /// LZW as GIF89a appendix F describes it, written plainly with a dictionary: an independent
    /// check on the decoder's table handling. Reports the input position at which the table filled.
    /// </summary>
    private static byte[] ReferenceLzw(ReadOnlySpan<byte> input, int minCodeSize, FullTable full, out int filledAt)
    {
        var bits = new List<bool>();
        void Put(int code, int width)
        {
            for (var i = 0; i < width; i++)
            {
                bits.Add(((code >> i) & 1) != 0);
            }
        }

        var clear = 1 << minCodeSize;
        var end = clear + 1;
        var next = clear + 2;
        var width = minCodeSize + 1;
        var table = new Dictionary<(int, int), int>();
        filledAt = -1;
        Put(clear, width);
        int prefix = input[0];
        for (var i = 1; i < input.Length; i++)
        {
            if (table.TryGetValue((prefix, input[i]), out var code))
            {
                prefix = code;
                continue;
            }

            Put(prefix, width);
            if (next < 4096)
            {
                table[(prefix, input[i])] = next++;

                // The decoder defines each entry one code later, so it widens one code later too.
                if (next > 1 << width && width < 12)
                {
                    width++;
                }
            }
            else
            {
                if (filledAt < 0)
                {
                    filledAt = i;
                }

                if (full == FullTable.Clear)
                {
                    Put(clear, width);
                    table.Clear();
                    next = clear + 2;
                    width = minCodeSize + 1;
                }
            }

            prefix = input[i];
        }

        Put(prefix, width);
        if (next < 4096 && ++next > 1 << width && width < 12)
        {
            width++;
        }

        Put(end, width);
        var bytes = new byte[(bits.Count + 7) / 8];
        for (var i = 0; i < bits.Count; i++)
        {
            if (bits[i])
            {
                bytes[i >> 3] |= (byte)(1 << (i & 7));
            }
        }

        return bytes;
    }

    /// <summary>Builds GIF files block by block.</summary>
    private sealed class GifBuilder : IDisposable
    {
        private readonly MemoryStream _out = new();

        public GifBuilder(int width, int height, byte[][]? globalPalette = null)
        {
            _out.Write("GIF89a"u8);
            _out.Write([(byte)width, (byte)(width >> 8), (byte)height, (byte)(height >> 8)]);
            if (globalPalette is null)
            {
                _out.Write([0, 0, 0]);
            }
            else
            {
                _out.Write([(byte)(0x80 | (TableBits(globalPalette.Length) - 1)), 0, 0]);
                WriteTable(globalPalette);
            }
        }

        public GifBuilder Control(int disposal, int transparent = -1, int delay = 0)
        {
            _out.Write([0x21, 0xF9, 4, (byte)((disposal << 2) | (transparent >= 0 ? 1 : 0)), (byte)delay, (byte)(delay >> 8), (byte)Math.Max(0, transparent), 0]);
            return this;
        }

        public GifBuilder Loop(int repeats)
        {
            _out.Write([0x21, 0xFF, 11]);
            _out.Write("NETSCAPE2.0"u8);
            _out.Write([3, 1, (byte)repeats, (byte)(repeats >> 8), 0]);
            return this;
        }

        public GifBuilder Comment(string text)
        {
            var bytes = Encoding.ASCII.GetBytes(text);
            _out.Write([0x21, 0xFE, (byte)bytes.Length]);
            _out.Write(bytes);
            _out.WriteByte(0);
            return this;
        }

        public GifBuilder Image(int left, int top, int width, int height, byte[] indices, byte[][]? local = null, bool interlaced = false, int minCodeSize = 2, byte[]? lzw = null, int? cutAfter = null)
        {
            _out.WriteByte(0x2C);
            _out.Write([(byte)left, (byte)(left >> 8), (byte)top, (byte)(top >> 8), (byte)width, (byte)(width >> 8), (byte)height, (byte)(height >> 8)]);
            var packed = (interlaced ? 0x40 : 0) | (local is null ? 0 : 0x80 | (TableBits(local.Length) - 1));
            _out.WriteByte((byte)packed);
            if (local is not null)
            {
                WriteTable(local);
            }

            var stream = indices;
            if (interlaced)
            {
                stream = new byte[indices.Length];
                var r = 0;
                foreach (var (start, step) in new[] { (0, 8), (4, 8), (2, 4), (1, 2) })
                {
                    for (var y = start; y < height; y += step)
                    {
                        Array.Copy(indices, y * width, stream, r++ * width, width);
                    }
                }
            }

            var data = lzw ?? ReferenceLzw(stream, minCodeSize, FullTable.Clear, out _);
            _out.WriteByte((byte)minCodeSize);
            var limit = cutAfter ?? data.Length;
            for (var i = 0; i < limit; i += 255)
            {
                var n = Math.Min(255, limit - i);
                _out.WriteByte((byte)n);
                _out.Write(data, i, n);
            }

            if (cutAfter is null)
            {
                _out.WriteByte(0);
            }

            return this;
        }

        public void Dispose() => _out.Dispose();

        public byte[] Finish(bool trailer = true)
        {
            if (trailer)
            {
                _out.WriteByte(0x3B);
            }

            var bytes = _out.ToArray();
            Dispose();
            return bytes;
        }

        private static int TableBits(int entries)
        {
            var bits = 1;
            while (1 << bits < entries)
            {
                bits++;
            }

            return bits;
        }

        private void WriteTable(byte[][] palette)
        {
            var entries = 1 << TableBits(palette.Length);
            for (var i = 0; i < entries; i++)
            {
                _out.Write(i < palette.Length ? palette[i] : [0, 0, 0]);
            }
        }
    }

    private static readonly byte[][] Rgbw = [[255, 0, 0], [0, 255, 0], [0, 0, 255], [255, 255, 255]];

    private static uint[] Rgba(Image image, int frame = 0)
    {
        var bytes = new byte[image.Width * image.Height * 4];
        image.CopyPixels(bytes, ExchangeFormat.Rgba8, frame);
        return [.. System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(bytes)];
    }

    /// <summary>An RGBA word as <see cref="Rgba"/> returns it.</summary>
    private static uint Px(byte r, byte g, byte b, byte a = 255) => BitConverter.ToUInt32([r, g, b, a]);

    private static readonly uint Red = Px(255, 0, 0), Green = Px(0, 255, 0), Blue = Px(0, 0, 255), White = Px(255, 255, 255);

    private const uint Clear = 0;

    private static uint ColorOf(byte index) => index switch { 0 => Red, 1 => Green, 2 => Blue, _ => White };

    // ---------------------------------------------------------------- decoding hand-built files

    [Fact]
    public void AStillImageDecodesThroughItsGlobalTable()
    {
        byte[] indices = [0, 1, 2, 3, 3, 2, 1, 0];
        var file = new GifBuilder(4, 2, Rgbw).Image(0, 0, 4, 2, indices).Finish();
        using var image = Image.Load(file);
        Assert.Equal(PixelFormat.Rgba8, image.Format);
        Assert.Single(image.Frames);
        Assert.Equal(indices.Select(ColorOf), Rgba(image));
        Assert.Null(image.Metadata.LoopCount);
    }

    [Fact]
    public void ALocalTableOverridesTheGlobalOne()
    {
        byte[][] local = [[10, 20, 30], [40, 50, 60]];
        var file = new GifBuilder(2, 1, Rgbw).Image(0, 0, 2, 1, [1, 0], local).Finish();
        using var image = Image.Load(file);
        Assert.Equal([Px(40, 50, 60), Px(10, 20, 30)], Rgba(image));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(5)]
    [InlineData(8)]
    [InlineData(9)]
    [InlineData(17)]
    public void InterlacedRowsLandInPlace(int height)
    {
        const int Width = 3;
        var indices = new byte[Width * height];
        for (var y = 0; y < height; y++)
        {
            indices.AsSpan(y * Width, Width).Fill((byte)(y % 4));
        }

        var file = new GifBuilder(Width, height, Rgbw).Image(0, 0, Width, height, indices, interlaced: true).Finish();
        using var image = Image.Load(file);
        Assert.Equal(indices.Select(ColorOf), Rgba(image));
    }

    [Fact]
    public void TheTransparentIndexLetsTheCanvasShowThrough()
    {
        var file = new GifBuilder(2, 1, Rgbw)
            .Image(0, 0, 2, 1, [2, 2])
            .Control(disposal: 1, transparent: 0)
            .Image(0, 0, 2, 1, [0, 1])
            .Finish();
        using var image = Image.Load(file);
        Assert.Equal([Blue, Blue], Rgba(image, 0));
        Assert.Equal([Blue, Green], Rgba(image, 1));

        // On the first frame, with nothing beneath, it is transparent.
        var single = new GifBuilder(2, 1, Rgbw).Control(0, transparent: 3).Image(0, 0, 2, 1, [3, 0]).Finish();
        using var still = Image.Load(single);
        Assert.Equal([Clear, Red], Rgba(still));
    }

    /// <summary>
    /// A red 4×4 screen, a green 2×2 frame at (1, 1) with the disposal under test, then a blue
    /// pixel at (0, 0): the third frame shows what the disposal left.
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void EachDisposalLeavesWhatTheSpecificationSays(int disposal)
    {
        var file = new GifBuilder(4, 4, Rgbw)
            .Control(1)
            .Image(0, 0, 4, 4, new byte[16])
            .Control(disposal)
            .Image(1, 1, 2, 2, [1, 1, 1, 1])
            .Control(1)
            .Image(0, 0, 1, 1, [2])
            .Finish();
        using var image = Image.Load(file);
        Assert.Equal(3, image.Frames.Count);

        var second = Rgba(image, 1);
        var third = Rgba(image, 2);
        for (var y = 0; y < 4; y++)
        {
            for (var x = 0; x < 4; x++)
            {
                var inside = x is 1 or 2 && y is 1 or 2;
                Assert.Equal(inside ? Green : Red, second[y * 4 + x]);
                var expected = x == 0 && y == 0 ? Blue
                    : !inside ? Red
                    : disposal switch { 2 => Clear, 3 => Red, _ => Green };
                Assert.Equal(expected, third[y * 4 + x]);
            }
        }
    }

    [Fact]
    public void RestoreToPreviousOnTheFirstFrameRestoresTheEmptyScreen()
    {
        var file = new GifBuilder(2, 1, Rgbw)
            .Control(3)
            .Image(0, 0, 2, 1, [0, 0])
            .Control(1, transparent: 3)
            .Image(0, 0, 2, 1, [3, 1])
            .Finish();
        using var image = Image.Load(file);
        Assert.Equal([Clear, Green], Rgba(image, 1));
    }

    [Fact]
    public void DelaysLoopCountAndFramesAreRead()
    {
        var file = new GifBuilder(1, 1, Rgbw)
            .Loop(2)
            .Comment("ignored")
            .Control(1, delay: 7)
            .Image(0, 0, 1, 1, [0])
            .Control(1, delay: 250)
            .Image(0, 0, 1, 1, [1])
            .Finish();
        using var image = Image.Load(file);
        Assert.Equal(TimeSpan.FromMilliseconds(70), image.Frames[0].Metadata.Duration);
        Assert.Equal(TimeSpan.FromMilliseconds(2500), image.Frames[1].Metadata.Duration);
        Assert.Equal(3, image.Metadata.LoopCount); // two repetitions after the first showing

        var forever = new GifBuilder(1, 1, Rgbw).Loop(0).Image(0, 0, 1, 1, [0]).Finish();
        using var loops = Image.Load(forever);
        Assert.Equal(0, loops.Metadata.LoopCount);

        Assert.Equal(2, Image.Identify(file).FrameCount);
        using var first = Image.Load(file, new LoadOptions { MaxFrames = 1 });
        Assert.Single(first.Frames);
    }

    [Fact]
    public void FramesReachingPastTheScreenAreClipped()
    {
        var file = new GifBuilder(2, 2, Rgbw).Image(1, 1, 2, 2, [1, 2, 3, 0]).Finish();
        using var image = Image.Load(file);
        Assert.Equal([Clear, Clear, Clear, Green], Rgba(image));
    }

    [Fact]
    public void ATruncatedStreamFailsUnlessImageDamageIsTolerated()
    {
        var indices = new byte[64 * 16];
        new Random(5).NextBytes(indices);
        for (var i = 0; i < indices.Length; i++)
        {
            indices[i] &= 3;
        }

        var lzw = ReferenceLzw(indices, 2, FullTable.Clear, out _);
        var file = new GifBuilder(64, 16, Rgbw).Image(0, 0, 64, 16, indices, lzw: lzw, cutAfter: lzw.Length / 2).Finish(trailer: false);

        Assert.Throws<InvalidImageContentException>(() => Image.Load(file, new LoadOptions { Integrity = DecodeIntegrity.Strict }));
        Assert.Throws<InvalidImageContentException>(() => Image.Load(file, new LoadOptions { Integrity = DecodeIntegrity.TolerateAncillary }));

        using var image = Image.Load(file, new LoadOptions { Integrity = DecodeIntegrity.TolerateImageData });
        var pixels = Rgba(image);

        // The first rows are there, the last are blank.
        Assert.Equal(indices.Take(64 * 2).Select(ColorOf), pixels.Take(64 * 2));
        Assert.All(pixels.Skip(64 * 15), p => Assert.Equal(Clear, p));
    }

    [Fact]
    public void AMissingTrailerIsAnErrorOnlyWhenStrict()
    {
        var file = new GifBuilder(2, 1, Rgbw).Image(0, 0, 2, 1, [0, 1]).Finish(trailer: false);
        Assert.Throws<InvalidImageContentException>(() => Image.Load(file, new LoadOptions { Integrity = DecodeIntegrity.Strict }));
        using var image = Image.Load(file);
        Assert.Equal([Red, Green], Rgba(image));
    }

    [Fact]
    public void AnInvalidCodeIsDamage()
    {
        // Minimum code size 2: clear 4, end 5; the first code after a clear cannot be 6.
        var lzw = new byte[] { 0x34, 0x00 }; // codes (3 bits): 4, 6, 0
        var file = new GifBuilder(2, 1, Rgbw).Image(0, 0, 2, 1, [0, 0], lzw: lzw).Finish();
        Assert.Throws<InvalidImageContentException>(() => Image.Load(file));
        using var tolerated = Image.Load(file, new LoadOptions { Integrity = DecodeIntegrity.TolerateImageData });
        Assert.Equal([Clear, Clear], Rgba(tolerated));
    }

    /// <summary>
    /// Random 8-bit indices fill the table about every 3,800 codes. Ending the image on each side
    /// of the moment the table fills (entry 4095 defined, the next one refused) exercises the end
    /// code at 12 bits, the clear at a full table, and the deferred clear.
    /// </summary>
    [Theory]
    [InlineData(FullTable.Clear)]
    [InlineData(FullTable.Defer)]
    public void TheCodeTableFillsAndEmptiesAtTwelveBits(FullTable full)
    {
        var indices = new byte[20000];
        new Random(11).NextBytes(indices);
        ReferenceLzw(indices, 8, full, out var filledAt);
        Assert.True(filledAt > 0);

        byte[][] palette = [.. Enumerable.Range(0, 256).Select(i => new[] { (byte)i, (byte)(255 - i), (byte)(i * 7) })];
        foreach (var length in new[] { filledAt - 2, filledAt - 1, filledAt, filledAt + 1, filledAt + 2, indices.Length })
        {
            var part = indices.AsSpan(0, length).ToArray();
            var lzw = ReferenceLzw(part, 8, full, out _);
            var file = new GifBuilder(length, 1, palette).Image(0, 0, length, 1, part, minCodeSize: 8, lzw: lzw).Finish();
            using var image = Image.Load(file, new LoadOptions { Integrity = DecodeIntegrity.Strict });
            var pixels = Rgba(image);
            for (var i = 0; i < length; i++)
            {
                Assert.True(Px(palette[part[i]][0], palette[part[i]][1], palette[part[i]][2]) == pixels[i], $"length {length}, pixel {i}");
            }
        }
    }

    [Fact]
    public void LongRunsDecodeThroughLongStrings()
    {
        // One colour throughout: every code is the previous string plus one, up to thousands long.
        var indices = new byte[3_000_000];
        indices.AsSpan(2_000_000).Fill(1);
        var lzw = ReferenceLzw(indices, 2, FullTable.Clear, out _);
        var output = new byte[indices.Length + GifLzw.DecodeSlack];
        var data = new byte[lzw.Length + 8];
        lzw.CopyTo(data, 0);
        Assert.Equal(LzwStatus.Complete, GifLzw.Decode(data, lzw.Length, 2, output, indices.Length, out var written));
        Assert.Equal(indices.Length, written);
        Assert.True(indices.AsSpan().SequenceEqual(output.AsSpan(0, indices.Length)));
    }

    [Fact]
    public void TheXmpApplicationExtensionIsRead()
    {
        var xmp = "<x:xmpmeta xmlns:x='adobe:ns:meta/'><rdf:RDF/></x:xmpmeta>"u8.ToArray();
        using var source = Image.FromPixels([1, 2, 3, 255], 1, 1, ExchangeFormat.Rgba8);
        source.Metadata.Xmp = xmp;
        var file = Encode(source, new GifEncoder());
        Assert.Contains("XMP DataXMP", Encoding.ASCII.GetString(file));
        using var image = Image.Load(file);
        Assert.Equal(xmp, image.Metadata.Xmp);
        using var bare = Image.Load(file, new LoadOptions { SkipMetadata = true });
        Assert.Null(bare.Metadata.Xmp);
    }

    // ---------------------------------------------------------------- encoding

    private static byte[] Encode(Image image, GifEncoder encoder)
    {
        using var stream = new MemoryStream();
        image.Save(stream, encoder);
        return stream.ToArray();
    }

    /// <summary>Pixels drawn from a fixed set of colours, so that a GIF holds them exactly.</summary>
    private static Image PaletteImage(int width, int height, Rgba8[] colors, int seed, int frames = 1, Func<int, int, int, int>? pick = null)
    {
        var random = new Random(seed);
        Image? image = null;
        for (var f = 0; f < frames; f++)
        {
            var bytes = new byte[width * height * 4];
            for (var i = 0; i < width * height; i++)
            {
                var c = colors[pick?.Invoke(f, i % width, i / width) ?? random.Next(colors.Length)];
                bytes[i * 4] = c.R;
                bytes[i * 4 + 1] = c.G;
                bytes[i * 4 + 2] = c.B;
                bytes[i * 4 + 3] = c.A;
            }

            var frame = Image.FromPixels(bytes, width, height, ExchangeFormat.Rgba8);
            frame.Frames.Root.Metadata.Duration = TimeSpan.FromMilliseconds(10 * (f + 1));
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

        return image!;
    }

    private static Rgba8[] Colors(int count, int seed)
    {
        var random = new Random(seed);
        var set = new HashSet<Rgba8>();
        while (set.Count < count)
        {
            set.Add(new Rgba8((byte)random.Next(256), (byte)random.Next(256), (byte)random.Next(256), 255));
        }

        return [.. set];
    }

    private static GifEncoder Exact(Rgba8[] colors, GifColorTableMode mode = GifColorTableMode.Global, bool dedup = true, bool interlace = false) => new()
    {
        Quantizer = new PaletteQuantizer(colors) { Dither = null, Matching = ColorMatching.Exact },
        ColorTableMode = mode,
        DeduplicateFrames = dedup,
        Interlace = interlace,
    };

    private static void AssertSamePixels(Image expected, Image actual)
    {
        Assert.Equal(expected.Frames.Count, actual.Frames.Count);
        for (var f = 0; f < expected.Frames.Count; f++)
        {
            Assert.True(Rgba(expected, f).AsSpan().SequenceEqual(Rgba(actual, f)), $"frame {f} differs");
        }
    }

    [Theory]
    [InlineData(2, false)]
    [InlineData(7, false)]
    [InlineData(16, true)]
    [InlineData(200, false)]
    [InlineData(256, true)]
    public void APaletteImageRoundTripsExactly(int count, bool interlace)
    {
        var colors = Colors(count, count);
        using var source = PaletteImage(97, 61, colors, count);
        foreach (var mode in new[] { GifColorTableMode.Global, GifColorTableMode.Local })
        {
            using var decoded = Image.Load(Encode(source, Exact(colors, mode, interlace: interlace)));
            AssertSamePixels(source, decoded);
        }
    }

    [Fact]
    public void ALargePaletteImageRoundTripsThroughParallelPieces()
    {
        // Large enough that the LZW stream is written in pieces in parallel.
        var colors = Colors(256, 3);
        using var source = PaletteImage(1500, 1000, colors, 3, pick: (_, x, y) => (x / 7 + y / 3 * 5 + (x * y % 11)) % 256);
        var file = Encode(source, Exact(colors));
        using var decoded = Image.Load(file, new LoadOptions { Integrity = DecodeIntegrity.Strict });
        AssertSamePixels(source, decoded);

        using var single = Image.Load(file, new LoadOptions { Configuration = new ImagingConfiguration { MaxDegreeOfParallelism = 1 } });
        AssertSamePixels(source, single);
    }

    [Fact]
    public void TheDefaultEncoderKeepsAFewColoursExactly()
    {
        var colors = Colors(5, 9);
        using var source = PaletteImage(40, 30, colors, 9);
        using var decoded = Image.Load(Encode(source, new GifEncoder()));
        AssertSamePixels(source, decoded);
    }

    [Fact]
    public void AnRgbPhotographIsQuantisedNotRefused()
    {
        var rgb = new byte[120 * 80 * 3];
        for (var i = 0; i < rgb.Length; i++)
        {
            rgb[i] = (byte)(i * 7 % 251);
        }

        using var source = Image.FromPixels(rgb, 120, 80, ExchangeFormat.Rgb8);
        foreach (var encoder in new[]
        {
            new GifEncoder(),
            new GifEncoder { Quantizer = new OctreeQuantizer { MaxColors = 16 } },
            new GifEncoder { Quantizer = new WuQuantizer { Dither = null, MaxColors = 64 }, ColorTableMode = GifColorTableMode.Local },
        })
        {
            var file = Encode(source, encoder);
            using var decoded = Image.Load(file);
            Assert.Equal(source.Size, decoded.Size);
            var a = new byte[rgb.Length];
            decoded.CopyPixels(a, ExchangeFormat.Rgb8);
            var mean = a.Zip(rgb, (x, y) => Math.Abs(x - y)).Average();
            Assert.True(mean < 12, $"mean error {mean}");
        }
    }

    [Fact]
    public void TransparencyFollowsTheThreshold()
    {
        byte[] pixels =
        [
            255, 0, 0, 255,
            0, 255, 0, 0,
            0, 0, 255, 127,
            9, 9, 9, 128,
        ];
        using var source = Image.FromPixels(pixels, 4, 1, ExchangeFormat.Rgba8);
        using var decoded = Image.Load(Encode(source, new GifEncoder { Quantizer = new WuQuantizer { Dither = null } }));
        Assert.Equal([Red, Clear, Clear, Px(9, 9, 9)], Rgba(decoded));

        using var opaque = Image.Load(Encode(source, new GifEncoder { TransparencyThreshold = 0, Quantizer = new WuQuantizer { Dither = null } }));
        Assert.DoesNotContain(Clear, Rgba(opaque));
    }

    [Fact]
    public void LoopCountAndDelaysRoundTrip()
    {
        var colors = Colors(4, 1);
        using var source = PaletteImage(8, 8, colors, 1, frames: 3);
        foreach (var plays in new int?[] { 0, 1, 3, null })
        {
            using var decoded = Image.Load(Encode(source, new GifEncoder { LoopCount = plays }));
            Assert.Equal(plays switch { null => 0, 1 => null, _ => plays }, decoded.Metadata.LoopCount);
            Assert.Equal(source.Frames.Select(f => f.Metadata.Duration), decoded.Frames.Select(f => f.Metadata.Duration));
        }

        // The image's own loop count is used when the encoder does not set one.
        source.Metadata.LoopCount = 5;
        using var again = Image.Load(Encode(source, new GifEncoder()));
        Assert.Equal(5, again.Metadata.LoopCount);
    }

    [Fact]
    public void ApngCarriesTheLoopCountToo()
    {
        var colors = Colors(4, 2);
        using var source = PaletteImage(8, 8, colors, 2, frames: 2);
        source.Metadata.LoopCount = 4;
        using var stream = new MemoryStream();
        source.Save(stream, new Formats.Png.PngEncoder());
        using var decoded = Image.Load(stream.ToArray());
        Assert.Equal(4, decoded.Metadata.LoopCount);

        using var gif = Image.Load(Encode(decoded, new GifEncoder()));
        Assert.Equal(4, gif.Metadata.LoopCount);
    }

    /// <summary>The image descriptors' rectangles, in order.</summary>
    private static List<(int X, int Y, int W, int H)> Rectangles(byte[] file)
    {
        var list = new List<(int, int, int, int)>();
        var o = 13 + ((file[10] & 0x80) != 0 ? 3 << ((file[10] & 7) + 1) : 0);
        while (o < file.Length && file[o] != 0x3B)
        {
            if (file[o] == 0x21)
            {
                o += 2;
            }
            else
            {
                list.Add((file[o + 1] | file[o + 2] << 8, file[o + 3] | file[o + 4] << 8, file[o + 5] | file[o + 6] << 8, file[o + 7] | file[o + 8] << 8));
                var packed = file[o + 9];
                o += 10 + ((packed & 0x80) != 0 ? 3 << ((packed & 7) + 1) : 0) + 1;
            }

            while (file[o] != 0)
            {
                o += file[o] + 1;
            }

            o++;
        }

        return list;
    }

    [Theory]
    [InlineData(GifColorTableMode.Global)]
    [InlineData(GifColorTableMode.Local)]
    public void DeduplicationStoresOnlyWhatChanges(GifColorTableMode mode)
    {
        // A noisy background; each frame moves a 6×5 block of one colour across it.
        var colors = Colors(32, 4);
        var background = new int[64 * 48];
        var random = new Random(4);
        for (var i = 0; i < background.Length; i++)
        {
            background[i] = random.Next(1, 32);
        }

        using var source = PaletteImage(64, 48, colors, 4, frames: 6, pick: (f, x, y) =>
            x >= 5 + f * 8 && x < 11 + f * 8 && y >= 10 + f * 3 && y < 15 + f * 3 ? 0 : background[y * 64 + x]);

        var deduplicated = Encode(source, Exact(colors, mode));
        var whole = Encode(source, Exact(colors, mode, dedup: false));
        Assert.True(deduplicated.Length < whole.Length * 0.6, $"{deduplicated.Length} against {whole.Length}");

        // After the first, a frame stores the old and new place of the block: 14 × 8.
        var rects = Rectangles(deduplicated);
        Assert.Equal((0, 0, 64, 48), rects[0]);
        Assert.All(rects.Skip(1), r => Assert.Equal((14, 8), (r.W, r.H)));
        Assert.All(Rectangles(whole), r => Assert.Equal((0, 0, 64, 48), r));

        using var a = Image.Load(deduplicated);
        using var b = Image.Load(whole);
        AssertSamePixels(source, a);
        AssertSamePixels(source, b);
    }

    [Fact]
    public void IdenticalFramesStillShowForTheirTime()
    {
        var colors = Colors(3, 6);
        using var source = PaletteImage(10, 10, colors, 6, frames: 3, pick: (_, x, y) => (x + y) % 3);
        var file = Encode(source, Exact(colors));
        Assert.All(Rectangles(file).Skip(1), r => Assert.Equal((1, 1), (r.W, r.H)));
        using var decoded = Image.Load(file);
        AssertSamePixels(source, decoded);
        Assert.Equal(TimeSpan.FromMilliseconds(30), decoded.Frames[2].Metadata.Duration);
    }

    [Theory]
    [InlineData(GifColorTableMode.Global, true)]
    [InlineData(GifColorTableMode.Local, true)]
    [InlineData(GifColorTableMode.Global, false)]
    public void PixelsTurningTransparentAreClearedByDisposal(GifColorTableMode mode, bool dedup)
    {
        // A shape that shrinks, grows and moves over a transparent screen.
        Rgba8[] colors = [new(0, 0, 0, 0), new(200, 10, 10, 255), new(10, 200, 10, 255), new(10, 10, 200, 255)];
        int[] sizes = [10, 4, 7, 0, 9];
        using var source = PaletteImage(24, 16, colors, 8, frames: sizes.Length, pick: (f, x, y) =>
            Math.Abs(x - 8 - f) < sizes[f] / 2 + 1 && Math.Abs(y - 8) < sizes[f] / 2 + 1 && sizes[f] > 0 ? 1 + (x + f) % 3 : 0);

        var file = Encode(source, Exact(colors, mode, dedup));
        using var decoded = Image.Load(file);
        AssertSamePixels(source, decoded);
    }

    [Fact]
    public void TheEncoderRefusesAScreenGifCannotDescribe()
    {
        using var image = Image.Create(70000, 1, PixelFormat.Rgb8);
        Assert.Throws<ArgumentException>(() => Encode(image, new GifEncoder()));
    }

    [Fact]
    public void TheFormatEncodesAndDecodesByExtension()
    {
        var format = ImagingConfiguration.Default.Formats.FindByExtension(".gif")!;
        Assert.True(format.CanDecode);
        Assert.True(format.CanEncode);
        Assert.IsType<GifEncoder>(format.CreateEncoder());
    }

    [Fact]
    public void TheEncodedStreamDecodesWithASingleThread()
    {
        // The decoder's parallel paths and its single-threaded path agree.
        var colors = Colors(64, 12);
        using var source = PaletteImage(700, 500, colors, 12, frames: 3);
        var file = Encode(source, Exact(colors, GifColorTableMode.Local));
        using var one = Image.Load(file, new LoadOptions { Configuration = new ImagingConfiguration { MaxDegreeOfParallelism = 1 } });
        using var many = Image.Load(file);
        AssertSamePixels(source, one);
        AssertSamePixels(source, many);
    }
}
