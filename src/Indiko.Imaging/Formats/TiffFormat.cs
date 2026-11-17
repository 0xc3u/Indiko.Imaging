using Indiko.Imaging.Formats.Tiff;

namespace Indiko.Imaging.Formats;

/// <summary>TIFF 6.0 with the Adobe technical notes; BigTIFF is read too.</summary>
/// <remarks>
/// <see cref="Image.Load(byte[], LoadOptions?)"/> returns as frames every page that is neither a
/// reduced-resolution copy nor a transparency mask, when all of them share size and storage, and
/// the first of them otherwise; <see cref="LoadOptions.MaxFrames"/> limits the count. Every page,
/// whatever its kind, is available through <see cref="TiffFile"/>.
/// </remarks>
internal sealed class TiffFormat : ImageFormat
{
    public override string Name => "TIFF";

    public override IReadOnlyList<string> MimeTypes { get; } = ["image/tiff"];

    public override IReadOnlyList<string> Extensions { get; } = ["tif", "tiff"];

    public override int HeaderSize => 4;

    public override bool CanIdentify => true;

    public override bool CanDecode => true;

    public override bool CanEncode => true;

    public override ImageEncoder CreateEncoder() => new TiffEncoder();

    public override bool IsMatch(ReadOnlySpan<byte> header) =>
        header.Length >= 4 && (header.StartsWith("II\x2A\0"u8) || header.StartsWith("MM\0\x2A"u8)
            || header.StartsWith("II\x2B\0"u8) || header.StartsWith("MM\0\x2B"u8));

    internal override Image Decode(ImageSource source, LoadOptions options) => TiffDecoder.Decode(source, options);

    internal override ImageInfo Identify(ImageSource source, LoadOptions options)
    {
        var reader = new TiffReader(source);
        var plan = TiffDecoder.Plan(reader, options);
        return Info(plan.Frames[0].Page, plan.Storage, plan.Frames.Count, options);
    }

    internal ImageInfo Info(TiffPage page, PixelFormat storage, int frames, LoadOptions options) => new()
    {
        Format = this,
        Width = page.Width,
        Height = page.Height,
        PixelFormat = storage,
        BitsPerPixel = page.Bits * page.Samples,
        FrameCount = frames,
        Metadata = options.SkipMetadata ? new ImageMetadata() : TiffDecoder.ReadMetadata(page.Ifd, options),
    };
}
