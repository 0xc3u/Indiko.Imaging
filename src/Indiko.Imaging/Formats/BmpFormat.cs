using System.Buffers.Binary;

namespace Indiko.Imaging.Formats;

/// <summary>Windows and OS/2 bitmaps.</summary>
internal sealed class BmpFormat : ImageFormat
{
    public override string Name => "BMP";

    public override IReadOnlyList<string> MimeTypes { get; } = ["image/bmp", "image/x-bmp"];

    public override IReadOnlyList<string> Extensions { get; } = ["bmp", "dib"];

    public override int HeaderSize => 18;

    public override bool CanIdentify => true;

    public override bool IsMatch(ReadOnlySpan<byte> header)
    {
        if (header.Length < 18 || header[0] != (byte)'B' || header[1] != (byte)'M')
        {
            return false;
        }

        var dib = BinaryPrimitives.ReadUInt32LittleEndian(header[14..]);
        return dib is 12 or 16 or 40 or 52 or 56 or 64 or 108 or 124;
    }

    internal override ImageInfo Identify(ImageSource source, LoadOptions options)
    {
        var reader = new SourceReader(source, 14);
        var dib = reader.ReadU32LE();
        int width, height, bpp;
        uint compression = 0, alphaMask = 0;
        var metadata = new ImageMetadata();
        if (dib == 12)
        {
            width = reader.ReadU16LE();
            height = (short)reader.ReadU16LE();
            reader.Skip(2);
            bpp = reader.ReadU16LE();
        }
        else
        {
            width = (int)reader.ReadU32LE();
            height = (int)reader.ReadU32LE();
            reader.Skip(2);
            bpp = reader.ReadU16LE();
            if (dib >= 40)
            {
                compression = reader.ReadU32LE();
                reader.Skip(4);
                var x = (int)reader.ReadU32LE();
                var y = (int)reader.ReadU32LE();
                if (x > 0 && y > 0)
                {
                    metadata.Resolution = new Resolution(x, y, ResolutionUnit.PerMeter);
                }

                reader.Skip(8);
                if (dib >= 56)
                {
                    reader.Skip(12);
                    alphaMask = reader.ReadU32LE();
                }
            }
        }

        if (width <= 0 || height == 0 || height == int.MinValue)
        {
            throw new InvalidImageContentException($"BMP dimensions {width}×{height} are invalid.");
        }

        // BI_ALPHABITFIELDS (6) always carries alpha; otherwise a non-zero alpha mask says so.
        var hasAlpha = compression == 6 || (alphaMask != 0 && bpp is 16 or 32);
        return new ImageInfo
        {
            Format = this,
            Width = width,
            Height = Math.Abs(height),
            PixelFormat = hasAlpha ? PixelFormat.Rgba8 : PixelFormat.Rgb8,
            BitsPerPixel = bpp,
            Metadata = metadata,
        };
    }
}
