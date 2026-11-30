using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using Indiko.Imaging.Conversion;
using Indiko.Imaging.Memory;
using Indiko.Imaging.Formats.Netpbm;

namespace Indiko.Imaging.Formats;

/// <summary>Netpbm: PBM (P1, P4), PGM (P2, P5) and PPM (P3, P6), 8 and 16 bits.</summary>
internal sealed class NetpbmFormat : ImageFormat
{
    public override string Name => "Netpbm";

    public override IReadOnlyList<string> MimeTypes { get; } = ["image/x-portable-anymap", "image/x-portable-bitmap", "image/x-portable-graymap", "image/x-portable-pixmap"];

    public override IReadOnlyList<string> Extensions { get; } = ["pnm", "pbm", "pgm", "ppm"];

    public override int HeaderSize => 3;

    public override bool CanIdentify => true;

    public override bool CanDecode => true;

    public override bool CanEncode => true;

    public override ImageEncoder CreateEncoder() => new NetpbmEncoder();

    public override bool IsMatch(ReadOnlySpan<byte> header) =>
        header.Length >= 3 && header[0] == (byte)'P' && header[1] is >= (byte)'1' and <= (byte)'6' && IsSpace(header[2]);

    internal override ImageInfo Identify(ImageSource source, LoadOptions options)
    {
        var header = ReadHeader(new SourceReader(source));
        return new ImageInfo
        {
            Format = this,
            Width = header.Width,
            Height = header.Height,
            PixelFormat = header.StorageFormat,
            BitsPerPixel = header.Kind == Kind.Bitmap ? 1 : header.Channels * (header.MaxValue > 255 ? 16 : 8),
            Metadata = MetadataOf(header),
        };
    }

    internal override Image Decode(ImageSource source, LoadOptions options)
    {
        var reader = new SourceReader(source);
        var header = ReadHeader(reader);
        var configuration = options.Configuration;
        var format = header.StorageFormat;
        new PixelBudget(options).Claim(header.Width, header.Height, format);

        // The data says whether it can fill the image before anything is allocated: a binary row
        // has a fixed size, and a plain value takes at least one character.
        var available = source.GetAllMemory().Length - reader.Position;
        var rowValues = (long)header.Width * header.Channels;
        var rowBytes = header.Plain ? rowValues
            : header.Kind == Kind.Bitmap ? (header.Width + 7L) / 8
            : rowValues * (header.MaxValue > 255 ? 2 : 1);
        var needed = rowBytes * header.Height;
        if (available < needed && (header.Plain || options.Integrity != DecodeIntegrity.TolerateImageData))
        {
            throw new InvalidImageContentException($"The Netpbm data holds {available} bytes; {header.Width}×{header.Height} pixels need {needed}.");
        }

        var pixels = PixelBuffer.Allocate(configuration.Allocator, header.Width, header.Height, format, clear: false, configuration.PreferContiguousBuffers);
        try
        {
            var data = source.GetAllMemory().Span[(int)reader.Position..];
            if (header.Plain)
            {
                DecodePlain(data, header, pixels);
            }
            else
            {
                DecodeBinary(data, header, pixels, options.Integrity);
            }
        }
        catch
        {
            pixels.Dispose();
            throw;
        }

        return new Image(configuration, [new ImageFrame(pixels)], MetadataOf(header));
    }

    private static ImageMetadata MetadataOf(Header header)
    {
        var metadata = new ImageMetadata();
        metadata.SetFormatMetadata(new NetpbmMetadata
        {
            Encoding = header.Plain ? NetpbmEncoding.Plain : NetpbmEncoding.Binary,
            Color = header.Kind switch
            {
                Kind.Bitmap => NetpbmColor.BlackAndWhite,
                Kind.Graymap => NetpbmColor.Grayscale,
                _ => NetpbmColor.Rgb,
            },
            MaxValue = header.Kind == Kind.Bitmap ? 1 : header.MaxValue,
        });
        return metadata;
    }

    private static void DecodeBinary(ReadOnlySpan<byte> data, Header header, PixelBuffer pixels, DecodeIntegrity integrity)
    {
        var width = header.Width;
        int rowBytes = header.Kind == Kind.Bitmap
            ? (width + 7) / 8
            : width * header.Channels * (header.MaxValue > 255 ? 2 : 1);

        for (var y = 0; y < header.Height; y++)
        {
            var row = pixels.GetRow(y);
            var offset = (long)y * rowBytes;
            if (offset + rowBytes > data.Length)
            {
                if (integrity == DecodeIntegrity.TolerateImageData)
                {
                    for (; y < header.Height; y++)
                    {
                        pixels.GetRow(y).Clear();
                    }

                    return;
                }

                throw new InvalidImageContentException($"The Netpbm data ends at row {y} of {header.Height}.");
            }

            var src = data.Slice((int)offset, rowBytes);
            if (header.Kind == Kind.Bitmap)
            {
                for (var x = 0; x < width; x++)
                {
                    // 1 is black.
                    row[x] = (src[x >> 3] & (0x80 >> (x & 7))) != 0 ? (byte)0 : (byte)255;
                }
            }
            else if (header.MaxValue > 255)
            {
                var dst = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, ushort>(row);
                for (var i = 0; i < dst.Length; i++)
                {
                    dst[i] = BinaryPrimitives.ReadUInt16BigEndian(src[(i * 2)..]);
                }

                if (header.MaxValue != 65535)
                {
                    Rescale16(dst, header.MaxValue);
                }
            }
            else
            {
                src.CopyTo(row);
                if (header.MaxValue != 255)
                {
                    Rescale8(row, header.MaxValue);
                }
            }
        }
    }

    private static void DecodePlain(ReadOnlySpan<byte> data, Header header, PixelBuffer pixels)
    {
        var position = 0;
        var wide = header.MaxValue > 255;
        for (var y = 0; y < header.Height; y++)
        {
            var row = pixels.GetRow(y);
            var values = header.Width * header.Channels;
            for (var i = 0; i < values; i++)
            {
                int value;
                if (header.Kind == Kind.Bitmap)
                {
                    // Plain PBM digits need no separator.
                    SkipSpaceAndComments(data, ref position);
                    if (position >= data.Length || data[position] is not ((byte)'0' or (byte)'1'))
                    {
                        throw new InvalidImageContentException("Plain PBM data ends early or holds a value other than 0 or 1.");
                    }

                    value = data[position++] == (byte)'1' ? 0 : 255;
                }
                else
                {
                    value = ReadNumber(data, ref position);
                    if (value > header.MaxValue)
                    {
                        throw new InvalidImageContentException($"A sample of {value} exceeds the maximum {header.MaxValue}.");
                    }

                    value = wide
                        ? (int)((value * 65535L + header.MaxValue / 2) / header.MaxValue)
                        : (value * 255 + header.MaxValue / 2) / header.MaxValue;
                }

                if (wide)
                {
                    System.Runtime.InteropServices.MemoryMarshal.Cast<byte, ushort>(row)[i] = (ushort)value;
                }
                else
                {
                    row[i] = (byte)value;
                }
            }
        }
    }

    private static void Rescale8(Span<byte> row, int max)
    {
        Span<byte> lut = stackalloc byte[256];
        for (var v = 0; v < 256; v++)
        {
            lut[v] = (byte)Math.Min(255, (v * 255 + max / 2) / max);
        }

        for (var i = 0; i < row.Length; i++)
        {
            row[i] = lut[row[i]];
        }
    }

    private static void Rescale16(Span<ushort> row, int max)
    {
        for (var i = 0; i < row.Length; i++)
        {
            row[i] = (ushort)Math.Min(65535, (row[i] * 65535L + max / 2) / max);
        }
    }

    private enum Kind
    {
        Bitmap,
        Graymap,
        Pixmap,
    }

    private readonly record struct Header(Kind Kind, bool Plain, int Width, int Height, int MaxValue)
    {
        public int Channels => Kind == Kind.Pixmap ? 3 : 1;

        public PixelFormat StorageFormat => (Kind, MaxValue > 255) switch
        {
            (Kind.Pixmap, true) => PixelFormat.Rgb16,
            (Kind.Pixmap, false) => PixelFormat.Rgb8,
            (_, true) => PixelFormat.Gray16,
            _ => PixelFormat.Gray8,
        };
    }

    private static Header ReadHeader(SourceReader reader)
    {
        Span<byte> buffer = stackalloc byte[512];
        var n = (int)Math.Min(buffer.Length, reader.Length);
        reader.Read(buffer[..n]);
        var data = buffer[..n];
        var type = data[1] - (byte)'0';
        var position = 2;
        var width = ReadNumber(data, ref position);
        var height = ReadNumber(data, ref position);
        var kind = type is 1 or 4 ? Kind.Bitmap : type is 2 or 5 ? Kind.Graymap : Kind.Pixmap;
        var max = kind == Kind.Bitmap ? 1 : ReadNumber(data, ref position);
        if (width <= 0 || height <= 0 || max is <= 0 or > 65535)
        {
            throw new InvalidImageContentException($"The Netpbm header {width}×{height}, maximum {max}, is invalid.");
        }

        // Exactly one whitespace byte separates the header from binary data.
        if (position >= data.Length || !IsSpace(data[position]))
        {
            throw new InvalidImageContentException("The Netpbm header is not followed by whitespace.");
        }

        reader.Position = position + 1;
        return new Header(kind, type <= 3, width, height, kind == Kind.Bitmap ? 1 : max);
    }

    private static int ReadNumber(ReadOnlySpan<byte> data, ref int position)
    {
        SkipSpaceAndComments(data, ref position);
        long value = 0;
        var start = position;
        while (position < data.Length && data[position] is >= (byte)'0' and <= (byte)'9')
        {
            value = value * 10 + (data[position++] - '0');
            if (value > int.MaxValue)
            {
                throw new InvalidImageContentException("A Netpbm number is too large.");
            }
        }

        if (position == start)
        {
            throw new InvalidImageContentException("A Netpbm number was expected.");
        }

        return (int)value;
    }

    private static void SkipSpaceAndComments(ReadOnlySpan<byte> data, ref int position)
    {
        while (position < data.Length)
        {
            if (IsSpace(data[position]))
            {
                position++;
            }
            else if (data[position] == (byte)'#')
            {
                while (position < data.Length && data[position] is not ((byte)'\n' or (byte)'\r'))
                {
                    position++;
                }
            }
            else
            {
                return;
            }
        }
    }

    private static bool IsSpace(byte b) => b is (byte)' ' or (byte)'\t' or (byte)'\n' or (byte)'\r' or 0x0B or 0x0C;
}
