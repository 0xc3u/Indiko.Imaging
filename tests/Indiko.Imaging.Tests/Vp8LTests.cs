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
    [InlineData("photo-12mp-palette.png", 5)]
    [InlineData("photo-12mp-palette.png", 6)]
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
}
