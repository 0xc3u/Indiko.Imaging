using System.Buffers.Binary;

namespace Indiko.Imaging.Formats.Bmp;

/// <summary>How the pixels of a device-independent bitmap are stored.</summary>
internal enum DibCompression
{
    /// <summary>BI_RGB: uncompressed.</summary>
    Rgb = 0,

    /// <summary>BI_RLE8: run-length encoded, 8 bits per index.</summary>
    Rle8 = 1,

    /// <summary>BI_RLE4: run-length encoded, 4 bits per index.</summary>
    Rle4 = 2,

    /// <summary>BI_BITFIELDS: uncompressed, channels at the positions of masks.</summary>
    Bitfields = 3,

    /// <summary>BI_JPEG: the pixel data is a JPEG file.</summary>
    Jpeg = 4,

    /// <summary>BI_PNG: the pixel data is a PNG file.</summary>
    Png = 5,

    /// <summary>BI_ALPHABITFIELDS: as <see cref="Bitfields"/> with an alpha mask.</summary>
    AlphaBitfields = 6,

    /// <summary>OS/2 2.x: run-length encoded 24-bit pixels.</summary>
    Rle24 = 100,

    /// <summary>OS/2 2.x: modified Huffman, one-dimensional (not supported).</summary>
    Huffman1D = 101,
}

/// <summary>
/// A bitmap information header in any of its published layouts: BITMAPCOREHEADER and the OS/2
/// 1.x header (12 bytes), the OS/2 2.x header (16 to 64 bytes), BITMAPINFOHEADER (40),
/// the 52- and 56-byte variants with masks, BITMAPV4HEADER (108) and BITMAPV5HEADER (124).
/// </summary>
internal struct DibHeader
{
    /// <summary>"MBED": the profile is embedded at <see cref="ProfileOffset"/>.</summary>
    public const uint ProfileEmbedded = 0x4D424544;

    /// <summary>"LINK": the profile data is a file name.</summary>
    public const uint ProfileLinked = 0x4C494E4B;

    public int HeaderSize;
    public int Width;
    public int Height;
    public bool TopDown;
    public int BitsPerPixel;
    public DibCompression Compression;
    public uint RawCompression;
    public int ImageSize;
    public int XPixelsPerMeter;
    public int YPixelsPerMeter;
    public int ColorsUsed;
    public uint RedMask;
    public uint GreenMask;
    public uint BlueMask;
    public uint AlphaMask;
    public uint ColorSpaceType;
    public int ProfileOffset;
    public int ProfileSize;

    /// <summary>Bytes the masks take after the header (BITMAPINFOHEADER with bitfields), 0 otherwise.</summary>
    public int ExtraMaskBytes;

    /// <summary>Bytes per colour table entry: 3 for the 12-byte header, 4 otherwise.</summary>
    public int PaletteEntrySize;

    /// <summary>Whether the header is one of the OS/2 layouts.</summary>
    public bool IsOs2;

    /// <summary>Bytes from the start of the header to the colour table.</summary>
    public readonly int PaletteStart => HeaderSize + ExtraMaskBytes;

    /// <summary>Entries the colour table declares, before checking how many fit.</summary>
    public readonly int DeclaredPaletteCount =>
        BitsPerPixel <= 8
            ? (ColorsUsed > 0 && ColorsUsed < (1 << BitsPerPixel) ? ColorsUsed : 1 << BitsPerPixel)
            : Math.Clamp(ColorsUsed, 0, 256);

    /// <summary>Bytes in one stored row of uncompressed pixels, padded to four bytes.</summary>
    public readonly long Stride => (((long)Width * BitsPerPixel) + 31) / 32 * 4;

    /// <summary>Whether the decoded pixels carry alpha.</summary>
    public readonly bool HasAlpha =>
        Compression == DibCompression.AlphaBitfields
        || (Compression == DibCompression.Bitfields && AlphaMask != 0 && BitsPerPixel is 16 or 32);

    /// <summary>Whether the pixels are indices into the colour table.</summary>
    public readonly bool IsIndexed =>
        Compression is DibCompression.Rle4 or DibCompression.Rle8
        || (Compression == DibCompression.Rgb && BitsPerPixel <= 8);

    /// <summary>
    /// Read a header at <paramref name="offset"/>. Fields beyond the available bytes are read as
    /// zero, so that identification works on a prefix of the file.
    /// </summary>
    public static DibHeader Parse(ReadOnlySpan<byte> data, int offset)
    {
        if (data.Length < offset + 4)
        {
            throw new InvalidImageContentException("The bitmap header is truncated.");
        }

        var size = BinaryPrimitives.ReadInt32LittleEndian(data[offset..]);
        if (size < 12 || (size > 12 && size < 16) || size > 65536)
        {
            throw new InvalidImageContentException($"A bitmap header of {size} bytes is not a known layout.");
        }

        var available = data[offset..];
        if (available.Length < Math.Min(size, 64) && available.Length < 16)
        {
            throw new InvalidImageContentException("The bitmap header is truncated.");
        }

        var h = new DibHeader { HeaderSize = size, PaletteEntrySize = 4 };
        if (size == 12)
        {
            if (available.Length < 12)
            {
                throw new InvalidImageContentException("The bitmap header is truncated.");
            }

            h.Width = BinaryPrimitives.ReadUInt16LittleEndian(available[4..]);
            h.Height = BinaryPrimitives.ReadInt16LittleEndian(available[6..]);
            h.BitsPerPixel = BinaryPrimitives.ReadUInt16LittleEndian(available[10..]);
            h.PaletteEntrySize = 3;
            h.IsOs2 = true;
        }
        else
        {
            h.Width = Field(available, size, 4);
            h.Height = Field(available, size, 8);
            h.BitsPerPixel = (int)((uint)Field(available, size, 12) >> 16);
            h.RawCompression = (uint)Field(available, size, 16);
            h.ImageSize = Field(available, size, 20);
            h.XPixelsPerMeter = Field(available, size, 24);
            h.YPixelsPerMeter = Field(available, size, 28);
            h.ColorsUsed = Field(available, size, 32);

            // No Windows header has these sizes; every OS/2 2.x header does.
            h.IsOs2 = size is not (40 or 52 or 56 or 108 or 124) && size <= 64;
            h.Compression = (h.RawCompression, h.IsOs2, h.BitsPerPixel) switch
            {
                (3, true, _) => DibCompression.Huffman1D,
                (4, true, _) or (4, false, 24) => DibCompression.Rle24,
                ( <= 6, _, _) => (DibCompression)h.RawCompression,
                _ => throw new ImageFormatNotSupportedException($"Bitmap compression {h.RawCompression} is not supported."),
            };

            if (size >= 52 && !h.IsOs2)
            {
                h.RedMask = (uint)Field(available, size, 40);
                h.GreenMask = (uint)Field(available, size, 44);
                h.BlueMask = (uint)Field(available, size, 48);
                if (size >= 56)
                {
                    h.AlphaMask = (uint)Field(available, size, 52);
                }
            }
            else if (h.Compression is DibCompression.Bitfields or DibCompression.AlphaBitfields)
            {
                // BITMAPINFOHEADER: the masks follow the header.
                h.ExtraMaskBytes = h.Compression == DibCompression.AlphaBitfields ? 16 : 12;
                h.RedMask = (uint)Field(available, size + 16, size);
                h.GreenMask = (uint)Field(available, size + 16, size + 4);
                h.BlueMask = (uint)Field(available, size + 16, size + 8);
                if (h.Compression == DibCompression.AlphaBitfields)
                {
                    h.AlphaMask = (uint)Field(available, size + 16, size + 12);
                }
            }

            if (size >= 108)
            {
                h.ColorSpaceType = (uint)Field(available, size, 56);
            }

            if (size >= 124)
            {
                h.ProfileOffset = Field(available, size, 112);
                h.ProfileSize = Field(available, size, 116);
            }
        }

        if (h.Height < 0)
        {
            if (h.Height == int.MinValue)
            {
                throw new InvalidImageContentException("The bitmap height is invalid.");
            }

            h.TopDown = true;
            h.Height = -h.Height;
        }

        if (h.Width <= 0 || h.Height == 0)
        {
            throw new InvalidImageContentException($"Bitmap dimensions {h.Width}×{h.Height} are invalid.");
        }

        // Masks are meaningful only for bitfields; uncompressed 16 and 32 bits have fixed layouts.
        if (h.Compression == DibCompression.Rgb && h.BitsPerPixel is 16 or 32)
        {
            (h.RedMask, h.GreenMask, h.BlueMask, h.AlphaMask) = h.BitsPerPixel == 16
                ? (0x7C00u, 0x03E0u, 0x001Fu, 0u)
                : (0x00FF0000u, 0x0000FF00u, 0x000000FFu, 0u);
        }

        h.Validate();
        return h;
    }

    private readonly void Validate()
    {
        var ok = Compression switch
        {
            DibCompression.Rgb => BitsPerPixel is 1 or 2 or 4 or 8 or 16 or 24 or 32,
            DibCompression.Rle8 => BitsPerPixel == 8,
            DibCompression.Rle4 => BitsPerPixel == 4,
            DibCompression.Rle24 => BitsPerPixel == 24,
            DibCompression.Bitfields or DibCompression.AlphaBitfields => BitsPerPixel is 16 or 32,
            DibCompression.Jpeg or DibCompression.Png => true,
            DibCompression.Huffman1D => throw new ImageFormatNotSupportedException("OS/2 modified Huffman bitmaps are not supported."),
            _ => false,
        };

        if (!ok)
        {
            throw new InvalidImageContentException($"A bitmap of {BitsPerPixel} bits per pixel with compression {RawCompression} is invalid.");
        }
    }

    /// <summary>A 32-bit field at <paramref name="at"/>, or 0 if it lies beyond the header or the data.</summary>
    private static int Field(ReadOnlySpan<byte> header, int size, int at) =>
        at + 4 <= size && at + 4 <= header.Length ? BinaryPrimitives.ReadInt32LittleEndian(header[at..]) : 0;
}
