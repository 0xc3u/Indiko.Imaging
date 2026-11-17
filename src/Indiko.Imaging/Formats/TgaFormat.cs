using System.Buffers.Binary;
using Indiko.Imaging.Formats.Tga;

namespace Indiko.Imaging.Formats;

/// <summary>Truevision TGA. No signature: detected by the plausibility of its fixed header, after all other formats.</summary>
internal sealed class TgaFormat : ImageFormat
{
    public override string Name => "TGA";

    public override IReadOnlyList<string> MimeTypes { get; } = ["image/x-tga", "image/x-targa"];

    public override IReadOnlyList<string> Extensions { get; } = ["tga", "targa", "icb", "vda", "vst"];

    public override int HeaderSize => 18;

    public override bool CanIdentify => true;

    public override bool CanDecode => true;

    public override bool CanEncode => true;

    public override ImageEncoder CreateEncoder() => new TgaEncoder();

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
        var header = TgaHeader.Read(source);
        return new ImageInfo
        {
            Format = this,
            Width = header.Width,
            Height = header.Height,
            PixelFormat = header.Format,
            BitsPerPixel = header.Depth,
        };
    }

    internal override Image Decode(ImageSource source, LoadOptions options) => TgaDecoder.Decode(source, options, this);
}
