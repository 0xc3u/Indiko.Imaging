using System.Buffers.Binary;

namespace Indiko.Imaging.Formats;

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
