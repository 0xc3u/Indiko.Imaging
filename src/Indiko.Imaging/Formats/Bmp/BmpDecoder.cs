namespace Indiko.Imaging.Formats.Bmp;

/// <summary>What pixels become that a run-length encoded bitmap never writes (skipped by a delta or an end-of-line or end-of-bitmap escape).</summary>
public enum BmpSkippedPixels
{
    /// <summary>Transparent black. The image is then decoded with alpha, but only if a pixel was actually skipped.</summary>
    Transparent,

    /// <summary>Opaque black.</summary>
    Black,

    /// <summary>The first colour of the colour table.</summary>
    FirstPaletteColor,
}

/// <summary>
/// Decodes BMP files with options beyond <see cref="LoadOptions"/>. <see cref="Image.Load(byte[], LoadOptions?)"/>
/// decodes bitmaps as <see cref="Default"/> does.
/// </summary>
/// <remarks>
/// Uncompressed 24-bit and opaque 32-bit bitmaps, 16-bit bitmaps without alpha and bitmaps with a
/// colour table decode to <see cref="PixelFormat.Rgb8"/>; bitmaps whose bitfields include alpha
/// decode to <see cref="PixelFormat.Rgba8"/>. A 32-bit bitmap without bitfields is opaque: its
/// fourth byte is unused, as the format defines it, whatever an alpha mask in a V4 or V5 header
/// says. Run-length encoded bitmaps decode to <see cref="PixelFormat.Rgb8"/>, or to
/// <see cref="PixelFormat.Rgba8"/> when pixels were skipped and <see cref="SkippedPixels"/> is
/// <see cref="BmpSkippedPixels.Transparent"/>.
/// </remarks>
public sealed class BmpDecoder
{
    /// <summary>The decoder <see cref="Image.Load(byte[], LoadOptions?)"/> uses.</summary>
    public static BmpDecoder Default { get; } = new();

    /// <summary>What pixels become that run-length encoding skips.</summary>
    public BmpSkippedPixels SkippedPixels { get; init; } = BmpSkippedPixels.Transparent;

    /// <summary>Decode a BMP file held in memory.</summary>
    /// <exception cref="InvalidImageContentException">The content is not a valid bitmap.</exception>
    /// <exception cref="ImageFormatNotSupportedException">The bitmap uses a compression that is not supported.</exception>
    public Image Decode(ReadOnlyMemory<byte> data, LoadOptions? options = null)
    {
        var image = DibDecoder.DecodeFile(data, options ?? LoadOptions.Default, SkippedPixels);
        image.Metadata.SourceFormat ??= ImageFormats.Bmp;
        return image;
    }

    /// <summary>Decode a BMP file from a stream, from its current position.</summary>
    /// <exception cref="InvalidImageContentException">The content is not a valid bitmap.</exception>
    /// <exception cref="ImageFormatNotSupportedException">The bitmap uses a compression that is not supported.</exception>
    public Image Decode(Stream stream, LoadOptions? options = null)
    {
        options ??= LoadOptions.Default;
        using var source = ImageSource.FromStream(stream, options.Configuration);
        return Decode(source.GetAllMemory(), options);
    }
}
