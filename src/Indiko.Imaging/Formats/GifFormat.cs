using Indiko.Imaging.Formats.Gif;

namespace Indiko.Imaging.Formats;

/// <summary>GIF87a and GIF89a.</summary>
internal sealed class GifFormat : ImageFormat
{
    public override string Name => "GIF";

    public override IReadOnlyList<string> MimeTypes { get; } = ["image/gif"];

    public override IReadOnlyList<string> Extensions { get; } = ["gif"];

    public override int HeaderSize => 6;

    public override bool CanIdentify => true;

    public override bool CanDecode => true;

    public override bool CanEncode => true;

    public override ImageEncoder CreateEncoder() => new GifEncoder();

    internal override Image Decode(ImageSource source, LoadOptions options) =>
        GifDecoder.Decode(source.GetAllMemory(), options);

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
