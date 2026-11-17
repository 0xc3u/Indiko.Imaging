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
        { ExchangeFormat.Abgr8, ExchangeFormat.Rgba8, 0 },
        { ExchangeFormat.Bgr8, ExchangeFormat.Rgb8, 0 },
        { ExchangeFormat.Bgr8, ExchangeFormat.Bgra8, 0 },
        { ExchangeFormat.Bgra8, ExchangeFormat.Bgr8, 0 },
        { ExchangeFormat.Gray8, ExchangeFormat.Rgb8, 0 },
        { ExchangeFormat.RgbaF32, ExchangeFormat.Rgba8, 0 },
        { ExchangeFormat.Bgra8, ExchangeFormat.Bgra8Premultiplied, 0 },
        { ExchangeFormat.Rgba8Premultiplied, ExchangeFormat.Rgba8, 1 },
        { ExchangeFormat.Bgra8Premultiplied, ExchangeFormat.Bgra8, 1 },
        { ExchangeFormat.Rgba8Premultiplied, ExchangeFormat.Bgra8Premultiplied, 0 },
        { ExchangeFormat.Bgra8Premultiplied, ExchangeFormat.Rgba8Premultiplied, 0 },
        { ExchangeFormat.Rgba8Premultiplied, ExchangeFormat.Argb8Premultiplied, 0 },
        { ExchangeFormat.Argb8Premultiplied, ExchangeFormat.Rgba8Premultiplied, 0 },
        { ExchangeFormat.Rgba8Premultiplied, ExchangeFormat.Abgr8Premultiplied, 0 },
        { ExchangeFormat.Abgr8Premultiplied, ExchangeFormat.Rgba8Premultiplied, 0 },
        { ExchangeFormat.Rgba8Premultiplied, ExchangeFormat.RgbaF32Premultiplied, 0 },
        { ExchangeFormat.RgbaF32Premultiplied, ExchangeFormat.Rgba8Premultiplied, 0 },
    };

    /// <summary>
    /// Valid pixels of a layout: premultiplied colour no larger than its alpha, floats in a range
    /// that also reaches past 0..1.
    /// </summary>
    private static byte[] Pixels(ExchangeFormat format, int count, int seed)
    {
        var bytes = RandomBytes(count * format.BytesPerPixel, seed);
        if (format is ExchangeFormat.RgbaF32 or ExchangeFormat.RgbaF32Premultiplied)
        {
            var floats = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(bytes.AsSpan());
            var random = new Random(seed);
            for (var i = 0; i < floats.Length; i++)
            {
                floats[i] = (float)(random.NextDouble() * 1.4 - 0.2);
            }

            if (format == ExchangeFormat.RgbaF32Premultiplied)
            {
                for (var i = 0; i < floats.Length; i += 4)
                {
                    floats[i + 3] = Math.Clamp(floats[i + 3], 0, 1);
                    for (var c = 0; c < 3; c++)
                    {
                        floats[i + c] = Math.Clamp(floats[i + c], 0, floats[i + 3]);
                    }
                }
            }
        }
        else if (format.Alpha == AlphaRepresentation.Premultiplied)
        {
            // 8-bit, four channels: alpha is first for the ARGB and ABGR orders, last otherwise.
            var alphaFirst = format is ExchangeFormat.Argb8Premultiplied or ExchangeFormat.Abgr8Premultiplied;
            for (var i = 0; i < bytes.Length; i += 4)
            {
                var a = alphaFirst ? i : i + 3;
                for (var c = 0; c < 4; c++)
                {
                    if (i + c != a)
                    {
                        bytes[i + c] = (byte)Math.Min(bytes[i + c], bytes[a]);
                    }
                }
            }
        }

        return bytes;
    }

    [Theory]
    [MemberData(nameof(FastPairs))]
    public void EveryFastPathAgreesWithTheGeneralPath(ExchangeFormat from, ExchangeFormat to, int tolerance)
    {
        // Odd lengths exercise both the vector loops and the scalar tails.
        foreach (var count in new[] { 1, 3, 7, 15, 16, 17, 63, 1000, 1001 })
        {
            var fromCodec = PixelConverter.CodecFor(from);
            var toCodec = PixelConverter.CodecFor(to);
            var source = Pixels(from, count, count);
            var fast = new byte[count * toCodec.BytesPerPixel];
            var general = new byte[fast.Length];

            FastPaths.Find(from, to)!(source, fast, count);
            PixelConverter.General(fromCodec, source, toCodec, general, count);

            if (to is ExchangeFormat.RgbaF32 or ExchangeFormat.RgbaF32Premultiplied)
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
        Assert.Equal(0, bytes[7]);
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

    /// <summary>Every layout: each holds its values without loss in the storage it maps to.</summary>
    public static TheoryData<ExchangeFormat> LosslessLayouts => new(Enum.GetValues<ExchangeFormat>());

    [Theory]
    [MemberData(nameof(LosslessLayouts))]
    public void BringingPixelsInAndCopyingThemOutLosesNothing(ExchangeFormat layout)
    {
        const int Width = 37, Height = 5;
        var bpp = PixelConverter.BytesPerPixel(layout);
        var source = RandomBytes(Width * Height * bpp, (int)layout);
        var span = source.AsSpan();
        switch (layout)
        {
            case ExchangeFormat.RgbF32 or ExchangeFormat.RgbaF32 or ExchangeFormat.RgbaF32Premultiplied:
            {
                // Finite values, past 0..1 too: float storage keeps them.
                var floats = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(span);
                for (var i = 0; i < floats.Length; i++)
                {
                    floats[i] = (i % 97) / 48f - 0.5f;
                }

                break;
            }

            case ExchangeFormat.RgbaF16 or ExchangeFormat.RgbaF16Premultiplied or ExchangeFormat.HalfSingle or ExchangeFormat.Half2:
            {
                var halves = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, Half>(span);
                for (var i = 0; i < halves.Length; i++)
                {
                    halves[i] = (Half)((i % 89) / 22f - 1);
                }

                break;
            }

            case ExchangeFormat.NormalizedByte2 or ExchangeFormat.NormalizedByte4:
                // -128 is the one code that reads as another (-127), by the usual convention.
                for (var i = 0; i < span.Length; i++)
                {
                    span[i] = span[i] == 0x80 ? (byte)0x81 : span[i];
                }

                break;

            case ExchangeFormat.NormalizedShort2 or ExchangeFormat.NormalizedShort4:
            {
                var shorts = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, short>(span);
                for (var i = 0; i < shorts.Length; i++)
                {
                    shorts[i] = Math.Max(shorts[i], (short)-32767);
                }

                break;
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

    [Fact]
    public void EveryExchangeFormatDescribesItself()
    {
        foreach (var format in Enum.GetValues<ExchangeFormat>())
        {
            var codec = PixelConverter.CodecFor(format);
            Assert.Equal(codec.BytesPerPixel, format.BytesPerPixel);
            Assert.Equal(codec.BytesPerPixel * 8, format.BitsPerPixel);
            Assert.Equal(format.ChannelCount, format.ChannelBits.Count);
            Assert.Equal(format.BitsPerPixel, format.ChannelBits.Sum());
            Assert.Equal(codec.HasAlpha, format.Alpha != AlphaRepresentation.None);
            Assert.Equal(codec.Premultiplied, format.Alpha == AlphaRepresentation.Premultiplied);
            Assert.Equal(format.Alpha == AlphaRepresentation.None, !format.Storage.HasAlpha);
            Assert.Equal(format.Alpha == AlphaRepresentation.Premultiplied, format.Storage.Premultiplied);
        }

        Assert.Equal([5, 6, 5], ExchangeFormat.Bgr565.ChannelBits);
        Assert.Equal(AlphaRepresentation.Premultiplied, PixelFormat.Rgba8Premultiplied.Alpha);
        Assert.Equal(AlphaRepresentation.None, PixelFormat.Rgb16.Alpha);
        Assert.Equal(16, PixelFormat.RgbaF16.BitsPerComponent);
        Assert.Throws<ArgumentOutOfRangeException>(() => ((ExchangeFormat)999).BitsPerPixel);
    }

    [Fact]
    public void SignedBytesMapLikeSignedShorts()
    {
        // Pairs as red, green: (v + 128) / 255 lands exactly on the 8-bit storage's levels.
        sbyte[] values = [-128, 127, -1, 0, 1, 64];
        using var image = Image.FromPixels(System.Runtime.InteropServices.MemoryMarshal.AsBytes(values.AsSpan()), 3, 1, ExchangeFormat.SByte2);
        Assert.Equal(PixelFormat.Rgb8, image.Format);
        var rgb = new byte[9];
        image.CopyPixels(rgb, ExchangeFormat.Rgb8);
        Assert.Equal(new byte[] { 0, 255, 0, 127, 128, 0, 129, 192, 0 }, rgb);
    }
}
