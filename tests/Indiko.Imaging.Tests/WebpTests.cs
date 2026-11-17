using System.Buffers.Binary;
using System.Text;
using Indiko.Imaging.Benchmarks;
using Indiko.Imaging.Formats;
using Indiko.Imaging.Formats.Webp;
using Indiko.Imaging.Formats.Webp.Lossy;

namespace Indiko.Imaging.Tests;

/// <summary>
/// WebP: hand-built files against RFC 9649 (container, alpha, animation) and RFC 6386 (VP8),
/// the decoder's parts against plain versions of the specified arithmetic, and the corpus.
/// </summary>
public sealed unsafe class WebpTests
{
    // ------------------------------------------------------------------ a plain VP8 key-frame writer

    /// <summary>The boolean entropy encoder of RFC 6386 section 7.3, written plainly.</summary>
    private sealed class BoolWriter
    {
        private readonly List<byte> _output = [];
        private uint _range = 255;
        private uint _bottom;
        private int _bitCount = 24;

        public void Write(int probability, bool value)
        {
            var split = 1 + (((_range - 1) * (uint)probability) >> 8);
            if (value)
            {
                _bottom += split;
                _range -= split;
            }
            else
            {
                _range = split;
            }

            while (_range < 128)
            {
                _range <<= 1;
                if ((_bottom & (1u << 31)) != 0)
                {
                    AddOne();
                }

                _bottom <<= 1;
                if (--_bitCount == 0)
                {
                    _output.Add((byte)(_bottom >> 24));
                    _bottom &= (1 << 24) - 1;
                    _bitCount = 8;
                }
            }
        }

        public void Literal(int value, int bits)
        {
            for (var b = bits - 1; b >= 0; b--)
            {
                Write(128, ((value >> b) & 1) != 0);
            }
        }

        public byte[] Finish()
        {
            var c = _bitCount;
            var v = _bottom;
            if ((v & (1u << (32 - c))) != 0)
            {
                AddOne();
            }

            v <<= c & 7;
            c >>= 3;
            while (--c >= 0)
            {
                v <<= 8;
            }

            for (var i = 0; i < 4; i++)
            {
                _output.Add((byte)(v >> 24));
                v <<= 8;
            }

            return [.. _output];
        }

        private void AddOne()
        {
            var i = _output.Count - 1;
            while (_output[i] == 255)
            {
                _output[i--] = 0;
            }

            _output[i]++;
        }
    }

    private static readonly int[] Bands = [0, 1, 2, 3, 6, 4, 5, 6, 6, 6, 6, 6, 6, 6, 6, 7];

    /// <summary>A DC token (section 13.2) at position 0 and the end of block after it. Returns whether the block is non-zero.</summary>
    private static readonly byte[] DefaultProbabilities = Vp8DecTables.DefaultCoefficientProbabilities.ToArray();

    private static bool WriteDc(BoolWriter w, int type, int ctx, int token)
    {
        var probabilities = DefaultProbabilities;
        int P(int band, int context, int node) => probabilities[((type * 8 + band) * 3 + context) * 11 + node];
        if (token == 0)
        {
            w.Write(P(0, ctx, 0), false);
            return false;
        }

        w.Write(P(0, ctx, 0), true);
        w.Write(P(0, ctx, 1), true);
        var a = Math.Abs(token);
        if (a == 1)
        {
            w.Write(P(0, ctx, 2), false);
        }
        else
        {
            w.Write(P(0, ctx, 2), true);
            if (a <= 4)
            {
                w.Write(P(0, ctx, 3), false);
                if (a == 2)
                {
                    w.Write(P(0, ctx, 4), false);
                }
                else
                {
                    w.Write(P(0, ctx, 4), true);
                    w.Write(P(0, ctx, 5), a == 4);
                }
            }
            else
            {
                w.Write(P(0, ctx, 3), true);
                if (a <= 10)
                {
                    w.Write(P(0, ctx, 6), false);
                    if (a <= 6)
                    {
                        w.Write(P(0, ctx, 7), false);
                        w.Write(159, a == 6);
                    }
                    else
                    {
                        w.Write(P(0, ctx, 7), true);
                        w.Write(165, ((a - 7) >> 1) != 0);
                        w.Write(145, ((a - 7) & 1) != 0);
                    }
                }
                else
                {
                    w.Write(P(0, ctx, 6), true);
                    int baseValue;
                    byte[] extra;
                    if (a <= 34)
                    {
                        w.Write(P(0, ctx, 8), false);
                        w.Write(P(0, ctx, 9), a > 18);
                        (baseValue, extra) = a <= 18 ? (11, new byte[] { 173, 148, 140 }) : (19, new byte[] { 176, 155, 140, 135 });
                    }
                    else
                    {
                        w.Write(P(0, ctx, 8), true);
                        w.Write(P(0, ctx, 10), a > 66);
                        (baseValue, extra) = a <= 66 ? (35, new byte[] { 180, 157, 141, 134, 130 }) : (67, new byte[] { 254, 254, 243, 230, 196, 177, 153, 140, 133, 130, 129 });
                    }

                    for (var k = 0; k < extra.Length; k++)
                    {
                        w.Write(extra[k], (((a - baseValue) >> (extra.Length - 1 - k)) & 1) != 0);
                    }
                }
            }
        }

        w.Write(128, token < 0);
        w.Write(P(Bands[1], a == 1 ? 1 : 2, 0), false); // end of block at position 1
        return true;
    }

    /// <summary>
    /// A VP8 key frame of one flat colour: the first macroblock carries a Y2 DC token and U and V DC
    /// tokens (quantiser index 0), every other macroblock is skipped and predicts from its
    /// neighbours with DC_PRED, which repeats the colour.
    /// </summary>
    private static byte[] SolidVp8(int width, int height, int yToken, int uToken, int vToken, int filterLevel = 0, int log2Partitions = 0)
    {
        var header = new BoolWriter();
        header.Literal(0, 2);           // colour space, clamping
        header.Literal(0, 1);           // no segmentation
        header.Literal(0, 1);           // normal filter
        header.Literal(filterLevel, 6);
        header.Literal(0, 3);           // sharpness
        header.Literal(0, 1);           // no filter deltas
        header.Literal(log2Partitions, 2); // token partitions
        header.Literal(0, 7);           // quantiser index
        for (var i = 0; i < 5; i++)
        {
            header.Literal(0, 1);       // no quantiser deltas
        }

        header.Literal(0, 1);           // refresh entropy probabilities
        foreach (var p in Vp8DecTables.CoefficientUpdateProbabilities)
        {
            header.Write(p, false);     // no coefficient probability updates
        }

        header.Literal(1, 1);           // macroblocks may be skipped
        header.Literal(128, 8);         // probability of not skipping

        var tokens = new BoolWriter();
        var mbCols = (width + 15) / 16;
        var mbRows = (height + 15) / 16;
        var coded = yToken != 0 || uToken != 0 || vToken != 0;
        for (var r = 0; r < mbRows; r++)
        {
            for (var c = 0; c < mbCols; c++)
            {
                var skip = !(coded && r == 0 && c == 0);
                header.Write(128, skip);
                header.Write(145, true);  // luma mode DC_PRED: "100"
                header.Write(156, false);
                header.Write(163, false);
                header.Write(142, false); // chroma mode DC_PRED: "0"
                if (skip)
                {
                    continue;
                }

                WriteDc(tokens, 1, 0, yToken);
                for (var b = 0; b < 16; b++)
                {
                    var probabilities = Vp8DecTables.DefaultCoefficientProbabilities;
                    tokens.Write(probabilities[((0 * 8 + Bands[1]) * 3 + 0) * 11], false); // Y after Y2: empty
                }

                foreach (var token in new[] { uToken, vToken })
                {
                    var nz = new bool[4];
                    for (var b = 0; b < 4; b++)
                    {
                        var ctx = (b >= 2 && nz[b - 2] ? 1 : 0) + ((b & 1) == 1 && nz[b - 1] ? 1 : 0);
                        nz[b] = WriteDc(tokens, 2, ctx, token);
                    }
                }
            }
        }

        var first = header.Finish();
        var rest = tokens.Finish();

        // Only the first row has tokens, so only the first partition has data; the rest are empty
        // but for the encoder's flush, and the sizes of all but the last precede them.
        var partitions = 1 << log2Partitions;
        if (partitions > 1)
        {
            var empty = new BoolWriter().Finish();
            var sizes = new List<byte>();
            var data = new List<byte>(rest);
            for (var i = 0; i < partitions - 1; i++)
            {
                var size = i == 0 ? rest.Length : empty.Length;
                sizes.AddRange([(byte)size, (byte)(size >> 8), (byte)(size >> 16)]);
                if (i > 0)
                {
                    data.AddRange(empty);
                }
            }

            data.AddRange(empty);
            rest = [.. sizes, .. data];
        }

        var frame = new byte[10 + first.Length + rest.Length];
        var tag = (1 << 4) | (first.Length << 5); // key frame, version 0, shown
        frame[0] = (byte)tag;
        frame[1] = (byte)(tag >> 8);
        frame[2] = (byte)(tag >> 16);
        frame[3] = 0x9D;
        frame[4] = 0x01;
        frame[5] = 0x2A;
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(6), (ushort)width);
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(8), (ushort)height);
        first.CopyTo(frame, 10);
        rest.CopyTo(frame, 10 + first.Length);
        return frame;
    }

    // ------------------------------------------------------------------ RIFF building blocks

    private static byte[] Chunk(string id, ReadOnlySpan<byte> payload)
    {
        var chunk = new byte[8 + payload.Length + (payload.Length & 1)];
        Encoding.ASCII.GetBytes(id).CopyTo(chunk, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(chunk.AsSpan(4), (uint)payload.Length);
        payload.CopyTo(chunk.AsSpan(8));
        return chunk;
    }

    private static byte[] Riff(params byte[][] chunks)
    {
        var body = chunks.SelectMany(c => c).ToArray();
        var file = new byte[12 + body.Length];
        "RIFF"u8.CopyTo(file);
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(4), (uint)(4 + body.Length));
        "WEBP"u8.CopyTo(file.AsSpan(8));
        body.CopyTo(file, 12);
        return file;
    }

    private static void Put24(Span<byte> b, int v)
    {
        b[0] = (byte)v;
        b[1] = (byte)(v >> 8);
        b[2] = (byte)(v >> 16);
    }

    private static byte[] Vp8X(byte flags, int width, int height)
    {
        var payload = new byte[10];
        payload[0] = flags;
        Put24(payload.AsSpan(4), width - 1);
        Put24(payload.AsSpan(7), height - 1);
        return Chunk("VP8X", payload);
    }

    private static byte[] Anim(byte b, byte g, byte r, byte a, ushort loops)
    {
        var payload = new byte[6];
        payload[0] = b;
        payload[1] = g;
        payload[2] = r;
        payload[3] = a;
        BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(4), loops);
        return Chunk("ANIM", payload);
    }

    private static byte[] Anmf(int x, int y, int width, int height, int duration, bool blend, bool dispose, params byte[][] chunks)
    {
        var data = chunks.SelectMany(c => c).ToArray();
        var payload = new byte[16 + data.Length];
        Put24(payload, x / 2);
        Put24(payload.AsSpan(3), y / 2);
        Put24(payload.AsSpan(6), width - 1);
        Put24(payload.AsSpan(9), height - 1);
        Put24(payload.AsSpan(12), duration);
        payload[15] = (byte)((blend ? 0 : 2) | (dispose ? 1 : 0));
        data.CopyTo(payload, 16);
        return Chunk("ANMF", payload);
    }

    /// <summary>An uncompressed alpha chunk: header byte, then the filtered values.</summary>
    private static byte[] RawAlpha(int filter, ReadOnlySpan<byte> residue)
    {
        var payload = new byte[1 + residue.Length];
        payload[0] = (byte)(filter << 2);
        residue.CopyTo(payload.AsSpan(1));
        return Chunk("ALPH", payload);
    }

    private static Rgba8[] Pixels(Image image, int frame = 0)
    {
        var bytes = new byte[image.Width * image.Height * 4];
        image.CopyPixels(bytes, ExchangeFormat.Rgba8, frame);
        var pixels = new Rgba8[image.Width * image.Height];
        for (var i = 0; i < pixels.Length; i++)
        {
            pixels[i] = new Rgba8(bytes[4 * i], bytes[4 * i + 1], bytes[4 * i + 2], bytes[4 * i + 3]);
        }

        return pixels;
    }

    /// <summary>The colour a solid frame decodes to.</summary>
    private static Rgba8 SolidColor(byte[] vp8)
    {
        using var image = Image.Load(Riff(Chunk("VP8 ", vp8)));
        return Pixels(image)[0];
    }

    // ------------------------------------------------------------------ the entropy decoder

    [Fact]
    public void BoolDecoderReadsWhatTheReferenceEncoderWrote()
    {
        var random = new Random(6386);
        var probabilities = new int[20000];
        var values = new bool[probabilities.Length];
        var writer = new BoolWriter();
        for (var i = 0; i < probabilities.Length; i++)
        {
            probabilities[i] = random.Next(1, 256);

            // Bits that mostly follow their probability, as real data does, and some that do not.
            values[i] = random.Next(256) >= probabilities[i] ^ (i % 97 == 0);
            writer.Write(probabilities[i], values[i]);
        }

        writer.Literal(0x1234, 16);
        var data = writer.Finish();
        var reader = new Vp8DecBoolReader(data, 0, data.Length);
        for (var i = 0; i < probabilities.Length; i++)
        {
            Assert.Equal(values[i] ? 1 : 0, reader.GetBit(probabilities[i]));
        }

        Assert.Equal(0x1234, reader.GetLiteral(16));
        Assert.Equal(0, reader.Overrun);
    }

    [Fact]
    public void BoolDecoderReadsZerosPastTheEndAndCountsThem()
    {
        var data = new byte[] { 0xFF, 0xFF, 0x00, 0x7F, 0xAA };
        var reader = new Vp8DecBoolReader(data, 1, 2); // a partition of two bytes inside a larger buffer
        for (var i = 0; i < 200; i++)
        {
            reader.GetBit(128);
        }

        Assert.True(reader.Overrun > 8);
    }

    [Fact]
    public void SignedAndTreeValuesFollowTheHeaderSyntax()
    {
        var w = new BoolWriter();
        w.Literal(5, 4);
        w.Write(128, true);  // negative
        w.Write(128, false); // absent optional value
        w.Write(128, true);  // present optional value
        w.Literal(9, 6);
        w.Write(128, false);

        // B_PRED subblock mode B_HU_PRED is "11111111" (section 11.2).
        var probabilities = new byte[9] { 10, 20, 30, 40, 50, 60, 70, 80, 90 };
        foreach (var node in new[] { 0, 1, 2, 3, 6, 7, 8 })
        {
            w.Write(probabilities[node], true);
        }

        var data = w.Finish();
        var reader = new Vp8DecBoolReader(data, 0, data.Length);
        Assert.Equal(-5, reader.GetSigned(4));
        Assert.Equal(0, reader.GetOptionalSigned(6));
        Assert.Equal(9, reader.GetOptionalSigned(6));
        Assert.Equal(Vp8DecTables.BHu, reader.ReadTree(Vp8DecTables.SubblockModeTree, probabilities));
    }

    // ------------------------------------------------------------------ transforms and the loop filter

    /// <summary>Section 14.4, written plainly with 16-bit intermediates as the reference decoder keeps them.</summary>
    private static void ReferenceIdctAdd(short[] input, byte[] block)
    {
        const int c1 = 20091, s1 = 35468;
        var tmp = new short[16];
        for (var i = 0; i < 4; i++)
        {
            var a1 = input[i] + input[8 + i];
            var b1 = input[i] - input[8 + i];
            var c = ((input[4 + i] * s1) >> 16) - (input[12 + i] + ((input[12 + i] * c1) >> 16));
            var d = input[4 + i] + ((input[4 + i] * c1) >> 16) + ((input[12 + i] * s1) >> 16);
            tmp[i] = (short)(a1 + d);
            tmp[12 + i] = (short)(a1 - d);
            tmp[4 + i] = (short)(b1 + c);
            tmp[8 + i] = (short)(b1 - c);
        }

        for (var i = 0; i < 4; i++)
        {
            int i0 = tmp[4 * i], i1 = tmp[4 * i + 1], i2 = tmp[4 * i + 2], i3 = tmp[4 * i + 3];
            var a1 = i0 + i2;
            var b1 = i0 - i2;
            var c = ((i1 * s1) >> 16) - (i3 + ((i3 * c1) >> 16));
            var d = i1 + ((i1 * c1) >> 16) + ((i3 * s1) >> 16);
            int[] residue = [(a1 + d + 4) >> 3, (b1 + c + 4) >> 3, (b1 - c + 4) >> 3, (a1 - d + 4) >> 3];
            for (var x = 0; x < 4; x++)
            {
                block[4 * i + x] = (byte)Math.Clamp(block[4 * i + x] + residue[x], 0, 255);
            }
        }
    }

    [Fact]
    public void InverseDctMatchesTheReferenceArithmetic()
    {
        var random = new Random(144);
        for (var trial = 0; trial < 2000; trial++)
        {
            var coefficients = new short[16];
            var magnitude = trial % 3 == 0 ? 2048 : 200;
            for (var i = 0; i < 16; i++)
            {
                coefficients[i] = (short)(random.Next(4) == 0 ? random.Next(-magnitude, magnitude) : 0);
            }

            var prediction = new byte[16];
            random.NextBytes(prediction);
            var expected = (byte[])prediction.Clone();
            ReferenceIdctAdd(coefficients, expected);

            var actual = (byte[])prediction.Clone();
            var work = (short[])coefficients.Clone();
            fixed (byte* p = actual)
            fixed (short* c = work)
            {
                Vp8DecTransforms.Add(p, 4, c);
            }

            Assert.Equal(expected, actual);
            Assert.All(work, v => Assert.Equal(0, v)); // cleared for reuse
        }
    }

    [Fact]
    public void DcOnlyShortcutEqualsTheFullTransform()
    {
        for (var dc = -2048; dc <= 2048; dc += 7)
        {
            var prediction = Enumerable.Range(0, 16).Select(i => (byte)(i * 16)).ToArray();
            var expected = (byte[])prediction.Clone();
            var full = new short[16];
            full[0] = (short)dc;
            ReferenceIdctAdd(full, expected);
            fixed (byte* p = prediction)
            fixed (short* c = full)
            {
                Vp8DecTransforms.AddDc(p, 4, c);
            }

            Assert.Equal(expected, prediction);
        }
    }

    [Fact]
    public void WalshTransformOfDcAloneIsFlatAndInvertsTheForwardTransform()
    {
        // Section 14.3: a lone DC spreads evenly, (dc + 3) >> 3 into each of the 16 blocks.
        var input = new short[16];
        input[0] = 803;
        var mb = new short[16 * 16];
        Vp8DecTransforms.InverseWalsh(input, mb);
        for (var b = 0; b < 16; b++)
        {
            Assert.Equal((803 + 3) >> 3, mb[16 * b]);
        }

        // The forward transform of section 14.3 (scaled by 8): its inverse returns the input.
        var random = new Random(5);
        for (var trial = 0; trial < 200; trial++)
        {
            var dcs = Enumerable.Range(0, 16).Select(_ => random.Next(-500, 500)).ToArray();
            var y2 = new short[16];
            for (var u = 0; u < 4; u++)
            {
                for (var v = 0; v < 4; v++)
                {
                    var sum = 0;
                    for (var i = 0; i < 4; i++)
                    {
                        for (var j = 0; j < 4; j++)
                        {
                            sum += dcs[4 * i + j] * Hadamard(u, i) * Hadamard(v, j);
                        }
                    }

                    y2[4 * u + v] = (short)(sum / 2);
                }
            }

            Vp8DecTransforms.InverseWalsh(y2, mb);
            for (var b = 0; b < 16; b++)
            {
                Assert.InRange(mb[16 * b] - dcs[b], -1, 1);
            }
        }

        // Rows of the 4-point Walsh-Hadamard transform in the order of section 14.3.
        static int Hadamard(int k, int n) => k switch
        {
            0 => 1,
            1 => n < 2 ? 1 : -1,
            2 => n is 0 or 3 ? 1 : -1,
            _ => n is 0 or 2 ? 1 : -1,
        };
    }

    public static TheoryData<int> FilterSeeds() => [1, 2, 3, 4, 5, 6, 7, 8];

    [Theory]
    [MemberData(nameof(FilterSeeds))]
    public void VectorLoopFilterMatchesTheScalarOne(int seed)
    {
        Assert.SkipUnless(Vp8DecLoopFilterSimd.IsSupported, "No vector loop filter on this machine.");
        var random = new Random(seed);
        const int stride = 48;
        var plane = new byte[stride * 40];

        // Smooth areas with small steps, so that every threshold is met somewhere and missed elsewhere.
        for (var y = 0; y < 40; y++)
        {
            for (var x = 0; x < stride; x++)
            {
                plane[y * stride + x] = (byte)Math.Clamp(100 + (x >= 24 ? 20 : 0) + (y >= 20 ? -15 : 0) + random.Next(-6 * (seed % 4 + 1), 6 * (seed % 4 + 1)), 0, 255);
            }
        }

        var level = random.Next(1, 64);
        var interior = random.Next(1, 64);
        var hev = random.Next(0, 3);
        var mbEdge = 2 * (level + 2) + interior;
        var subEdge = 2 * level + interior;
        foreach (var macroblock in new[] { true, false })
        {
            var edge = macroblock ? mbEdge : subEdge;

            // Luma, vertical edge at x = 24, rows 4..19.
            Compare(plane, p => Vp8DecLoopFilterSimd.LumaVertical(p + 4 * stride + 24, stride, macroblock, edge, interior, hev),
                p => Scalar(p + 4 * stride + 24, 1, stride, 16, macroblock, edge, interior, hev));

            // Luma, horizontal edge at y = 20, columns 8..23.
            Compare(plane, p => Vp8DecLoopFilterSimd.LumaHorizontal(p + 20 * stride + 8, stride, macroblock, edge, interior, hev),
                p => Scalar(p + 20 * stride + 8, stride, 1, 16, macroblock, edge, interior, hev));

            // Chroma: U at x = 24 rows 4..11 and V at x = 24 rows 22..29, filtered together.
            Compare(plane, p => Vp8DecLoopFilterSimd.ChromaVertical(p + 4 * stride + 24, p + 22 * stride + 24, stride, macroblock, edge, interior, hev),
                p =>
                {
                    Scalar(p + 4 * stride + 24, 1, stride, 8, macroblock, edge, interior, hev);
                    Scalar(p + 22 * stride + 24, 1, stride, 8, macroblock, edge, interior, hev);
                });
            Compare(plane, p => Vp8DecLoopFilterSimd.ChromaHorizontal(p + 20 * stride + 4, p + 20 * stride + 30, stride, macroblock, edge, interior, hev),
                p =>
                {
                    Scalar(p + 20 * stride + 4, stride, 1, 8, macroblock, edge, interior, hev);
                    Scalar(p + 20 * stride + 30, stride, 1, 8, macroblock, edge, interior, hev);
                });
        }

        Compare(plane, p => Vp8DecLoopFilterSimd.SimpleVertical(p + 4 * stride + 24, stride, mbEdge), p => Vp8DecLoopFilter.SimpleVertical(p + 4 * stride + 24, stride, mbEdge));
        Compare(plane, p => Vp8DecLoopFilterSimd.SimpleHorizontal(p + 20 * stride + 8, stride, subEdge), p => Vp8DecLoopFilter.SimpleHorizontal(p + 20 * stride + 8, stride, subEdge));

        static void Scalar(byte* p, int across, int along, int count, bool macroblock, int edge, int interior, int hev)
        {
            if (macroblock)
            {
                Vp8DecLoopFilter.MacroblockEdge(p, across, along, count, edge, interior, hev);
            }
            else
            {
                Vp8DecLoopFilter.SubblockEdge(p, across, along, count, edge, interior, hev);
            }
        }

        static void Compare(byte[] plane, Filter vector, Filter scalar)
        {
            var a = (byte[])plane.Clone();
            var b = (byte[])plane.Clone();
            fixed (byte* pa = a, pb = b)
            {
                vector(pa);
                scalar(pb);
            }

            Assert.Equal(b, a);
        }
    }

    private delegate void Filter(byte* plane);

    // ------------------------------------------------------------------ frames

    [Fact]
    public void SolidFrameDecodesToItsColourEverywhere()
    {
        // 40 × 24: three macroblocks across, two down, cropped.
        var vp8 = SolidVp8(40, 24, yToken: 8 * 60, uToken: 2 * -30, vToken: 2 * 40);
        using var image = Image.Load(Riff(Chunk("VP8 ", vp8)));
        Assert.Equal(40, image.Width);
        Assert.Equal(24, image.Height);
        Assert.Equal(PixelFormat.Rgb8, image.Format);
        var pixels = Pixels(image);
        Assert.All(pixels, p => Assert.Equal(pixels[0], p));

        // Y = 188, U = 98, V = 168 through BT.601 with limited range.
        var (r, g, b) = Bt601(188, 98, 168);
        Assert.InRange(pixels[0].R, r - 1, r + 1);
        Assert.InRange(pixels[0].G, g - 1, g + 1);
        Assert.InRange(pixels[0].B, b - 1, b + 1);
    }

    private static (int R, int G, int B) Bt601(int y, int u, int v)
    {
        var l = (y - 16) * 255.0 / 219;
        var cb = (u - 128) * 255.0 / 224;
        var cr = (v - 128) * 255.0 / 224;
        static int C(double x) => (int)Math.Clamp(Math.Floor(x + 0.5), 0, 255);
        return (C(l + 1.402 * cr), C(l - 1.772 * 0.114 / 0.587 * cb - 1.402 * 0.299 / 0.587 * cr), C(l + 1.772 * cb));
    }

    [Fact]
    public void LargeTokensAndTheLoopFilterKeepAFlatFrameFlat()
    {
        // Every token category, through a frame with the loop filter on.
        foreach (var token in new[] { 1, 2, 3, 4, 5, 6, 7, 10, 11, 18, 19, 34, 35, 66, 67, 500, 2000 })
        {
            var vp8 = SolidVp8(33, 17, yToken: token, uToken: -token, vToken: token / 2, filterLevel: 20);
            using var image = Image.Load(Riff(Chunk("VP8 ", vp8)));
            var pixels = Pixels(image);
            Assert.All(pixels, p => Assert.Equal(pixels[0], p));
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void TokenPartitionsAreFoundByTheirSizes(int log2Partitions)
    {
        var single = SolidVp8(70, 50, 8 * 25, 12, -8);
        var split = SolidVp8(70, 50, 8 * 25, 12, -8, log2Partitions: log2Partitions);
        using var a = Image.Load(Riff(Chunk("VP8 ", single)));
        using var b = Image.Load(Riff(Chunk("VP8 ", split)));
        Assert.Equal(Pixels(a), Pixels(b));
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 1)]
    [InlineData(17, 3)]
    [InlineData(3, 33)]
    public void TinyAndOddSizesDecode(int width, int height)
    {
        var vp8 = SolidVp8(width, height, 8 * -20, 30, 10);
        using var image = Image.Load(Riff(Chunk("VP8 ", vp8)));
        Assert.Equal((width, height), (image.Width, image.Height));
        var pixels = Pixels(image);
        Assert.All(pixels, p => Assert.Equal(pixels[0], p));
        Assert.Equal(SolidColor(SolidVp8(32, 32, 8 * -20, 30, 10)), pixels[0]);
    }

    // ------------------------------------------------------------------ container

    [Fact]
    public void SimpleAndExtendedLayoutsDecodeAlike()
    {
        var vp8 = SolidVp8(20, 20, 8 * 30, 0, 0);
        using var simple = Image.Load(Riff(Chunk("VP8 ", vp8)));

        // Extended, with unknown chunks of odd size before and after the image.
        var file = Riff(Vp8X(0, 20, 20), Chunk("ABCD", [1, 2, 3]), Chunk("VP8 ", vp8), Chunk("WXYZ", [9]));
        using var extended = Image.Load(file);
        Assert.Equal(PixelFormat.Rgb8, extended.Format);
        Assert.Equal(Pixels(simple), Pixels(extended));
        Assert.Equal(ImageFormats.Webp, Image.DetectFormat(file));
    }

    [Fact]
    public void AnOddSizedImageChunkIsPadded()
    {
        var vp8 = SolidVp8(16, 16, 8 * 10, 0, 0);
        if (vp8.Length % 2 == 0)
        {
            vp8 = [.. vp8, 0]; // trailing data inside the frame is ignored by the decoder
        }

        var file = Riff(Vp8X(0x08, 16, 16), Chunk("VP8 ", vp8), Chunk("EXIF", [(byte)'I', (byte)'I', 42, 0]));
        Assert.Equal(0, file[12 + 18 + 8 + vp8.Length]); // the pad byte
        Assert.Equal((byte)'E', file[12 + 18 + 8 + vp8.Length + 1]);
        using var image = Image.Load(file);
        Assert.Equal([(byte)'I', (byte)'I', 42, 0], image.Metadata.Exif);
    }

    [Fact]
    public void MetadataChunksBecomeMetadata()
    {
        var vp8 = SolidVp8(16, 16, 0, 0, 0);
        var icc = Enumerable.Range(0, 131).Select(i => (byte)i).ToArray();
        byte[] tiff = [(byte)'M', (byte)'M', 0, 42, 0, 0, 0, 8];
        var xmp = Encoding.UTF8.GetBytes("<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"/>");
        var file = Riff(Vp8X(0x20 | 0x08 | 0x04, 16, 16), Chunk("ICCP", icc), Chunk("VP8 ", vp8), Chunk("EXIF", [.. "Exif\0\0"u8, .. tiff]), Chunk("XMP ", xmp));

        using var image = Image.Load(file);
        Assert.Equal(icc, image.Metadata.Icc);
        Assert.Equal(tiff, image.Metadata.Exif); // the APP1-style prefix is dropped
        Assert.Equal(xmp, image.Metadata.Xmp);
        Assert.Equal(ImageFormats.Webp, image.Metadata.SourceFormat);

        var info = Image.Identify(file);
        Assert.Equal((16, 16), (info.Width, info.Height));
        Assert.Equal(PixelFormat.Rgb8, info.PixelFormat);
        Assert.Equal(icc, info.Metadata.Icc);
        Assert.Equal(tiff, info.Metadata.Exif);
        Assert.Equal(xmp, info.Metadata.Xmp);

        using var bare = Image.Load(file, new LoadOptions { SkipMetadata = true });
        Assert.Null(bare.Metadata.Icc);
        Assert.Null(bare.Metadata.Exif);
        Assert.Null(bare.Metadata.Xmp);
    }

    [Fact]
    public void TruncatedImageDataFollowsTheIntegrityMode()
    {
        var vp8 = SolidVp8(64, 64, 8 * 20, 6, -6);
        var file = Riff(Chunk("VP8 ", vp8));
        var cut = file[..(file.Length - vp8.Length / 2)]; // inside the first partition

        Assert.Throws<InvalidImageContentException>(() => Image.Load(cut, new LoadOptions { Integrity = DecodeIntegrity.Strict }));
        Assert.Throws<InvalidImageContentException>(() => Image.Load(cut));
        using var partial = Image.Load(cut, new LoadOptions { Integrity = DecodeIntegrity.TolerateImageData });
        Assert.Equal((64, 64), (partial.Width, partial.Height));
    }

    [Fact]
    public void TruncatedMetadataFollowsTheIntegrityMode()
    {
        var vp8 = SolidVp8(16, 16, 0, 0, 0);
        var file = Riff(Vp8X(0x04, 16, 16), Chunk("VP8 ", vp8), Chunk("XMP ", new byte[100]));
        var cut = file[..^40];

        Assert.Throws<InvalidImageContentException>(() => Image.Load(cut, new LoadOptions { Integrity = DecodeIntegrity.Strict }));
        using var image = Image.Load(cut);
        Assert.Null(image.Metadata.Xmp);
        using var whole = Image.Load(Riff(Chunk("VP8 ", vp8)));
        Assert.Equal(Pixels(whole), Pixels(image));
    }

    [Fact]
    public void NotAWebpFileIsRefused()
    {
        Assert.Throws<InvalidImageContentException>(() => WebpDecoder.Default.Decode(new byte[] { 1, 2, 3 }));
        Assert.Throws<InvalidImageContentException>(() => Image.Load(Riff(Chunk("ALPH", [0]))));
    }

    // ------------------------------------------------------------------ alpha

    /// <summary>A small alpha plane and its residues under each filter, worked out by hand from RFC 9649.</summary>
    public static TheoryData<int, byte[]> HandFilteredAlpha() => new()
    {
        // 3 × 2: [10 20 30 / 40 60 255]
        { 0, [10, 20, 30, 40, 60, 255] },
        { 1, [10, 10, 10, 30, 20, 195] },                // left; first column from above
        { 2, [10, 10, 10, 30, 40, 225] },                // above; first row from the left
        { 3, [10, 10, 10, 30, 10, 185] },                // clip(left + above - above-left)
    };

    [Theory]
    [MemberData(nameof(HandFilteredAlpha))]
    public void AlphaFiltersAreUndoneAsSpecified(int filter, byte[] residue)
    {
        byte[] alpha = [10, 20, 30, 40, 60, 255];
        var undone = (byte[])residue.Clone();
        WebpAlpha.Unfilter(undone, 3, 2, filter);
        Assert.Equal(alpha, undone);

        var filtered = new byte[6];
        WebpAlpha.Filter(alpha, filtered, 3, 2, filter);
        Assert.Equal(residue, filtered);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void RawAlphaChunkGivesAnRgbaImage(int filter)
    {
        const int w = 37, h = 21;
        var alpha = new byte[w * h];
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                alpha[y * w + x] = (byte)((x * 7 + y * 13) ^ (x * y));
            }
        }

        var residue = new byte[alpha.Length];
        WebpAlpha.Filter(alpha, residue, w, h, filter);
        var vp8 = SolidVp8(w, h, 8 * 40, 10, 20);
        var file = Riff(Vp8X(0x10, w, h), RawAlpha(filter, residue), Chunk("VP8 ", vp8));

        using var image = Image.Load(file);
        Assert.Equal(PixelFormat.Rgba8, image.Format);
        Assert.Equal(PixelFormat.Rgba8, Image.Identify(file).PixelFormat);
        var pixels = Pixels(image);
        var color = SolidColor(vp8);
        for (var i = 0; i < pixels.Length; i++)
        {
            Assert.Equal(color with { A = alpha[i] }, pixels[i]);
        }
    }

    [Fact]
    public void ChosenAlphaFilterLeavesTheSmallestResidues()
    {
        // A vertical ramp repeats down each column: the vertical filter leaves nothing.
        const int w = 16, h = 16;
        var alpha = new byte[w * h];
        for (var i = 0; i < alpha.Length; i++)
        {
            alpha[i] = (byte)((i % w) * 37);
        }

        Assert.Equal(WebpAlpha.FilterVertical, WebpAlpha.ChooseFilter(alpha, w, h));
    }

    // ------------------------------------------------------------------ animation

    private static (byte[] File, Rgba8[] Colors) Animation(bool firstDisposes, bool secondBlends, bool secondDisposes, byte[]? alphaOfSecond)
    {
        // Canvas 32 × 24. Frame 0: the whole canvas, opaque. Frame 1: 16 × 12 at (8, 6). Frame 2: 8 × 8 at (20, 10), opaque, blended.
        var vp8A = SolidVp8(32, 24, 8 * 50, 20, -20);
        var vp8B = SolidVp8(16, 12, 8 * -40, -30, 30);
        var vp8C = SolidVp8(8, 8, 8 * 10, 40, 40);
        var second = alphaOfSecond is null
            ? Anmf(8, 6, 16, 12, 70, secondBlends, secondDisposes, Chunk("VP8 ", vp8B))
            : Anmf(8, 6, 16, 12, 70, secondBlends, secondDisposes, RawAlpha(0, alphaOfSecond), Chunk("VP8 ", vp8B), Chunk("UNKN", [1, 2, 3]));
        var file = Riff(
            Vp8X((byte)(0x02 | (alphaOfSecond is null ? 0 : 0x10)), 32, 24),
            Anim(b: 30, g: 20, r: 10, a: 255, loops: 3),
            Anmf(0, 0, 32, 24, 40, blend: false, dispose: firstDisposes, Chunk("VP8 ", vp8A)),
            second,
            Anmf(20, 10, 8, 8, 100, blend: true, dispose: false, Chunk("VP8 ", vp8C)));
        return (file, [SolidColor(vp8A), SolidColor(vp8B), SolidColor(vp8C)]);
    }

    /// <summary>RFC 9649 section 2.7.2 for this animation, written plainly with doubles.</summary>
    private static Rgba8[][] Compose(Rgba8[] colors, Rgba8 background, bool firstDisposes, bool secondBlends, bool secondDisposes, byte[]? alphaOfSecond)
    {
        var canvas = Enumerable.Repeat(background, 32 * 24).ToArray();
        var frames = new List<Rgba8[]>();
        (int X, int Y, int W, int H, bool Blend, bool Dispose)[] placements =
        [
            (0, 0, 32, 24, false, firstDisposes),
            (8, 6, 16, 12, secondBlends, secondDisposes),
            (20, 10, 8, 8, true, false),
        ];

        for (var f = 0; f < 3; f++)
        {
            if (f > 0 && placements[f - 1].Dispose)
            {
                var d = placements[f - 1];
                for (var y = d.Y; y < d.Y + d.H; y++)
                {
                    for (var x = d.X; x < d.X + d.W; x++)
                    {
                        canvas[y * 32 + x] = background;
                    }
                }
            }

            var p = placements[f];
            for (var y = 0; y < p.H; y++)
            {
                for (var x = 0; x < p.W; x++)
                {
                    var src = colors[f];
                    if (f == 1 && alphaOfSecond is not null)
                    {
                        src = src with { A = alphaOfSecond[y * p.W + x] };
                    }

                    ref var dst = ref canvas[(p.Y + y) * 32 + p.X + x];
                    if (!p.Blend)
                    {
                        dst = src;
                        continue;
                    }

                    var sa = src.A / 255.0;
                    var da = dst.A / 255.0 * (1 - sa);
                    var a = sa + da;
                    static byte C(double v) => (byte)Math.Clamp(Math.Floor(v + 0.5), 0, 255);
                    dst = a == 0
                        ? default
                        : new Rgba8(C((src.R * sa + dst.R * da) / a), C((src.G * sa + dst.G * da) / a), C((src.B * sa + dst.B * da) / a), C(a * 255));
                }
            }

            frames.Add((Rgba8[])canvas.Clone());
        }

        return [.. frames];
    }

    public static TheoryData<bool, bool, bool, bool> AnimationCases()
    {
        var data = new TheoryData<bool, bool, bool, bool>();
        foreach (var firstDisposes in new[] { false, true })
        {
            foreach (var blend in new[] { false, true })
            {
                foreach (var dispose in new[] { false, true })
                {
                    foreach (var alpha in new[] { false, true })
                    {
                        data.Add(firstDisposes, blend, dispose, alpha);
                    }
                }
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(AnimationCases))]
    public void AnimationFramesAreComposedOnTheCanvas(bool firstDisposes, bool secondBlends, bool secondDisposes, bool withAlpha)
    {
        byte[]? alpha = null;
        if (withAlpha)
        {
            // Transparent, half and opaque stripes.
            alpha = new byte[16 * 12];
            for (var i = 0; i < alpha.Length; i++)
            {
                alpha[i] = (i % 16) switch { < 5 => 0, < 11 => 128, _ => 255 };
            }
        }

        var (file, colors) = Animation(firstDisposes, secondBlends, secondDisposes, alpha);
        foreach (var background in new[] { WebpBackground.Transparent, WebpBackground.AnimationColor })
        {
            using var image = new WebpDecoder { Background = background }.Decode(file);
            Assert.Equal(3, image.Frames.Count);
            Assert.Equal(PixelFormat.Rgba8, image.Format);
            var fill = background == WebpBackground.AnimationColor ? new Rgba8(10, 20, 30, 255) : default;
            var expected = Compose(colors, fill, firstDisposes, secondBlends, secondDisposes, alpha);
            for (var f = 0; f < 3; f++)
            {
                var actual = Pixels(image, f);
                for (var i = 0; i < actual.Length; i++)
                {
                    var e = expected[f][i];
                    var a = actual[i];
                    Assert.True(
                        Math.Abs(e.R - a.R) <= 1 && Math.Abs(e.G - a.G) <= 1 && Math.Abs(e.B - a.B) <= 1 && Math.Abs(e.A - a.A) <= 1,
                        $"{background}, frame {f}, pixel ({i % 32}, {i / 32}): expected {e}, got {a}");
                }
            }

            var meta = image.Frames[1].Metadata;
            Assert.Equal(TimeSpan.FromMilliseconds(70), meta.Duration);
            Assert.Equal(secondBlends ? FrameBlendMode.Over : FrameBlendMode.Source, meta.BlendMode);
            Assert.Equal(secondDisposes ? FrameDisposal.Background : FrameDisposal.None, meta.Disposal);
            Assert.Equal(new Processing.Rectangle(8, 6, 16, 12), meta.EncodedBounds);
            Assert.Equal(3, image.Metadata.LoopCount);
            Assert.Equal(new Rgba8(10, 20, 30, 255), image.Metadata.BackgroundColor);
        }
    }

    [Fact]
    public void IdentifyCountsFramesAndReadsTheAnimationHeader()
    {
        var (file, _) = Animation(false, true, false, null);
        var info = Image.Identify(file);
        Assert.Equal(3, info.FrameCount);
        Assert.Equal((32, 24), (info.Width, info.Height));
        Assert.Equal(PixelFormat.Rgba8, info.PixelFormat);
        Assert.Equal(3, info.Metadata.LoopCount);
        Assert.Equal(new Rgba8(10, 20, 30, 255), info.Metadata.BackgroundColor);

        using var two = Image.Load(file, new LoadOptions { MaxFrames = 2 });
        Assert.Equal(2, two.Frames.Count);
    }

    [Fact]
    public void FrameOutsideTheCanvasIsClippedOrRefused()
    {
        var vp8 = SolidVp8(16, 16, 0, 0, 0);
        var file = Riff(Vp8X(0x02, 20, 20), Anim(0, 0, 0, 0, 0), Anmf(10, 10, 16, 16, 10, false, false, Chunk("VP8 ", vp8)));
        Assert.Throws<InvalidImageContentException>(() => Image.Load(file, new LoadOptions { Integrity = DecodeIntegrity.Strict }));
        using var image = Image.Load(file);
        var pixels = Pixels(image);
        Assert.Equal(default, pixels[0]);
        Assert.Equal(255, pixels[19 * 20 + 19].A);
    }

    // ------------------------------------------------------------------ corpus

    [Fact]
    public void LossyCorpusPhotoMatchesTheReferenceClosely()
    {
        var set = CorpusReferenceSet.TryLoad(BenchEnvironment.Corpus.Folder);
        var reference = set?.Files.FirstOrDefault(f => f.Name == "photo-12mp-lossy.webp");
        Assert.SkipWhen(reference?.PixelFile is null, "The corpus references have not been generated.");
        using var image = Image.Load(BenchEnvironment.Corpus.Read("photo-12mp-lossy.webp"));
        Assert.Equal(PixelFormat.Rgb8, image.Format);
        var actual = new byte[image.Width * image.Height * 4];
        image.CopyPixels(actual, ExchangeFormat.Rgba8);
        var expected = File.ReadAllBytes(Path.Combine(BenchEnvironment.Corpus.Folder, reference!.PixelFile!));
        long sum = 0;
        var max = 0;
        for (var i = 0; i < actual.Length; i++)
        {
            var d = Math.Abs(actual[i] - expected[i]);
            sum += d;
            max = Math.Max(max, d);
        }

        // The same prediction, transforms and loop filter; only the colour conversion rounds differently.
        Assert.True((double)sum / actual.Length < 0.02 && max <= 2, $"mean {(double)sum / actual.Length:0.0000}, max {max}");
    }

    [Fact]
    public void CorpusFilesIdentify()
    {
        Assert.SkipUnless(File.Exists(Path.Combine(BenchEnvironment.Corpus.Folder, "anim-vga-20f.webp")), "The corpus has not been generated.");
        var animation = Image.Identify(BenchEnvironment.Corpus.Read("anim-vga-20f.webp"));
        Assert.Equal((640, 480, 20), (animation.Width, animation.Height, animation.FrameCount));
        Assert.Equal(PixelFormat.Rgba8, animation.PixelFormat);
        var lossy = Image.Identify(BenchEnvironment.Corpus.Read("photo-12mp-lossy.webp"));
        Assert.Equal((4000, 3000, PixelFormat.Rgb8), (lossy.Width, lossy.Height, lossy.PixelFormat));
        var lossless = Image.Identify(BenchEnvironment.Corpus.Read("photo-12mp-lossless.webp"));
        Assert.Equal((4000, 3000), (lossless.Width, lossless.Height));
    }

    // ------------------------------------------------------------------ encoder and muxer (skip until the bitstream encoders are merged)

    private static byte[] Encode(Image image, WebpEncoder encoder)
    {
        using var stream = new MemoryStream();
        try
        {
            image.Save(stream, encoder);
        }
        catch (NotImplementedException e)
        {
            Assert.Skip($"encoder not merged: {e.Message}");
        }

        return stream.ToArray();
    }

    private static List<string> ChunkIds(byte[] file)
    {
        var ids = new List<string>();
        for (var offset = 12; offset + 8 <= file.Length;)
        {
            ids.Add(Encoding.ASCII.GetString(file, offset, 4));
            var size = (int)BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan(offset + 4));
            offset += 8 + size + (size & 1);
        }

        return ids;
    }

    private static Image Gradient(int width, int height, bool alpha)
    {
        var image = Image.Create(width, height, alpha ? PixelFormat.Rgba8 : PixelFormat.Rgb8);
        var bytes = alpha ? 4 : 3;
        for (var y = 0; y < height; y++)
        {
            var row = image.Frames.Root.GetRow(y);
            for (var x = 0; x < width; x++)
            {
                row[x * bytes] = (byte)(x * 255 / width);
                row[x * bytes + 1] = (byte)(y * 255 / height);
                row[x * bytes + 2] = (byte)((x + y) * 2);
                if (alpha)
                {
                    row[x * bytes + 3] = (byte)(x < width / 2 ? 255 : y * 255 / height);
                }
            }
        }

        return image;
    }

    [Fact]
    public void LossyStillIsASimpleFile()
    {
        using var image = Gradient(64, 48, alpha: false);
        var file = Encode(image, new WebpEncoder { Quality = 90 });
        Assert.Equal(["VP8 "], ChunkIds(file));
        using var decoded = Image.Load(file);
        Assert.Equal((64, 48, PixelFormat.Rgb8), (decoded.Width, decoded.Height, decoded.Format));
    }

    [Theory]
    [InlineData(WebpAlphaCompression.Lossless, WebpAlphaFilter.Adaptive)]
    [InlineData(WebpAlphaCompression.None, WebpAlphaFilter.Gradient)]
    public void LossyAlphaGoesIntoAnAlphaChunkExactly(WebpAlphaCompression compression, WebpAlphaFilter filter)
    {
        using var image = Gradient(64, 48, alpha: true);
        var file = Encode(image, new WebpEncoder { AlphaCompression = compression, AlphaFilter = filter });
        Assert.Equal(["VP8X", "ALPH", "VP8 "], ChunkIds(file));
        using var decoded = Image.Load(file);
        var expected = Pixels(image);
        var actual = Pixels(decoded);
        Assert.Equal(expected.Select(p => p.A), actual.Select(p => p.A));
    }

    [Fact]
    public void LosslessRoundTripsExactly()
    {
        using var image = Gradient(64, 48, alpha: true);
        var file = Encode(image, new WebpEncoder { Lossless = true, Exact = true });
        Assert.Equal(["VP8L"], ChunkIds(file));
        using var decoded = Image.Load(file);
        Assert.Equal(Pixels(image), Pixels(decoded));
    }

    [Fact]
    public void MetadataIsWrittenInTheSpecifiedOrder()
    {
        using var image = Gradient(32, 32, alpha: false);
        image.Metadata.Icc = [1, 2, 3];
        image.Metadata.Exif = [(byte)'I', (byte)'I', 42, 0, 8, 0, 0, 0];
        image.Metadata.Xmp = Encoding.UTF8.GetBytes("<x/>");
        var file = Encode(image, new WebpEncoder());
        Assert.Equal(["VP8X", "ICCP", "VP8 ", "EXIF", "XMP "], ChunkIds(file));
        Assert.Equal(0x20 | 0x08 | 0x04, file[20]);
        using var decoded = Image.Load(file);
        Assert.Equal(image.Metadata.Icc, decoded.Metadata.Icc);
        Assert.Equal(image.Metadata.Exif, decoded.Metadata.Exif);
        Assert.Equal(image.Metadata.Xmp, decoded.Metadata.Xmp);

        var bare = Encode(image, new WebpEncoder { SkipMetadata = true });
        Assert.Equal(["VP8 "], ChunkIds(bare));
    }

    [Fact]
    public void AnimationStoresChangedRectanglesAndRoundTrips()
    {
        using var image = Image.Create(40, 30, PixelFormat.Rgba8, new RgbaF(0.2f, 0.4f, 0.6f, 1));
        image.Metadata.LoopCount = 2;
        for (var f = 1; f < 4; f++)
        {
            var frame = image.Frames.AddCopyOf(f - 1);
            frame.Metadata.Duration = TimeSpan.FromMilliseconds(50 * f);
            for (var y = 5 + f; y < 12 + f; y++)
            {
                var row = frame.GetRow<Rgba8>(y);
                for (var x = 3 * f; x < 3 * f + 9; x++)
                {
                    row[x] = f == 3 && x % 2 == 0 ? default : new Rgba8((byte)(60 * f), 0, 0, 255);
                }
            }
        }

        var file = Encode(image, new WebpEncoder { Lossless = true });
        Assert.Equal(["VP8X", "ANIM", "ANMF", "ANMF", "ANMF", "ANMF"], ChunkIds(file));
        using var decoded = Image.Load(file);
        Assert.Equal(4, decoded.Frames.Count);
        Assert.Equal(2, decoded.Metadata.LoopCount);
        for (var f = 0; f < 4; f++)
        {
            Assert.Equal(Pixels(image, f), Pixels(decoded, f));
            var bounds = decoded.Frames[f].Metadata.EncodedBounds!.Value;
            Assert.True(f == 0 || bounds.Width < 40, $"frame {f} stores {bounds}");
            Assert.Equal(0, bounds.X % 2);
            Assert.Equal(0, bounds.Y % 2);
        }

        Assert.Equal(TimeSpan.FromMilliseconds(100), decoded.Frames[2].Metadata.Duration);
    }
}
