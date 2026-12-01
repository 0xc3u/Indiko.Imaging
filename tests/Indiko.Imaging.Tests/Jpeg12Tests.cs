using Indiko.Imaging.Formats.Jpeg;

namespace Indiko.Imaging.Tests;

/// <summary>
/// JPEG of 12-bit precision (T.81, extended process), against an independent file: a 12-bit
/// JPEG and the 16-bit picture it was encoded from, published together as test images under the
/// BSD licence (Reference/LICENSE.txt). The library's own encoder writes only 8 bits, so it
/// cannot supply the reference.
/// </summary>
public sealed class Jpeg12Tests
{
    private static readonly string Folder = Path.Combine(AppContext.BaseDirectory, "Reference");
    private static readonly string Jpeg = Path.Combine(Folder, "monkey12.jpg");
    private static readonly string Source = Path.Combine(Folder, "monkey16.png");

    [Fact]
    public void ATwelveBitJpegDecodesToSixteenBitsAndIdentifiesSo()
    {
        using var image = Image.Load(Jpeg);
        var info = Image.Identify(Jpeg);

        Assert.Equal(PixelFormat.Rgb16, image.Format);
        Assert.Equal(PixelFormat.Rgb16, info.PixelFormat);
        Assert.Equal((149, 227), (image.Width, image.Height));
        Assert.Equal(12, image.Metadata.GetFormatMetadata<JpegMetadata>()!.Precision);
        Assert.NotNull(image.GetColorProfile());
    }

    [Fact]
    public void ATwelveBitJpegMatchesThePictureItWasEncodedFrom()
    {
        using var decoded = Image.Load(Jpeg);
        using var source = Image.Load(Source);

        var psnr = Psnr(Values(decoded), Values(source));
        Assert.True(psnr >= 43, $"PSNR {psnr:0.00} dB");
    }

    [Fact]
    public void TwelveBitsAreKeptNotRoundedToEight()
    {
        using var decoded = Image.Load(Jpeg);
        var values = Values(decoded);

        // Eight bits widened to sixteen are multiples of 257; twelve bits are not, and take
        // many more distinct values.
        Assert.Contains(values, v => v % 257 != 0);
        Assert.True(values.Distinct().Count() > 1024, $"{values.Distinct().Count()} distinct values");
    }

    [Theory]
    [InlineData(75, 114)]
    [InlineData(38, 57)]
    [InlineData(19, 29)]
    public void ATwelveBitJpegDecodesToSizeInTheFrequencyDomain(int width, int height)
    {
        using var reduced = Image.Load(Jpeg, new LoadOptions { TargetSize = new Size(width, height) });
        using var full = Image.Load(Jpeg);
        full.Apply(p => p.Resize(new Processing.ResizeOptions { Size = new Size(width, height), Mode = Processing.FitMode.Stretch }));

        Assert.Equal(PixelFormat.Rgb16, reduced.Format);
        Assert.Equal((width, height), (reduced.Width, reduced.Height));
        var psnr = Psnr(Values(reduced), Values(full));
        Assert.True(psnr >= 29, $"PSNR {psnr:0.00} dB");
    }

    [Fact]
    public void ATwelveBitJpegConvertsToEightBits()
    {
        using var decoded = Image.Load(Jpeg);
        using var narrow = decoded.ConvertTo(PixelFormat.Rgb8);
        var wide = Values(decoded);
        var bytes = new byte[narrow.Width * narrow.Height * 3];
        narrow.CopyPixels(bytes, ExchangeFormat.Rgb8);

        for (var i = 0; i < bytes.Length; i++)
        {
            Assert.InRange(bytes[i] - wide[i] / 257.0, -1, 1);
        }
    }

    private static ushort[] Values(Image image)
    {
        var values = new ushort[image.Width * image.Height * 3];
        var bytes = new byte[values.Length * 2];
        image.CopyPixels(bytes, ExchangeFormat.Rgb16);
        Buffer.BlockCopy(bytes, 0, values, 0, bytes.Length);
        return values;
    }

    private static double Psnr(ushort[] a, ushort[] b)
    {
        Assert.Equal(a.Length, b.Length);
        double sum = 0;
        for (var i = 0; i < a.Length; i++)
        {
            var d = (a[i] - b[i]) / 65535.0;
            sum += d * d;
        }

        return sum == 0 ? 99 : 10 * Math.Log10(a.Length / sum);
    }
}
