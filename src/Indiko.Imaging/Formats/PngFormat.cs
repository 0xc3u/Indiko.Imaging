using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using Indiko.Imaging.Formats.Png;
using Indiko.Imaging.Icc;
using Indiko.Imaging.ColorSpaces;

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

    public override bool CanDecode => true;

    public override bool CanEncode => true;

    public override ImageEncoder CreateEncoder() => new PngEncoder();

    internal override Image Decode(ImageSource source, LoadOptions options) =>
        Png.PngDecoder.Decode(source.GetAllMemory(), options, this);

    public override bool IsMatch(ReadOnlySpan<byte> header) => header.StartsWith(Signature);

    internal override ImageInfo Identify(ImageSource source, LoadOptions options)
    {
        var reader = new SourceReader(source, 8);
        if (reader.ReadU32BE() != 13 || reader.ReadU32BE() != PngChunk.Ihdr)
        {
            throw new InvalidImageContentException("A PNG must start with a 13-byte IHDR chunk.");
        }

        var width = (int)reader.ReadU32BE();
        var height = (int)reader.ReadU32BE();
        var depth = reader.ReadByte();
        var colorType = reader.ReadByte();
        reader.Skip(2); // compression, filter
        var interlaced = reader.ReadByte() == 1;
        reader.Skip(4); // CRC
        if (width <= 0 || height <= 0)
        {
            throw new InvalidImageContentException($"PNG dimensions {width}×{height} are invalid.");
        }

        var metadata = new ImageMetadata();
        var png = FormatMetadata(metadata);
        png.ColorType = (PngColorType)colorType;
        png.BitDepth = depth;
        png.Interlaced = interlaced;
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

            if (type == PngChunk.Idat || type == PngChunk.Iend)
            {
                break;
            }

            var next = reader.Position + length + 4;
            if (type == PngChunk.Trns)
            {
                transparency = true;
            }
            else if (type == PngChunk.Actl && length >= 8)
            {
                frames = (int)Math.Max(1, Math.Min(int.MaxValue, reader.ReadU32BE()));
                metadata.LoopCount = (int)Math.Min(int.MaxValue, reader.ReadU32BE());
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
        if (length > options.MaxAncillaryBytes || !IsMetadataChunk(type))
        {
            return;
        }

        ReadMetadataChunk(type, reader.ReadBytes(length, options.MaxAncillaryBytes), metadata, options);
    }

    private static bool IsMetadataChunk(uint type) => type is PngChunk.Phys or PngChunk.Exif or PngChunk.Iccp or PngChunk.Itxt
        or PngChunk.Text or PngChunk.Ztxt or PngChunk.Gama or PngChunk.Chrm or PngChunk.Srgb or PngChunk.Cicp;

    /// <summary>The PNG metadata of <paramref name="metadata"/>, attached if it has none yet.</summary>
    internal static PngMetadata FormatMetadata(ImageMetadata metadata)
    {
        var png = metadata.GetFormatMetadata<PngMetadata>();
        if (png is null)
        {
            png = new PngMetadata();
            metadata.SetFormatMetadata(png);
        }

        return png;
    }

    /// <summary>Read one ancillary chunk into the metadata. Damage is skipped unless integrity is strict.</summary>
    internal static void ReadMetadataChunk(uint type, ReadOnlySpan<byte> data, ImageMetadata metadata, LoadOptions options)
    {
        if (data.Length > options.MaxAncillaryBytes)
        {
            return;
        }

        try
        {
            switch (type)
            {
                case PngChunk.Phys when data.Length == 9:
                    var x = BinaryPrimitives.ReadUInt32BigEndian(data);
                    var y = BinaryPrimitives.ReadUInt32BigEndian(data[4..]);
                    metadata.Resolution = new Resolution(x, y, data[8] == 1 ? ResolutionUnit.PerMeter : ResolutionUnit.AspectRatio);
                    break;
                case PngChunk.Exif:
                    metadata.Exif = data.ToArray();
                    break;
                case PngChunk.Iccp:
                    var name = data.IndexOf((byte)0);
                    if (name > 0 && name + 2 <= data.Length)
                    {
                        metadata.Icc = Inflate(data[(name + 2)..], options.MaxAncillaryBytes);
                    }

                    break;
                case PngChunk.Itxt or PngChunk.Text or PngChunk.Ztxt:
                    ReadText(type, data, metadata, options);
                    break;
                case PngChunk.Gama when data.Length == 4:
                    FormatMetadata(metadata).Gamma = BinaryPrimitives.ReadUInt32BigEndian(data) / 100000.0;
                    break;
                case PngChunk.Chrm when data.Length == 32:
                    var c = new double[8];
                    for (var i = 0; i < 8; i++)
                    {
                        c[i] = BinaryPrimitives.ReadUInt32BigEndian(data[(i * 4)..]) / 100000.0;
                    }

                    FormatMetadata(metadata).Chromaticities = Chromaticities.FromXy(c[2], c[3], c[4], c[5], c[6], c[7], c[0], c[1]);
                    break;
                case PngChunk.Srgb when data.Length == 1 && data[0] <= 3:
                    FormatMetadata(metadata).SrgbIntent = (IccRenderingIntent)data[0];
                    break;
                case PngChunk.Cicp when data.Length == 4:
                    metadata.Cicp = new Cicp(data[0], data[1], data[2], data[3] != 0);
                    break;
                default:
                    if (type is PngChunk.Phys or PngChunk.Gama or PngChunk.Chrm or PngChunk.Srgb or PngChunk.Cicp)
                    {
                        throw new InvalidDataException($"PNG chunk {ChunkName(type)} has the wrong length.");
                    }

                    break;
            }
        }
        catch (InvalidDataException) when (options.Integrity != DecodeIntegrity.Strict)
        {
            // A damaged ancillary chunk is skipped unless integrity is strict.
        }
        catch (InvalidDataException e)
        {
            throw new InvalidImageContentException(e.Message, e);
        }
    }

    /// <summary>tEXt, zTXt and iTXt (PNG 11.3.3). iTXt with the XMP keyword is the XMP packet.</summary>
    private static void ReadText(uint type, ReadOnlySpan<byte> data, ImageMetadata metadata, LoadOptions options)
    {
        var keywordEnd = data.IndexOf((byte)0);
        if (keywordEnd is < 1 or > 79)
        {
            throw new InvalidDataException("A PNG text chunk has no valid keyword.");
        }

        var keyword = Encoding.Latin1.GetString(data[..keywordEnd]);
        var rest = data[(keywordEnd + 1)..];
        switch (type)
        {
            case PngChunk.Text:
                FormatMetadata(metadata).TextEntries.Add(new PngTextEntry(keyword, Encoding.Latin1.GetString(rest), PngTextKind.Text));
                return;
            case PngChunk.Ztxt:
                if (rest.Length < 1 || rest[0] != 0)
                {
                    throw new InvalidDataException("A PNG zTXt chunk has an unknown compression method.");
                }

                var inflated = Inflate(rest[1..], options.MaxAncillaryBytes);
                FormatMetadata(metadata).TextEntries.Add(new PngTextEntry(keyword, Encoding.Latin1.GetString(inflated), PngTextKind.CompressedText));
                return;
        }

        if (rest.Length < 2)
        {
            throw new InvalidDataException("A PNG iTXt chunk is truncated.");
        }

        var compressed = rest[0] == 1;
        rest = rest[2..];
        var language = rest.IndexOf((byte)0);
        if (language < 0)
        {
            throw new InvalidDataException("A PNG iTXt chunk has no language tag.");
        }

        var languageTag = Encoding.ASCII.GetString(rest[..language]);
        rest = rest[(language + 1)..];
        var translated = rest.IndexOf((byte)0);
        if (translated < 0)
        {
            throw new InvalidDataException("A PNG iTXt chunk has no translated keyword.");
        }

        var translatedKeyword = Encoding.UTF8.GetString(rest[..translated]);
        rest = rest[(translated + 1)..];
        var text = compressed ? Inflate(rest, options.MaxAncillaryBytes) : rest.ToArray();
        if (keyword == "XML:com.adobe.xmp")
        {
            metadata.Xmp = text;
            return;
        }

        FormatMetadata(metadata).TextEntries.Add(
            new PngTextEntry(keyword, Encoding.UTF8.GetString(text), PngTextKind.InternationalText, languageTag, translatedKeyword) { Compressed = compressed });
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

    internal static string ChunkName(uint type) => Encoding.ASCII.GetString([(byte)(type >> 24), (byte)(type >> 16), (byte)(type >> 8), (byte)type]);
}
