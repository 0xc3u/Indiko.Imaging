using System.Buffers.Binary;
using Indiko.Imaging.Formats.Qoi;

namespace Indiko.Imaging.Formats;

/// <summary>The Quite OK Image format.</summary>
internal sealed class QoiFormat : ImageFormat
{
    public override string Name => "QOI";

    public override IReadOnlyList<string> MimeTypes { get; } = ["image/qoi"];

    public override IReadOnlyList<string> Extensions { get; } = ["qoi"];

    public override int HeaderSize => 14;

    public override bool CanIdentify => true;

    public override bool CanDecode => true;

    public override bool CanEncode => true;

    public override ImageEncoder CreateEncoder() => new QoiEncoder();

    internal override Image Decode(ImageSource source, LoadOptions options) => QoiDecoder.Decode(source, options, this);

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
