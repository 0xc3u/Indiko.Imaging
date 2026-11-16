using Indiko.Imaging.Conversion;

namespace Indiko.Imaging.Tests;

/// <summary>Conversions between pixel layouts are exact where the layouts allow it.</summary>
public sealed class PixelConversionTests
{
    private static byte[] RandomBytes(int count, int seed)
    {
        var bytes = new byte[count];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }

    public static TheoryData<ExchangeFormat, ExchangeFormat, int> FastPairs => new()
    {
        { ExchangeFormat.Rgba8, ExchangeFormat.Bgra8, 0 },
        { ExchangeFormat.Bgra8, ExchangeFormat.Rgba8, 0 },
        { ExchangeFormat.Rgba8, ExchangeFormat.Argb8, 0 },
        { ExchangeFormat.Argb8, ExchangeFormat.Rgba8, 0 },
        { ExchangeFormat.Rgba8, ExchangeFormat.Abgr8, 0 },
        { ExchangeFormat.Rgb8, ExchangeFormat.Bgr8, 0 },
        { ExchangeFormat.Rgb8, ExchangeFormat.Rgba8, 0 },
        { ExchangeFormat.Rgba8, ExchangeFormat.Rgb8, 0 },
        { ExchangeFormat.Rgba8, ExchangeFormat.RgbaF32, 0 },
        { ExchangeFormat.Rgba8, ExchangeFormat.Rgba8Premultiplied, 0 },
        { ExchangeFormat.Gray8, ExchangeFormat.Rgba8, 0 },
        { ExchangeFormat.Rgba8, ExchangeFormat.Gray8, 1 },
        { ExchangeFormat.Rgb8, ExchangeFormat.Gray8, 1 },
    };

    [Theory]
    [MemberData(nameof(FastPairs))]
    public void EveryFastPathAgreesWithTheGeneralPath(ExchangeFormat from, ExchangeFormat to, int tolerance)
    {
        // Odd lengths exercise both the vector loops and the scalar tails.
        foreach (var count in new[] { 1, 3, 7, 15, 16, 17, 63, 1000, 1001 })
        {
            var fromCodec = PixelConverter.CodecFor(from);
            var toCodec = PixelConverter.CodecFor(to);
            var source = RandomBytes(count * fromCodec.BytesPerPixel, count);
            var fast = new byte[count * toCodec.BytesPerPixel];
            var general = new byte[fast.Length];

            FastPaths.Find(from, to)!(source, fast, count);
            PixelConverter.General(fromCodec, source, toCodec, general, count);

            if (to is ExchangeFormat.RgbaF32)
            {
                var a = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(fast);
                var b = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(general);
                for (var i = 0; i < a.Length; i++)
                {
                    Assert.Equal(b[i], a[i], 6);
                }
            }
            else
            {
                for (var i = 0; i < fast.Length; i++)
                {
                    Assert.True(Math.Abs(fast[i] - general[i]) <= tolerance, $"{from}->{to}, {count} px, byte {i}: fast {fast[i]}, general {general[i]}");
                }
            }
        }
    }

    [Fact]
    public void FloatToBytesRoundsAndClamps()
    {
        float[] values = [-0.5f, 0f, 0.5f / 255f, 1.49f / 255f, 0.5f, 1f, 1.5f, float.NaN, 0, 0, 0, 0, 0, 0, 0, 0, 0.25f];
        var bytes = new byte[values.Length];
        FastPaths.F32ToU8x4(System.Runtime.InteropServices.MemoryMarshal.AsBytes(values.AsSpan()), bytes, values.Length / 4);
        FastPaths.F32ToU8x4(System.Runtime.InteropServices.MemoryMarshal.AsBytes(values.AsSpan(16)), bytes.AsSpan(16), 0);

        Assert.Equal(0, bytes[0]);
        Assert.Equal(0, bytes[1]);
        Assert.Equal(1, bytes[2]);
        Assert.Equal(1, bytes[3]);
        Assert.Equal(128, bytes[4]);
        Assert.Equal(255, bytes[5]);
        Assert.Equal(255, bytes[6]);
    }

    [Fact]
    public void PremultiplicationIsExactlyRounded()
    {
        var source = new byte[256 * 256 * 4];
        var i = 0;
        for (var a = 0; a < 256; a++)
        {
            for (var c = 0; c < 256; c++)
            {
                source[i++] = (byte)c;
                source[i++] = (byte)(255 - c);
                source[i++] = (byte)(c / 2);
                source[i++] = (byte)a;
            }
        }

        var result = new byte[source.Length];
        FastPaths.Premultiply8(source, result, source.Length / 4);

        for (var p = 0; p < source.Length; p += 4)
        {
            var a = source[p + 3];
            for (var k = 0; k < 3; k++)
            {
                var expected = (int)Math.Round(source[p + k] * a / 255.0, MidpointRounding.AwayFromZero);
                Assert.Equal(expected, result[p + k]);
            }

            Assert.Equal(a, result[p + 3]);
        }
    }

    public static TheoryData<ExchangeFormat> LosslessLayouts => new()
    {
        ExchangeFormat.Rgba8, ExchangeFormat.Bgra8, ExchangeFormat.Argb8, ExchangeFormat.Abgr8, ExchangeFormat.Rgb8,
        ExchangeFormat.Bgr8, ExchangeFormat.Gray8, ExchangeFormat.GrayAlpha8, ExchangeFormat.Gray16, ExchangeFormat.Rgb16,
        ExchangeFormat.Rgba16, ExchangeFormat.RgbaF32, ExchangeFormat.Bgr565, ExchangeFormat.Bgra4444, ExchangeFormat.Bgra5551,
        ExchangeFormat.Rgba1010102, ExchangeFormat.Rg16, ExchangeFormat.Short4, ExchangeFormat.Alpha8,
    };

    [Theory]
    [MemberData(nameof(LosslessLayouts))]
    public void BringingPixelsInAndCopyingThemOutLosesNothing(ExchangeFormat layout)
    {
        const int Width = 37, Height = 5;
        var bpp = PixelConverter.BytesPerPixel(layout);
        var source = RandomBytes(Width * Height * bpp, (int)layout);
        if (layout == ExchangeFormat.RgbaF32)
        {
            var floats = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(source.AsSpan());
            for (var i = 0; i < floats.Length; i++)
            {
                floats[i] = (i % 97) / 96f;
            }
        }

        using var image = Image.FromPixels(source, Width, Height, layout);
        var copy = new byte[source.Length];
        image.CopyPixels(copy, layout);

        Assert.Equal(source, copy);
    }

    [Fact]
    public void AnImageTakesTheStorageThatHoldsItsLayout()
    {
        using var bgra = Image.FromPixels(new byte[4 * 4], 2, 2, ExchangeFormat.Bgra8);
        using var bgr565 = Image.FromPixels(new byte[2 * 4], 2, 2, ExchangeFormat.Bgr565);
        using var r10 = Image.FromPixels(new byte[4 * 4], 2, 2, ExchangeFormat.Rgba1010102);

        Assert.Equal(PixelFormat.Rgba8, bgra.Format);
        Assert.Equal(PixelFormat.Rgb8, bgr565.Format);
        Assert.Equal(PixelFormat.Rgba16, r10.Format);
    }

    [Fact]
    public void GreyBecomesColourWithEqualChannelsAndColourBecomesGreyByBt709()
    {
        using var image = Image.FromPixels([255, 0, 0, 255], 1, 1, ExchangeFormat.Rgba8);
        var gray = new byte[1];
        image.CopyPixels(gray, ExchangeFormat.Gray8);
        Assert.Equal(54, gray[0]); // 0.2126 × 255

        using var grey = Image.FromPixels([200], 1, 1, ExchangeFormat.Gray8);
        var rgb = new byte[3];
        grey.CopyPixels(rgb, ExchangeFormat.Rgb8);
        Assert.Equal([200, 200, 200], rgb);
    }

    [Fact]
    public void APremultipliedFormatIsOnlyAllowedWithAlpha()
    {
        Assert.Throws<ArgumentException>(() => new PixelFormat(ColorModel.Rgb, ComponentType.U8, premultiplied: true));
        Assert.Equal(4, PixelFormat.Rgba8.BytesPerPixel);
        Assert.Equal(16, PixelFormat.RgbaF32.BytesPerPixel);
        Assert.Equal("Rgba8P", PixelFormat.Rgba8Premultiplied.ToString());
    }
}
