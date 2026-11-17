using System.Buffers.Binary;
using Indiko.Imaging.Formats.Bmp;
using Indiko.Imaging.Formats.Png;
using Indiko.Imaging.Processing;
using Indiko.Imaging.Processing.Quantization;

namespace Indiko.Imaging.Formats.Icon;

/// <summary>How the images of an icon are stored.</summary>
public enum IconCompression
{
    /// <summary>PNG for 256-pixel images, bitmaps with an AND mask for smaller ones: what every reader accepts.</summary>
    Auto,

    /// <summary>Every image as PNG.</summary>
    Png,

    /// <summary>Every image as a bitmap with an AND mask.</summary>
    Bitmap,
}

/// <summary>
/// Writes Windows icons. <see cref="ImageEncoder.Encode"/> writes one image, or one per size of
/// <see cref="Sizes"/>; <see cref="Encode(IReadOnlyList{Image}, Stream)"/> writes several.
/// </summary>
public sealed class IconEncoder : ImageEncoder
{
    /// <summary>The sizes Windows commonly asks for: 16, 24, 32, 48, 64, 128 and 256.</summary>
    public static IReadOnlyList<int> StandardSizes { get; } = [16, 24, 32, 48, 64, 128, 256];

    /// <inheritdoc/>
    public override ImageFormat Format => ImageFormats.Ico;

    /// <summary>
    /// Square sizes to generate from the image, each 1 to 256: the image is fitted inside and
    /// padded with transparency. Null writes the image as it is, scaled down to fit 256 × 256 if
    /// it is larger.
    /// </summary>
    public IReadOnlyList<int>? Sizes { get; init; }

    /// <summary>How each image is stored.</summary>
    public IconCompression Compression { get; init; } = IconCompression.Auto;

    /// <summary>Bits per pixel of images stored as bitmaps: 1, 4, 8, 24 or 32. Only 32 keeps partial transparency.</summary>
    public int BitsPerPixel { get; init; } = 32;

    /// <summary>The quantiser for 1- to 8-bit images; null uses a Wu quantiser with as many colours as the depth holds.</summary>
    public ColorQuantizer? Quantizer { get; init; }

    /// <summary>Write each image of <paramref name="images"/> (its first frame) as one entry, in order.</summary>
    public void Encode(IReadOnlyList<Image> images, Stream destination)
    {
        ArgumentNullException.ThrowIfNull(images);
        ArgumentNullException.ThrowIfNull(destination);
        IconWriter.Write(destination, images, sizes: null, Compression, BitsPerPixel, Quantizer, cursor: false, default);
    }

    /// <inheritdoc/>
    protected override void EncodeCore(Image image, Stream destination) =>
        IconWriter.Write(destination, [image], Sizes, Compression, BitsPerPixel, Quantizer, cursor: false, default);
}

/// <summary>
/// Writes Windows cursors: icons with a hotspot. <see cref="Hotspot"/> is in the pixels of the
/// image given (the first image, for several) and is scaled to every other size.
/// </summary>
public sealed class CursorEncoder : ImageEncoder
{
    /// <inheritdoc/>
    public override ImageFormat Format => ImageFormats.Cur;

    /// <summary>The pointer's position within the image.</summary>
    public Point Hotspot { get; init; }

    /// <summary>Square sizes to generate from the image, as <see cref="IconEncoder.Sizes"/>.</summary>
    public IReadOnlyList<int>? Sizes { get; init; }

    /// <summary>How each image is stored.</summary>
    public IconCompression Compression { get; init; } = IconCompression.Auto;

    /// <summary>Bits per pixel of images stored as bitmaps: 1, 4, 8, 24 or 32.</summary>
    public int BitsPerPixel { get; init; } = 32;

    /// <summary>The quantiser for 1- to 8-bit images.</summary>
    public ColorQuantizer? Quantizer { get; init; }

    /// <summary>Write each image of <paramref name="images"/> as one entry, in order.</summary>
    public void Encode(IReadOnlyList<Image> images, Stream destination)
    {
        ArgumentNullException.ThrowIfNull(images);
        ArgumentNullException.ThrowIfNull(destination);
        IconWriter.Write(destination, images, sizes: null, Compression, BitsPerPixel, Quantizer, cursor: true, Hotspot);
    }

    /// <inheritdoc/>
    protected override void EncodeCore(Image image, Stream destination) =>
        IconWriter.Write(destination, [image], Sizes, Compression, BitsPerPixel, Quantizer, cursor: true, Hotspot);
}

/// <summary>Writes the ICONDIR structure and its entries.</summary>
internal static class IconWriter
{
    public static void Write(
        Stream destination, IReadOnlyList<Image> sources, IReadOnlyList<int>? sizes, IconCompression compression, int bits, ColorQuantizer? quantizer, bool cursor, Point hotspot)
    {
        var bytes = Build(sources, sizes, compression, bits, quantizer, cursor, hotspot);
        destination.Write(bytes);
    }

    public static byte[] Build(IReadOnlyList<Image> sources, IReadOnlyList<int>? sizes, IconCompression compression, int bits, ColorQuantizer? quantizer, bool cursor, Point hotspot)
    {
        if (bits is not (1 or 4 or 8 or 24 or 32))
        {
            throw new NotSupportedException($"Icon bitmaps have 1, 4, 8, 24 or 32 bits per pixel, not {bits}.");
        }

        if (sources.Count is 0 or > ushort.MaxValue)
        {
            throw new ArgumentException("An icon holds 1 to 65535 images.", nameof(sources));
        }

        var reference = sources[0];
        var images = new List<Image>();
        try
        {
            if (sizes is not null)
            {
                if (sizes.Count == 0)
                {
                    throw new ArgumentException("At least one size is needed.", nameof(sizes));
                }

                foreach (var size in sizes)
                {
                    if (size is < 1 or > 256)
                    {
                        throw new ArgumentOutOfRangeException(nameof(sizes), size, "Icon sizes are 1 to 256.");
                    }

                    images.Add(Fit(reference, size, size, pad: true));
                }
            }
            else
            {
                foreach (var source in sources)
                {
                    images.Add(source.Width <= 256 && source.Height <= 256 ? ToRgba(source) : Fit(source, 256, 256, pad: false));
                }
            }

            var entries = new List<(byte[] Data, int Width, int Height, int Bits, Point Hotspot)>(images.Count);
            foreach (var image in images)
            {
                var spot = cursor
                    ? new Point(
                        Math.Clamp((int)((long)hotspot.X * image.Width / reference.Width), 0, image.Width - 1),
                        Math.Clamp((int)((long)hotspot.Y * image.Height / reference.Height), 0, image.Height - 1))
                    : default;
                var png = compression == IconCompression.Png || (compression == IconCompression.Auto && (image.Width >= 256 || image.Height >= 256));
                entries.Add(png
                    ? (EncodePng(image), image.Width, image.Height, 32, spot)
                    : (EncodeBitmap(image, bits, quantizer), image.Width, image.Height, bits, spot));
            }

            return Assemble(entries, cursor);
        }
        finally
        {
            foreach (var image in images)
            {
                image.Dispose();
            }
        }
    }

    internal static byte[] Assemble(List<(byte[] Data, int Width, int Height, int Bits, Point Hotspot)> entries, bool cursor)
    {
        var total = 6 + (16 * entries.Count) + entries.Sum(e => (long)e.Data.Length);
        if (total > Array.MaxLength)
        {
            throw new InvalidOperationException("The icon would be larger than 2 GiB.");
        }

        var output = new byte[total];
        var span = output.AsSpan();
        BinaryPrimitives.WriteUInt16LittleEndian(span[2..], cursor ? (ushort)2 : (ushort)1);
        BinaryPrimitives.WriteUInt16LittleEndian(span[4..], (ushort)entries.Count);
        var offset = 6 + (16 * entries.Count);
        for (var i = 0; i < entries.Count; i++)
        {
            var (data, width, height, bits, spot) = entries[i];
            var d = span.Slice(6 + (16 * i), 16);
            d[0] = (byte)(width >= 256 ? 0 : width);
            d[1] = (byte)(height >= 256 ? 0 : height);
            d[2] = (byte)(bits < 8 ? 1 << bits : 0);
            BinaryPrimitives.WriteUInt16LittleEndian(d[4..], cursor ? (ushort)spot.X : (ushort)1);
            BinaryPrimitives.WriteUInt16LittleEndian(d[6..], cursor ? (ushort)spot.Y : (ushort)bits);
            BinaryPrimitives.WriteUInt32LittleEndian(d[8..], (uint)data.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(d[12..], (uint)offset);
            data.CopyTo(span[offset..]);
            offset += data.Length;
        }

        return output;
    }

    private static Image ToRgba(Image source)
    {
        if (source.Frames.Count == 1)
        {
            return source.ConvertTo(PixelFormat.Rgba8);
        }

        // Only the first frame becomes an icon image.
        using var first = source.Clone();
        while (first.Frames.Count > 1)
        {
            first.Frames.RemoveAt(first.Frames.Count - 1);
        }

        return first.ConvertTo(PixelFormat.Rgba8);
    }

    private static Image Fit(Image source, int width, int height, bool pad)
    {
        using var rgba = ToRgba(source);
        if (rgba.Width == width && rgba.Height == height)
        {
            return rgba.Clone();
        }

        return rgba.Derive(p => p.Resize(new ResizeOptions
        {
            Size = new Size(width, height),
            Mode = pad ? FitMode.Pad : FitMode.Max,
            Filter = Resampler.Lanczos3,
            PadColor = default,
        }));
    }

    private static byte[] EncodePng(Image image)
    {
        using var stream = new MemoryStream();
        image.Save(stream, new PngEncoder { SkipMetadata = true });
        return stream.ToArray();
    }

    internal static byte[] EncodeBitmap(Image image, int bits, ColorQuantizer? quantizer)
    {
        var pixels = image.Frames.Root.Pixels;
        Image? cleared = null;
        if (bits < 32 && pixels.Format.HasAlpha)
        {
            // Under a set mask bit the screen is XORed with the image: transparent pixels must be black.
            cleared = image.Clone();
            for (var y = 0; y < cleared.Height; y++)
            {
                var row = cleared.Frames.Root.GetRow<Rgba8>(y);
                for (var x = 0; x < row.Length; x++)
                {
                    if (row[x].A < 128)
                    {
                        row[x] = default;
                    }
                }
            }

            pixels = cleared.Frames.Root.Pixels;
        }

        try
        {
            var encoder = new BmpEncoder { BitsPerPixel = bits, Quantizer = quantizer, SkipMetadata = true };
            return encoder.EncodeIconEntry(pixels, image.Configuration, bits);
        }
        finally
        {
            cleared?.Dispose();
        }
    }
}
