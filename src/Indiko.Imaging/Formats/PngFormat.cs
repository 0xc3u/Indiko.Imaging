using System.IO.Compression;
using System.Text;

namespace Indiko.Imaging.Formats;

/// <summary>PNG and APNG (W3C PNG Specification, third edition).</summary>
internal sealed class PngFormat : ImageFormat
{
    private static ReadOnlySpan<byte> Signature => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    public override string Name => "PNG";

    public override IReadOnlyList<string> MimeTypes { get; } = ["image/png", "image/apng"];

    public override IReadOnlyList<string> Extensions { get; } = ["png", "apng"];

    public override int HeaderSize => 8;

    public override bool CanIdentify => true;

    public override bool IsMatch(ReadOnlySpan<byte> header) => header.StartsWith(Signature);

    internal override ImageInfo Identify(ImageSource source, LoadOptions options)
    {
        var reader = new SourceReader(source, 8);
        if (reader.ReadU32BE() != 13 || reader.ReadU32BE() != Chunk("IHDR"))
        {
            throw new InvalidImageContentException("A PNG must start with a 13-byte IHDR chunk.");
        }

        var width = (int)reader.ReadU32BE();
        var height = (int)reader.ReadU32BE();
        var depth = reader.ReadByte();
        var colorType = reader.ReadByte();
        reader.Skip(3 + 4); // compression, filter, interlace, CRC
        if (width <= 0 || height <= 0)
        {
            throw new InvalidImageContentException($"PNG dimensions {width}×{height} are invalid.");
        }

        var metadata = new ImageMetadata();
        var transparency = false;
        var frames = 1;

        while (!reader.AtEnd)
        {
            var length = reader.ReadU32BE();
            var type = reader.ReadU32BE();
            if (length > int.MaxValue)
            {
                throw new InvalidImageContentException("A PNG chunk length exceeds 2^31 - 1.");
            }

            if (type == Chunk("IDAT") || type == Chunk("IEND"))
            {
                break;
            }

            var next = reader.Position + length + 4;
            if (type == Chunk("tRNS"))
            {
                transparency = true;
            }
            else if (type == Chunk("acTL") && length >= 8)
            {
                frames = (int)Math.Max(1, Math.Min(int.MaxValue, reader.ReadU32BE()));
            }
            else if (!options.SkipMetadata)
            {
                ReadMetadata(reader, type, (int)length, metadata, options);
            }

            reader.Position = next;
        }

        var (format, channels) = (colorType, depth) switch
        {
            (0, 16) => (transparency ? new PixelFormat(ColorModel.GrayAlpha, ComponentType.U16) : PixelFormat.Gray16, 1),
            (0, _) => (transparency ? PixelFormat.GrayAlpha8 : PixelFormat.Gray8, 1),
            (2, 16) => (transparency ? PixelFormat.Rgba16 : PixelFormat.Rgb16, 3),
            (2, _) => (transparency ? PixelFormat.Rgba8 : PixelFormat.Rgb8, 3),
            (3, _) => (transparency ? PixelFormat.Rgba8 : PixelFormat.Rgb8, 1),
            (4, 16) => (new PixelFormat(ColorModel.GrayAlpha, ComponentType.U16), 2),
            (4, _) => (PixelFormat.GrayAlpha8, 2),
            (6, 16) => (PixelFormat.Rgba16, 4),
            (6, _) => (PixelFormat.Rgba8, 4),
            _ => throw new InvalidImageContentException($"PNG colour type {colorType} is invalid."),
        };

        return new ImageInfo
        {
            Format = this,
            Width = width,
            Height = height,
            PixelFormat = format,
            BitsPerPixel = channels * depth,
            FrameCount = frames,
            Metadata = metadata,
        };
    }

    private static void ReadMetadata(SourceReader reader, uint type, int length, ImageMetadata metadata, LoadOptions options)
    {
        if (length > options.MaxAncillaryBytes)
        {
            return;
        }

        try
        {
            if (type == Chunk("pHYs") && length == 9)
            {
                var x = reader.ReadU32BE();
                var y = reader.ReadU32BE();
                metadata.Resolution = new Resolution(x, y, reader.ReadByte() == 1 ? ResolutionUnit.PerMeter : ResolutionUnit.AspectRatio);
            }
            else if (type == Chunk("eXIf"))
            {
                metadata.Exif = reader.ReadBytes(length, options.MaxAncillaryBytes);
            }
            else if (type == Chunk("iCCP"))
            {
                var data = reader.ReadBytes(length, options.MaxAncillaryBytes);
                var name = data.AsSpan().IndexOf((byte)0);
                if (name > 0 && name + 2 <= data.Length)
                {
                    metadata.Icc = Inflate(data.AsSpan(name + 2), options.MaxAncillaryBytes);
                }
            }
            else if (type == Chunk("iTXt"))
            {
                var data = reader.ReadBytes(length, options.MaxAncillaryBytes);
                ReadXmp(data, metadata, options);
            }
        }
        catch (InvalidDataException) when (options.Integrity != DecodeIntegrity.Strict)
        {
            // A damaged ancillary chunk is skipped unless integrity is strict.
        }
    }

    private static void ReadXmp(byte[] data, ImageMetadata metadata, LoadOptions options)
    {
        var span = data.AsSpan();
        var keywordEnd = span.IndexOf((byte)0);
        if (keywordEnd < 0 || !span[..keywordEnd].SequenceEqual("XML:com.adobe.xmp"u8) || keywordEnd + 3 > span.Length)
        {
            return;
        }

        var compressed = span[keywordEnd + 1] == 1;
        var rest = span[(keywordEnd + 3)..];
        var language = rest.IndexOf((byte)0);
        if (language < 0)
        {
            return;
        }

        rest = rest[(language + 1)..];
        var translated = rest.IndexOf((byte)0);
        if (translated < 0)
        {
            return;
        }

        rest = rest[(translated + 1)..];
        metadata.Xmp = compressed ? Inflate(rest, options.MaxAncillaryBytes) : rest.ToArray();
    }

    private static byte[] Inflate(ReadOnlySpan<byte> compressed, int limit)
    {
        using var input = new MemoryStream(compressed.ToArray());
        using var zlib = new ZLibStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        var buffer = new byte[16 * 1024];
        int n;
        while ((n = zlib.Read(buffer)) > 0)
        {
            if (output.Length + n > limit)
            {
                throw new InvalidDataException("A compressed PNG chunk inflates beyond the ancillary limit.");
            }

            output.Write(buffer, 0, n);
        }

        return output.ToArray();
    }

    private static uint Chunk(string name) =>
        ((uint)name[0] << 24) | ((uint)name[1] << 16) | ((uint)name[2] << 8) | name[3];

    internal static string ChunkName(uint type) => Encoding.ASCII.GetString([(byte)(type >> 24), (byte)(type >> 16), (byte)(type >> 8), (byte)type]);
}
