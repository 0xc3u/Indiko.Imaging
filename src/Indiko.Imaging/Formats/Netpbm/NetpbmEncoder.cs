using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using Indiko.Imaging.Conversion;
using Indiko.Imaging.Memory;

namespace Indiko.Imaging.Formats.Netpbm;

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
