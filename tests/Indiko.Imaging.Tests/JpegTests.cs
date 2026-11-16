using Indiko.Imaging.Benchmarks;
using Indiko.Imaging.Formats.Jpeg;

namespace Indiko.Imaging.Tests;

/// <summary>The JPEG encoder and decoder agree, and the error stays where the quality puts it.</summary>
public sealed class JpegTests
{
    private static Image Photo()
    {
        var corpus = BenchEnvironment.Corpus;
        var path = Path.Combine(corpus.Folder, "small-vga.png");
        if (File.Exists(path))
        {
            return Image.Load(path);
        }

        // Without the corpus: a smooth synthetic picture.
        var rgb = new byte[320 * 240 * 3];
        for (var y = 0; y < 240; y++)
        {
            for (var x = 0; x < 320; x++)
            {
                var i = (y * 320 + x) * 3;
                rgb[i] = (byte)(x * 255 / 319);
                rgb[i + 1] = (byte)(y * 255 / 239);
                rgb[i + 2] = (byte)((x + y) % 256);
            }
        }

        return Image.FromPixels(rgb, 320, 240, ExchangeFormat.Rgb8);
    }

    private static double Psnr(Image a, Image b)
    {
        var x = new byte[a.Width * a.Height * 3];
        var y = new byte[x.Length];
        a.CopyPixels(x, ExchangeFormat.Rgb8);
        b.CopyPixels(y, ExchangeFormat.Rgb8);
        double sum = 0;
        for (var i = 0; i < x.Length; i++)
        {
            double d = x[i] - y[i];
            sum += d * d;
        }

        var mse = sum / x.Length;
        return mse == 0 ? 99 : 10 * Math.Log10(255.0 * 255.0 / mse);
    }

    private static byte[] Encode(Image image, JpegEncoder encoder)
    {
        using var stream = new MemoryStream();
        image.Save(stream, encoder);
        return stream.ToArray();
    }

    public static TheoryData<JpegColorType, JpegSubsampling, bool, int, double> Cases => new()
    {
        { JpegColorType.YCbCr, JpegSubsampling.Ratio420, false, 85, 32 },
        { JpegColorType.YCbCr, JpegSubsampling.Ratio444, false, 90, 34 },
        { JpegColorType.YCbCr, JpegSubsampling.Ratio422, false, 75, 30 },
        { JpegColorType.YCbCr, JpegSubsampling.Ratio411, false, 75, 28 },
        { JpegColorType.YCbCr, JpegSubsampling.Ratio410, false, 75, 27 },
        { JpegColorType.YCbCr, JpegSubsampling.Ratio420, true, 85, 32 },
        { JpegColorType.YCbCr, JpegSubsampling.Ratio444, true, 95, 36 },
        { JpegColorType.Rgb, JpegSubsampling.Ratio444, false, 90, 33 },
        { JpegColorType.Cmyk, JpegSubsampling.Ratio444, false, 95, 30 },
        { JpegColorType.Ycck, JpegSubsampling.Ratio420, false, 95, 28 },
        { JpegColorType.YCbCr, JpegSubsampling.Ratio420, false, 10, 22 },
        { JpegColorType.YCbCr, JpegSubsampling.Ratio444, false, 100, 40 },
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void EveryVariantDecodesBackCloseToTheSource(JpegColorType color, JpegSubsampling subsampling, bool progressive, int quality, double minimumPsnr)
    {
        using var source = Photo();
        var jpeg = Encode(source, new JpegEncoder { ColorType = color, Subsampling = subsampling, Progressive = progressive, Quality = quality });
        using var decoded = Image.Load(jpeg);

        Assert.Equal(source.Size, decoded.Size);
        var psnr = Psnr(source, decoded);
        Assert.True(psnr >= minimumPsnr, $"PSNR {psnr:0.0} dB below {minimumPsnr}");
    }

    [Fact]
    public void GreyEncodesAsOneComponent()
    {
        using var source = Photo();
        using var gray = source.ConvertTo(PixelFormat.Gray8);
        var jpeg = Encode(gray, new JpegEncoder { ColorType = JpegColorType.Luminance, Quality = 90 });
        using var decoded = Image.Load(jpeg);

        Assert.Equal(PixelFormat.Gray8, decoded.Format);
        Assert.True(Psnr(gray, decoded) > 35);
    }

    [Fact]
    public void RestartIntervalsDoNotChangeThePicture()
    {
        using var source = Photo();
        var plain = Encode(source, new JpegEncoder { Quality = 80, RestartRows = 0 });
        var restarted = Encode(source, new JpegEncoder { Quality = 80, RestartRows = 1 });
        using var a = Image.Load(plain);
        using var b = Image.Load(restarted);

        Assert.Equal(99, Psnr(a, b));
        Assert.Contains(0xD0, FindMarkers(restarted));
        Assert.DoesNotContain(0xD0, FindMarkers(plain));
    }

    private static HashSet<int> FindMarkers(byte[] jpeg)
    {
        var markers = new HashSet<int>();
        for (var i = 0; i + 1 < jpeg.Length; i++)
        {
            if (jpeg[i] == 0xFF && jpeg[i + 1] != 0 && jpeg[i + 1] != 0xFF)
            {
                markers.Add(jpeg[i + 1]);
            }
        }

        return markers;
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(7, 3)]
    [InlineData(17, 9)]
    [InlineData(33, 1)]
    public void OddSizesSurvive(int width, int height)
    {
        var rgb = new byte[width * height * 3];
        new Random(width * height).NextBytes(rgb);
        using var source = Image.FromPixels(rgb, width, height, ExchangeFormat.Rgb8);
        foreach (var progressive in new[] { false, true })
        {
            using var decoded = Image.Load(Encode(source, new JpegEncoder { Quality = 100, Subsampling = JpegSubsampling.Ratio444, Progressive = progressive }));
            Assert.Equal(source.Size, decoded.Size);
            Assert.True(Psnr(source, decoded) > 30);
        }
    }

    [Fact]
    public void DecodingToASizeUsesTheReducedTransformAndFitsTheTarget()
    {
        using var source = Photo();
        var jpeg = Encode(source, new JpegEncoder { Quality = 90 });
        using var full = Image.Load(jpeg);
        using var reduced = Image.Load(jpeg, new LoadOptions { TargetSize = new Size(source.Width / 4, source.Height / 4) });
        using var reference = full.Derive(p => p.Resize(source.Width / 4, source.Height / 4, Processing.Resampler.Box));

        Assert.Equal(new Size(source.Width / 4, source.Height / 4), reduced.Size);
        Assert.True(Psnr(reference, reduced) > 30, $"PSNR {Psnr(reference, reduced):0.0}");
    }

    [Fact]
    public void MetadataSurvivesARoundTrip()
    {
        using var source = Photo();
        source.Metadata.Exif = [0x49, 0x49, 0x2A, 0x00, 8, 0, 0, 0, 0, 0];
        source.Metadata.Icc = Enumerable.Range(0, 70_000).Select(i => (byte)i).ToArray(); // spans two segments
        source.Metadata.Xmp = "<x:xmpmeta xmlns:x='adobe:ns:meta/'/>"u8.ToArray();
        source.Metadata.Iptc = [0x1C, 0x02, 0x05, 0x00, 0x03, (byte)'a', (byte)'b', (byte)'c'];
        source.Metadata.Resolution = new Resolution(300, 300, ResolutionUnit.PerInch);

        using var decoded = Image.Load(Encode(source, new JpegEncoder()));

        Assert.Equal(source.Metadata.Exif, decoded.Metadata.Exif);
        Assert.Equal(source.Metadata.Icc, decoded.Metadata.Icc);
        Assert.Equal(source.Metadata.Xmp, decoded.Metadata.Xmp);
        Assert.Equal(source.Metadata.Iptc, decoded.Metadata.Iptc);
        Assert.Equal(new Resolution(300, 300, ResolutionUnit.PerInch), decoded.Metadata.Resolution);
    }

    [Fact]
    public void TheInverseTransformMatchesItsDefinition()
    {
        // One coefficient at a time, against the T.81 formula computed directly.
        var quant = Enumerable.Repeat((ushort)1, 64).ToArray();
        var table = JpegIdct.PrepareFull(quant);
        for (var position = 0; position < 64; position += 5)
        {
            var coefficients = new short[64];
            coefficients[position] = 100;
            var output = new byte[64];
            JpegIdct.Full(coefficients, table, output, 8);

            int u = position % 8, v = position / 8;
            for (var y = 0; y < 8; y++)
            {
                for (var x = 0; x < 8; x++)
                {
                    var cu = u == 0 ? 1 / Math.Sqrt(2) : 1;
                    var cv = v == 0 ? 1 / Math.Sqrt(2) : 1;
                    var expected = 0.25 * cu * cv * 100 * Math.Cos((2 * x + 1) * u * Math.PI / 16) * Math.Cos((2 * y + 1) * v * Math.PI / 16) + 128;
                    Assert.InRange(output[y * 8 + x], Math.Floor(expected - 0.51), Math.Ceiling(expected + 0.51));
                }
            }
        }
    }
}
