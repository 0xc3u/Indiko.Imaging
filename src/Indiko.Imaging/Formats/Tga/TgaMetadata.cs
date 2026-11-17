namespace Indiko.Imaging.Formats.Tga;

/// <summary>
/// What a TGA states about its layout: read on decode, and used by <see cref="TgaEncoder"/> for
/// settings not set explicitly. A colour-mapped file's map is <see cref="ImageMetadata.Palette"/>.
/// </summary>
public sealed class TgaMetadata : IFormatMetadata
{
    /// <summary>Bits per pixel as stored (for a colour-mapped image, of the index).</summary>
    public int BitsPerPixel { get; set; } = 24;

    /// <summary>Whether the pixel data was run-length encoded.</summary>
    public TgaCompression Compression { get; set; }

    /// <summary>The row order.</summary>
    public TgaOrigin Origin { get; set; }

    /// <summary>Whether pixels were stored right to left.</summary>
    public bool RightToLeft { get; set; }

    /// <summary>Attribute (alpha) bits per pixel.</summary>
    public int AlphaBits { get; set; }

    /// <summary>Whether the image was colour-mapped (image type 1 or 9).</summary>
    public bool ColorMapped { get; set; }

    /// <summary>Whether the image was grey (image type 3 or 11).</summary>
    public bool Grayscale { get; set; }

    /// <inheritdoc/>
    public IFormatMetadata Clone() => (TgaMetadata)MemberwiseClone();
}
