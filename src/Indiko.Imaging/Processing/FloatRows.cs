using System.Runtime.InteropServices;
using Indiko.Imaging.Conversion;
using Indiko.Imaging.Memory;

namespace Indiko.Imaging.Processing;

/// <summary>
/// Rows of any storage as float RGBA and back: the common ground of passes that look at
/// neighbourhoods. 8-bit RGBA takes the vectorised path.
/// </summary>
internal static class FloatRows
{
    /// <summary>Read <paramref name="count"/> pixels of row <paramref name="y"/> from column <paramref name="x"/>.</summary>
    /// <param name="buffer">The pixels.</param>
    /// <param name="y">The row.</param>
    /// <param name="x">The first column.</param>
    /// <param name="count">How many pixels.</param>
    /// <param name="rgba">Receives four floats per pixel.</param>
    /// <param name="premultiplied">Produce premultiplied values (whatever the storage holds).</param>
    public static void Read(PixelBuffer buffer, int y, int x, int count, Span<float> rgba, bool premultiplied)
    {
        var format = buffer.Format;
        var bpp = format.BytesPerPixel;
        var source = buffer.GetRow(y).Slice(x * bpp, count * bpp);
        var target = rgba[..(count * 4)];
        if (format.Component == ComponentType.U8 && format.Model == ColorModel.Rgba)
        {
            FastPaths.U8ToF32x4(source, MemoryMarshal.AsBytes(target), count);
        }
        else
        {
            PixelConverter.CodecFor(format).ToRgbaF(source, target, count);
        }

        if (premultiplied && !format.Premultiplied)
        {
            PixelConverter.Premultiply(target);
        }
        else if (!premultiplied && format.Premultiplied)
        {
            PixelConverter.Unpremultiply(target);
        }
    }

    /// <summary>Read a whole row.</summary>
    public static void Read(PixelBuffer buffer, int y, Span<float> rgba, bool premultiplied) =>
        Read(buffer, y, 0, buffer.Width, rgba, premultiplied);

    /// <summary>
    /// Write <paramref name="count"/> pixels to row <paramref name="y"/> at column <paramref name="x"/>.
    /// <paramref name="rgba"/> may be changed in the process.
    /// </summary>
    /// <param name="buffer">The pixels.</param>
    /// <param name="y">The row.</param>
    /// <param name="x">The first column.</param>
    /// <param name="count">How many pixels.</param>
    /// <param name="rgba">Four floats per pixel.</param>
    /// <param name="premultiplied">Whether <paramref name="rgba"/> holds premultiplied values.</param>
    public static void Write(PixelBuffer buffer, int y, int x, int count, Span<float> rgba, bool premultiplied)
    {
        var format = buffer.Format;
        var bpp = format.BytesPerPixel;
        var target = buffer.GetRow(y).Slice(x * bpp, count * bpp);
        var source = rgba[..(count * 4)];
        if (premultiplied && !format.Premultiplied)
        {
            PixelConverter.Unpremultiply(source);
        }
        else if (!premultiplied && format.Premultiplied)
        {
            PixelConverter.Premultiply(source);
        }

        if (format.Component == ComponentType.U8 && format.Model == ColorModel.Rgba)
        {
            FastPaths.F32ToU8x4(MemoryMarshal.AsBytes(source), target, count);
        }
        else
        {
            PixelConverter.CodecFor(format).FromRgbaF(source, target, count);
        }
    }

    /// <summary>Write a whole row.</summary>
    public static void Write(PixelBuffer buffer, int y, Span<float> rgba, bool premultiplied) =>
        Write(buffer, y, 0, buffer.Width, rgba, premultiplied);
}
