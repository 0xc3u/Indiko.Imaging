using System.Buffers.Binary;
using System.Diagnostics;
using Indiko.Imaging.Benchmarks;
using Indiko.Imaging.Formats.Webp.Lossless;

namespace Indiko.Imaging.Tests;

/// <summary>The WebP lossless bitstream (RFC 9649, section 3): decoder and encoder.</summary>
public sealed class Vp8LTests
{
    private static readonly ImagingConfiguration Config = ImagingConfiguration.Default;

    /// <summary>The VP8L chunk of a simple-format WebP file (RIFF header, then "VP8L" at offset 12).</summary>
    private static byte[] Vp8LChunk(byte[] file)
    {
        Assert.True(file.AsSpan(12, 4).SequenceEqual("VP8L"u8), "not a simple-format lossless WebP file");
        var size = (int)BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan(16));
        return file.AsSpan(20, size).ToArray();
    }

    private static byte[] ToRgba(ReadOnlySpan<uint> argb)
    {
        var bytes = new byte[argb.Length * 4];
        for (var i = 0; i < argb.Length; i++)
        {
            var p = argb[i];
            bytes[4 * i] = (byte)(p >> 16);
            bytes[4 * i + 1] = (byte)(p >> 8);
            bytes[4 * i + 2] = (byte)p;
            bytes[4 * i + 3] = (byte)(p >> 24);
        }

        return bytes;
    }

    private static uint[] DecodeChunk(byte[] chunk)
    {
        var (w, h, _) = Vp8LDecoder.ReadHeader(chunk);
        var argb = new uint[w * h];
        Vp8LDecoder.Decode(chunk, w, h, headerless: false, argb, Config);
        return argb;
    }

    [Fact]
    public void TheCorpusFileDecodesExactly()
    {
        const string name = "photo-12mp-lossless.webp";
        var set = CorpusReferenceSet.TryLoad(BenchEnvironment.Corpus.Folder);
        var path = Path.Combine(BenchEnvironment.Corpus.Folder, name);
        Assert.SkipWhen(set is null || !File.Exists(path), "The corpus has not been generated.");
        var reference = set!.Files.Single(f => f.Name == name);
        var chunk = Vp8LChunk(File.ReadAllBytes(path));
        var (w, h, _) = Vp8LDecoder.ReadHeader(chunk);
        Assert.Equal(reference.Width, w);
        Assert.Equal(reference.Height, h);
        var argb = DecodeChunk(chunk);
        var rgba = ToRgba(argb);
        var rowBytes = w * 4;
        for (var y = 0; y < h; y++)
        {
            Assert.True(reference.RowHashes![y] == CorpusReference.HashRow(rgba.AsSpan(y * rowBytes, rowBytes)), $"row {y} differs from the reference");
        }
    }

    [Fact]
    public void TimeTheCorpusFile()
    {
        var path = Path.Combine(BenchEnvironment.Corpus.Folder, "photo-12mp-lossless.webp");
        Assert.SkipUnless(File.Exists(path), "The corpus has not been generated.");
        var chunk = Vp8LChunk(File.ReadAllBytes(path));
        var (w, h, _) = Vp8LDecoder.ReadHeader(chunk);
        var argb = new uint[w * h];
        var best = double.MaxValue;
        for (var i = 0; i < 5; i++)
        {
            var clock = Stopwatch.StartNew();
            Vp8LDecoder.Decode(chunk, w, h, false, argb, Config);
            best = Math.Min(best, clock.Elapsed.TotalMilliseconds);
        }

        TestContext.Current.SendDiagnosticMessage($"decode {w}x{h}: {best:0.0} ms");
        Console.WriteLine($"VP8L decode {w}x{h}: {best:0.0} ms");
    }

    // ------------------------------------------------------------------------------------
    // Test images

    /// <summary>Smooth gradients with noise: a stand-in for a photograph.</summary>
    internal static uint[] Photo(int width, int height, int seed = 1, bool alpha = false)
    {
        var random = new Random(seed);
        var px = new uint[width * height];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var r = (x * 255 / Math.Max(1, width - 1) + random.Next(-6, 7)) & 0xFF;
                var g = (y * 255 / Math.Max(1, height - 1) + random.Next(-6, 7)) & 0xFF;
                var b = ((x + y) * 3 + random.Next(-12, 13)) & 0xFF;
                var a = alpha ? (x * 7 + y * 3) & 0xFF : 255;
                px[y * width + x] = ((uint)a << 24) | ((uint)r << 16) | ((uint)g << 8) | (uint)b;
            }
        }

        return px;
    }

    /// <summary>Flat shapes in a few colours: a stand-in for a graphic.</summary>
    internal static uint[] Graphic(int width, int height, int colours, int seed = 2)
    {
        var random = new Random(seed);
        var palette = new uint[colours];
        for (var i = 0; i < colours; i++)
        {
            palette[i] = 0xFF000000u | (uint)random.Next(0, 1 << 24);
        }

        var px = new uint[width * height];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var index = ((x / 7) + (y / 5) * 3 + (x * y / 97)) % colours;
                px[y * width + x] = palette[index];
            }
        }

        return px;
    }

    private static uint[] RoundTrip(uint[] px, int width, int height, Vp8LEncodeOptions options, out byte[] encoded)
    {
        encoded = Vp8LEncoder.Encode(px, width, height, width, options, headerless: false, Config);
        var (w, h, _) = Vp8LDecoder.ReadHeader(encoded);
        Assert.Equal(width, w);
        Assert.Equal(height, h);
        var decoded = new uint[width * height];
        Vp8LDecoder.Decode(encoded, width, height, false, decoded, Config);
        return decoded;
    }

    private static void AssertSame(uint[] expected, uint[] actual)
    {
        Assert.Equal(expected.Length, actual.Length);
        for (var i = 0; i < expected.Length; i++)
        {
            if (expected[i] != actual[i])
            {
                Assert.Fail($"pixel {i}: expected {expected[i]:X8}, got {actual[i]:X8}");
            }
        }
    }

    public static TheoryData<int> Methods() => [0, 1, 2, 3, 4, 5, 6];

    [Theory]
    [MemberData(nameof(Methods))]
    public void APhotographRoundTripsAtEveryMethod(int method)
    {
        var px = Photo(301, 207);
        var decoded = RoundTrip(px, 301, 207, new Vp8LEncodeOptions(method, 75, 100, true), out var encoded);
        AssertSame(px, decoded);
        Assert.True(encoded.Length < px.Length * 4 * 3 / 4, $"{encoded.Length} bytes");
    }

    [Theory]
    [MemberData(nameof(Methods))]
    public void AGraphicRoundTripsAtEveryMethod(int method)
    {
        var px = Graphic(333, 190, 200);
        var decoded = RoundTrip(px, 333, 190, new Vp8LEncodeOptions(method, 75, 100, true), out _);
        AssertSame(px, decoded);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(16)]
    [InlineData(17)]
    [InlineData(256)]
    [InlineData(257)]
    public void PalettesOfEverySizeRoundTrip(int colours)
    {
        foreach (var width in new[] { 1, 7, 64, 129 })
        {
            var px = Graphic(width, 37, colours, seed: colours);
            var decoded = RoundTrip(px, width, 37, new Vp8LEncodeOptions(4, 75, 100, true), out _);
            AssertSame(px, decoded);
        }
    }

    private static uint[] LoadArgb(string path, out int width, out int height)
    {
        using var image = Image.Load(path);
        width = image.Width;
        height = image.Height;
        var rgba = new byte[width * height * 4];
        image.CopyPixels(rgba, ExchangeFormat.Rgba8);
        var px = new uint[width * height];
        for (var i = 0; i < px.Length; i++)
        {
            px[i] = ((uint)rgba[4 * i + 3] << 24) | ((uint)rgba[4 * i] << 16) | ((uint)rgba[4 * i + 1] << 8) | rgba[4 * i + 2];
        }

        return px;
    }

    [Theory]
    [InlineData("photo-12mp.png", 4)]
    [InlineData("small-vga.png", 4)]
    [InlineData("small-vga.png", 0)]
    [InlineData("small-vga.png", 6)]
    [InlineData("photo-12mp-palette.png", 4)]
    [InlineData("overlay-vga-rgba.png", 4)]
    public void TimeTheEncoderOnCorpusFiles(string name, int method)
    {
        var path = Path.Combine(BenchEnvironment.Corpus.Folder, name);
        Assert.SkipUnless(File.Exists(path), "The corpus has not been generated.");
        var px = LoadArgb(path, out var w, out var h);
        var options = new Vp8LEncodeOptions(method, 75, 100, true);
        var best = double.MaxValue;
        byte[] encoded = [];
        for (var i = 0; i < (w * h > 1_000_000 ? 2 : 5); i++)
        {
            var clock = Stopwatch.StartNew();
            encoded = Vp8LEncoder.Encode(px, w, h, w, options, false, Config);
            best = Math.Min(best, clock.Elapsed.TotalMilliseconds);
        }

        var decoded = new uint[w * h];
        Vp8LDecoder.Decode(encoded, w, h, false, decoded, Config);
        AssertSame(px, decoded);
        Console.WriteLine($"VP8L encode {name} m{method}: {best:0.0} ms, {encoded.Length:N0} bytes");
    }

    // ------------------------------------------------------------------------------------
    // Hand-built bitstreams. The packing, the canonical codes and the reference decoding below
    // are written for these tests from RFC 9649, independently of the code under test.

    /// <summary>Least-significant-bit-first bit packing.</summary>
    private sealed class Bits
    {
        private readonly List<byte> _bytes = [];
        private int _acc;
        private int _count;

        public Bits Put(long value, int count)
        {
            for (var i = 0; i < count; i++)
            {
                PutBit((int)((value >> i) & 1));
            }

            return this;
        }

        /// <summary>A prefix code, most significant bit first, as the decoder reads it.</summary>
        public Bits PutCode(int code, int length)
        {
            for (var i = length - 1; i >= 0; i--)
            {
                PutBit((code >> i) & 1);
            }

            return this;
        }

        private void PutBit(int bit)
        {
            _acc |= bit << _count;
            if (++_count == 8)
            {
                _bytes.Add((byte)_acc);
                _acc = 0;
                _count = 0;
            }
        }

        public byte[] ToArray() => _count > 0 ? [.. _bytes, (byte)_acc] : [.. _bytes];
    }

    /// <summary>A canonical prefix code given by its lengths.</summary>
    private sealed class Code
    {
        private readonly int[] _lengths;
        private readonly int[] _codes;
        private readonly int _single = -1;

        public Code(int[] lengths)
        {
            _lengths = lengths;
            _codes = new int[lengths.Length];
            var used = lengths.Count(l => l > 0);
            if (used == 1)
            {
                _single = Array.FindIndex(lengths, l => l > 0);
                return;
            }

            var code = 0;
            for (var len = 1; len <= 15; len++)
            {
                for (var s = 0; s < lengths.Length; s++)
                {
                    if (lengths[s] == len)
                    {
                        _codes[s] = code++;
                    }
                }

                code <<= 1;
            }
        }

        public void Write(Bits b, int symbol)
        {
            if (_single >= 0)
            {
                Assert.Equal(_single, symbol);
                return;
            }

            Assert.True(_lengths[symbol] > 0, $"symbol {symbol} is not in the code");
            b.PutCode(_codes[symbol], _lengths[symbol]);
        }
    }

    private static Bits Header(int width, int height) =>
        new Bits().Put(0x2F, 8).Put(width - 1, 14).Put(height - 1, 14).Put(0, 1).Put(0, 3);

    /// <summary>A simple code of one or two symbols.</summary>
    private static Code Simple(Bits b, int alphabet, params int[] symbols)
    {
        b.Put(1, 1).Put(symbols.Length - 1, 1);
        if (symbols[0] <= 1)
        {
            b.Put(0, 1).Put(symbols[0], 1);
        }
        else
        {
            b.Put(1, 1).Put(symbols[0], 8);
        }

        if (symbols.Length == 2)
        {
            b.Put(symbols[1], 8);
        }

        var lengths = new int[alphabet];
        foreach (var s in symbols)
        {
            lengths[s] = 1;
        }

        return new Code(lengths);
    }

    /// <summary>
    /// A normal code: every code length as a token of the code-length code, which here gives the
    /// symbols 0-15 four bits each (so symbol l is written as the four bits of l).
    /// </summary>
    private static Code Normal(Bits b, int[] lengths, int maxSymbol = -1)
    {
        b.Put(0, 1).Put(19 - 4, 4);
        foreach (var s in new[] { 17, 18, 0, 1, 2, 3, 4, 5, 16, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15 })
        {
            b.Put(s < 16 ? 4 : 0, 3);
        }

        if (maxSymbol >= 0)
        {
            b.Put(1, 1).Put(3, 3).Put(maxSymbol - 2, 8);
        }
        else
        {
            b.Put(0, 1);
        }

        foreach (var l in maxSymbol >= 0 ? lengths[..maxSymbol] : lengths)
        {
            b.PutCode(l, 4);
        }

        return new Code(lengths);
    }

    private static int[] Lengths(int alphabet, params (int From, int To, int Length)[] ranges)
    {
        var lengths = new int[alphabet];
        foreach (var (from, to, length) in ranges)
        {
            for (var s = from; s <= to; s++)
            {
                lengths[s] = length;
            }
        }

        return lengths;
    }

    /// <summary>The five codes of a group: 8-bit literals, no copies, no cache.</summary>
    private static Code[] RawGroup(Bits b) =>
    [
        Normal(b, Lengths(280, (0, 255, 8))),
        Normal(b, Lengths(256, (0, 255, 8))),
        Normal(b, Lengths(256, (0, 255, 8))),
        Normal(b, Lengths(256, (0, 255, 8))),
        Simple(b, 40, 0),
    ];

    private static void Literal(Bits b, Code[] g, uint argb)
    {
        g[0].Write(b, (int)((argb >> 8) & 0xFF));
        g[1].Write(b, (int)((argb >> 16) & 0xFF));
        g[2].Write(b, (int)(argb & 0xFF));
        g[3].Write(b, (int)(argb >> 24));
    }

    /// <summary>An entropy-coded image of literals only.</summary>
    private static void RawImage(Bits b, uint[] px, bool main)
    {
        b.Put(0, 1);
        if (main)
        {
            b.Put(0, 1);
        }

        var g = RawGroup(b);
        foreach (var p in px)
        {
            Literal(b, g, p);
        }
    }

    private static uint[] Decode(byte[] stream, int width, int height, bool headerless = false)
    {
        var argb = new uint[width * height];
        Vp8LDecoder.Decode(stream, width, height, headerless, argb, Config);
        return argb;
    }

    // Reference arithmetic, per channel as the RFC states it.
    private static int Ch(uint p, int c) => (int)((p >> (24 - (8 * c))) & 0xFF);

    private static uint Pack(int a, int r, int g, int b) =>
        ((uint)(a & 0xFF) << 24) | ((uint)(r & 0xFF) << 16) | ((uint)(g & 0xFF) << 8) | (uint)(b & 0xFF);

    private static uint PerChannel(uint x, uint y, Func<int, int, int> f) =>
        Pack(f(Ch(x, 0), Ch(y, 0)), f(Ch(x, 1), Ch(y, 1)), f(Ch(x, 2), Ch(y, 2)), f(Ch(x, 3), Ch(y, 3)));

    private static uint Avg(uint x, uint y) => PerChannel(x, y, (a, b) => (a + b) / 2);

    private static int Clamp(int v) => v < 0 ? 0 : v > 255 ? 255 : v;

    private static uint Predictor(int mode, uint l, uint t, uint tr, uint tl)
    {
        switch (mode)
        {
            case 1: return l;
            case 2: return t;
            case 3: return tr;
            case 4: return tl;
            case 5: return Avg(Avg(l, tr), t);
            case 6: return Avg(l, tl);
            case 7: return Avg(l, t);
            case 8: return Avg(tl, t);
            case 9: return Avg(t, tr);
            case 10: return Avg(Avg(l, tl), Avg(t, tr));
            case 11:
            {
                int pl = 0, pt = 0;
                for (var c = 0; c < 4; c++)
                {
                    var estimate = Ch(l, c) + Ch(t, c) - Ch(tl, c);
                    pl += Math.Abs(estimate - Ch(l, c));
                    pt += Math.Abs(estimate - Ch(t, c));
                }

                return pl < pt ? l : t;
            }

            case 12:
                return Pack(
                    Clamp(Ch(l, 0) + Ch(t, 0) - Ch(tl, 0)), Clamp(Ch(l, 1) + Ch(t, 1) - Ch(tl, 1)),
                    Clamp(Ch(l, 2) + Ch(t, 2) - Ch(tl, 2)), Clamp(Ch(l, 3) + Ch(t, 3) - Ch(tl, 3)));
            case 13:
            {
                var a = Avg(l, t);
                return PerChannel(a, tl, (x, y) => Clamp(x + ((x - y) / 2)));
            }

            default:
                return 0xFF000000u;
        }
    }

    private sealed record TransformData(int Type, int Bits, uint[] Data, int Width);

    /// <summary>The inverse transforms, last first, straight from the RFC's pseudo-code.</summary>
    private static uint[] ReferenceInverse(uint[] residual, int height, List<TransformData> transforms)
    {
        var px = residual;
        for (var i = transforms.Count - 1; i >= 0; i--)
        {
            var t = transforms[i];
            var w = t.Width;
            var tw = (w + (1 << t.Bits) - 1) >> t.Bits;
            var output = new uint[w * height];
            switch (t.Type)
            {
                case 0:
                    for (var y = 0; y < height; y++)
                    {
                        for (var x = 0; x < w; x++)
                        {
                            uint pred;
                            if (x == 0 && y == 0)
                            {
                                pred = 0xFF000000u;
                            }
                            else if (y == 0)
                            {
                                pred = output[x - 1];
                            }
                            else if (x == 0)
                            {
                                pred = output[(y - 1) * w];
                            }
                            else
                            {
                                var mode = (int)((t.Data[((y >> t.Bits) * tw) + (x >> t.Bits)] >> 8) & 0xF);
                                var tr = x == w - 1 ? output[y * w] : output[((y - 1) * w) + x + 1];
                                pred = Predictor(mode, output[(y * w) + x - 1], output[((y - 1) * w) + x], tr, output[((y - 1) * w) + x - 1]);
                            }

                            output[(y * w) + x] = PerChannel(px[(y * w) + x], pred, (a, b) => a + b);
                        }
                    }

                    break;
                case 1:
                    for (var y = 0; y < height; y++)
                    {
                        for (var x = 0; x < w; x++)
                        {
                            var e = t.Data[((y >> t.Bits) * tw) + (x >> t.Bits)];
                            var g2r = (sbyte)(e & 0xFF);
                            var g2b = (sbyte)((e >> 8) & 0xFF);
                            var r2b = (sbyte)((e >> 16) & 0xFF);
                            var p = px[(y * w) + x];
                            var green = (sbyte)Ch(p, 2);
                            var red = (Ch(p, 1) + ((g2r * green) >> 5)) & 0xFF;
                            var blue = (Ch(p, 3) + ((g2b * green) >> 5) + ((r2b * (sbyte)red) >> 5)) & 0xFF;
                            output[(y * w) + x] = Pack(Ch(p, 0), red, Ch(p, 2), blue);
                        }
                    }

                    break;
                case 2:
                    for (var k = 0; k < output.Length; k++)
                    {
                        var p = px[k];
                        output[k] = Pack(Ch(p, 0), Ch(p, 1) + Ch(p, 2), Ch(p, 2), Ch(p, 3) + Ch(p, 2));
                    }

                    break;
                default:
                {
                    var size = t.Data.Length;
                    var widthBits = size > 16 ? 0 : size > 4 ? 1 : size > 2 ? 2 : 3;
                    var packed = (w + (1 << widthBits) - 1) >> widthBits;
                    var bitsPerPixel = 8 >> widthBits;
                    for (var y = 0; y < height; y++)
                    {
                        for (var x = 0; x < w; x++)
                        {
                            var g = Ch(px[(y * packed) + (x >> widthBits)], 2);
                            var index = (g >> ((x & ((1 << widthBits) - 1)) * bitsPerPixel)) & ((1 << bitsPerPixel) - 1);
                            output[(y * w) + x] = index < size ? t.Data[index] : 0u;
                        }
                    }

                    break;
                }
            }

            px = output;
        }

        return px;
    }

    private static uint[] RandomPixels(Random random, int count, uint mask = 0xFFFFFFFFu)
    {
        var px = new uint[count];
        for (var i = 0; i < px.Length; i++)
        {
            px[i] = (uint)random.NextInt64(0, 1L << 32) & mask;
        }

        return px;
    }

    /// <summary>
    /// Random residuals under random transforms, written as literals and decoded; the result must
    /// be what the RFC's own pseudo-code makes of them. Cross-colour and predictor tiles use every
    /// tile size; colour indexing every bundling width, and indices beyond the table.
    /// </summary>
    [Theory]
    [InlineData("sg", 1)]
    [InlineData("pred", 2)]
    [InlineData("pred", 3)]
    [InlineData("cc", 4)]
    [InlineData("sg pred cc", 5)]
    [InlineData("sg pred cc", 6)]
    [InlineData("ci2", 7)]
    [InlineData("ci3", 8)]
    [InlineData("ci11", 9)]
    [InlineData("ci200", 10)]
    [InlineData("ci5 pred", 11)]
    [InlineData("ci16 sg cc", 12)]
    public void TransformsDecodeAsTheSpecificationSays(string transforms, int seed)
    {
        var random = new Random(seed);
        foreach (var (width, height) in new[] { (1, 1), (37, 23), (64, 9), (5, 70), (130, 3) })
        {
            var b = Header(width, height);
            var list = new List<TransformData>();
            var xsize = width;
            foreach (var name in transforms.Split(' '))
            {
                b.Put(1, 1);
                if (name == "sg")
                {
                    b.Put(2, 2);
                    list.Add(new TransformData(2, 0, [], xsize));
                }
                else if (name is "pred" or "cc")
                {
                    var bits = random.Next(2, 7);
                    var tiles = ((xsize + (1 << bits) - 1) >> bits) * ((height + (1 << bits) - 1) >> bits);
                    var data = name == "pred"
                        ? RandomPixels(random, tiles, 0xFFFF0FFFu)
                        : RandomPixels(random, tiles);
                    b.Put(name == "pred" ? 0 : 1, 2).Put(bits - 2, 3);
                    RawImage(b, data, main: false);
                    list.Add(new TransformData(name == "pred" ? 0 : 1, bits, data, xsize));
                }
                else
                {
                    var size = int.Parse(name[2..], System.Globalization.CultureInfo.InvariantCulture);
                    var palette = RandomPixels(random, size);
                    var deltas = new uint[size];
                    for (var i = 0; i < size; i++)
                    {
                        deltas[i] = i == 0 ? palette[0] : PerChannel(palette[i], palette[i - 1], (x, y) => x - y);
                    }

                    b.Put(3, 2).Put(size - 1, 8);
                    RawImage(b, deltas, main: false);
                    list.Add(new TransformData(3, 0, palette, xsize));
                    var widthBits = size > 16 ? 0 : size > 4 ? 1 : size > 2 ? 2 : 3;
                    xsize = (xsize + (1 << widthBits) - 1) >> widthBits;
                }
            }

            b.Put(0, 1);
            var residual = RandomPixels(random, xsize * height);
            RawImage(b, residual, main: true);

            var expected = ReferenceInverse(residual, height, list);
            AssertSame(expected, Decode(b.ToArray(), width, height));
        }
    }

    [Fact]
    public void SimpleCodesOfOneAndTwoSymbolsDecode()
    {
        // 3 × 2: green from a two-symbol code (one bit each), the rest single symbols (no bits).
        var b = Header(3, 2).Put(0, 1).Put(0, 1).Put(0, 1);
        var green = Simple(b, 280, 200, 7);
        Simple(b, 256, 0x40);
        Simple(b, 256, 1);
        Simple(b, 256, 0xFF);
        Simple(b, 40, 0);
        int[] greens = [7, 200, 200, 7, 7, 200];
        foreach (var g in greens)
        {
            green.Write(b, g);
        }

        var decoded = Decode(b.ToArray(), 3, 2);
        AssertSame(greens.Select(g => 0xFF400001u | ((uint)g << 8)).ToArray(), decoded);
    }

    [Fact]
    public void NormalCodesWithLongCodesDecode()
    {
        // Green lengths 1, 2, ..., 14, 15, 15 over symbols 0-15 reach the second-level tables;
        // red uses a trimmed code-length sequence (max_symbol).
        var b = Header(16, 4).Put(0, 1).Put(0, 1).Put(0, 1);
        var greenLengths = new int[280];
        for (var s = 0; s < 15; s++)
        {
            greenLengths[s] = s + 1;
        }

        greenLengths[15] = 15;
        var green = Normal(b, greenLengths);
        var red = Normal(b, Lengths(256, (0, 1, 2), (2, 3, 2)), maxSymbol: 4);
        Simple(b, 256, 9);
        Simple(b, 256, 0xFF);
        Simple(b, 40, 0);
        var random = new Random(3);
        var expected = new uint[64];
        for (var i = 0; i < expected.Length; i++)
        {
            var g = i < 16 ? i : random.Next(0, 16);
            var r = random.Next(0, 4);
            green.Write(b, g);
            red.Write(b, r);
            expected[i] = 0xFF000009u | ((uint)r << 16) | ((uint)g << 8);
        }

        AssertSame(expected, Decode(b.ToArray(), 16, 4));
    }

    [Fact]
    public void TheColourCacheHoldsEveryDecodedPixel()
    {
        const int cacheBits = 3;
        var random = new Random(5);
        uint[] colours = [0xFF102030u, 0x80405060u, 0x00000000u, 0xFFFFFFFFu, 0x12345678u, 0xFEDCBA98u];
        var px = new uint[24 * 5];
        for (var i = 0; i < px.Length; i++)
        {
            px[i] = colours[random.Next(colours.Length)];
        }

        // Green: literals in 9 bits, cache symbols in 4 bits (complete: 256/512 + 8/16).
        var b = Header(24, 5).Put(0, 1).Put(1, 1).Put(cacheBits, 4).Put(0, 1);
        var green = Normal(b, Lengths(280 + 8, (0, 255, 9), (280, 287, 4)));
        var red = Normal(b, Lengths(256, (0, 255, 8)));
        var blue = Normal(b, Lengths(256, (0, 255, 8)));
        var alpha = Normal(b, Lengths(256, (0, 255, 8)));
        Simple(b, 40, 0);

        var cache = new uint[1 << cacheBits];
        var valid = new bool[1 << cacheBits];
        var hits = 0;
        foreach (var p in px)
        {
            var slot = (int)((0x1E35A7BDu * p) >> (32 - cacheBits));
            if (valid[slot] && cache[slot] == p)
            {
                green.Write(b, 280 + slot);
                hits++;
            }
            else
            {
                green.Write(b, (int)((p >> 8) & 0xFF));
                red.Write(b, (int)((p >> 16) & 0xFF));
                blue.Write(b, (int)(p & 0xFF));
                alpha.Write(b, (int)(p >> 24));
            }

            cache[slot] = p;
            valid[slot] = true;
        }

        Assert.True(hits > px.Length / 4, $"{hits} hits");
        AssertSame(px, Decode(b.ToArray(), 24, 5));
    }

    /// <summary>The 120 short distance codes as RFC 9649 lists them: (dx, dy), dx positive to the left.</summary>
    private static readonly (int Dx, int Dy)[] RfcDistanceMap =
    [
        (0, 1), (1, 0), (1, 1), (-1, 1), (0, 2), (2, 0), (1, 2), (-1, 2), (2, 1), (-2, 1),
        (2, 2), (-2, 2), (0, 3), (3, 0), (1, 3), (-1, 3), (3, 1), (-3, 1), (2, 3), (-2, 3),
        (3, 2), (-3, 2), (0, 4), (4, 0), (1, 4), (-1, 4), (4, 1), (-4, 1), (3, 3), (-3, 3),
        (2, 4), (-2, 4), (4, 2), (-4, 2), (0, 5), (3, 4), (-3, 4), (4, 3), (-4, 3), (5, 0),
        (1, 5), (-1, 5), (5, 1), (-5, 1), (2, 5), (-2, 5), (5, 2), (-5, 2), (4, 4), (-4, 4),
        (3, 5), (-3, 5), (5, 3), (-5, 3), (0, 6), (6, 0), (1, 6), (-1, 6), (6, 1), (-6, 1),
        (2, 6), (-2, 6), (6, 2), (-6, 2), (4, 5), (-4, 5), (5, 4), (-5, 4), (3, 6), (-3, 6),
        (6, 3), (-6, 3), (0, 7), (7, 0), (1, 7), (-1, 7), (5, 5), (-5, 5), (7, 1), (-7, 1),
        (4, 6), (-4, 6), (6, 4), (-6, 4), (2, 7), (-2, 7), (7, 2), (-7, 2), (3, 7), (-3, 7),
        (7, 3), (-7, 3), (5, 6), (-5, 6), (6, 5), (-6, 5), (8, 0), (4, 7), (-4, 7), (7, 4),
        (-7, 4), (8, 1), (8, 2), (6, 6), (-6, 6), (8, 3), (5, 7), (-5, 7), (7, 5), (-7, 5),
        (8, 4), (6, 7), (-6, 7), (7, 6), (-7, 6), (8, 5), (7, 7), (-7, 7), (8, 6), (8, 7),
    ];

    /// <summary>The prefix symbol and extra bits of a length or distance, found by searching the decode rule.</summary>
    private static (int Prefix, int ExtraBits, int Extra) PrefixOf(int value)
    {
        for (var prefix = 0; prefix < 40; prefix++)
        {
            if (prefix < 4)
            {
                if (value == prefix + 1)
                {
                    return (prefix, 0, 0);
                }

                continue;
            }

            var extraBits = (prefix - 2) >> 1;
            var offset = (2 + (prefix & 1)) << extraBits;
            if (value > offset && value <= offset + (1 << extraBits))
            {
                return (prefix, extraBits, value - offset - 1);
            }
        }

        throw new ArgumentOutOfRangeException(nameof(value));
    }

    private static int MapDistance(int width, int code)
    {
        if (code > 120)
        {
            return code - 120;
        }

        var (dx, dy) = RfcDistanceMap[code - 1];
        return Math.Max(1, (dy * width) + dx);
    }

    /// <summary>A group whose green code has literals, all length prefixes, and whose distance code has all 40 prefixes.</summary>
    private static Code[] CopyGroup(Bits b) =>
    [
        Normal(b, Lengths(280, (0, 255, 9), (256, 271, 6), (272, 279, 5))),
        Normal(b, Lengths(256, (0, 255, 8))),
        Normal(b, Lengths(256, (0, 255, 8))),
        Normal(b, Lengths(256, (0, 255, 8))),
        Normal(b, Lengths(40, (0, 31, 6), (32, 39, 4))),
    ];

    private static void Copy(Bits b, Code[] g, int length, int code)
    {
        var (lp, lb, lx) = PrefixOf(length);
        g[0].Write(b, 256 + lp);
        b.Put(lx, lb);
        var (dp, db, dx) = PrefixOf(code);
        g[4].Write(b, dp);
        b.Put(dx, db);
    }

    [Theory]
    [InlineData(20)]
    [InlineData(5)]
    [InlineData(1)]
    public void BackwardReferencesCopyWithEveryDistanceCode(int width)
    {
        // Literals first, then a copy for each of the 120 short codes and a few long distances,
        // with runs (distance 1) and repeating patterns (distance 2, 3) that overlap themselves.
        var height = 120 + (8000 / width);
        var random = new Random(width);
        var expected = new List<uint>();
        var b = Header(width, height).Put(0, 1).Put(0, 1).Put(0, 1);
        var g = CopyGroup(b);
        void Lit(uint p)
        {
            Literal(b, g, p);
            expected.Add(p);
        }

        void Cp(int length, int code)
        {
            var distance = MapDistance(width, code);
            Assert.True(distance <= expected.Count);
            Copy(b, g, length, code);
            for (var i = 0; i < length; i++)
            {
                expected.Add(expected[^distance]);
            }
        }

        while (expected.Count < 8 * width + 8)
        {
            Lit((uint)random.Next());
        }

        Cp(37, 122);   // distance 2: a pattern repeated past its own end
        Cp(11, 121);   // distance 1: a run
        Cp(9, 123);    // distance 3
        for (var code = 1; code <= 120; code++)
        {
            Cp(1 + (code % 5), code);
        }

        Cp(4096, 121);
        while (expected.Count < width * height - 300)
        {
            Cp(random.Next(1, 300), random.Next(1, Math.Min(expected.Count, 5000) + 120));
            Lit((uint)random.Next());
        }

        while (expected.Count < width * height)
        {
            Lit((uint)random.Next());
        }

        AssertSame([.. expected], Decode(b.ToArray(), width, height));
    }

    [Fact]
    public void TheDistanceMapIsEveryNearbyOffset()
    {
        var set = new HashSet<(int, int)>();
        for (var code = 1; code <= 120; code++)
        {
            var d = Vp8LCommon.PlaneCodeToDistance(1000, code);
            set.Add((((d + 7) % 1000) - 7, (d + 7) / 1000));
            Assert.Equal(MapDistance(1000, code), d);
            Assert.Equal(MapDistance(3, code), Vp8LCommon.PlaneCodeToDistance(3, code));
        }

        Assert.Equal(120, set.Count);
        Assert.Equal(1, Vp8LCommon.PlaneCodeToDistance(1000, 121));
        Assert.Equal(5000, Vp8LCommon.PlaneCodeToDistance(1000, 5120));
    }

    [Fact]
    public void MetaPrefixCodesChooseTheGroupPerTile()
    {
        // 12 × 5 with 4 × 4 tiles: 3 × 2 tiles referring to groups 0, 2 and 3; group 1 is
        // transmitted but unused. Each group's codes are single symbols: a colour per group.
        var b = Header(12, 5).Put(0, 1).Put(0, 1).Put(1, 1).Put(0, 3);
        uint[] tiles = [0u << 8, 2u << 8, 3u << 8, 3u << 8, 0u << 8, 2u << 8];
        RawImage(b, tiles, main: false);
        uint[] colours = [0xFF112233u, 0xFF445566u, 0x80778899u, 0x01AABBCCu];
        foreach (var c in colours)
        {
            Simple(b, 280, (int)((c >> 8) & 0xFF));
            Simple(b, 256, (int)((c >> 16) & 0xFF));
            Simple(b, 256, (int)(c & 0xFF));
            Simple(b, 256, (int)(c >> 24));
            Simple(b, 40, 0);
        }

        var expected = new uint[60];
        for (var y = 0; y < 5; y++)
        {
            for (var x = 0; x < 12; x++)
            {
                expected[(y * 12) + x] = colours[tiles[((y >> 2) * 3) + (x >> 2)] >> 8];
            }
        }

        AssertSame(expected, Decode(b.ToArray(), 12, 5));
    }

    [Fact]
    public void HeaderlessStreamsDecode()
    {
        // An ALPH payload: no signature or size, alpha values in green; here with subtract-green.
        var random = new Random(7);
        var px = RandomPixels(random, 30 * 7, 0x0000FF00u);
        var b = new Bits().Put(1, 1).Put(2, 2).Put(0, 1);
        RawImage(b, px, main: true);
        var decoded = Decode(b.ToArray(), 30, 7, headerless: true);
        AssertSame(px.Select(p => p | ((p >> 8) * 0x00010001u)).ToArray(), decoded);
    }

    [Fact]
    public void TheHeaderIsRead()
    {
        var header = new Bits().Put(0x2F, 8).Put(16383, 14).Put(4999, 14).Put(1, 1).Put(0, 3).ToArray();
        Assert.Equal((16384, 5000, true), Vp8LDecoder.ReadHeader(header));
        var noAlpha = new Bits().Put(0x2F, 8).Put(0, 14).Put(2, 14).Put(0, 1).Put(0, 3).ToArray();
        Assert.Equal((1, 3, false), Vp8LDecoder.ReadHeader(noAlpha));
    }

    // ------------------------------------------------------------------------------------
    // Damaged data

    public static TheoryData<string> DamagedStreams() =>
    [
        "signature", "version", "short header", "size mismatch", "transform twice", "cache bits 0",
        "cache bits 12", "over-subscribed", "incomplete", "no symbols", "simple symbol outside",
        "max symbol too large", "repeat past alphabet", "distance before start", "copy past end",
        "truncated",
    ];

    [Theory]
    [MemberData(nameof(DamagedStreams))]
    public void DamagedStreamsAreRefused(string damage)
    {
        var (width, height) = (4, 3);
        Bits b;
        switch (damage)
        {
            case "signature":
                b = new Bits().Put(0x2E, 8).Put(3, 14).Put(2, 14).Put(0, 4);
                break;
            case "version":
                b = new Bits().Put(0x2F, 8).Put(3, 14).Put(2, 14).Put(0, 1).Put(1, 3);
                break;
            case "short header":
                b = new Bits().Put(0x2F, 8).Put(3, 14);
                break;
            case "size mismatch":
                b = Header(5, 3).Put(0, 3);
                RawGroup(b);
                break;
            case "transform twice":
                b = Header(width, height).Put(1, 1).Put(2, 2).Put(1, 1).Put(2, 2).Put(0, 1);
                break;
            case "cache bits 0":
                b = Header(width, height).Put(0, 1).Put(1, 1).Put(0, 4);
                break;
            case "cache bits 12":
                b = Header(width, height).Put(0, 1).Put(1, 1).Put(12, 4);
                break;
            case "over-subscribed":
                b = Header(width, height).Put(0, 3);
                Normal(b, Lengths(280, (0, 2, 1)));
                break;
            case "incomplete":
                b = Header(width, height).Put(0, 3);
                Normal(b, Lengths(280, (0, 2, 2)));
                break;
            case "no symbols":
                b = Header(width, height).Put(0, 3);
                Normal(b, new int[280]);
                break;
            case "simple symbol outside":
                b = Header(width, height).Put(0, 3);
                Simple(b, 280, 1);
                Simple(b, 256, 1);
                Simple(b, 256, 1);
                Simple(b, 256, 1);
                b.Put(1, 1).Put(0, 1).Put(1, 1).Put(200, 8);
                break;
            case "max symbol too large":
                b = Header(width, height).Put(0, 3).Put(0, 1).Put(15, 4);
                for (var i = 0; i < 19; i++)
                {
                    b.Put(i is >= 2 and not 8 ? 4 : 0, 3);
                }

                b.Put(1, 1).Put(7, 3).Put(1000, 16);
                break;
            case "repeat past alphabet":
                // Distance code: code-length code of the single symbol 18 (zeros, 11-138).
                b = Header(width, height).Put(0, 3);
                Simple(b, 280, 1);
                Simple(b, 256, 1);
                Simple(b, 256, 1);
                Simple(b, 256, 1);
                b.Put(0, 1).Put(0, 4).Put(0, 3).Put(1, 3).Put(0, 3).Put(0, 3).Put(0, 1).Put(127, 7);
                break;
            case "distance before start":
            {
                b = Header(width, height).Put(0, 3);
                var g = CopyGroup(b);
                Literal(b, g, 1);
                Copy(b, g, 1, 120 + 2);
                break;
            }

            case "copy past end":
            {
                b = Header(width, height).Put(0, 3);
                var g = CopyGroup(b);
                Literal(b, g, 1);
                Copy(b, g, 12, 121);
                break;
            }

            default:
            {
                b = Header(width, height).Put(0, 3);
                var g = RawGroup(b);
                for (var i = 0; i < 7; i++)
                {
                    Literal(b, g, (uint)i * 0x01010101u);
                }

                break;
            }
        }

        var stream = b.ToArray();
        var error = Assert.Throws<InvalidImageContentException>(() => Decode(stream, width, height));
        var expected = damage switch
        {
            "signature" => "no signature",
            "version" => "version",
            "short header" => "shorter than its header",
            "size mismatch" => "header says",
            "transform twice" => "occurs twice",
            "cache bits 0" or "cache bits 12" => "colour cache",
            "over-subscribed" or "incomplete" or "no symbols" => "not a valid code",
            "simple symbol outside" => "outside its alphabet",
            "max symbol too large" => "more code lengths than symbols",
            "repeat past alphabet" => "passes the end of the alphabet",
            "distance before start" or "copy past end" => "outside the image",
            _ => "ends inside",
        };
        Assert.Contains(expected, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void EveryTruncationIsRefused()
    {
        var px = Photo(23, 17, alpha: true);
        var stream = Vp8LEncoder.Encode(px, 23, 17, 23, new Vp8LEncodeOptions(4, 75, 100, true), false, Config);
        for (var length = 0; length < stream.Length; length++)
        {
            var cut = stream[..length];
            Assert.Throws<InvalidImageContentException>(() => Decode(cut, 23, 17));
        }
    }

    [Fact]
    public void DamageInALargeImageStopsTheTransformThread()
    {
        // Large enough for the inverse transforms to run on their own thread.
        var px = Photo(700, 400);
        var stream = Vp8LEncoder.Encode(px, 700, 400, 700, new Vp8LEncodeOptions(2, 75, 100, true), false, Config);
        AssertSame(px, Decode(stream, 700, 400));
        for (var k = 1; k < 10; k++)
        {
            var cut = stream[..(stream.Length * k / 10)];
            Assert.Throws<InvalidImageContentException>(() => Decode(cut, 700, 400));
        }
    }

    [Fact]
    public void CorruptStreamsFailCleanly()
    {
        // Flipped bits either still decode or are refused as damaged; nothing else may happen.
        var random = new Random(11);
        foreach (var (px, w, h) in new[] { (Photo(41, 29, alpha: true), 41, 29), (Graphic(57, 31, 6), 57, 31), (Graphic(64, 40, 200), 64, 40) })
        {
            var stream = Vp8LEncoder.Encode(px, w, h, w, new Vp8LEncodeOptions(5, 75, 100, true), false, Config);
            for (var trial = 0; trial < 300; trial++)
            {
                var damaged = (byte[])stream.Clone();
                for (var flips = random.Next(1, 4); flips > 0; flips--)
                {
                    var bit = random.Next(8, damaged.Length * 8);
                    damaged[bit >> 3] ^= (byte)(1 << (bit & 7));
                }

                try
                {
                    Decode(damaged, w, h);
                }
                catch (InvalidImageContentException)
                {
                }
            }
        }
    }

    // ------------------------------------------------------------------------------------
    // Encoder

    [Fact]
    public void EncodingIsDeterministic()
    {
        var px = Photo(400, 300, alpha: true);
        foreach (var method in new[] { 2, 4, 6 })
        {
            var options = new Vp8LEncodeOptions(method, 75, 100, true);
            var first = Vp8LEncoder.Encode(px, 400, 300, 400, options, false, Config);
            for (var i = 0; i < 3; i++)
            {
                Assert.Equal(first, Vp8LEncoder.Encode(px, 400, 300, 400, options, false, Config));
            }
        }
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(1, 9)]
    [InlineData(9, 1)]
    [InlineData(2, 2)]
    [InlineData(3, 300)]
    [InlineData(300, 3)]
    public void TinyImagesRoundTrip(int width, int height)
    {
        foreach (var px in new[] { Photo(width, height, alpha: true), Graphic(width, height, 3), Graphic(width, height, 1) })
        {
            for (var method = 0; method <= 6; method++)
            {
                AssertSame(px, RoundTrip(px, width, height, new Vp8LEncodeOptions(method, 75, 100, true), out _));
            }
        }
    }

    [Fact]
    public void TheWidestImagesRoundTripAndWiderOnesAreRefused()
    {
        foreach (var width in new[] { 16383, 16384 })
        {
            var px = Photo(width, 2);
            AssertSame(px, RoundTrip(px, width, 2, new Vp8LEncodeOptions(4, 75, 100, true), out _));
            var tall = Photo(2, width);
            AssertSame(tall, RoundTrip(tall, 2, width, new Vp8LEncodeOptions(1, 75, 100, true), out _));
        }

        Assert.Throws<ArgumentOutOfRangeException>(() => Vp8LEncoder.Encode(new uint[16385], 16385, 1, 16385, new Vp8LEncodeOptions(4, 75, 100, true), false, Config));
        Assert.Throws<InvalidImageContentException>(() => Vp8LDecoder.Decode([0x2F, 0, 0, 0, 0], 16385, 1, false, new uint[16385], Config));
    }

    [Theory]
    [MemberData(nameof(Methods))]
    public void AlphaRoundTripsExactly(int method)
    {
        var px = Photo(160, 90, seed: method, alpha: true);
        for (var i = 0; i < px.Length; i += 7)
        {
            px[i] &= 0x00FFFFFFu;
        }

        AssertSame(px, RoundTrip(px, 160, 90, new Vp8LEncodeOptions(method, 75, 100, true), out var encoded));
        Assert.Equal(1, (encoded[4] >> 4) & 1);
    }

    [Fact]
    public void OpaqueImagesSayTheyHaveNoAlpha()
    {
        RoundTrip(Photo(30, 20), 30, 20, new Vp8LEncodeOptions(4, 75, 100, true), out var encoded);
        Assert.Equal(0, (encoded[4] >> 4) & 1);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(4)]
    [InlineData(6)]
    public void WithoutExactTheColourUnderTransparencyIsFree(int method)
    {
        var random = new Random(method);
        var px = Photo(200, 120, alpha: true);
        for (var i = 0; i < px.Length; i++)
        {
            if ((i / 200 / 10 + i % 200 / 10) % 3 == 0)
            {
                px[i] = (uint)random.Next() & 0x00FFFFFFu;
            }
        }

        var exact = RoundTrip(px, 200, 120, new Vp8LEncodeOptions(method, 75, 100, true), out var exactBytes);
        AssertSame(px, exact);
        var free = RoundTrip(px, 200, 120, new Vp8LEncodeOptions(method, 75, 100, false), out var freeBytes);
        for (var i = 0; i < px.Length; i++)
        {
            Assert.Equal(px[i] >> 24, free[i] >> 24);
            if (px[i] >> 24 != 0)
            {
                Assert.Equal(px[i], free[i]);
            }
        }

        Assert.True(freeBytes.Length < exactBytes.Length * 0.9, $"{freeBytes.Length} against {exactBytes.Length}");
    }

    [Theory]
    [MemberData(nameof(Methods))]
    public void HeaderlessAlphaRoundTrips(int method)
    {
        // As an ALPH payload: the alpha values in green.
        var alpha = Photo(97, 61, alpha: true).Select(p => (p >> 24) << 8).ToArray();
        var stream = Vp8LEncoder.Encode(alpha, 97, 61, 97, new Vp8LEncodeOptions(method, 75, 100, true), headerless: true, Config);
        AssertSame(alpha, Decode(stream, 97, 61, headerless: true));
        var withHeader = Vp8LEncoder.Encode(alpha, 97, 61, 97, new Vp8LEncodeOptions(method, 75, 100, true), headerless: false, Config);
        Assert.InRange(withHeader.Length - stream.Length, 4, 6);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(20)]
    [InlineData(40)]
    [InlineData(60)]
    [InlineData(80)]
    [InlineData(99)]
    public void NearLosslessStaysNearTheSource(int level)
    {
        var px = Photo(256, 128, alpha: true);
        var decoded = RoundTrip(px, 256, 128, new Vp8LEncodeOptions(4, 75, level, true), out var encoded);
        RoundTrip(px, 256, 128, new Vp8LEncodeOptions(4, 75, 100, true), out var lossless);
        var bound = 1 << Math.Clamp((100 - level + 19) / 20, 1, 5);
        var worst = 0;
        for (var i = 0; i < px.Length; i++)
        {
            Assert.Equal(px[i] >> 24, decoded[i] >> 24);
            for (var shift = 0; shift < 24; shift += 8)
            {
                worst = Math.Max(worst, Math.Abs((int)((px[i] >> shift) & 0xFF) - (int)((decoded[i] >> shift) & 0xFF)));
            }
        }

        Assert.True(worst <= bound, $"deviation {worst} above {bound}");
        Assert.True(worst > 0);
        Assert.True(encoded.Length < lossless.Length, $"{encoded.Length} against {lossless.Length}");
    }

    [Fact]
    public void AStridedSourceEncodesLikeAContiguousOne()
    {
        var px = Photo(50, 40);
        var strided = new uint[70 * 40];
        for (var y = 0; y < 40; y++)
        {
            px.AsSpan(y * 50, 50).CopyTo(strided.AsSpan(y * 70));
        }

        var options = new Vp8LEncodeOptions(4, 75, 100, true);
        Assert.Equal(Vp8LEncoder.Encode(px, 50, 40, 50, options, false, Config), Vp8LEncoder.Encode(strided, 50, 40, 70, options, false, Config));
    }

    [Theory]
    [InlineData(2, 3)]
    [InlineData(4, 2)]
    [InlineData(16, 1)]
    [InlineData(250, 0)]
    public void FewColoursAreIndexedAndBundled(int colours, int widthBits)
    {
        var px = Graphic(128, 64, colours);
        var stream = Vp8LEncoder.Encode(px, 128, 64, 128, new Vp8LEncodeOptions(4, 75, 100, true), false, Config);
        AssertSame(px, Decode(stream, 128, 64));

        // The first transform is colour indexing with the palette size; bundling follows from it.
        var bits = BinaryPrimitives.ReadUInt32LittleEndian(stream.AsSpan(5));
        Assert.Equal(1u, bits & 1);
        Assert.Equal(3u, (bits >> 1) & 3);
        var size = (int)((bits >> 3) & 0xFF) + 1;
        Assert.Equal(px.Distinct().Count(), size);
        Assert.Equal(widthBits, size > 16 ? 0 : size > 4 ? 1 : size > 2 ? 2 : 3);
    }
}
