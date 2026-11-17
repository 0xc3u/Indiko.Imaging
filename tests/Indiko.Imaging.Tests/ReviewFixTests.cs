using Indiko.Imaging.Formats.Tiff;
using Indiko.Imaging.Formats.Webp.Lossy;
using Indiko.Imaging.Processing;

namespace Indiko.Imaging.Tests;

/// <summary>Defects found by the API review, each held to its fix.</summary>
public sealed class ReviewFixTests
{
    private static float[] Floats(Image image)
    {
        var bytes = new byte[image.Width * image.Height * 16];
        image.CopyPixels(bytes, ExchangeFormat.RgbaF32);
        return System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(bytes).ToArray();
    }

    private static Image Flat(float value, int size)
    {
        var pixels = new float[size * size * 4];
        for (var i = 0; i < pixels.Length; i += 4)
        {
            (pixels[i], pixels[i + 1], pixels[i + 2], pixels[i + 3]) = (value, value / 2, -0.25f, 1);
        }

        return Image.FromPixels(System.Runtime.InteropServices.MemoryMarshal.AsBytes(pixels.AsSpan()), size, size, ExchangeFormat.RgbaF32);
    }

    [Fact]
    public void ResizingInLinearLightKeepsValuesOutsideTheUnitRange()
    {
        using var image = Flat(4f, 16);
        using var resized = image.Derive(p => p.Resize(new ResizeOptions { Size = new Size(8, 8), Linear = true }));
        var pixels = Floats(resized);
        Assert.Equal(4f, pixels[0], 3);
        Assert.Equal(2f, pixels[1], 3);
        Assert.Equal(-0.25f, pixels[2], 3);
    }

    [Fact]
    public void DrawingInLinearLightKeepsValuesOutsideTheUnitRange()
    {
        using var image = Flat(4f, 8);
        using var overlay = Flat(3f, 4);
        using var drawn = image.Derive(p => p.DrawImage(overlay, new Point(2, 2), opacity: 0.5f, linear: true));
        var pixels = Floats(drawn);
        Assert.Equal(4f, pixels[0], 3);
        var inside = (2 * 8 + 2) * 4;
        Assert.True(pixels[inside] > 3f && pixels[inside] < 4f, $"{pixels[inside]}");
    }

    [Fact]
    public void SixtyFourBitTiffValuesNarrowForAnExifBlock()
    {
        Span<byte> little = stackalloc byte[16];
        BitConverter.TryWriteBytes(little, 7UL);
        BitConverter.TryWriteBytes(little[8..], 0xFFFF_FFFFUL);
        var narrowed = TiffIfdBuilder.Narrow(TiffType.Long8, little, fromBigEndian: false, toBigEndian: true);
        Assert.NotNull(narrowed);
        Assert.Equal(TiffType.Long, narrowed.Value.Type);
        Assert.Equal(new byte[] { 0, 0, 0, 7, 0xFF, 0xFF, 0xFF, 0xFF }, narrowed.Value.Bytes);

        BitConverter.TryWriteBytes(little, -5L);
        var signed = TiffIfdBuilder.Narrow(TiffType.SLong8, little[..8], fromBigEndian: false, toBigEndian: false);
        Assert.Equal(TiffType.SLong, signed!.Value.Type);
        Assert.Equal(-5, BitConverter.ToInt32(signed.Value.Bytes));

        BitConverter.TryWriteBytes(little, 1UL << 32);
        Assert.Null(TiffIfdBuilder.Narrow(TiffType.Ifd8, little[..8], false, false));
    }

    [Fact]
    public unsafe void TheEncodersInverseTransformsMatchTheDecoderForEveryCoefficient()
    {
        var random = new Random(11);
        var coeffs = stackalloc short[16];
        var pred = stackalloc byte[16];
        var a = stackalloc byte[16];
        var b = stackalloc byte[16];
        var wht = stackalloc short[16];
        var mb = new short[256];
        for (var round = 0; round < 20_000; round++)
        {
            for (var i = 0; i < 16; i++)
            {
                // The full 16-bit range, where the 16-bit intermediate wraps.
                coeffs[i] = (short)random.Next(short.MinValue, short.MaxValue + 1);
                pred[i] = (byte)random.Next(256);
            }

            Vp8EncDsp.InverseTransformAdd(coeffs, pred, 4, a, 4);
            Vp8EncDsp.InverseTransformAddScalar(coeffs, pred, 4, b, 4);
            Assert.True(new Span<byte>(a, 16).SequenceEqual(new Span<byte>(b, 16)), $"round {round}");

            Vp8EncDsp.InverseWht(coeffs, wht);
            Vp8DecTransforms.InverseWalsh(new ReadOnlySpan<short>(coeffs, 16), mb);
            for (var i = 0; i < 16; i++)
            {
                Assert.Equal(mb[16 * i], wht[i]);
            }
        }
    }

    [Fact]
    public void EveryPixelStructMatchesItsStorage()
    {
        Check<Rgba8>();
        Check<Rgb8>();
        Check<Gray8>();
        Check<GrayAlpha8>();
        Check<Rgba16>();
        Check<Rgb16>();
        Check<Gray16>();
        Check<GrayAlpha16>();
        Check<RgbaF>();

        static void Check<T>()
            where T : unmanaged, IPixel
        {
            Assert.Equal(T.Format.BytesPerPixel, System.Runtime.CompilerServices.Unsafe.SizeOf<T>());
            using var image = Image.Create(3, 2, T.Format);
            Assert.Equal(3, image.Frames.Root.GetRow<T>(1).Length);
        }
    }
}
