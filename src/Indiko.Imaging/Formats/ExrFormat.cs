using Indiko.Imaging.Formats.Exr;

namespace Indiko.Imaging.Formats;

/// <summary>OpenEXR: single-part scanline images are decoded and encoded; tiled, deep and multi-part files are recognised and refused.</summary>
internal sealed class ExrFormat : ImageFormat
{
    public override string Name => "OpenEXR";

    public override IReadOnlyList<string> MimeTypes { get; } = ["image/x-exr"];

    public override IReadOnlyList<string> Extensions { get; } = ["exr"];

    public override int HeaderSize => 4;

    public override bool CanIdentify => true;

    public override bool CanDecode => true;

    public override bool CanEncode => true;

    public override ImageEncoder CreateEncoder() => new ExrEncoder();

    public override bool IsMatch(ReadOnlySpan<byte> header) =>
        header.Length >= 4 && header[0] == 0x76 && header[1] == 0x2F && header[2] == 0x31 && header[3] == 0x01;

    internal override Image Decode(ImageSource source, LoadOptions options) => ExrDecoder.Decode(source, options, this);

    internal override ImageInfo Identify(ImageSource source, LoadOptions options)
    {
        var header = ExrHeader.Read(source);
        var layout = ExrLayout.Plan(header);
        var bits = 0;
        foreach (var c in header.Channels)
        {
            bits += c.Size * 8;
        }

        var metadata = new ImageMetadata { SourceFormat = this };
        if (!options.SkipMetadata)
        {
            ExrDecoder.ApplyAspect(header, metadata);
            metadata.SetFormatMetadata(ExrDecoder.MetadataOf(header));
        }

        return new ImageInfo
        {
            Format = this,
            Width = header.DisplayWidth,
            Height = header.DisplayHeight,
            PixelFormat = layout.Format,
            BitsPerPixel = bits,
            Metadata = metadata,
        };
    }
}
