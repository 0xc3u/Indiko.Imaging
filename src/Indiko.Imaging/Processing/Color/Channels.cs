using System.Runtime.InteropServices;
using Indiko.Imaging.Conversion;
using Indiko.Imaging.Memory;

namespace Indiko.Imaging.Processing;

/// <summary>Where an output channel of a swizzle takes its value from.</summary>
public enum ColorChannel
{
    /// <summary>The red channel.</summary>
    Red,

    /// <summary>The green channel.</summary>
    Green,

    /// <summary>The blue channel.</summary>
    Blue,

    /// <summary>The alpha channel.</summary>
    Alpha,

    /// <summary>The constant 0.</summary>
    Zero,

    /// <summary>The constant 1.</summary>
    One,
}

/// <summary>
/// For each pixel of the output, the pixel of the source it takes its value from. Coordinates
/// outside the source give the fill colour. Called from several threads at once.
/// </summary>
/// <param name="x">Column of the output pixel.</param>
/// <param name="y">Row of the output pixel.</param>
/// <returns>Column and row of the source pixel.</returns>
public delegate (int X, int Y) PixelMapping(int x, int y);

internal static class Swizzle
{
    /// <summary>The swizzle as a permutation matrix with offsets for the constants.</summary>
    public static ColorMatrix Matrix(ColorChannel red, ColorChannel green, ColorChannel blue, ColorChannel alpha)
    {
        var v = new float[20];
        Row(v, 0, red);
        Row(v, 1, green);
        Row(v, 2, blue);
        Row(v, 3, alpha);
        return ColorMatrix.FromArray(v);
    }

    private static void Row(float[] v, int output, ColorChannel from)
    {
        switch (from)
        {
            case ColorChannel.Red or ColorChannel.Green or ColorChannel.Blue or ColorChannel.Alpha:
                v[output * 4 + (int)from] = 1;
                break;
            case ColorChannel.Zero:
                break;
            case ColorChannel.One:
                v[16 + output] = 1;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(from));
        }
    }
}

internal sealed class RemapStep(PixelMapping mapping, Size size, RgbaF fill) : PassStep
{
    internal override Pass Build() => new RemapPass(mapping, size, fill);

    /// <inheritdoc/>
    public override string ToString() => $"Remap({size.Width}x{size.Height})";
}

/// <summary>Every output pixel is a copy of one source pixel, bytes as stored: no filtering, no conversion.</summary>
internal sealed class RemapPass(PixelMapping mapping, Size size, RgbaF fill) : Pass
{
    public override PixelBuffer Run(PassContext context, PixelBuffer source, bool mayModify)
    {
        var format = source.Format;
        var bpp = format.BytesPerPixel;
        var destination = context.Allocate(size.Width, size.Height, format);
        Span<float> color = [fill.R, fill.G, fill.B, fill.A];
        var pixel = new byte[bpp];
        PixelConverter.Convert(ExchangeFormat.RgbaF32, MemoryMarshal.AsBytes(color), format, pixel, 1);
        var width = source.Width;
        var height = source.Height;
        try
        {
            context.ForBands(size.Height, (long)size.Width * 16, (from, to) =>
            {
                for (var y = from; y < to; y++)
                {
                    var output = destination.GetRow(y);
                    for (var x = 0; x < size.Width; x++)
                    {
                        var (sx, sy) = mapping(x, y);
                        var target = output.Slice(x * bpp, bpp);
                        if ((uint)sx < (uint)width && (uint)sy < (uint)height)
                        {
                            source.GetRow(sy).Slice(sx * bpp, bpp).CopyTo(target);
                        }
                        else
                        {
                            pixel.CopyTo(target);
                        }
                    }
                }
            });
        }
        catch
        {
            destination.Dispose();
            throw;
        }

        return destination;
    }
}
