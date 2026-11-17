namespace Indiko.Imaging.Formats.Bmp;

/// <summary>How a bitmap's pixels were stored (the biCompression field).</summary>
public enum BmpCompression
{
    /// <summary>BI_RGB: uncompressed.</summary>
    Rgb = 0,

    /// <summary>BI_RLE8.</summary>
    Rle8 = 1,

    /// <summary>BI_RLE4.</summary>
    Rle4 = 2,

    /// <summary>BI_BITFIELDS.</summary>
    Bitfields = 3,

    /// <summary>BI_JPEG: an embedded JPEG file.</summary>
    Jpeg = 4,

    /// <summary>BI_PNG: an embedded PNG file.</summary>
    Png = 5,

    /// <summary>BI_ALPHABITFIELDS.</summary>
    AlphaBitfields = 6,

    /// <summary>OS/2 2.x RLE24.</summary>
    Rle24 = 100,

    /// <summary>OS/2 2.x one-dimensional Huffman.</summary>
    Huffman1D = 101,
}

/// <summary>
/// What a bitmap states about its layout: read on decode, and used by <see cref="BmpEncoder"/> for
/// settings not set explicitly where the image still fits them. An indexed bitmap's colour table
/// is <see cref="ImageMetadata.Palette"/>.
/// </summary>
public sealed class BmpMetadata : IFormatMetadata
{
    /// <summary>Bits per pixel: 1, 2, 4, 8, 16, 24 or 32.</summary>
    public int BitsPerPixel { get; set; } = 24;

    /// <summary>
    /// The size of the information header, which names its version: 12 (BITMAPCOREHEADER or OS/2
    /// 1.x), 16 to 64 (OS/2 2.x), 40 (BITMAPINFOHEADER), 52 and 56 (with masks), 108 (V4), 124 (V5).
    /// </summary>
    public int InfoHeaderSize { get; set; } = 40;

    /// <summary>Whether the header is one of the OS/2 layouts.</summary>
    public bool IsOs2 { get; set; }

    /// <summary>The compression.</summary>
    public BmpCompression Compression { get; set; }

    /// <summary>Whether rows were stored top to bottom (a negative height).</summary>
    public bool TopDown { get; set; }

    /// <summary>The red, green, blue and alpha masks of a bitfields bitmap, or of the 16- and 32-bit defaults.</summary>
    public (uint Red, uint Green, uint Blue, uint Alpha) Masks { get; set; }

    /// <inheritdoc/>
    public IFormatMetadata Clone() => (BmpMetadata)MemberwiseClone();
}
