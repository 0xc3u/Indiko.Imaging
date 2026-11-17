using System.Buffers.Binary;

namespace Indiko.Imaging.Formats;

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
