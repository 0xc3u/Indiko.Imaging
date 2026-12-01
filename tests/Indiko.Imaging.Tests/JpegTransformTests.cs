using Indiko.Imaging.Formats.Jpeg;
using Indiko.Imaging.Fuzz;
using Indiko.Imaging.Icc;
using Indiko.Imaging.Metadata;

namespace Indiko.Imaging.Tests;

/// <summary>Lossless turns and mirrors of a JPEG's coefficients (<see cref="JpegTransform"/>).</summary>
public sealed class JpegTransformTests
{
    private static readonly ExifOrientation[] Every =
    [
        ExifOrientation.TopLeft, ExifOrientation.TopRight, ExifOrientation.BottomRight, ExifOrientation.BottomLeft,
        ExifOrientation.LeftTop, ExifOrientation.RightTop, ExifOrientation.RightBottom, ExifOrientation.LeftBottom,
    ];

    public static TheoryData<ExifOrientation, JpegSubsampling> Cases()
    {
        var data = new TheoryData<ExifOrientation, JpegSubsampling>();
        foreach (var orientation in Every)
        {
            foreach (var subsampling in new[] { JpegSubsampling.Ratio444, JpegSubsampling.Ratio422, JpegSubsampling.Ratio420 })
            {
                data.Add(orientation, subsampling);
            }
        }

        return data;
    }

    private static byte[] Jpeg(int width, int height, JpegSubsampling subsampling, bool progressive = false, Action<Image>? prepare = null)
    {
        using var image = Seeds.Picture(width, height, alpha: false);
        prepare?.Invoke(image);
        using var stream = new MemoryStream();
        image.Save(stream, new JpegEncoder { Quality = 90, Subsampling = subsampling, Progressive = progressive });
        return stream.ToArray();
    }

    private static byte[] Pixels(byte[] jpeg)
    {
        using var image = Image.Load(jpeg);
        var pixels = new byte[image.Width * image.Height * 3];
        image.CopyPixels(pixels, ExchangeFormat.Rgb8);
        return pixels;
    }

    /// <summary>The orientation that turns a picture back.</summary>
    private static ExifOrientation Inverse(ExifOrientation orientation) => orientation switch
    {
        ExifOrientation.RightTop => ExifOrientation.LeftBottom,
        ExifOrientation.LeftBottom => ExifOrientation.RightTop,
        _ => orientation,
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void TurningThereAndBackGivesThePictureExactly(ExifOrientation orientation, JpegSubsampling subsampling)
    {
        var jpeg = Jpeg(64, 48, subsampling);
        Assert.True(JpegTransform.IsExact(jpeg, orientation));

        var turned = JpegTransform.Apply(jpeg, orientation);
        var back = JpegTransform.Apply(turned, Inverse(orientation));

        Assert.Equal(Pixels(jpeg), Pixels(back));
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void TheResultIsThePictureOriented(ExifOrientation orientation, JpegSubsampling subsampling)
    {
        var jpeg = Jpeg(64, 48, subsampling);
        var turned = JpegTransform.Apply(jpeg, orientation);

        using var expected = Image.Load(jpeg);
        expected.Apply(p => p.Orient(orientation));
        using var actual = Image.Load(turned);
        Assert.Equal((expected.Width, expected.Height), (actual.Width, actual.Height));

        var a = new byte[expected.Width * expected.Height * 3];
        var b = new byte[a.Length];
        expected.CopyPixels(a, ExchangeFormat.Rgb8);
        actual.CopyPixels(b, ExchangeFormat.Rgb8);

        // The same coefficients, transformed exactly; the inverse DCT and the chroma upsampling are
        // not symmetric to the last rounding, and a turned 4:2:2 is upsampled vertically instead.
        double sum = 0;
        var largest = 0;
        for (var i = 0; i < a.Length; i++)
        {
            var d = Math.Abs(a[i] - b[i]);
            largest = Math.Max(largest, d);
            sum += d * d;
        }

        var psnr = sum == 0 ? 99 : 10 * Math.Log10(255.0 * 255 * a.Length / sum);
        if (subsampling == JpegSubsampling.Ratio444)
        {
            Assert.True(largest <= 1, $"largest difference {largest}");
        }
        else
        {
            Assert.True(psnr >= 38, $"PSNR {psnr:0.0} dB");
        }
    }

    [Fact]
    public void FourQuarterTurnsGiveThePictureBack()
    {
        var jpeg = Jpeg(64, 48, JpegSubsampling.Ratio420);
        var current = jpeg;
        for (var i = 0; i < 4; i++)
        {
            current = JpegTransform.Apply(current, ExifOrientation.RightTop);
        }

        Assert.Equal(Pixels(jpeg), Pixels(current));
    }

    [Fact]
    public void ACutEdgeMayOnlyEndUpRightOrBottom()
    {
        // 33×17 at 4:2:0 cuts the 16-pixel MCUs on the right and at the bottom.
        var jpeg = Jpeg(33, 17, JpegSubsampling.Ratio420);

        Assert.True(JpegTransform.IsExact(jpeg, ExifOrientation.TopLeft));
        Assert.True(JpegTransform.IsExact(jpeg, ExifOrientation.LeftTop));
        Assert.False(JpegTransform.IsExact(jpeg, ExifOrientation.TopRight));
        Assert.False(JpegTransform.IsExact(jpeg, ExifOrientation.BottomLeft));
        Assert.False(JpegTransform.IsExact(jpeg, ExifOrientation.RightTop));
        Assert.False(JpegTransform.IsExact(jpeg, ExifOrientation.LeftBottom));
        Assert.Throws<InvalidOperationException>(() => JpegTransform.Apply(jpeg, ExifOrientation.RightTop));

        // Transposing is exact at any size, and its own inverse.
        var transposed = JpegTransform.Apply(jpeg, ExifOrientation.LeftTop);
        Assert.Equal((17, 33), (Image.Identify(transposed).Width, Image.Identify(transposed).Height));
        Assert.Equal(Pixels(jpeg), Pixels(JpegTransform.Apply(transposed, ExifOrientation.LeftTop)));
    }

    [Fact]
    public void AProgressiveSourceGivesTheSameFileAsABaselineOne()
    {
        var baseline = Jpeg(64, 48, JpegSubsampling.Ratio420);
        var progressive = Jpeg(64, 48, JpegSubsampling.Ratio420, progressive: true);

        Assert.Equal(
            JpegTransform.Apply(baseline, ExifOrientation.RightTop),
            JpegTransform.Apply(progressive, ExifOrientation.RightTop));
    }

    [Fact]
    public void MetadataSegmentsAreKept()
    {
        var jpeg = Jpeg(64, 48, JpegSubsampling.Ratio420, prepare: image => image.Metadata.SetIccProfile(IccProfile.CreateSrgbV2()));

        var turned = JpegTransform.Apply(jpeg, ExifOrientation.RightTop);

        var before = Image.Identify(jpeg).Metadata;
        var after = Image.Identify(turned).Metadata;
        Assert.Equal(before.GetIccProfile()!.ToBytes(), after.GetIccProfile()!.ToBytes());
    }

    [Fact]
    public void TwelveBitJpegIsNotTransformed()
    {
        var jpeg = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Reference", "monkey12.jpg"));

        Assert.False(JpegTransform.IsExact(jpeg, ExifOrientation.LeftTop));
        Assert.Throws<ImageFormatNotSupportedException>(() => JpegTransform.Apply(jpeg, ExifOrientation.LeftTop));
    }

    [Fact]
    public void WhatIsNotAJpegIsNeverExact()
    {
        Assert.False(JpegTransform.IsExact([], ExifOrientation.RightTop));
        Assert.False(JpegTransform.IsExact([0x89, (byte)'P', (byte)'N', (byte)'G'], ExifOrientation.RightTop));
    }
}
