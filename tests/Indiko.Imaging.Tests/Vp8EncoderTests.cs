// The test-only boolean decoder below follows RFC 6386 "VP8 Data Format and Decoding Guide"
// (IETF, 2011), section 7.3 and bool_decoder.h of its reference decoder (section 20). Copyright (c)
// 2010, 2011, Google Inc.; the code components of the RFC are under the Revised BSD licence (IETF
// Trust). See NOTICE.

using System.Buffers.Binary;
using System.Diagnostics;
using Indiko.Imaging.Benchmarks;
using Indiko.Imaging.Formats.Webp.Lossy;

namespace Indiko.Imaging.Tests;

/// <summary>
/// The VP8 lossy encoder (RFC 6386) piece by piece: header fields, transforms, predictors, the
/// boolean and token coders, determinism and option checks. That whole files decode is shown by
/// the corpus tool's crosscheck against the established decoder.
/// </summary>
public sealed unsafe class Vp8EncoderTests(ITestOutputHelper output)
{
    private static Vp8EncodeOptions Options(float quality = 75, int method = 4, int passes = 1, int sns = 50, int filter = 60, int sharpness = 0, int segments = 4) =>
        new(quality, method, passes, sns, filter, sharpness, segments);

    /// <summary>A deterministic test picture: gradients, a hard edge, a fine texture and a flat area.</summary>
    private static byte[] Picture(int width, int height, int seed = 1)
    {
        var random = new Random(seed);
        var rgba = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var i = (y * width + x) * 4;
                var texture = (x / 3 + y / 2) % 2 == 0 ? 40 : 0;
                var edge = x > width / 2 ? 90 : 0;
                var flat = y > height * 3 / 4;
                rgba[i] = (byte)(flat ? 120 : Math.Clamp(x * 255 / Math.Max(1, width - 1) / 2 + texture + random.Next(8), 0, 255));
                rgba[i + 1] = (byte)(flat ? 140 : Math.Clamp(y * 255 / Math.Max(1, height - 1) / 2 + edge + random.Next(8), 0, 255));
                rgba[i + 2] = (byte)(flat ? 160 : Math.Clamp(128 + edge - texture + random.Next(8), 0, 255));
                rgba[i + 3] = (byte)random.Next(256); // ignored
            }
        }

        return rgba;
    }

    private static byte[] Encode(byte[] rgba, int width, int height, Vp8EncodeOptions options, int threads = 4) =>
        Vp8Encoder.Encode(rgba, width, height, width * 4, options, new ImagingConfiguration { MaxDegreeOfParallelism = threads });

    // ---------------------------------------------------------------------------------------
    // A boolean decoder, for the tests only (RFC 6386, 7.3).

    private sealed class BoolDecoder
    {
        private readonly byte[] _data;
        private int _position;
        private uint _value;
        private uint _range = 255;
        private int _bitCount;

        public BoolDecoder(ReadOnlySpan<byte> data)
        {
            _data = data.ToArray();
            _value = (uint)((Next() << 8) | Next());
        }

        private int Next() => _position < _data.Length ? _data[_position++] : 0;

        public int Read(int probability)
        {
            var split = 1 + (((_range - 1) * (uint)probability) >> 8);
            var bigSplit = split << 8;
            int bit;
            if (_value >= bigSplit)
            {
                bit = 1;
                _range -= split;
                _value -= bigSplit;
            }
            else
            {
                bit = 0;
                _range = split;
            }

            while (_range < 128)
            {
                _value <<= 1;
                _range <<= 1;
                if (++_bitCount == 8)
                {
                    _bitCount = 0;
                    _value |= (uint)Next();
                }
            }

            return bit;
        }

        public int Literal(int bits)
        {
            var v = 0;
            for (var i = 0; i < bits; i++)
            {
                v = (v << 1) | Read(128);
            }

            return v;
        }

        public int OptionalSigned(int bits)
        {
            if (Read(128) == 0)
            {
                return 0;
            }

            var magnitude = Literal(bits);
            return Read(128) == 1 ? -magnitude : magnitude;
        }
    }

    // ---------------------------------------------------------------------------------------
    // Frame header.

    [Fact]
    public void TheFrameTagStartCodeAndSizesAreAKeyFrames()
    {
        var data = Encode(Picture(37, 21), 37, 21, Options(sns: 0, sharpness: 5, segments: 1));
        var tag = data[0] | (data[1] << 8) | (data[2] << 16);
        Assert.Equal(0, tag & 1);         // key frame
        Assert.Equal(0, (tag >> 1) & 7);  // version 0: the normal loop filter and six-tap filters
        Assert.Equal(1, (tag >> 4) & 1);  // shown
        var firstPartition = tag >> 5;
        Assert.True(10 + firstPartition < data.Length);
        Assert.Equal(new byte[] { 0x9D, 0x01, 0x2A }, data[3..6]);
        Assert.Equal(37, BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(6))); // no scaling bits
        Assert.Equal(21, BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(8)));
    }

    [Fact]
    public void TheFirstPartitionHeaderCarriesTheOptions()
    {
        var data = Encode(Picture(64, 48), 64, 48, Options(quality: 75, sns: 0, filter: 60, sharpness: 5, segments: 1));
        var firstPartition = (data[0] | (data[1] << 8) | (data[2] << 16)) >> 5;
        var d = new BoolDecoder(data.AsSpan(10, firstPartition));
        Assert.Equal(0, d.Literal(1)); // colour space
        Assert.Equal(0, d.Literal(1)); // clamping required
        Assert.Equal(0, d.Literal(1)); // no segmentation with one segment
        Assert.Equal(0, d.Literal(1)); // normal filter
        var quant = Vp8EncAnalysis.QualityToQuant(75);
        Assert.Equal((int)Math.Round(0.6 * 0.4 * Vp8EncTables.AcQuant[quant]), d.Literal(6));
        Assert.Equal(5, d.Literal(3)); // sharpness
        Assert.Equal(0, d.Literal(1)); // no mode or reference filter deltas
        Assert.Equal(0, d.Literal(2)); // one token partition
        Assert.Equal(quant, d.Literal(7));
        Assert.Equal(0, d.OptionalSigned(4)); // y dc
        Assert.Equal(0, d.OptionalSigned(4)); // y2 dc
        Assert.Equal(0, d.OptionalSigned(4)); // y2 ac
        Assert.Equal(Vp8EncAnalysis.UvQuantDelta, d.OptionalSigned(4)); // uv dc
        Assert.Equal(Vp8EncAnalysis.UvQuantDelta, d.OptionalSigned(4)); // uv ac
        Assert.Equal(1, d.Literal(1)); // refresh entropy probabilities
    }

    [Fact]
    public void SpatialNoiseShapingWritesAbsoluteSegmentQuantisers()
    {
        // Left half flat, right half busy: two activity classes at least.
        const int W = 128, H = 64;
        var rgba = Picture(W, H);
        for (var y = 0; y < H; y++)
        {
            for (var x = 0; x < W / 2; x++)
            {
                rgba.AsSpan((y * W + x) * 4, 3).Fill(100);
            }
        }

        var data = Encode(rgba, W, H, Options(sns: 100, segments: 4));
        var firstPartition = (data[0] | (data[1] << 8) | (data[2] << 16)) >> 5;
        var d = new BoolDecoder(data.AsSpan(10, firstPartition));
        d.Literal(2);
        Assert.Equal(1, d.Literal(1)); // segmentation enabled
        Assert.Equal(1, d.Literal(1)); // map updated
        Assert.Equal(1, d.Literal(1)); // data updated
        Assert.Equal(1, d.Literal(1)); // absolute values
        var quants = new int[4];
        for (var s = 0; s < 4; s++)
        {
            quants[s] = d.OptionalSigned(7);
        }

        Assert.All(quants, q => Assert.InRange(q, 0, 127));
        Assert.True(quants.Distinct().Count() >= 2, "a flat and a busy region share one quantiser");
        var baseQuant = Vp8EncAnalysis.QualityToQuant(75);
        Assert.Contains(quants, q => q < baseQuant);
        Assert.Contains(quants, q => q > baseQuant);
    }

    // ---------------------------------------------------------------------------------------
    // Transforms.

    [Fact]
    public void TheForwardAndInverseDctReturnTheResidual()
    {
        var random = new Random(7);
        var src = stackalloc byte[16];
        var pred = stackalloc byte[16];
        var rec = stackalloc byte[16];
        var coeffs = stackalloc short[16];
        int exact = 0, total = 0, worst = 0;
        for (var trial = 0; trial < 20000; trial++)
        {
            for (var i = 0; i < 16; i++)
            {
                src[i] = (byte)random.Next(256);
                pred[i] = (byte)random.Next(256);
            }

            Vp8EncDsp.ForwardTransform(src, 4, pred, 4, coeffs);
            Vp8EncDsp.InverseTransformAdd(coeffs, pred, 4, rec, 4);
            for (var i = 0; i < 16; i++)
            {
                var e = Math.Abs(rec[i] - src[i]);
                worst = Math.Max(worst, e);
                exact += e == 0 ? 1 : 0;
                total++;
            }
        }

        Assert.True(worst <= 1, $"worst error {worst}");
        Assert.True(exact > total * 0.9, $"{exact} of {total} exact"); // the inverse floors its products
    }

    [Fact]
    public void TheVectorTransformsMatchThePortableOnes()
    {
        var random = new Random(11);
        var src = stackalloc byte[16];
        var pred = stackalloc byte[16];
        var a = stackalloc short[16];
        var b = stackalloc short[16];
        var ra = stackalloc byte[16];
        var rb = stackalloc byte[16];
        for (var trial = 0; trial < 20000; trial++)
        {
            for (var i = 0; i < 16; i++)
            {
                src[i] = (byte)random.Next(256);
                pred[i] = (byte)random.Next(256);
            }

            Vp8EncDsp.ForwardTransform(src, 4, pred, 4, a);
            Vp8EncDsp.ForwardTransformScalar(src, 4, pred, 4, b);
            Assert.True(new Span<short>(a, 16).SequenceEqual(new Span<short>(b, 16)));

            // Dequantised coefficients as the encoder produces them: up to a DC of 255·16/2.
            for (var i = 0; i < 16; i++)
            {
                a[i] = (short)random.Next(-2100, 2101);
            }

            Vp8EncDsp.InverseTransformAdd(a, pred, 4, ra, 4);
            Vp8EncDsp.InverseTransformAddScalar(a, pred, 4, rb, 4);
            Assert.True(new Span<byte>(ra, 16).SequenceEqual(new Span<byte>(rb, 16)));
        }
    }

    [Fact]
    public void TheInverseDctOfADcOnlyBlockIsFlat()
    {
        // RFC 6386, 14.4: a DC of 8·v adds v to every pixel.
        var coeffs = stackalloc short[16];
        var pred = stackalloc byte[16];
        var rec = stackalloc byte[16];
        coeffs[0] = 40;
        new Span<byte>(pred, 16).Fill(100);
        Vp8EncDsp.InverseTransformAdd(coeffs, pred, 4, rec, 4);
        Assert.All(new Span<byte>(rec, 16).ToArray(), v => Assert.Equal(105, v));
    }

    [Fact]
    public void TheWalshHadamardTransformIsExactForEvenSums()
    {
        var random = new Random(3);
        var input = stackalloc short[16];
        var y2 = stackalloc short[16];
        var back = stackalloc short[16];
        for (var trial = 0; trial < 20000; trial++)
        {
            var sum = 0;
            for (var i = 0; i < 16; i++)
            {
                input[i] = (short)random.Next(-2040, 2041);
                sum += input[i];
            }

            Vp8EncDsp.ForwardWht(input, y2);
            Vp8EncDsp.InverseWht(y2, back);
            for (var i = 0; i < 16; i++)
            {
                var e = Math.Abs(back[i] - input[i]);
                if ((sum & 1) == 0)
                {
                    Assert.Equal(0, e);
                }
                else
                {
                    Assert.True(e <= 1);
                }
            }
        }
    }

    [Fact]
    public void TheInverseWalshHadamardTransformMatchesTheSpecification()
    {
        // RFC 6386, 14.3: a lone DC of 16 gives (16 + 3) >> 3 = 2 everywhere; a lone first AC
        // splits the columns into halves of opposite sign.
        var input = stackalloc short[16];
        var output = stackalloc short[16];
        input[0] = 16;
        Vp8EncDsp.InverseWht(input, output);
        Assert.All(new Span<short>(output, 16).ToArray(), v => Assert.Equal(2, v));

        new Span<short>(input, 16).Clear();
        input[1] = 16;
        Vp8EncDsp.InverseWht(input, output);
        for (var i = 0; i < 16; i++)
        {
            Assert.Equal((i & 3) < 2 ? 2 : -2, output[i]);
        }
    }

    // ---------------------------------------------------------------------------------------
    // Predictors.

    private static int Avg3(int x, int y, int z) => (x + 2 * y + z + 2) >> 2;

    private static int Avg2(int x, int y) => (x + y + 1) >> 1;

    [Fact]
    public void TheSubblockPredictorsMatchHandComputations()
    {
        const int Bps = Vp8EncDsp.Bps;
        var buffer = stackalloc byte[8 * Bps];
        var dst = stackalloc byte[8 * Bps];
        var b = buffer + Bps + 1;
        int p = 10;
        int[] a = [20, 45, 60, 90, 100, 130, 140, 200];
        int[] l = [33, 50, 77, 91];
        b[-Bps - 1] = (byte)p;
        for (var i = 0; i < 8; i++)
        {
            b[-Bps + i] = (byte)a[i];
        }

        for (var i = 0; i < 4; i++)
        {
            b[i * Bps - 1] = (byte)l[i];
        }

        Vp8EncDsp.PredictSubblock(b, dst);
        int At(int mode, int row, int col) => Vp8EncDsp.Mode(dst, mode)[row * Bps + col];

        // B_DC_PRED: the rounded mean of the four above and four left.
        Assert.Equal((a[0] + a[1] + a[2] + a[3] + l[0] + l[1] + l[2] + l[3] + 4) >> 3, At(0, 2, 3));

        // B_TM_PRED: L[r] + A[c] − P, clamped.
        Assert.Equal(Math.Clamp(l[3] + a[2] - p, 0, 255), At(1, 3, 2));

        // B_VE_PRED: the smoothed row above, every row alike.
        Assert.Equal(Avg3(p, a[0], a[1]), At(2, 3, 0));
        Assert.Equal(Avg3(a[2], a[3], a[4]), At(2, 1, 3));

        // B_HE_PRED: the smoothed column, the last row using L[3] twice.
        Assert.Equal(Avg3(p, l[0], l[1]), At(3, 0, 2));
        Assert.Equal(Avg3(l[2], l[3], l[3]), At(3, 3, 0));

        // B_LD_PRED: down-left diagonals of the row above and its right part.
        Assert.Equal(Avg3(a[0], a[1], a[2]), At(4, 0, 0));
        Assert.Equal(Avg3(a[3], a[4], a[5]), At(4, 1, 2));
        Assert.Equal(Avg3(a[6], a[7], a[7]), At(4, 3, 3));

        // B_RD_PRED: down-right diagonals through the corner.
        Assert.Equal(Avg3(l[0], p, a[0]), At(5, 2, 2));
        Assert.Equal(Avg3(l[3], l[2], l[1]), At(5, 3, 0));
        Assert.Equal(Avg3(a[1], a[2], a[3]), At(5, 0, 3));

        // B_VR_PRED, B_VL_PRED, B_HD_PRED, B_HU_PRED: the half-step diagonals.
        Assert.Equal(Avg2(p, a[0]), At(6, 0, 0));
        Assert.Equal(Avg3(l[2], l[1], l[0]), At(6, 3, 0));
        Assert.Equal(Avg2(a[0], a[1]), At(7, 0, 0));
        Assert.Equal(Avg3(a[5], a[6], a[7]), At(7, 3, 3));
        Assert.Equal(Avg3(a[4], a[5], a[6]), At(7, 2, 3));
        Assert.Equal(Avg2(l[0], p), At(8, 0, 0));
        Assert.Equal(Avg2(l[3], l[2]), At(8, 3, 0));
        Assert.Equal(Avg3(a[0], a[1], a[2]), At(8, 0, 3));
        Assert.Equal(Avg2(l[0], l[1]), At(9, 0, 0));
        Assert.Equal(Avg3(l[2], l[3], l[3]), At(9, 1, 3));
        Assert.Equal(l[3], At(9, 3, 3));
        Assert.Equal(l[3], At(9, 2, 2));
    }

    [Fact]
    public void TheWholeBlockPredictorsHandleMissingEdges()
    {
        const int Bps = Vp8EncDsp.Bps;
        var buffer = stackalloc byte[18 * Bps];
        var dst = stackalloc byte[64 * Bps];
        var b = buffer + Bps + 1;
        b[-Bps - 1] = 50;
        for (var i = 0; i < 16; i++)
        {
            b[-Bps + i] = (byte)(10 * i);
            b[i * Bps - 1] = (byte)(200 - i);
        }

        var sumTop = Enumerable.Range(0, 16).Sum(i => 10 * i);
        var sumLeft = Enumerable.Range(0, 16).Sum(i => 200 - i);

        Vp8EncDsp.PredictBlock(b - Bps, b - 1, 16, hasTop: false, hasLeft: false, dst);
        Assert.Equal(128, dst[5 * Bps + 7]);
        Vp8EncDsp.PredictBlock(b - Bps, b - 1, 16, hasTop: true, hasLeft: false, dst);
        Assert.Equal((sumTop + 8) >> 4, dst[0]);
        Vp8EncDsp.PredictBlock(b - Bps, b - 1, 16, hasTop: false, hasLeft: true, dst);
        Assert.Equal((sumLeft + 8) >> 4, dst[15 * Bps + 15]);
        Vp8EncDsp.PredictBlock(b - Bps, b - 1, 16, hasTop: true, hasLeft: true, dst);
        Assert.Equal((sumTop + sumLeft + 16) >> 5, dst[3]);

        var v = dst + 16 * Bps;
        var h = dst + 32 * Bps;
        var tm = dst + 48 * Bps;
        Assert.Equal(70, v[9 * Bps + 7]);
        Assert.Equal(200 - 9, h[9 * Bps + 7]);
        Assert.Equal(Math.Clamp(200 - 9 + 70 - 50, 0, 255), tm[9 * Bps + 7]);
        Assert.Equal(255, tm[0 * Bps + 15]); // 200 + 150 − 50 clamps
    }

    // ---------------------------------------------------------------------------------------
    // Entropy coding.

    [Fact]
    public void TheBoolEncoderRoundTripsThroughTheDecoder()
    {
        var random = new Random(5);
        var bits = new int[50000];
        var probs = new int[bits.Length];
        var writer = new Vp8EncBoolWriter(16);
        for (var i = 0; i < bits.Length; i++)
        {
            probs[i] = random.Next(1, 256);
            // Mostly follow the probability, sometimes not: long runs of 0xFF bytes and carries.
            bits[i] = random.Next(256) >= probs[i] ? 1 : 0;
            writer.PutBit(bits[i], probs[i]);
        }

        writer.PutLiteral(0x5A, 8);
        writer.PutOptionalSigned(-13, 6);
        var data = writer.Finish().ToArray();
        var reader = new BoolDecoder(data);
        for (var i = 0; i < bits.Length; i++)
        {
            Assert.Equal(bits[i], reader.Read(probs[i]));
        }

        Assert.Equal(0x5A, reader.Literal(8));
        Assert.Equal(-13, reader.OptionalSigned(6));
    }

    [Fact]
    public void ExtremeProbabilitiesRoundTrip()
    {
        foreach (var (prob, bit) in new[] { (1, 1), (255, 0), (1, 0), (255, 1) })
        {
            var writer = new Vp8EncBoolWriter(16);
            for (var i = 0; i < 4000; i++)
            {
                writer.PutBit(bit, prob);
            }

            var reader = new BoolDecoder(writer.Finish());
            for (var i = 0; i < 4000; i++)
            {
                Assert.Equal(bit, reader.Read(prob));
            }
        }
    }

    [Fact]
    public void RecordedTokensWriteTheSameBytesAsDirectBools()
    {
        var random = new Random(9);
        var probs = Vp8EncTables.DefaultCoeffProbs.ToArray();
        var buffer = new Vp8EncTokenBuffer();
        var direct = new Vp8EncBoolWriter(16);
        for (var i = 0; i < 20000; i++)
        {
            var bit = random.Next(2);
            if (random.Next(3) == 0)
            {
                var p = random.Next(1, 256);
                buffer.Add((bit << 15) | 0x4000 | p);
                direct.PutBit(bit, p);
            }
            else
            {
                var index = random.Next(1056);
                buffer.Add((bit << 15) | index);
                direct.PutBit(bit, probs[index]);
            }
        }

        var recorded = new Vp8EncBoolWriter(16);
        recorded.PutTokens(buffer.Data.AsSpan(0, buffer.Count), probs);
        Assert.Equal(direct.Finish().ToArray(), recorded.Finish().ToArray());
    }

    /// <summary>Reads one block's tokens back (RFC 6386, 13.2), the way a decoder walks the tree.</summary>
    private static short[] ReadBlock(BoolDecoder d, byte[] probs, int first, int type, int ctx)
    {
        var levels = new short[16];
        var bands = Vp8EncTables.Bands;
        var n = first;
        var afterZero = false;
        while (n < 16)
        {
            var p = ((type * 8 + bands[n]) * 3 + ctx) * 11;
            if (!afterZero && d.Read(probs[p]) == 0)
            {
                break; // end of block
            }

            if (d.Read(probs[p + 1]) == 0)
            {
                ctx = 0;
                afterZero = true;
                n++;
                continue;
            }

            int v;
            if (d.Read(probs[p + 2]) == 0)
            {
                v = 1;
            }
            else if (d.Read(probs[p + 3]) == 0)
            {
                v = d.Read(probs[p + 4]) == 0 ? 2 : d.Read(probs[p + 5]) == 0 ? 3 : 4;
            }
            else if (d.Read(probs[p + 6]) == 0)
            {
                v = d.Read(probs[p + 7]) == 0 ? 5 + Extra(d, Vp8EncTables.Cat1Probs) : 7 + Extra(d, Vp8EncTables.Cat2Probs);
            }
            else if (d.Read(probs[p + 8]) == 0)
            {
                v = d.Read(probs[p + 9]) == 0 ? 11 + Extra(d, Vp8EncTables.Cat3Probs) : 19 + Extra(d, Vp8EncTables.Cat4Probs);
            }
            else
            {
                v = d.Read(probs[p + 10]) == 0 ? 35 + Extra(d, Vp8EncTables.Cat5Probs) : 67 + Extra(d, Vp8EncTables.Cat6Probs);
            }

            levels[n] = (short)(d.Read(128) == 1 ? -v : v);
            ctx = v == 1 ? 1 : 2;
            afterZero = false;
            n++;
        }

        return levels;
    }

    private static int Extra(BoolDecoder d, ReadOnlySpan<byte> probs)
    {
        var v = 0;
        foreach (var p in probs)
        {
            v = (v << 1) | d.Read(p);
        }

        return v;
    }

    [Fact]
    public void TokensRoundTripThroughTheCoefficientTree()
    {
        var random = new Random(13);
        var probs = Vp8EncTables.DefaultCoeffProbs.ToArray();
        var counts = new int[1056 * 2];
        var buffer = new Vp8EncTokenBuffer();
        var blocks = new List<(short[] Levels, int First, int Type, int Ctx)>();
        fixed (int* c = counts)
        {
            var sink = new Vp8EncRecordingSink(c, buffer);
            for (var i = 0; i < 3000; i++)
            {
                var type = random.Next(4);
                var first = type == 0 ? 1 : 0;
                var levels = new short[16];
                var count = random.Next(17);
                for (var k = 0; k < count; k++)
                {
                    var pos = random.Next(first, 16);
                    var magnitude = random.Next(10) switch
                    {
                        < 5 => 1,
                        < 8 => random.Next(2, 11),
                        < 9 => random.Next(11, 67),
                        _ => random.Next(67, Vp8EncCosts.MaxLevel + 1),
                    };
                    levels[pos] = (short)(random.Next(2) == 0 ? magnitude : -magnitude);
                }

                var ctx = random.Next(3);
                fixed (short* l = levels)
                {
                    var nz = Vp8EncTokens.CodeBlock(ref sink, l, first, type, ctx);
                    Assert.Equal(levels.Skip(first).Any(v => v != 0) ? 1 : 0, nz);
                }

                blocks.Add((levels, first, type, ctx));
            }
        }

        var writer = new Vp8EncBoolWriter(16);
        writer.PutTokens(buffer.Data.AsSpan(0, buffer.Count), probs);
        var reader = new BoolDecoder(writer.Finish());
        foreach (var (levels, first, type, ctx) in blocks)
        {
            Assert.Equal(levels, ReadBlock(reader, probs, first, type, ctx));
        }

        // Every tree bool was counted once.
        Assert.Equal(buffer.Data.Take(buffer.Count).Count(e => (e & 0x4000) == 0), counts.Sum());
    }

    [Fact]
    public void BitCostsAreBinaryLogarithms()
    {
        Assert.Equal(65536, Vp8EncCosts.Log2Q16(2));
        Assert.Equal(8L << 16, Vp8EncCosts.Log2Q16(256));
        Assert.InRange(Vp8EncCosts.Log2Q16(3), 103872, 103873); // log2 3 = 1.5849625
        Assert.Equal(256, Vp8EncCosts.BitCost(0, 128));
        Assert.Equal(256, Vp8EncCosts.BitCost(1, 128));
        Assert.Equal(2048, Vp8EncCosts.BitCost(0, 1)); // −log2(1/256) = 8 bits
        Assert.InRange(Vp8EncCosts.BitCost(0, 255), 1, 2);
        Assert.Equal(256, Vp8EncCosts.ExtraAndSign[1]); // a sign only
        Assert.Equal(256 + Vp8EncCosts.BitCost(1, 159), Vp8EncCosts.ExtraAndSign[6]); // DCT_CAT1, extra bit 1
    }

    // ---------------------------------------------------------------------------------------
    // Quantisation.

    [Fact]
    public void TheVectorQuantiserMatchesThePortableOne()
    {
        var random = new Random(17);
        var matrix = new Vp8EncMatrix();
        var coeffs = stackalloc short[16];
        var la = stackalloc short[16];
        var lb = stackalloc short[16];
        var da = stackalloc short[16];
        var db = stackalloc short[16];
        for (var trial = 0; trial < 20000; trial++)
        {
            var quant = random.Next(128);
            var y2 = random.Next(2) == 0;
            matrix.Set(Vp8EncTables.DcQuant[quant] * (y2 ? 2 : 1), Vp8EncTables.AcQuant[quant], random.Next(1 << 17), random.Next(1 << 17));
            for (var i = 0; i < 16; i++)
            {
                coeffs[i] = (short)random.Next(y2 ? -16320 : -2600, y2 ? 16321 : 2601);
            }

            var first = random.Next(2);
            new Span<short>(da, 16).Clear();
            new Span<short>(db, 16).Clear();
            var lastA = Vp8EncMbCoder.Quantize(coeffs, la, da, &matrix, first, out var maskA);
            var lastB = Vp8EncMbCoder.QuantizeScalar(coeffs, lb, db, &matrix, first, out var maskB);
            Assert.Equal(lastB, lastA);
            Assert.Equal(maskB, maskA);
            Assert.True(new Span<short>(la, 16).SequenceEqual(new Span<short>(lb, 16)));
            Assert.True(new Span<short>(da + first, 16 - first).SequenceEqual(new Span<short>(db + first, 16 - first)));
        }
    }

    [Fact]
    public void QualityMapsMonotonicallyOntoTheQuantiser()
    {
        Assert.Equal(0, Vp8EncAnalysis.QualityToQuant(100));
        Assert.True(Vp8EncAnalysis.QualityToQuant(0) > Vp8EncAnalysis.QualityToQuant(50));
        var previous = int.MaxValue;
        for (var q = 0f; q <= 100f; q += 0.5f)
        {
            var quant = Vp8EncAnalysis.QualityToQuant(q);
            Assert.InRange(quant, 0, 127);
            Assert.True(quant <= previous);
            previous = quant;
        }
    }

    [Fact]
    public void TheDeterministicExponentialIsAccurate()
    {
        Assert.Equal(1.0, Vp8EncAnalysis.Exp2(0));
        Assert.Equal(2.0, Vp8EncAnalysis.Exp2(1), 12);
        Assert.Equal(0.5, Vp8EncAnalysis.Exp2(-1), 12);
        Assert.Equal(Math.Sqrt(2), Vp8EncAnalysis.Exp2(0.5), 12);
    }

    // ---------------------------------------------------------------------------------------
    // The whole encoder.

    [Fact]
    public void TheSameInputGivesTheSameBytesWhateverTheThreadCount()
    {
        var rgba = Picture(200, 150);
        var options = Options(sns: 70, segments: 4);
        var one = Encode(rgba, 200, 150, options, threads: 1);
        Assert.Equal(one, Encode(rgba, 200, 150, options, threads: 1));
        Assert.Equal(one, Encode(rgba, 200, 150, options, threads: 3));
        Assert.Equal(one, Encode(rgba, 200, 150, options, threads: 16));
    }

    [Fact]
    public void AlphaAndStridePaddingDoNotChangeTheOutput()
    {
        const int W = 45, H = 30;
        var rgba = Picture(W, H, seed: 4);
        var padded = new byte[(W * 4 + 12) * H];
        for (var y = 0; y < H; y++)
        {
            rgba.AsSpan(y * W * 4, W * 4).CopyTo(padded.AsSpan(y * (W * 4 + 12)));
            padded.AsSpan(y * (W * 4 + 12) + W * 4, 12).Fill(0xEE);
        }

        var opaque = (byte[])rgba.Clone();
        for (var i = 3; i < opaque.Length; i += 4)
        {
            opaque[i] = 255;
        }

        var expected = Encode(opaque, W, H, Options());
        Assert.Equal(expected, Encode(rgba, W, H, Options()));
        Assert.Equal(expected, Vp8Encoder.Encode(padded, W, H, W * 4 + 12, Options(), ImagingConfiguration.Default));
    }

    [Fact]
    public void TheReconstructionIsCloseToTheSourceAndImprovesWithQuality()
    {
        const int W = 96, H = 64;
        var rgba = Picture(W, H, seed: 2);
        double LumaPsnr(float quality, out int size)
        {
            var data = Vp8Encoder.EncodeWithReconstruction(rgba, W, H, W * 4, Options(quality), ImagingConfiguration.Default, out var recon);
            size = data.Length;
            double sum = 0;
            for (var y = 0; y < H; y++)
            {
                for (var x = 0; x < W; x++)
                {
                    var p = (y * W + x) * 4;
                    var luma = (16829 * rgba[p] + 33039 * rgba[p + 1] + 6416 * rgba[p + 2] + (16 << 16) + 32768) >> 16;
                    double d = luma - recon[y * W + x];
                    sum += d * d;
                }
            }

            return 10 * Math.Log10(255.0 * 255.0 * W * H / Math.Max(sum, 1e-9));
        }

        var low = LumaPsnr(30, out var lowSize);
        var mid = LumaPsnr(75, out var midSize);
        var high = LumaPsnr(98, out var highSize);
        Assert.True(low < mid && mid < high, $"{low:0.0} {mid:0.0} {high:0.0}");
        Assert.True(lowSize < midSize && midSize < highSize);
        Assert.True(mid > 30, $"q75: {mid:0.0} dB");
        Assert.True(high > 40, $"q98: {high:0.0} dB");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    public void EveryMethodEncodes(int method)
    {
        var rgba = Picture(70, 50, seed: method);
        var data = Encode(rgba, 70, 50, Options(method: method, passes: method == 6 ? 2 : 1));
        Assert.Equal(new byte[] { 0x9D, 0x01, 0x2A }, data[3..6]);
        Assert.True(data.Length > 30);
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(16, 16)]
    [InlineData(17, 3)]
    [InlineData(3, 33)]
    public void OddSizesEncode(int width, int height)
    {
        var data = Encode(Picture(width, height), width, height, Options());
        Assert.Equal(width, BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(6)));
        Assert.Equal(height, BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(8)));
    }

    // ---------------------------------------------------------------------------------------
    // Option checks.

    private static readonly Vp8EncodeOptions[] BadOptionSet =
    [
        Options(quality: -1),
        Options(quality: 100.5f),
        Options(quality: float.NaN),
        Options(method: -1),
        Options(method: 7),
        Options(passes: 0),
        Options(passes: 11),
        Options(sns: -1),
        Options(sns: 101),
        Options(filter: -1),
        Options(filter: 101),
        Options(sharpness: -1),
        Options(sharpness: 8),
        Options(segments: 0),
        Options(segments: 5),
    ];

    public static TheoryData<int> BadOptions() => [.. Enumerable.Range(0, BadOptionSet.Length)];

    [Theory]
    [MemberData(nameof(BadOptions))]
    public void OptionsOutOfRangeAreRefused(int index)
    {
        var rgba = new byte[16 * 16 * 4];
        Assert.Throws<ArgumentOutOfRangeException>("options", () => Vp8Encoder.Encode(rgba, 16, 16, 64, BadOptionSet[index], ImagingConfiguration.Default));
    }

    [Fact]
    public void OptionsAtTheirLimitsAreAccepted()
    {
        var rgba = Picture(20, 20);
        Encode(rgba, 20, 20, new Vp8EncodeOptions(0, 0, 1, 0, 0, 0, 1));
        Encode(rgba, 20, 20, new Vp8EncodeOptions(100, 6, 10, 100, 100, 7, 4));
    }

    [Fact]
    public void BadDimensionsAndBuffersAreRefused()
    {
        var rgba = new byte[16 * 16 * 4];
        var config = ImagingConfiguration.Default;
        Assert.Throws<ArgumentOutOfRangeException>("width", () => Vp8Encoder.Encode(rgba, 0, 16, 64, Options(), config));
        Assert.Throws<ArgumentOutOfRangeException>("height", () => Vp8Encoder.Encode(rgba, 16, 0, 64, Options(), config));
        Assert.Throws<ArgumentOutOfRangeException>("width", () => Vp8Encoder.Encode(rgba, 16384, 1, 16384 * 4, Options(), config));
        Assert.Throws<ArgumentOutOfRangeException>("height", () => Vp8Encoder.Encode(rgba, 1, 16384, 4, Options(), config));
        Assert.Throws<ArgumentOutOfRangeException>("stride", () => Vp8Encoder.Encode(rgba, 16, 16, 63, Options(), config));
        Assert.Throws<ArgumentException>("rgba", () => Vp8Encoder.Encode(rgba, 16, 17, 64, Options(), config));
        Assert.Throws<ArgumentNullException>("configuration", () => Vp8Encoder.Encode(rgba, 16, 16, 64, Options(), null!));
    }

    // ---------------------------------------------------------------------------------------
    // Timing (no assertion on time): the benchmark picture at the benchmark settings.

    [Fact]
    public void TimeTheBenchmarkPicture()
    {
        var path = Path.Combine(BenchEnvironment.Corpus.Folder, "photo-12mp.png");
        Assert.SkipUnless(File.Exists(path), "The corpus has not been generated.");
        using var image = Image.Load(path);
        var rgba = new byte[image.Width * image.Height * 4];
        image.CopyPixels(rgba, ExchangeFormat.Rgba8);
        var options = Options();
        Vp8Encoder.Encode(rgba, image.Width, image.Height, image.Width * 4, options, ImagingConfiguration.Default);
        var times = new List<double>();
        var size = 0;
        for (var i = 0; i < 3; i++)
        {
            var clock = Stopwatch.StartNew();
            size = Vp8Encoder.Encode(rgba, image.Width, image.Height, image.Width * 4, options, ImagingConfiguration.Default).Length;
            times.Add(clock.Elapsed.TotalMilliseconds);
        }

        output.WriteLine($"photo-12mp q75 m4: {size:N0} B, median {times.Order().ElementAt(1):0} ms ({string.Join(", ", times.Select(t => t.ToString("0")))})");
        Assert.True(size > 0);
    }
}
