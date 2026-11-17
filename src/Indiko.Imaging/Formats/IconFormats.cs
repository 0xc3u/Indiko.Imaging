using System.Buffers.Binary;
using Indiko.Imaging.Formats.Icon;

namespace Indiko.Imaging.Formats;

/// <summary>Windows icons and cursors: a directory of BMP- or PNG-encoded images.</summary>
/// <remarks>
/// Decoding returns the largest image, the deepest of equally large ones, as one frame of
/// <see cref="PixelFormat.Rgba8"/>; <see cref="IconFile"/> reads every image.
/// </remarks>
internal sealed class IconFormat(bool cursor) : ImageFormat
{
    public override string Name => cursor ? "CUR" : "ICO";

    public override IReadOnlyList<string> MimeTypes { get; } = cursor ? ["image/x-win-cursor"] : ["image/vnd.microsoft.icon", "image/x-icon"];

    public override IReadOnlyList<string> Extensions { get; } = cursor ? ["cur"] : ["ico"];

    public override int HeaderSize => 22;

    public override bool CanIdentify => true;

    public override bool CanDecode => true;

    public override bool CanEncode => true;

    public override ImageEncoder CreateEncoder() => cursor ? new CursorEncoder() : new IconEncoder();

    public override bool IsMatch(ReadOnlySpan<byte> header) =>
        header.Length >= 22
        && header[0] == 0 && header[1] == 0
        && header[2] == (cursor ? 2 : 1) && header[3] == 0
        && BinaryPrimitives.ReadUInt16LittleEndian(header[4..]) > 0
        && header[9] == 0; // reserved byte of the first entry

    internal override Image Decode(ImageSource source, LoadOptions options) =>
        IconDirectory.DecodeLargest(source.GetAllMemory(), options);

    internal override ImageInfo Identify(ImageSource source, LoadOptions options)
    {
        var largest = IconDirectory.Read(source.GetAllMemory().Span, options.Integrity).Largest;
        return new ImageInfo
        {
            Format = this,
            Width = largest.Width,
            Height = largest.Height,
            PixelFormat = PixelFormat.Rgba8,
            BitsPerPixel = largest.BitsPerPixel,
        };
    }
}

/// <summary>Windows animated cursors: RIFF "ACON".</summary>
/// <remarks>
/// Decoding returns one frame per step in play order, each the largest image of its icon, with
/// its duration. Every frame takes the size of the first; one of another size sits at the
/// top-left corner of a transparent canvas.
/// </remarks>
internal sealed class AniFormat : ImageFormat
{
    public override string Name => "ANI";

    public override IReadOnlyList<string> MimeTypes { get; } = ["application/x-navi-animation"];

    public override IReadOnlyList<string> Extensions { get; } = ["ani"];

    public override int HeaderSize => 12;

    public override bool CanIdentify => true;

    public override bool CanDecode => true;

    public override bool CanEncode => true;

    public override ImageEncoder CreateEncoder() => new AniEncoder();

    public override bool IsMatch(ReadOnlySpan<byte> header) =>
        header.Length >= 12 && header.StartsWith("RIFF"u8) && header[8..12].SequenceEqual("ACON"u8);

    internal override Image Decode(ImageSource source, LoadOptions options) => AniDecoder.Decode(source.GetAllMemory(), options);

    internal override ImageInfo Identify(ImageSource source, LoadOptions options) => AniDecoder.Identify(source.GetAllMemory(), this, options);
}
