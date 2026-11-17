using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using Indiko.Imaging.Benchmarks;
using Indiko.Imaging.Compression;

namespace Indiko.Imaging.Tests;

/// <summary>CCITT modified Huffman, T.4 and T.6: the code tables, the corpus page, round trips and damage.</summary>
public sealed class CcittTests
{
    // ---------------------------------------------------------------- tables

    private static IEnumerable<(string Code, int Run)> RunCodes(bool black)
    {
        for (var run = 0; run < 64; run++)
        {
            yield return ((black ? CcittCodes.BlackTerminating : CcittCodes.WhiteTerminating)[run], run);
        }

        var makeup = black ? CcittCodes.BlackMakeup : CcittCodes.WhiteMakeup;
        for (var i = 0; i < makeup.Length; i++)
        {
            yield return (makeup[i], (i + 1) * 64);
        }

        for (var i = 0; i < CcittCodes.ExtendedMakeup.Length; i++)
        {
            yield return (CcittCodes.ExtendedMakeup[i], 1792 + i * 64);
        }
    }

    private static void AssertPrefixFree(IReadOnlyList<string> codes)
    {
        for (var i = 0; i < codes.Count; i++)
        {
            Assert.Matches("^[01]+$", codes[i]);
            for (var j = 0; j < codes.Count; j++)
            {
                if (i != j)
                {
                    Assert.False(codes[j].StartsWith(codes[i], StringComparison.Ordinal), $"{codes[i]} is a prefix of {codes[j]}");
                }
            }
        }
    }

    /// <summary>Kraft sum in units of 2^-13.</summary>
    private static int Kraft(IEnumerable<string> codes) => codes.Sum(c => 1 << (13 - c.Length));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheRunCodesArePrefixFreeAndFillEverythingButTheEolSpace(bool black)
    {
        var codes = RunCodes(black).Select(c => c.Code).ToList();
        Assert.Equal(64 + 27 + 13, codes.Count);
        Assert.Equal(64, codes.Take(64).Distinct().Count());
        AssertPrefixFree([.. codes, CcittCodes.EndOfLine]);

        // Complete: every bit string is a code except those starting with eight zeros (EOL and fill).
        Assert.Equal((1 << 13) - (1 << 5), Kraft(codes));
        Assert.True(codes.Max(c => c.Length) == (black ? 13 : 12));
    }

    [Fact]
    public void TheModeCodesArePrefixFreeAndFillEverythingButTheEolSpace()
    {
        AssertPrefixFree([.. CcittCodes.ModeCodes, CcittCodes.EndOfLine]);
        Assert.Equal((1 << 13) - (1 << 6), Kraft(CcittCodes.ModeCodes));
    }

    [Fact]
    public void HandAssembledBitsDecode()
    {
        // MH, width 10: white 3 (1000), black 7 (00011) -> 1000 0001 1 then fill.
        var data = Bits("100000011");
        var output = new byte[2];
        Assert.Equal(1, Decode(data, new CcittParameters(CcittScheme.ModifiedHuffman, 10, false, false, false), 1, output, 2));
        Assert.Equal(new byte[] { 0b0001_1111, 0b1100_0000 }, output);

        // T.6, width 16, two rows: row 1 = H, white 4 (1011), black 4 (011), then V0 for the end at width... the
        // reference sentinels sit at the width, so after a2 = 8 the next changing element b1 = 16 and V0 ends the row.
        // Row 2 = V0 (a1 = 4), VR1 (a1 = 9), V0 (end).
        data = Bits("001" + "1011" + "011" + "1" + "1" + "011" + "1" + "000000000001000000000001");
        output = new byte[4];
        Assert.Equal(2, Decode(data, new CcittParameters(CcittScheme.T6, 16, false, false, false), 2, output, 2));
        Assert.Equal(new byte[] { 0b0000_1111, 0, 0b0000_1111, 0b1000_0000 }, output);
    }

    [Fact]
    public void EveryRunLengthDecodesBack()
    {
        // One row per run length: white r, then black to the end, in every scheme.
        foreach (var scheme in AllParameters(1))
        {
            for (var run = 0; run <= 5200; run += run < 200 ? 1 : 61)
            {
                var width = run + 70;
                var row = new byte[(width + 7) / 8];
                for (var x = run; x < width; x++)
                {
                    SetPixel(row, x);
                }

                // And the inverse: black r, then white.
                var inverse = new byte[row.Length];
                for (var x = 0; x < run; x++)
                {
                    SetPixel(inverse, x);
                }

                RoundTrip([.. row, .. inverse], row.Length, 2, scheme with { Width = width });
            }
        }
    }

    // ---------------------------------------------------------------- the corpus page

    private sealed record Strip(byte[] Data, int Width, int Height, bool BlackIsZero, bool LsbFirst, int Compression);

    /// <summary>The single strip of the corpus G4 page, found by a minimal reading of the first IFD.</summary>
    private static Strip? CorpusStrip()
    {
        var path = Path.Combine(BenchEnvironment.Corpus.Folder, "doc-a4-g4.tif");
        if (!File.Exists(path))
        {
            return null;
        }

        var file = File.ReadAllBytes(path);
        Assert.Equal((byte)'I', file[0]);
        var ifd = (int)BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan(4));
        var count = BinaryPrimitives.ReadUInt16LittleEndian(file.AsSpan(ifd));
        var tags = new Dictionary<int, int>();
        for (var i = 0; i < count; i++)
        {
            var entry = file.AsSpan(ifd + 2 + i * 12);
            var tag = BinaryPrimitives.ReadUInt16LittleEndian(entry);
            var type = BinaryPrimitives.ReadUInt16LittleEndian(entry[2..]);
            var n = BinaryPrimitives.ReadUInt32LittleEndian(entry[4..]);
            if (n == 1)
            {
                tags[tag] = type == 3 ? BinaryPrimitives.ReadUInt16LittleEndian(entry[8..]) : (int)BinaryPrimitives.ReadUInt32LittleEndian(entry[8..]);
            }
        }

        var offset = tags[273];
        var length = tags[279];
        return new Strip(
            file.AsSpan(offset, length).ToArray(),
            tags[256],
            tags[257],
            tags.GetValueOrDefault(262) == 1,
            tags.GetValueOrDefault(266, 1) == 2,
            tags[259]);
    }

    /// <summary>The PBM page: packed rows, MSB first, 1 = black.</summary>
    private static (byte[] Pixels, int Width, int Height)? CorpusPage()
    {
        var path = Path.Combine(BenchEnvironment.Corpus.Folder, "doc-a4.pbm");
        if (!File.Exists(path))
        {
            return null;
        }

        var file = File.ReadAllBytes(path);
        var fields = new List<int>();
        var p = 2;
        while (fields.Count < 2)
        {
            while (char.IsWhiteSpace((char)file[p]))
            {
                p++;
            }

            var start = p;
            while (!char.IsWhiteSpace((char)file[p]))
            {
                p++;
            }

            fields.Add(int.Parse(System.Text.Encoding.ASCII.GetString(file, start, p - start), System.Globalization.CultureInfo.InvariantCulture));
        }

        p++;
        return (file[p..], fields[0], fields[1]);
    }

    [Fact]
    public void TheCorpusG4PageDecodesToThePbmPage()
    {
        var strip = CorpusStrip();
        var page = CorpusPage();
        Assert.SkipWhen(strip is null || page is null, "The corpus has not been generated.");
        var (pbm, width, height) = page!.Value;
        Assert.Equal(4, strip!.Compression);
        Assert.Equal(width, strip.Width);
        Assert.Equal(height, strip.Height);

        var stride = (width + 7) / 8;
        var output = new byte[stride * height];
        var parameters = new CcittParameters(CcittScheme.T6, width, false, false, strip.LsbFirst);
        Assert.Equal(height, CcittDecoder.Decode(strip.Data, parameters, height, output, stride));

        // Under BlackIsZero a decoded 1 is white: the page is the PBM inverted.
        var padding = (byte)(0xFF << ((8 - width % 8) % 8));
        for (var y = 0; y < height; y++)
        {
            for (var i = 0; i < stride; i++)
            {
                var expected = pbm[y * stride + i];
                if (strip.BlackIsZero)
                {
                    expected = (byte)~expected;
                }

                if (i == stride - 1)
                {
                    expected &= padding;
                }

                Assert.True(expected == output[y * stride + i], $"row {y}, byte {i}");
            }
        }
    }

    [Fact]
    public void TheCorpusPageRoundTripsThroughEveryScheme()
    {
        var page = CorpusPage();
        Assert.SkipWhen(page is null, "The corpus has not been generated.");
        var (pixels, width, height) = page!.Value;
        foreach (var parameters in AllParameters(width))
        {
            RoundTrip(pixels, (width + 7) / 8, height, parameters);
        }
    }

    [Fact]
    public void TimeTheCorpusPage()
    {
        // Reports timings; asserts only that the work was done.
        var strip = CorpusStrip();
        Assert.SkipWhen(strip is null, "The corpus has not been generated.");
        var width = strip!.Width;
        var height = strip.Height;
        var stride = (width + 7) / 8;
        var output = new byte[stride * height];
        var g4 = new CcittParameters(CcittScheme.T6, width, false, false, strip.LsbFirst);
        void DecodePage() => Assert.Equal(height, CcittDecoder.Decode(strip.Data, g4, height, output, stride));

        // The first round runs while tiered compilation is still promoting the decoder; report the second.
        Median(DecodePage);
        var decode = Median(DecodePage);

        var log = new System.Text.StringBuilder();
        log.AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"decode T.6 {width}x{height}: {decode:F3} ms");
        foreach (var parameters in AllParameters(width).Where(p => !p.LsbFirst))
        {
            var writer = new ArrayBufferWriter<byte>(1 << 20);
            var encode = Median(() =>
            {
                writer.ResetWrittenCount();
                CcittEncoder.Encode(output, stride, height, parameters, writer);
            });
            var coded = writer.WrittenSpan.ToArray();
            var back = new byte[output.Length];
            var decodeBack = Median(() => CcittDecoder.Decode(coded, parameters, height, back, stride));
            log.AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"{Describe(parameters)}: {coded.Length} bytes, encode {encode:F3} ms, decode {decodeBack:F3} ms");
        }

        TestContext.Current.TestOutputHelper?.WriteLine(log.ToString());
        var report = Environment.GetEnvironmentVariable("INDIKO_CCITT_TIMING");
        if (!string.IsNullOrEmpty(report))
        {
            File.WriteAllText(report, log.ToString());
        }
    }

    private static double Median(Action action)
    {
        for (var i = 0; i < 40; i++)
        {
            action();
        }

        var times = new double[31];
        for (var i = 0; i < times.Length; i++)
        {
            var start = Stopwatch.GetTimestamp();
            action();
            times[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }

        Array.Sort(times);
        return times[times.Length / 2];
    }

    private static string Describe(CcittParameters p) =>
        p.Scheme switch
        {
            CcittScheme.ModifiedHuffman => "MH",
            CcittScheme.T6 => "T.6",
            _ => "T.4 " + (p.TwoDimensional ? "2D" : "1D") + (p.ByteAlignedEol ? " aligned" : string.Empty),
        } + (p.LsbFirst ? " LSB" : string.Empty);

    // ---------------------------------------------------------------- round trips and edge cases

    private static IEnumerable<CcittParameters> AllParameters(int width)
    {
        foreach (var lsb in new[] { false, true })
        {
            yield return new CcittParameters(CcittScheme.ModifiedHuffman, width, false, false, lsb);
            yield return new CcittParameters(CcittScheme.T4, width, false, false, lsb);
            yield return new CcittParameters(CcittScheme.T4, width, false, true, lsb);
            yield return new CcittParameters(CcittScheme.T4, width, true, false, lsb);
            yield return new CcittParameters(CcittScheme.T4, width, true, true, lsb);
            yield return new CcittParameters(CcittScheme.T6, width, false, false, lsb);
        }
    }

    private static byte[] Encode(ReadOnlySpan<byte> pixels, int stride, int rows, CcittParameters parameters)
    {
        var writer = new ArrayBufferWriter<byte>();
        CcittEncoder.Encode(pixels, stride, rows, parameters, writer);
        return writer.WrittenSpan.ToArray();
    }

    private static int Decode(byte[] data, CcittParameters parameters, int rows, byte[] output, int stride) =>
        CcittDecoder.Decode(data, parameters, rows, output, stride);

    /// <summary>Encodes, decodes and compares bit-exactly, ignoring the padding bits of the input.</summary>
    private static byte[] RoundTrip(byte[] pixels, int stride, int rows, CcittParameters parameters)
    {
        var coded = Encode(pixels, stride, rows, parameters);
        var output = new byte[stride * rows];
        Assert.Equal(rows, CcittDecoder.Decode(coded, parameters, rows, output, stride));
        var width = parameters.Width;
        var rowBytes = (width + 7) / 8;
        var padding = (byte)(0xFF << ((8 - width % 8) % 8));
        for (var y = 0; y < rows; y++)
        {
            for (var i = 0; i < rowBytes; i++)
            {
                var expected = pixels[y * stride + i];
                if (i == rowBytes - 1)
                {
                    expected &= padding;
                }

                if (expected != output[y * stride + i])
                {
                    Assert.Fail($"{Describe(parameters)} width {width}: row {y}, byte {i}: expected {expected:X2}, got {output[y * stride + i]:X2}");
                }
            }
        }

        return coded;
    }

    private static void SetPixel(byte[] row, int x, int offset = 0) => row[offset + (x >> 3)] |= (byte)(0x80 >> (x & 7));

    private static byte[] Page(int width, int height, Func<int, int, bool> black, int stride)
    {
        var pixels = new byte[stride * height];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                if (black(x, y))
                {
                    SetPixel(pixels, x, y * stride);
                }
            }
        }

        return pixels;
    }

    public static TheoryData<string> Pages => new() { "white", "black", "alternating", "checker", "stripes", "random", "text", "dot" };

    private static Func<int, int, bool> Pattern(string name)
    {
        var random = new Random(1234);
        var noise = new bool[64 * 1024];
        for (var i = 0; i < noise.Length; i++)
        {
            noise[i] = random.Next(4) == 0;
        }

        return name switch
        {
            "white" => (_, _) => false,
            "black" => (_, _) => true,
            "alternating" => (x, _) => (x & 1) == 1,
            "checker" => (x, y) => ((x + y) & 1) == 0,
            "stripes" => (x, y) => (x / (1 + y % 7)) % 2 == 0,
            "random" => (x, y) => noise[(x * 31 + y * 1009) & 0xFFFF],
            "text" => (x, y) => (y % 40) is > 8 and < 30 && (x % 23) < 3 + (y % 5) && ((x / 23 + y / 40) % 5) != 0,
            _ => (x, y) => x == y % 61,
        };
    }

    [Theory]
    [MemberData(nameof(Pages))]
    public void SyntheticPagesRoundTrip(string name)
    {
        foreach (var width in new[] { 1, 2, 7, 8, 9, 63, 64, 65, 1728, 2560, 2561, 2623, 2624, 2625, 5200 })
        {
            var height = width > 1000 ? 9 : 23;
            var stride = (width + 7) / 8 + 3;
            var pixels = Page(width, height, Pattern(name), stride);

            // Set the padding bits: the encoder must ignore them.
            for (var y = 0; y < height; y++)
            {
                if (width % 8 != 0)
                {
                    pixels[y * stride + width / 8] |= (byte)(0xFF >> (width % 8));
                }
            }

            foreach (var parameters in AllParameters(width))
            {
                RoundTrip(pixels, stride, height, parameters);
            }
        }
    }

    [Fact]
    public void ExactMakeupBoundariesRoundTrip()
    {
        // Runs of exactly 63, 64, 1728, 2560, 2561 and several times 2560, in both colours.
        foreach (var run in new[] { 63, 64, 65, 127, 128, 1727, 1728, 1729, 1791, 1792, 2559, 2560, 2561, 2623, 2624, 5120, 5121, 7743 })
        {
            var width = run * 2 + 5;
            var stride = (width + 7) / 8;
            var pixels = Page(width, 4, (x, y) => y % 2 == 0 ? x >= run && x < 2 * run : x < run, stride);
            foreach (var parameters in AllParameters(width))
            {
                RoundTrip(pixels, stride, 4, parameters);
            }
        }
    }

    [Fact]
    public void AnAllWhiteT6PageIsOneV0PerRow()
    {
        var width = 1728;
        var stride = width / 8;
        var coded = RoundTrip(new byte[stride * 8], stride, 8, new CcittParameters(CcittScheme.T6, width, false, false, false));

        // Eight V0 codes (one bit each), then EOFB (24 bits).
        Assert.Equal(new byte[] { 0xFF, 0x00, 0x10, 0x01 }, coded);
    }

    [Fact]
    public void PaddingBitsOfTheOutputAreZero()
    {
        var width = 13;
        var stride = 4;
        var pixels = Page(width, 3, (_, _) => true, stride);
        var output = new byte[stride * 3];
        output.AsSpan().Fill(0xAA);
        var parameters = new CcittParameters(CcittScheme.T6, width, false, false, false);
        Assert.Equal(3, CcittDecoder.Decode(Encode(pixels, stride, 3, parameters), parameters, 3, output, stride));
        Assert.Equal(new byte[] { 0xFF, 0xF8 }, output.AsSpan(0, 2).ToArray());
        Assert.Equal(new byte[] { 0xFF, 0xF8 }, output.AsSpan(8, 2).ToArray());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void T4StopsAtRtc(bool twoDimensional)
    {
        var width = 100;
        var stride = 13;
        var rows = 10;
        var pixels = Page(width, rows, Pattern("text"), stride);
        var parameters = new CcittParameters(CcittScheme.T4, width, twoDimensional, false, false);
        var coded = Encode(pixels, stride, rows, parameters);

        // Append RTC: six EOLs (each followed by a 1 tag bit in 2D), after fill to a byte boundary.
        var rtc = string.Concat(Enumerable.Repeat(CcittCodes.EndOfLine + (twoDimensional ? "1" : string.Empty), 6));
        coded = [.. coded, .. Bits(rtc)];
        var output = new byte[stride * (rows + 5)];
        Assert.Equal(rows, CcittDecoder.Decode(coded, parameters, rows + 5, output, stride));
        Assert.Equal(pixels.AsSpan(0, stride * rows).ToArray(), output.AsSpan(0, stride * rows).ToArray());
    }

    [Fact]
    public void T4WithoutALeadingEolStillDecodes()
    {
        // The first row's EOL is optional in practice: drop it from a byte-aligned stream.
        var width = 64;
        var stride = 8;
        var pixels = Page(width, 5, Pattern("checker"), stride);
        var parameters = new CcittParameters(CcittScheme.T4, width, false, true, false);
        var coded = Encode(pixels, stride, 5, parameters);

        // Byte-aligned EOL: four fill bits and the EOL take the first two bytes.
        Assert.Equal(new byte[] { 0x00, 0x01 }, coded.AsSpan(0, 2).ToArray());
        var output = new byte[stride * 5];
        Assert.Equal(5, CcittDecoder.Decode(coded.AsSpan(2), parameters, 5, output, stride));
        Assert.Equal(pixels, output);
    }

    [Fact]
    public void DamagedDataReturnsTheRowsBeforeTheDamage()
    {
        var width = 300;
        var stride = 38;
        var rows = 40;
        var pixels = Page(width, rows, Pattern("text"), stride);
        foreach (var parameters in AllParameters(width))
        {
            var coded = Encode(pixels, stride, rows, parameters);

            // Truncated: fewer rows, and those that came out are right.
            var output = new byte[stride * rows];
            var decoded = CcittDecoder.Decode(coded.AsSpan(0, coded.Length / 2), parameters, rows, output, stride);
            Assert.InRange(decoded, 1, rows - 1);
            Assert.Equal(pixels.AsSpan(0, decoded * stride).ToArray(), output.AsSpan(0, decoded * stride).ToArray());

            // Garbage: never throws, never claims more rows than asked for.
            var random = new Random(7);
            for (var trial = 0; trial < 50; trial++)
            {
                var broken = coded.ToArray();
                for (var k = 0; k < 4; k++)
                {
                    broken[random.Next(broken.Length)] ^= (byte)(1 << random.Next(8));
                }

                Assert.InRange(CcittDecoder.Decode(broken, parameters, rows, output, stride), 0, rows);
            }

            var noise = new byte[200];
            random.NextBytes(noise);
            Assert.InRange(CcittDecoder.Decode(noise, parameters, rows, output, stride), 0, rows);
            Assert.Equal(0, CcittDecoder.Decode([], parameters, rows, output, stride));
        }
    }

    [Fact]
    public void TheUncompressedExtensionIsRefused()
    {
        // T.6, width 8: V0 for row 1, then the extension code 0000001 111 on row 2.
        var data = Bits("1" + "0000001111" + "00000000");
        var output = new byte[2];
        Assert.Equal(1, Decode(data, new CcittParameters(CcittScheme.T6, 8, false, false, false), 2, output, 1));
    }

    [Fact]
    public void UnusableParametersThrow()
    {
        var output = new byte[16];
        Assert.Throws<InvalidImageContentException>(() =>
            CcittDecoder.Decode([0], new CcittParameters(CcittScheme.T6, 0, false, false, false), 1, output, 1));
        Assert.Throws<InvalidImageContentException>(() =>
            CcittDecoder.Decode([0], new CcittParameters(CcittScheme.T6, 17, false, false, false), 1, output, 2));
    }

    /// <summary>Packs a string of 0s and 1s MSB first, padding the last byte with zeros.</summary>
    private static byte[] Bits(string bits)
    {
        var bytes = new byte[(bits.Length + 7) / 8];
        for (var i = 0; i < bits.Length; i++)
        {
            if (bits[i] == '1')
            {
                bytes[i >> 3] |= (byte)(0x80 >> (i & 7));
            }
        }

        return bytes;
    }
}
