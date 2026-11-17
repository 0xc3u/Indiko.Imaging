using System.Buffers.Binary;
using Indiko.Imaging.Formats.Bmp;

namespace Indiko.Imaging.Formats;

/// <summary>Windows and OS/2 bitmaps.</summary>
internal sealed class BmpFormat : ImageFormat
{
    public override string Name => "BMP";

    public override IReadOnlyList<string> MimeTypes { get; } = ["image/bmp", "image/x-bmp"];

    public override IReadOnlyList<string> Extensions { get; } = ["bmp", "dib"];

    public override int HeaderSize => 18;

    public override bool CanIdentify => true;

    public override bool CanDecode => true;

    public override bool CanEncode => true;

    public override ImageEncoder CreateEncoder() => new BmpEncoder();

    public override bool IsMatch(ReadOnlySpan<byte> header)
    {
        if (header.Length < 18 || header[0] != (byte)'B' || header[1] != (byte)'M')
        {
            return false;
        }

        var dib = BinaryPrimitives.ReadUInt32LittleEndian(header[14..]);
        return dib is 12 or 16 or 40 or 52 or 56 or 64 or 108 or 124;
    }

    internal override Image Decode(ImageSource source, LoadOptions options) =>
        DibDecoder.DecodeFile(source.GetAllMemory(), options, BmpDecoder.Default.SkippedPixels);

    internal override ImageInfo Identify(ImageSource source, LoadOptions options)
    {
        // The file header, the largest information header and the masks that may follow it.
        Span<byte> prefix = stackalloc byte[14 + 124 + 16];
        var n = source.ReadAt(0, prefix);
        var header = DibHeader.Parse(prefix[..n], 14);
        var metadata = new ImageMetadata();
        if (header.XPixelsPerMeter > 0 && header.YPixelsPerMeter > 0)
        {
            metadata.Resolution = new Resolution(header.XPixelsPerMeter, header.YPixelsPerMeter, ResolutionUnit.PerMeter);
        }

        if (!options.SkipMetadata && header.ColorSpaceType == DibHeader.ProfileEmbedded && header.ProfileSize > 0
            && header.ProfileOffset >= header.HeaderSize && header.ProfileSize <= options.MaxAncillaryBytes
            && 14L + header.ProfileOffset + header.ProfileSize <= source.Length)
        {
            var icc = new byte[header.ProfileSize];
            source.ReadExactlyAt(14L + header.ProfileOffset, icc);
            metadata.Icc = icc;
        }

        return new ImageInfo
        {
            Format = this,
            Width = header.Width,
            Height = header.Height,
            PixelFormat = header.HasAlpha ? PixelFormat.Rgba8 : PixelFormat.Rgb8,
            BitsPerPixel = header.BitsPerPixel,
            Metadata = metadata,
        };
    }
}
