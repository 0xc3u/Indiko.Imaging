using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using Indiko.Imaging.Conversion;
using Indiko.Imaging.Memory;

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

/// <summary>Netpbm encodings.</summary>
public enum NetpbmEncoding
{
    /// <summary>Raw binary samples (P4, P5, P6).</summary>
    Binary,

    /// <summary>ASCII decimal samples (P1, P2, P3).</summary>
    Plain,
}

/// <summary>Which Netpbm image type to write.</summary>
public enum NetpbmColor
{
    /// <summary>Grey for grey images, colour otherwise.</summary>
    Auto,

    /// <summary>PBM: black and white, thresholded at mid-grey.</summary>
    BlackAndWhite,

    /// <summary>PGM: grey.</summary>
    Grayscale,

    /// <summary>PPM: colour.</summary>
    Rgb,
}

/// <summary>What a Netpbm header states: read on decode, and used by <see cref="NetpbmEncoder"/> for settings not set explicitly.</summary>
public sealed class NetpbmMetadata : IFormatMetadata
{
    /// <summary>Plain (ASCII) or binary samples.</summary>
    public NetpbmEncoding Encoding { get; set; }

    /// <summary>The image type: <see cref="NetpbmColor.BlackAndWhite"/> (PBM), <see cref="NetpbmColor.Grayscale"/> (PGM) or <see cref="NetpbmColor.Rgb"/> (PPM).</summary>
    public NetpbmColor Color { get; set; } = NetpbmColor.Rgb;

    /// <summary>The maximum sample value (1 for PBM).</summary>
    public int MaxValue { get; set; } = 255;

    /// <inheritdoc/>
    public IFormatMetadata Clone() => (NetpbmMetadata)MemberwiseClone();
}

/// <summary>Writes PBM, PGM and PPM.</summary>
/// <remarks>
/// Settings not set explicitly follow the image's <see cref="NetpbmMetadata"/>: plain or binary,
/// PBM for an image that is still black and white, and the maximum value when it suits the
/// image's sample width -- so that a file is written back as it was read.
/// </remarks>
public sealed class NetpbmEncoder : ImageEncoder
{
    private readonly NetpbmEncoding? _encoding;

    /// <inheritdoc/>
    public override ImageFormat Format => ImageFormats.Netpbm;

    /// <summary>Binary or plain. Default: the metadata's, otherwise binary.</summary>
    public NetpbmEncoding Encoding { get => _encoding ?? NetpbmEncoding.Binary; init => _encoding = value; }

    /// <summary>Which image type. <see cref="NetpbmColor.Auto"/>: PBM for a black-and-white image read from PBM, grey for grey images, colour otherwise.</summary>
    public NetpbmColor Color { get; init; } = NetpbmColor.Auto;

    /// <summary>Write 16-bit samples. Null chooses by the image: 16 bits when its components are wider than 8.</summary>
    public bool? SixteenBit { get; init; }

    /// <summary>
    /// The maximum sample value, 1 to 65535; samples are scaled to it. Null takes the metadata's
    /// when it suits the sample width, and otherwise 255 or 65535.
    /// </summary>
    public int? MaxValue { get; init; }

    /// <inheritdoc/>
    protected override void EncodeCore(Image image, Stream destination)
    {
        var pnm = image.Metadata.GetFormatMetadata<NetpbmMetadata>();
        var color = Color == NetpbmColor.Auto
            ? (image.Format.IsColor ? NetpbmColor.Rgb
                : pnm?.Color == NetpbmColor.BlackAndWhite && EncodingDefaults.FitsGrayDepth(image, 1) ? NetpbmColor.BlackAndWhite
                : NetpbmColor.Grayscale)
            : Color;
        var wide = color != NetpbmColor.BlackAndWhite && (SixteenBit ?? image.Format.Component != ComponentType.U8);
        var plain = (_encoding ?? pnm?.Encoding ?? NetpbmEncoding.Binary) == NetpbmEncoding.Plain;
        var maxValue = MaxValue ?? (pnm is { MaxValue: > 1 } && pnm.MaxValue > 255 == wide ? pnm.MaxValue : wide ? 65535 : 255);
        if (maxValue is < 1 or > 65535)
        {
            throw new InvalidOperationException($"A Netpbm maximum value is 1 to 65535, not {maxValue}.");
        }

        wide = color != NetpbmColor.BlackAndWhite && maxValue > 255;
        var magic = (color, plain) switch
        {
            (NetpbmColor.BlackAndWhite, true) => "P1",
            (NetpbmColor.Grayscale, true) => "P2",
            (_, true) => "P3",
            (NetpbmColor.BlackAndWhite, false) => "P4",
            (NetpbmColor.Grayscale, false) => "P5",
            _ => "P6",
        };

        var header = color == NetpbmColor.BlackAndWhite
            ? $"{magic}\n{image.Width} {image.Height}\n"
            : $"{magic}\n{image.Width} {image.Height}\n{maxValue}\n";
        destination.Write(System.Text.Encoding.ASCII.GetBytes(header));

        var layout = (color, wide) switch
        {
            (NetpbmColor.Rgb, false) => PixelFormat.Rgb8,
            (NetpbmColor.Rgb, true) => PixelFormat.Rgb16,
            (_, true) => PixelFormat.Gray16,
            _ => PixelFormat.Gray8,
        };

        var width = image.Width;
        var samples = width * layout.Channels;
        var converted = new byte[width * layout.BytesPerPixel];
        var output = new byte[plain ? samples * 6 + samples / 8 + 2 : Math.Max(converted.Length, (width + 7) / 8)];
        var scaled = new byte[converted.Length];
        var source = image.Frames.Root.Pixels;

        for (var y = 0; y < image.Height; y++)
        {
            var row = source.GetRow(y);
            ReadOnlySpan<byte> line;
            if (image.Format == layout)
            {
                line = row;
            }
            else
            {
                PixelConverter.Convert(image.Format, row, layout, converted, width);
                line = converted;
            }

            if (color != NetpbmColor.BlackAndWhite && maxValue != (wide ? 65535 : 255))
            {
                Rescale(line, scaled, wide, maxValue);
                line = scaled;
            }

            int length;
            if (color == NetpbmColor.BlackAndWhite)
            {
                length = plain ? WritePlainBits(line, output, width) : PackBits(line, output, width);
            }
            else if (plain)
            {
                length = WritePlain(line, output, samples, wide);
            }
            else if (wide)
            {
                var values = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, ushort>(line);
                for (var i = 0; i < values.Length; i++)
                {
                    BinaryPrimitives.WriteUInt16BigEndian(output.AsSpan(i * 2), values[i]);
                }

                length = values.Length * 2;
            }
            else
            {
                destination.Write(line);
                continue;
            }

            destination.Write(output, 0, length);
        }
    }

    /// <summary>Samples scaled from the full range of their width to 0..<paramref name="maxValue"/>, rounded.</summary>
    private static void Rescale(ReadOnlySpan<byte> line, byte[] scaled, bool wide, int maxValue)
    {
        if (wide)
        {
            var source = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, ushort>(line);
            var target = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, ushort>(scaled.AsSpan());
            for (var i = 0; i < source.Length; i++)
            {
                target[i] = (ushort)((source[i] * (long)maxValue + 32767) / 65535);
            }
        }
        else
        {
            for (var i = 0; i < line.Length; i++)
            {
                scaled[i] = (byte)((line[i] * maxValue + 127) / 255);
            }
        }
    }

    private static int PackBits(ReadOnlySpan<byte> gray, byte[] output, int width)
    {
        var bytes = (width + 7) / 8;
        Array.Clear(output, 0, bytes);
        for (var x = 0; x < width; x++)
        {
            if (gray[x] < 128)
            {
                output[x >> 3] |= (byte)(0x80 >> (x & 7));
            }
        }

        return bytes;
    }

    private static int WritePlainBits(ReadOnlySpan<byte> gray, byte[] output, int width)
    {
        var p = 0;
        for (var x = 0; x < width; x++)
        {
            output[p++] = gray[x] < 128 ? (byte)'1' : (byte)'0';
            output[p++] = (x + 1) % 35 == 0 || x == width - 1 ? (byte)'\n' : (byte)' ';
        }

        return p;
    }

    private static int WritePlain(ReadOnlySpan<byte> line, byte[] output, int samples, bool wide)
    {
        var p = 0;
        var column = 0;
        for (var i = 0; i < samples; i++)
        {
            int value = wide ? System.Runtime.InteropServices.MemoryMarshal.Cast<byte, ushort>(line)[i] : line[i];
            value.TryFormat(output.AsSpan(p), out var written, default, CultureInfo.InvariantCulture);
            p += written;
            column += written + 1;

            // Lines of plain Netpbm should not exceed 70 characters.
            var end = i == samples - 1 || column > 63;
            output[p++] = end ? (byte)'\n' : (byte)' ';
            if (end)
            {
                column = 0;
            }
        }

        return p;
    }
}
