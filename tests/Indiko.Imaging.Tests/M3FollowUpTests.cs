using System.Buffers.Binary;
using Indiko.Imaging.Processing;
using Indiko.Imaging.Processing.Compositing;

namespace Indiko.Imaging.Tests;

/// <summary>Area restriction for the first colour operations, linear-light compositing, EXIF dimensions after auto-orient.</summary>
public sealed class M3FollowUpTests
{
    private static Image Noise(int width, int height, int seed)
    {
        var bytes = new byte[width * height * 4];
        new Random(seed).NextBytes(bytes);
        return Image.FromPixels(bytes, width, height, ExchangeFormat.Rgba8);
    }

    private static byte[] Rgba(Image image)
    {
        var bytes = new byte[image.Width * image.Height * 4];
        image.CopyPixels(bytes, ExchangeFormat.Rgba8);
        return bytes;
    }

    public static TheoryData<string> Operations => new() { "invert", "brightness", "contrast", "grayscale" };

    private static void Apply(ProcessingBuilder p, string op, Rectangle? area)
    {
        switch (op)
        {
            case "invert":
                p.Invert(1, area);
                break;
            case "brightness":
                p.Brightness(1.3f, area);
                break;
            case "contrast":
                p.Contrast(1.4f, area);
                break;
            default:
                p.Grayscale(LumaWeights.Bt709, 1, area);
                break;
        }
    }

    [Theory]
    [MemberData(nameof(Operations))]
    public void AnAreaChangesExactlyThePixelsInside(string op)
    {
        using var image = Noise(40, 30, op.Length);
        var area = new Rectangle(7, 5, 20, 12);
        using var whole = image.Derive(p => Apply(p, op, null));
        using var restricted = image.Derive(p => Apply(p, op, area));

        var original = Rgba(image);
        var all = Rgba(whole);
        var part = Rgba(restricted);
        for (var y = 0; y < 30; y++)
        {
            for (var x = 0; x < 40; x++)
            {
                var inside = x >= area.X && x < area.Right && y >= area.Y && y < area.Bottom;
                for (var c = 0; c < 4; c++)
                {
                    var i = (y * 40 + x) * 4 + c;
                    Assert.True((inside ? all[i] : original[i]) == part[i], $"{op} at ({x},{y}) channel {c}");
                }
            }
        }
    }

    [Fact]
    public void LinearCompositingAveragesLight()
    {
        // Half-transparent white over black: half the light is code value 188, not 128.
        using var black = Image.Create(4, 4, PixelFormat.Rgba8, new RgbaF(0, 0, 0, 1));
        using var white = Image.Create(4, 4, PixelFormat.Rgba8, new RgbaF(1, 1, 1, 0.5f));

        using var encoded = black.Derive(p => p.DrawImage(white, new Point(0, 0)));
        using var linear = black.Derive(p => p.DrawImage(white, new Point(0, 0), linear: true));

        Assert.InRange(Rgba(encoded)[0], 127, 128);
        Assert.InRange(Rgba(linear)[0], 187, 189);
        Assert.Equal(255, Rgba(linear)[3]);
    }

    [Theory]
    [InlineData(BlendMode.Normal)]
    [InlineData(BlendMode.Multiply)]
    [InlineData(BlendMode.Screen)]
    public void LinearCompositingOfOpaqueNormalOrIdentityCasesKeepsCodeValues(BlendMode mode)
    {
        // An opaque Normal source replaces the backdrop; a white Multiply source and a black Screen
        // source leave it: those are exact in either space, up to one level of round-tripping.
        // Both opaque: with a translucent backdrop the formula rightly mixes in the source colour.
        using var backdrop = Noise(16, 8, 3);
        backdrop.Apply(p => p.ProcessRows((pixels, _) =>
        {
            foreach (ref var px in pixels)
            {
                px.A = 1;
            }
        }));
        using var opaque = Noise(16, 8, 4);
        for (var y = 0; y < 8; y++)
        {
            var row = opaque.Frames.Root.GetRow<Rgba8>(y);
            for (var x = 0; x < 16; x++)
            {
                row[x] = mode switch
                {
                    BlendMode.Normal => row[x] with { A = 255 },
                    BlendMode.Multiply => new Rgba8(255, 255, 255, 255),
                    _ => new Rgba8(0, 0, 0, 255),
                };
            }
        }

        using var linear = backdrop.Derive(p => p.DrawImage(opaque, new Point(0, 0), mode, linear: true));
        var expected = mode == BlendMode.Normal ? Rgba(opaque) : Rgba(backdrop);
        var actual = Rgba(linear);
        for (var i = 0; i < actual.Length; i++)
        {
            if (i % 4 == 3)
            {
                continue;
            }

            Assert.InRange(actual[i], expected[i] - 1, expected[i] + 1);
        }
    }

    /// <summary>
    /// A little-endian EXIF block: IFD0 with orientation, ImageWidth and ImageLength and a pointer
    /// to an EXIF IFD holding PixelXDimension and PixelYDimension.
    /// </summary>
    private static byte[] Exif(ushort orientation, (ushort Type, uint Value) width, (ushort Type, uint Value) height, (ushort Type, uint Value) pixelX, (ushort Type, uint Value) pixelY)
    {
        var data = new byte[8 + 2 + 4 * 12 + 4 + 2 + 2 * 12 + 4];
        "II"u8.CopyTo(data);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(2), 42);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4), 8);
        var p = 8;
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(p), 4);
        p += 2;
        void Entry(ushort tag, ushort type, uint value)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(p), tag);
            BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(p + 2), type);
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(p + 4), 1);
            if (type == 3)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(p + 8), (ushort)value);
            }
            else
            {
                BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(p + 8), value);
            }

            p += 12;
        }

        var exifIfd = 8 + 2 + 4 * 12 + 4;
        Entry(0x0100, width.Type, width.Value);
        Entry(0x0101, height.Type, height.Value);
        Entry(0x0112, 3, orientation);
        Entry(0x8769, 4, (uint)exifIfd);
        p += 4; // next IFD: none
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(p), 2);
        p += 2;
        Entry(0xA002, pixelX.Type, pixelX.Value);
        Entry(0xA003, pixelY.Type, pixelY.Value);
        return data;
    }

    private static uint Value(byte[] exif, ushort tag)
    {
        // Search both IFDs of the block built above.
        foreach (var ifd in new[] { 8, 8 + 2 + 4 * 12 + 4 })
        {
            int count = BinaryPrimitives.ReadUInt16LittleEndian(exif.AsSpan(ifd));
            for (var i = 0; i < count; i++)
            {
                var e = ifd + 2 + i * 12;
                if (BinaryPrimitives.ReadUInt16LittleEndian(exif.AsSpan(e)) == tag)
                {
                    return BinaryPrimitives.ReadUInt16LittleEndian(exif.AsSpan(e + 2)) == 3
                        ? BinaryPrimitives.ReadUInt16LittleEndian(exif.AsSpan(e + 8))
                        : BinaryPrimitives.ReadUInt32LittleEndian(exif.AsSpan(e + 8));
                }
            }
        }

        throw new KeyNotFoundException();
    }

    [Theory]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    public void ATransposingOrientationSwapsTheRecordedDimensions(ushort orientation)
    {
        using var image = Image.Create(40, 30, PixelFormat.Rgb8);
        image.Metadata.Exif = Exif(orientation, (4, 40), (3, 30), (4, 40), (3, 30));

        image.AutoOrient();

        Assert.Equal(new Size(30, 40), image.Size);
        var exif = image.Metadata.Exif!;
        Assert.Equal(1u, Value(exif, 0x0112));
        Assert.Equal(30u, Value(exif, 0x0100));
        Assert.Equal(40u, Value(exif, 0x0101));
        Assert.Equal(30u, Value(exif, 0xA002));
        Assert.Equal(40u, Value(exif, 0xA003));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void AnOrientationThatKeepsTheShapeKeepsTheDimensions(ushort orientation)
    {
        using var image = Image.Create(40, 30, PixelFormat.Rgb8);
        image.Metadata.Exif = Exif(orientation, (4, 40), (3, 30), (4, 40), (3, 30));

        image.AutoOrient();

        var exif = image.Metadata.Exif!;
        Assert.Equal(1u, Value(exif, 0x0112));
        Assert.Equal(40u, Value(exif, 0xA002));
        Assert.Equal(30u, Value(exif, 0xA003));
    }

    [Fact]
    public void AValueThatDoesNotFitItsNewTypeLeavesThePairAlone()
    {
        // PixelXDimension 70000 as LONG cannot move into PixelYDimension's SHORT.
        using var image = Image.Create(4, 2, PixelFormat.Rgb8);
        image.Metadata.Exif = Exif(6, (4, 4), (3, 2), (4, 70000), (3, 2));

        image.AutoOrient();

        var exif = image.Metadata.Exif!;
        Assert.Equal(70000u, Value(exif, 0xA002));
        Assert.Equal(2u, Value(exif, 0xA003));
        Assert.Equal(2u, Value(exif, 0x0100)); // the IFD0 pair still swaps
        Assert.Equal(4u, Value(exif, 0x0101));
    }
}
