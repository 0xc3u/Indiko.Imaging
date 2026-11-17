using Indiko.Imaging.Formats.Webp;

namespace Indiko.Imaging.Formats;

/// <summary>WebP (RFC 9649).</summary>
internal sealed class WebpFormat : ImageFormat
{
    public override string Name => "WebP";

    public override IReadOnlyList<string> MimeTypes { get; } = ["image/webp"];

    public override IReadOnlyList<string> Extensions { get; } = ["webp"];

    public override int HeaderSize => 12;

    public override bool CanIdentify => true;

    public override bool CanDecode => true;

    public override bool CanEncode => true;

    public override ImageEncoder CreateEncoder() => new WebpEncoder();

    internal override Image Decode(ImageSource source, LoadOptions options) =>
        WebpDecoder.DecodeCore(source.GetAllMemory(), options, WebpDecoder.Default.Background);

    public override bool IsMatch(ReadOnlySpan<byte> header) =>
        header.Length >= 12 && header.StartsWith("RIFF"u8) && header[8..12].SequenceEqual("WEBP"u8);

    internal override ImageInfo Identify(ImageSource source, LoadOptions options)
    {
        var reader = new SourceReader(source, 12);
        var metadata = new ImageMetadata();
        int width = 0, height = 0, frames = 0;
        var alpha = false;
        var lossless = false;
        var extended = false;
        var alphaChunk = false;

        while (reader.Remaining >= 8)
        {
            var id = reader.ReadU32BE();
            var size = reader.ReadU32LE();
            var next = reader.Position + size + (size & 1);

            if (id == Riff.Id("VP8X") && size >= 10)
            {
                var flags = reader.ReadByte();
                reader.Skip(3);
                width = (int)Read24(reader) + 1;
                height = (int)Read24(reader) + 1;
                alpha = (flags & 0x10) != 0;
                extended = true;
            }
            else if (id == Riff.Id("ALPH"))
            {
                alphaChunk = true;
            }
            else if (id == Riff.Id("ANIM") && size >= 6)
            {
                var b = reader.ReadByte();
                var g = reader.ReadByte();
                var r = reader.ReadByte();
                var a = reader.ReadByte();
                metadata.BackgroundColor = new Rgba8(r, g, b, a);
                metadata.LoopCount = reader.ReadU16LE();
            }
            else if (id == Riff.Id("VP8 ") && size >= 10)
            {
                reader.Skip(3);
                if (reader.ReadByte() != 0x9D || reader.ReadByte() != 0x01 || reader.ReadByte() != 0x2A)
                {
                    throw new InvalidImageContentException("The VP8 frame has no start code.");
                }

                var w = reader.ReadU16LE() & 0x3FFF;
                var h = reader.ReadU16LE() & 0x3FFF;
                if (width == 0)
                {
                    (width, height) = (w, h);
                }
            }
            else if (id == Riff.Id("VP8L") && size >= 5)
            {
                if (reader.ReadByte() != 0x2F)
                {
                    throw new InvalidImageContentException("The VP8L bitstream has no signature.");
                }

                var bits = reader.ReadU32LE();
                lossless = true;
                if (width == 0)
                {
                    width = (int)(bits & 0x3FFF) + 1;
                    height = (int)((bits >> 14) & 0x3FFF) + 1;
                    alpha |= ((bits >> 28) & 1) != 0;
                }
            }
            else if (id == Riff.Id("ANMF"))
            {
                frames++;
                if (frames >= options.MaxFrames)
                {
                    break;
                }
            }
            else if (!options.SkipMetadata && size <= options.MaxAncillaryBytes)
            {
                if (id == Riff.Id("ICCP"))
                {
                    metadata.Icc = reader.ReadBytes((int)size, options.MaxAncillaryBytes);
                }
                else if (id == Riff.Id("EXIF"))
                {
                    var exif = reader.ReadBytes((int)size, options.MaxAncillaryBytes);
                    metadata.Exif = exif.AsSpan().StartsWith("Exif\0\0"u8) ? exif[6..] : exif;
                }
                else if (id == Riff.Id("XMP "))
                {
                    metadata.Xmp = reader.ReadBytes((int)size, options.MaxAncillaryBytes);
                }
            }

            if (next > reader.Length)
            {
                break;
            }

            reader.Position = next;
        }

        if (width == 0 || height == 0)
        {
            throw new InvalidImageContentException("The WebP holds no image.");
        }

        return new ImageInfo
        {
            Format = this,
            Width = width,
            Height = height,
            // Animations compose onto an RGBA canvas; a lossy still has alpha when it carries an
            // alpha chunk, a lossless one when its header says so.
            PixelFormat = frames > 0 || (lossless ? alpha : alphaChunk || (alpha && !extended)) ? PixelFormat.Rgba8 : PixelFormat.Rgb8,
            BitsPerPixel = alpha || lossless ? 32 : 24,
            FrameCount = Math.Max(1, frames),
            Metadata = metadata,
        };
    }

    private static uint Read24(SourceReader reader) => reader.ReadByte() | ((uint)reader.ReadByte() << 8) | ((uint)reader.ReadByte() << 16);
}
