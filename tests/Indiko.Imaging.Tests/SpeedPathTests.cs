using Indiko.Imaging.Benchmarks;
using Indiko.Imaging.Compression;
using Indiko.Imaging.Formats.Jpeg;

namespace Indiko.Imaging.Tests;

/// <summary>Faster paths held to what the slower ones they replaced did.</summary>
public sealed class SpeedPathTests
{
    /// <summary>A stream that yields its bytes in uneven pieces and then, optionally, fails.</summary>
    private sealed class Source(byte[] data, int failAfter = -1) : Stream
    {
        private int _position;

        public bool Disposed { get; private set; }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (failAfter >= 0 && _position >= failAfter)
            {
                throw new InvalidDataException("broken");
            }

            var end = failAfter >= 0 ? Math.Min(data.Length, failAfter) : data.Length;
            var take = Math.Min(Math.Min(count, 7919), end - _position);
            data.AsSpan(_position, take).CopyTo(buffer.AsSpan(offset));
            _position += take;
            return take;
        }

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static byte[] Data(int length)
    {
        var data = new byte[length];
        new Random(length).NextBytes(data);
        return data;
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(262_144)]
    [InlineData(3_000_001)]
    public void ReadingAheadDeliversEveryByteInOrder(int length)
    {
        var data = Data(length);
        using var inner = new Source(data);
        using var ahead = new ReadAheadStream(inner);
        using var copy = new MemoryStream();
        var buffer = new byte[12_345];
        int read;
        while ((read = ahead.Read(buffer)) > 0)
        {
            copy.Write(buffer, 0, read);
        }

        Assert.Equal(data, copy.ToArray());
        Assert.Equal(0, ahead.Read(buffer));
    }

    [Fact]
    public void AnErrorArrivesAfterTheBytesBeforeIt()
    {
        var data = Data(1_000_000);
        using var inner = new Source(data, failAfter: 700_000);
        using var ahead = new ReadAheadStream(inner);
        var received = new byte[700_000];
        ahead.ReadExactly(received);
        Assert.Equal(data.AsSpan(0, 700_000).ToArray(), received);
        Assert.Throws<InvalidDataException>(() => ahead.ReadByte());
    }

    [Fact]
    public void StoppingEarlyLeavesTheInnerStreamOpen()
    {
        var inner = new Source(Data(5_000_000));
        var ahead = new ReadAheadStream(inner);
        Assert.NotEqual(-1, ahead.ReadByte());
        ahead.Dispose();
        Assert.False(inner.Disposed);
        Assert.Throws<ObjectDisposedException>(() => ahead.ReadByte());
        inner.Dispose();
    }

    [Fact]
    public void AnInterlacedPngCutShortKeepsWhatArrivedWhenTolerated()
    {
        // Large enough that inflation runs ahead on its own thread.
        var bytes = new byte[1200 * 900 * 3];
        new Random(3).NextBytes(bytes);
        using var image = Image.FromPixels(bytes, 1200, 900, ExchangeFormat.Rgb8);
        using var encoded = new MemoryStream();
        image.Save(encoded, new Formats.Png.PngEncoder { Interlace = true });
        var whole = encoded.ToArray();

        using (var back = Image.Load(whole))
        {
            var pixels = new byte[bytes.Length];
            back.CopyPixels(pixels, ExchangeFormat.Rgb8);
            Assert.Equal(bytes, pixels);
        }

        var cut = whole[..(whole.Length * 2 / 3)];
        Assert.ThrowsAny<ImagingException>(() => Image.Load(cut));
        using var tolerated = Image.Load(cut, new LoadOptions { Integrity = DecodeIntegrity.TolerateImageData });
        Assert.Equal((1200, 900), (tolerated.Width, tolerated.Height));
    }

    /// <summary>The search as it was before the tables were precomputed: the reference.</summary>
    private static int? ReferenceQuality(ushort[] luma, ushort[]? chroma)
    {
        long sum = 0, baseSum = 0, total = 0;
        for (var i = 0; i < 64; i++)
        {
            sum += luma[i];
            baseSum += JpegEncoder.LumaBase[i];
            total += luma[i] + (chroma?[i] ?? 0);
        }

        var scale = sum * 100.0 / baseSum;
        var guess = scale <= 100 ? (int)Math.Round((200 - scale) / 2) : (int)Math.Round(5000 / scale);
        var best = 0;
        var bestError = double.MaxValue;
        for (var q = guess <= 30 ? 1 : guess - 3; q <= Math.Min(100, guess + 3); q++)
        {
            var tableScale = q < 50 ? 5000 / q : 200 - q * 2;
            var error = Error(luma, JpegEncoder.LumaBase, tableScale);
            if (chroma is not null)
            {
                error += Error(chroma, JpegEncoder.ChromaBase, tableScale);
            }

            if (error < bestError)
            {
                bestError = error;
                best = q;
            }
        }

        return bestError <= total / 4.0 ? best : null;

        static long Error(ushort[] actual, byte[] baseTable, int scale)
        {
            long s = 0;
            for (var i = 0; i < 64; i++)
            {
                s += Math.Abs(actual[i] - Math.Clamp((baseTable[i] * scale + 50) / 100, 1, 255));
            }

            return s;
        }
    }

    private static ushort[] Scaled(byte[] table, int quality, Random random, int noise)
    {
        var scale = quality < 50 ? 5000 / quality : 200 - quality * 2;
        var result = new ushort[64];
        for (var i = 0; i < 64; i++)
        {
            var value = Math.Clamp((table[i] * scale + 50) / 100, 1, 255) + random.Next(-noise, noise + 1);
            result[i] = (ushort)Math.Clamp(value, 1, 65535);
        }

        return result;
    }

    [Fact]
    public void TheQualityEstimateMatchesTheReferenceSearch()
    {
        var random = new Random(7);
        for (var quality = 1; quality <= 100; quality++)
        {
            foreach (var noise in (int[])[0, 1, 3, 20, 200])
            {
                var luma = Scaled(JpegEncoder.LumaBase, quality, random, noise);
                var chroma = Scaled(JpegEncoder.ChromaBase, quality, random, noise);
                Assert.Equal(ReferenceQuality(luma, chroma), JpegMetadataReader.EstimateQuality(luma, chroma));
                Assert.Equal(ReferenceQuality(luma, null), JpegMetadataReader.EstimateQuality(luma, null));
            }
        }

        Assert.Null(JpegMetadataReader.EstimateQuality(null, null));
    }

    [Theory]
    [InlineData("photo-3mp-arith-progressive.jpg")]
    [InlineData("photo-3mp-arith.jpg")]
    [InlineData("photo-12mp-progressive.jpg")]
    public void ScansDecodedInParallelGiveTheSamePixelsAsInOrder(string name)
    {
        var path = Path.Combine(BenchEnvironment.Corpus.Folder, name);
        Assert.SkipUnless(File.Exists(path), "The corpus has not been generated.");
        var bytes = File.ReadAllBytes(path);
        var sequential = new LoadOptions { Configuration = new ImagingConfiguration { MaxDegreeOfParallelism = 1 } };
        using var inOrder = Image.Load(bytes, sequential);
        using var parallel = Image.Load(bytes);
        var a = new byte[inOrder.Width * inOrder.Height * 3];
        var b = new byte[a.Length];
        inOrder.CopyPixels(a, ExchangeFormat.Rgb8);
        parallel.CopyPixels(b, ExchangeFormat.Rgb8);
        Assert.Equal(a, b);
    }
}
