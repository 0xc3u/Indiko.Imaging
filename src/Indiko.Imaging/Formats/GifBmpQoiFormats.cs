using System.Buffers.Binary;

namespace Indiko.Imaging.Formats;

/// <summary>GIF87a and GIF89a.</summary>
internal sealed class GifFormat : ImageFormat
{
    public override string Name => "GIF";

    public override IReadOnlyList<string> MimeTypes { get; } = ["image/gif"];

    public override IReadOnlyList<string> Extensions { get; } = ["gif"];

    public override int HeaderSize => 6;

    public override bool CanIdentify => true;

    public override bool IsMatch(ReadOnlySpan<byte> header) =>
        header.StartsWith("GIF87a"u8) || header.StartsWith("GIF89a"u8);

    internal override ImageInfo Identify(ImageSource source, LoadOptions options)
    {
        var reader = new SourceReader(source, 6);
        var width = reader.ReadU16LE();
        var height = reader.ReadU16LE();
        var packed = reader.ReadByte();
        reader.Skip(2); // background index, aspect
        var bits = (packed & 7) + 1;
        if ((packed & 0x80) != 0)
        {
            reader.Skip(3 << bits);
        }

        var frames = 0;
        var maxFrames = options.MaxFrames;
        while (!reader.AtEnd && frames < maxFrames)
        {
            var block = reader.ReadByte();
            if (block == 0x3B)
            {
                break; // trailer
            }

            if (block == 0x21)
            {
                reader.Skip(1); // label
                SkipSubBlocks(reader);
            }
            else if (block == 0x2C)
            {
                frames++;
                reader.Skip(8);
                var imagePacked = reader.ReadByte();
                if ((imagePacked & 0x80) != 0)
                {
                    var localBits = (imagePacked & 7) + 1;
                    bits = Math.Max(bits, localBits);
                    reader.Skip(3 << localBits);
                }

                reader.Skip(1); // LZW minimum code size
                SkipSubBlocks(reader);
            }
            else
            {
                if (options.Integrity == DecodeIntegrity.Strict)
                {
                    throw new InvalidImageContentException($"Unexpected GIF block 0x{block:X2} at offset {reader.Position - 1}.");
                }

                break;
            }
        }

        return new ImageInfo
        {
            Format = this,
            Width = width,
            Height = height,
            PixelFormat = PixelFormat.Rgba8,
            BitsPerPixel = bits,
            FrameCount = Math.Max(1, frames),
        };
    }

    private static void SkipSubBlocks(SourceReader reader)
    {
        int size;
        while ((size = reader.ReadByte()) != 0)
        {
            reader.Skip(size);
        }
    }
}

/// <summary>Windows and OS/2 bitmaps.</summary>
internal sealed class BmpFormat : ImageFormat
{
    public override string Name => "BMP";

    public override IReadOnlyList<string> MimeTypes { get; } = ["image/bmp", "image/x-bmp"];

    public override IReadOnlyList<string> Extensions { get; } = ["bmp", "dib"];

    public override int HeaderSize => 18;

    public override bool CanIdentify => true;

    public override bool IsMatch(ReadOnlySpan<byte> header)
    {
        if (header.Length < 18 || header[0] != (byte)'B' || header[1] != (byte)'M')
        {
            return false;
        }

        var dib = BinaryPrimitives.ReadUInt32LittleEndian(header[14..]);
        return dib is 12 or 16 or 40 or 52 or 56 or 64 or 108 or 124;
    }

    internal override ImageInfo Identify(ImageSource source, LoadOptions options)
    {
        var reader = new SourceReader(source, 14);
        var dib = reader.ReadU32LE();
        int width, height, bpp;
        uint compression = 0, alphaMask = 0;
        var metadata = new ImageMetadata();
        if (dib == 12)
        {
            width = reader.ReadU16LE();
            height = (short)reader.ReadU16LE();
            reader.Skip(2);
            bpp = reader.ReadU16LE();
        }
        else
        {
            width = (int)reader.ReadU32LE();
            height = (int)reader.ReadU32LE();
            reader.Skip(2);
            bpp = reader.ReadU16LE();
            if (dib >= 40)
            {
                compression = reader.ReadU32LE();
                reader.Skip(4);
                var x = (int)reader.ReadU32LE();
                var y = (int)reader.ReadU32LE();
                if (x > 0 && y > 0)
                {
                    metadata.Resolution = new Resolution(x, y, ResolutionUnit.PerMeter);
                }

                reader.Skip(8);
                if (dib >= 56)
                {
                    reader.Skip(12);
                    alphaMask = reader.ReadU32LE();
                }
            }
        }

        if (width <= 0 || height == 0 || height == int.MinValue)
        {
            throw new InvalidImageContentException($"BMP dimensions {width}×{height} are invalid.");
        }

        // BI_ALPHABITFIELDS (6) always carries alpha; otherwise a non-zero alpha mask says so.
        var hasAlpha = compression == 6 || (alphaMask != 0 && bpp is 16 or 32);
        return new ImageInfo
        {
            Format = this,
            Width = width,
            Height = Math.Abs(height),
            PixelFormat = hasAlpha ? PixelFormat.Rgba8 : PixelFormat.Rgb8,
            BitsPerPixel = bpp,
            Metadata = metadata,
        };
    }
}

/// <summary>The Quite OK Image format.</summary>
internal sealed class QoiFormat : ImageFormat
{
    public override string Name => "QOI";

    public override IReadOnlyList<string> MimeTypes { get; } = ["image/qoi"];

    public override IReadOnlyList<string> Extensions { get; } = ["qoi"];

    public override int HeaderSize => 14;

    public override bool CanIdentify => true;

    public override bool IsMatch(ReadOnlySpan<byte> header) =>
        header.Length >= 14 && header.StartsWith("qoif"u8) && header[12] is 3 or 4 && header[13] <= 1;

    internal override ImageInfo Identify(ImageSource source, LoadOptions options)
    {
        Span<byte> header = stackalloc byte[14];
        source.ReadExactlyAt(0, header);
        var width = BinaryPrimitives.ReadUInt32BigEndian(header[4..]);
        var height = BinaryPrimitives.ReadUInt32BigEndian(header[8..]);
        if (width == 0 || height == 0 || width > int.MaxValue || height > int.MaxValue)
        {
            throw new InvalidImageContentException($"QOI dimensions {width}×{height} are invalid.");
        }

        var channels = header[12];
        return new ImageInfo
        {
            Format = this,
            Width = (int)width,
            Height = (int)height,
            PixelFormat = channels == 4 ? PixelFormat.Rgba8 : PixelFormat.Rgb8,
            BitsPerPixel = channels * 8,
        };
    }
}

/// <summary>Truevision TGA. No signature: detected by the plausibility of its fixed header, after all other formats.</summary>
internal sealed class TgaFormat : ImageFormat
{
    public override string Name => "TGA";

    public override IReadOnlyList<string> MimeTypes { get; } = ["image/x-tga", "image/x-targa"];

    public override IReadOnlyList<string> Extensions { get; } = ["tga", "targa", "icb", "vda", "vst"];

    public override int HeaderSize => 18;

    public override bool CanIdentify => true;

    internal override bool IsWeakMatch => true;

    public override bool IsMatch(ReadOnlySpan<byte> header)
    {
        if (header.Length < 18)
        {
            return false;
        }

        var colorMapType = header[1];
        var imageType = header[2];
        var width = BinaryPrimitives.ReadUInt16LittleEndian(header[12..]);
        var height = BinaryPrimitives.ReadUInt16LittleEndian(header[14..]);
        var depth = header[16];
        var mapped = imageType is 1 or 9;
        return colorMapType <= 1
            && imageType is 1 or 2 or 3 or 9 or 10 or 11
            && (colorMapType == 1) == mapped
            && width > 0 && height > 0
            && depth is 8 or 15 or 16 or 24 or 32
            && (header[17] & 0xC0) == 0;
    }

    internal override ImageInfo Identify(ImageSource source, LoadOptions options)
    {
        Span<byte> header = stackalloc byte[18];
        source.ReadExactlyAt(0, header);
        var imageType = header[2];
        var depth = header[16];
        var alphaBits = header[17] & 0x0F;
        var format = imageType is 3 or 11 ? PixelFormat.Gray8
            : depth == 32 || alphaBits > 0 ? PixelFormat.Rgba8
            : PixelFormat.Rgb8;
        return new ImageInfo
        {
            Format = this,
            Width = BinaryPrimitives.ReadUInt16LittleEndian(header[12..]),
            Height = BinaryPrimitives.ReadUInt16LittleEndian(header[14..]),
            PixelFormat = format,
            BitsPerPixel = depth,
        };
    }
}

/// <summary>Windows icons and cursors: a directory of BMP- or PNG-encoded images.</summary>
internal sealed class IconFormat(bool cursor) : ImageFormat
{
    public override string Name => cursor ? "CUR" : "ICO";

    public override IReadOnlyList<string> MimeTypes { get; } = cursor ? ["image/x-win-cursor"] : ["image/vnd.microsoft.icon", "image/x-icon"];

    public override IReadOnlyList<string> Extensions { get; } = cursor ? ["cur"] : ["ico"];

    public override int HeaderSize => 22;

    public override bool CanIdentify => true;

    public override bool IsMatch(ReadOnlySpan<byte> header) =>
        header.Length >= 22
        && header[0] == 0 && header[1] == 0
        && header[2] == (cursor ? 2 : 1) && header[3] == 0
        && BinaryPrimitives.ReadUInt16LittleEndian(header[4..]) > 0
        && header[9] == 0; // reserved byte of the first entry

    internal override ImageInfo Identify(ImageSource source, LoadOptions options) => IdentifyAt(source, 0, this);

    internal static ImageInfo IdentifyAt(ImageSource source, long offset, ImageFormat format)
    {
        var reader = new SourceReader(source, offset + 4);
        var count = reader.ReadU16LE();
        int bestWidth = 0, bestHeight = 0, bestBits = 0;
        for (var i = 0; i < count; i++)
        {
            int w = reader.ReadByte();
            int h = reader.ReadByte();
            reader.Skip(4); // colours, reserved, planes or hotspot x
            var bits = reader.ReadU16LE();
            reader.Skip(8); // size, offset
            w = w == 0 ? 256 : w;
            h = h == 0 ? 256 : h;
            if ((long)w * h > (long)bestWidth * bestHeight || ((long)w * h == (long)bestWidth * bestHeight && bits > bestBits))
            {
                (bestWidth, bestHeight, bestBits) = (w, h, bits);
            }
        }

        return new ImageInfo
        {
            Format = format,
            Width = bestWidth,
            Height = bestHeight,
            PixelFormat = PixelFormat.Rgba8,
            BitsPerPixel = bestBits == 0 ? 32 : bestBits,
            FrameCount = count,
        };
    }
}

/// <summary>Windows animated cursors: RIFF "ACON".</summary>
internal sealed class AniFormat : ImageFormat
{
    public override string Name => "ANI";

    public override IReadOnlyList<string> MimeTypes { get; } = ["application/x-navi-animation"];

    public override IReadOnlyList<string> Extensions { get; } = ["ani"];

    public override int HeaderSize => 12;

    public override bool CanIdentify => true;

    public override bool IsMatch(ReadOnlySpan<byte> header) =>
        header.Length >= 12 && header.StartsWith("RIFF"u8) && header[8..12].SequenceEqual("ACON"u8);

    internal override ImageInfo Identify(ImageSource source, LoadOptions options)
    {
        var reader = new SourceReader(source, 12);
        int frames = 0, width = 0, height = 0, bits = 32;
        while (reader.Remaining >= 8)
        {
            var id = reader.ReadU32BE();
            var size = reader.ReadU32LE();
            var next = reader.Position + size + (size & 1);
            if (id == Riff.Id("anih") && size >= 36)
            {
                reader.Skip(4);
                frames = (int)reader.ReadU32LE();
                reader.Skip(4);
                width = (int)reader.ReadU32LE();
                height = (int)reader.ReadU32LE();
                bits = (int)reader.ReadU32LE();
            }
            else if (id == Riff.Id("LIST") && (width == 0 || height == 0) && size >= 12 && reader.ReadU32BE() == Riff.Id("fram")
                && reader.ReadU32BE() == Riff.Id("icon"))
            {
                // Without a size in the header, the first icon has it.
                reader.Skip(4);
                var icon = IconFormat.IdentifyAt(source, reader.Position, this);
                (width, height, bits) = (icon.Width, icon.Height, icon.BitsPerPixel);
            }

            if (next > reader.Length)
            {
                break;
            }

            reader.Position = next;
        }

        if (width <= 0 || height <= 0)
        {
            throw new InvalidImageContentException("The animated cursor states no size and holds no icon.");
        }

        return new ImageInfo
        {
            Format = this,
            Width = width,
            Height = height,
            PixelFormat = PixelFormat.Rgba8,
            BitsPerPixel = bits == 0 ? 32 : bits,
            FrameCount = Math.Max(1, frames),
        };
    }
}

/// <summary>RIFF helpers.</summary>
internal static class Riff
{
    /// <summary>A four-character code as read big-endian.</summary>
    public static uint Id(string fourCc) =>
        ((uint)fourCc[0] << 24) | ((uint)fourCc[1] << 16) | ((uint)fourCc[2] << 8) | fourCc[3];
}
