using System.Buffers.Binary;

namespace Indiko.Imaging.Formats.Tga;

/// <summary>How the bytes of one stored pixel (or colour-map entry) become one pixel of storage.</summary>
internal enum TgaPixelKind
{
    /// <summary>Bytes are copied: 8-bit grey to Gray8, 16-bit grey with alpha to GrayAlpha8.</summary>
    Copy,

    /// <summary>16-bit grey whose second byte is not alpha: the first byte to Gray8.</summary>
    GrayLow,

    /// <summary>B, G, R to Rgb8.</summary>
    Bgr24,

    /// <summary>B, G, R, A to Rgba8.</summary>
    Bgra32,

    /// <summary>B, G, R, X to Rgb8; the fourth byte is not alpha.</summary>
    Bgrx32,

    /// <summary>A little-endian word X1R5G5B5 to Rgb8.</summary>
    Bgr15,

    /// <summary>A little-endian word A1R5G5B5 to Rgba8.</summary>
    Bgra16,

    /// <summary>An 8-bit index into the colour map.</summary>
    Index8,

    /// <summary>A 16-bit little-endian index into the colour map.</summary>
    Index16,
}

/// <summary>
/// The fixed header, the TGA 2.0 footer and extension area as far as decoding needs them, and
/// the decisions that follow from them (Truevision TGA File Format Specification 2.0).
/// </summary>
internal sealed class TgaHeader
{
    public const int Size = 18;

    /// <summary>Length of the TGA 2.0 footer.</summary>
    public const int FooterSize = 26;

    /// <summary>Length of the TGA 2.0 extension area.</summary>
    public const int ExtensionSize = 495;

    /// <summary>Offset of the attributes-type field (field 24) inside the extension area.</summary>
    public const int AttributesTypeOffset = 494;

    /// <summary>"TRUEVISION-XFILE." followed by a zero byte.</summary>
    public static ReadOnlySpan<byte> Signature => "TRUEVISION-XFILE.\0"u8;

    public int IdLength { get; private init; }

    public int ColorMapType { get; private init; }

    public int ImageType { get; private init; }

    public int MapFirstEntry { get; private init; }

    public int MapLength { get; private init; }

    public int MapEntryBits { get; private init; }

    public int Width { get; private init; }

    public int Height { get; private init; }

    public int Depth { get; private init; }

    public int AlphaBits { get; private init; }

    /// <summary>Pixels run right to left within a row (descriptor bit 4).</summary>
    public bool RightToLeft { get; private init; }

    /// <summary>Rows run top to bottom (descriptor bit 5).</summary>
    public bool TopToBottom { get; private init; }

    /// <summary>The extension area's attributes type, or -1 when the file has none.</summary>
    public int AttributesType { get; private init; } = -1;

    public bool RunLength => ImageType >= 9;

    public bool Mapped => ImageType is 1 or 9;

    public bool Gray => ImageType is 3 or 11;

    /// <summary>Bytes per stored pixel (an index for colour-mapped images).</summary>
    public int BytesPerPixel => (Depth + 7) / 8;

    /// <summary>Bytes per colour-map entry.</summary>
    public int MapEntryBytes => (MapEntryBits + 7) / 8;

    /// <summary>Where the pixel data starts: after the header, the image ID and the colour map.</summary>
    public long DataOffset => Size + IdLength + (ColorMapType == 1 ? (long)MapLength * MapEntryBytes : 0);

    /// <summary>The conversion of each stored pixel; for colour-mapped images, of each indexed pixel.</summary>
    public TgaPixelKind PixelKind { get; private set; }

    /// <summary>The conversion of each colour-map entry, for colour-mapped images.</summary>
    public TgaPixelKind MapKind { get; private set; }

    /// <summary>The storage decoding produces.</summary>
    public PixelFormat Format { get; private set; } = PixelFormat.Rgb8;

    /// <summary>Read and validate the header and, when present, the footer.</summary>
    public static TgaHeader Read(ImageSource source)
    {
        Span<byte> h = stackalloc byte[Size];
        source.ReadExactlyAt(0, h);
        var header = new TgaHeader
        {
            IdLength = h[0],
            ColorMapType = h[1],
            ImageType = h[2],
            MapFirstEntry = BinaryPrimitives.ReadUInt16LittleEndian(h[3..]),
            MapLength = BinaryPrimitives.ReadUInt16LittleEndian(h[5..]),
            MapEntryBits = h[7],
            Width = BinaryPrimitives.ReadUInt16LittleEndian(h[12..]),
            Height = BinaryPrimitives.ReadUInt16LittleEndian(h[14..]),
            Depth = h[16],
            AlphaBits = h[17] & 0x0F,
            RightToLeft = (h[17] & 0x10) != 0,
            TopToBottom = (h[17] & 0x20) != 0,
            AttributesType = ReadAttributesType(source),
        };

        header.Resolve();
        return header;
    }

    /// <summary>The attributes type from the extension area the footer points to, or -1.</summary>
    private static int ReadAttributesType(ImageSource source)
    {
        if (source.Length < Size + FooterSize)
        {
            return -1;
        }

        Span<byte> footer = stackalloc byte[FooterSize];
        if (source.ReadAt(source.Length - FooterSize, footer) != FooterSize || !footer[8..].SequenceEqual(Signature))
        {
            return -1;
        }

        var extension = BinaryPrimitives.ReadUInt32LittleEndian(footer);
        if (extension < Size || extension + ExtensionSize > source.Length - FooterSize)
        {
            return -1;
        }

        // The extension area starts with its own size, which is 495 in this version.
        Span<byte> size = stackalloc byte[2];
        source.ReadExactlyAt(extension, size);
        if (BinaryPrimitives.ReadUInt16LittleEndian(size) < ExtensionSize)
        {
            return -1;
        }

        Span<byte> field = stackalloc byte[1];
        source.ReadExactlyAt(extension + AttributesTypeOffset, field);
        return field[0];
    }

    private void Resolve()
    {
        if (ColorMapType > 1 || ImageType is not (1 or 2 or 3 or 9 or 10 or 11) || (Mapped && ColorMapType != 1))
        {
            throw new InvalidImageContentException($"TGA image type {ImageType} with colour-map type {ColorMapType} is invalid.");
        }

        if (Width == 0 || Height == 0)
        {
            throw new InvalidImageContentException($"TGA dimensions {Width}×{Height} are invalid.");
        }

        if (Mapped)
        {
            if (Depth is not (8 or 16))
            {
                throw new InvalidImageContentException($"A colour-mapped TGA cannot have {Depth}-bit indices.");
            }

            if (MapEntryBits is not (15 or 16 or 24 or 32))
            {
                throw new InvalidImageContentException($"TGA colour-map entries of {MapEntryBits} bits are not defined.");
            }

            PixelKind = Depth == 8 ? TgaPixelKind.Index8 : TgaPixelKind.Index16;
            (MapKind, Format) = Color(MapEntryBits);
        }
        else if (Gray)
        {
            (PixelKind, Format) = Depth switch
            {
                8 => (TgaPixelKind.Copy, PixelFormat.Gray8),
                16 when HasAlpha() => (TgaPixelKind.Copy, PixelFormat.GrayAlpha8),
                16 => (TgaPixelKind.GrayLow, PixelFormat.Gray8),
                _ => throw new InvalidImageContentException($"A grey TGA cannot have {Depth} bits per pixel."),
            };
        }
        else
        {
            if (Depth is not (15 or 16 or 24 or 32))
            {
                throw new InvalidImageContentException($"A true-colour TGA cannot have {Depth} bits per pixel.");
            }

            (PixelKind, Format) = Color(Depth);
        }

        if (ColorMapType == 1 && MapEntryBits is not (15 or 16 or 24 or 32))
        {
            // A map in a true-colour file is skipped, but its size must still be computable.
            throw new InvalidImageContentException($"TGA colour-map entries of {MapEntryBits} bits are not defined.");
        }
    }

    private (TgaPixelKind Kind, PixelFormat Format) Color(int bits) => bits switch
    {
        15 => (TgaPixelKind.Bgr15, PixelFormat.Rgb8),
        16 when HasAlpha() => (TgaPixelKind.Bgra16, PixelFormat.Rgba8),
        16 => (TgaPixelKind.Bgr15, PixelFormat.Rgb8),
        24 => (TgaPixelKind.Bgr24, PixelFormat.Rgb8),
        _ when !HasAlpha() => (TgaPixelKind.Bgrx32, PixelFormat.Rgb8),

        // Attributes type 4: the colour is premultiplied by alpha (16-bit alpha is one bit, where
        // the two are the same).
        _ when AttributesType == 4 => (TgaPixelKind.Bgra32, PixelFormat.Rgba8Premultiplied),
        _ => (TgaPixelKind.Bgra32, PixelFormat.Rgba8),
    };

    /// <summary>
    /// Whether the extra bits of a 16- or 32-bit pixel are alpha. The extension area decides when
    /// there is one: 3 is alpha, 4 premultiplied alpha, 0-2 mean the bits are not alpha. Otherwise
    /// the descriptor's count of attribute bits decides.
    /// </summary>
    private bool HasAlpha() => AttributesType >= 0 ? AttributesType is 3 or 4 : AlphaBits > 0;
}
