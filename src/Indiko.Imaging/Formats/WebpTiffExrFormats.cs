using System.Buffers.Binary;

namespace Indiko.Imaging.Formats;

/// <summary>WebP (RFC 9649).</summary>
internal sealed class WebpFormat : ImageFormat
{
    public override string Name => "WebP";

    public override IReadOnlyList<string> MimeTypes { get; } = ["image/webp"];

    public override IReadOnlyList<string> Extensions { get; } = ["webp"];

    public override int HeaderSize => 12;

    public override bool CanIdentify => true;

    public override bool IsMatch(ReadOnlySpan<byte> header) =>
        header.Length >= 12 && header.StartsWith("RIFF"u8) && header[8..12].SequenceEqual("WEBP"u8);

    internal override ImageInfo Identify(ImageSource source, LoadOptions options)
    {
        var reader = new SourceReader(source, 12);
        var metadata = new ImageMetadata();
        int width = 0, height = 0, frames = 0;
        var alpha = false;
        var lossless = false;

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
            PixelFormat = alpha ? PixelFormat.Rgba8 : PixelFormat.Rgb8,
            BitsPerPixel = alpha || lossless ? 32 : 24,
            FrameCount = Math.Max(1, frames),
            Metadata = metadata,
        };
    }

    private static uint Read24(SourceReader reader) => reader.ReadByte() | ((uint)reader.ReadByte() << 8) | ((uint)reader.ReadByte() << 16);
}

/// <summary>TIFF 6.0 (classic; BigTIFF is recognised and refused).</summary>
internal sealed class TiffFormat : ImageFormat
{
    public override string Name => "TIFF";

    public override IReadOnlyList<string> MimeTypes { get; } = ["image/tiff"];

    public override IReadOnlyList<string> Extensions { get; } = ["tif", "tiff"];

    public override int HeaderSize => 4;

    public override bool CanIdentify => true;

    public override bool IsMatch(ReadOnlySpan<byte> header) =>
        header.Length >= 4 && (header.StartsWith("II\x2A\0"u8) || header.StartsWith("MM\0\x2A"u8)
            || header.StartsWith("II\x2B\0"u8) || header.StartsWith("MM\0\x2B"u8));

    internal override ImageInfo Identify(ImageSource source, LoadOptions options)
    {
        var data = new TiffReader(source);
        var first = data.U32(4);
        var ifd = data.ReadIfd(first, options.MaxAncillaryBytes);

        var width = (int)ifd.Get(256);
        var height = (int)ifd.Get(257);
        if (width <= 0 || height <= 0)
        {
            throw new InvalidImageContentException($"TIFF dimensions {width}×{height} are invalid.");
        }

        var samples = (int)ifd.Get(277, 1);
        var bits = ifd.GetArray(258) is { Length: > 0 } b ? b : [1];
        var photometric = ifd.Get(262, 1);
        var sampleFormat = ifd.Get(339, 1);
        var extraSamples = ifd.GetArray(338)?.Length ?? 0;

        var metadata = new ImageMetadata();
        if (!options.SkipMetadata)
        {
            var x = ifd.GetRational(282);
            var y = ifd.GetRational(283);
            if (x > 0 && y > 0)
            {
                metadata.Resolution = new Resolution(x, y, ifd.Get(296, 2) switch
                {
                    2 => ResolutionUnit.PerInch,
                    3 => ResolutionUnit.PerCentimeter,
                    _ => ResolutionUnit.AspectRatio,
                });
            }

            metadata.Icc = ifd.GetBytes(34675);
            metadata.Xmp = ifd.GetBytes(700);
            metadata.Iptc = ifd.GetBytes(33723);
        }

        // Count pages along the chain of IFDs, guarding against loops.
        var pages = 1;
        var seen = new HashSet<uint> { first };
        for (var next = ifd.Next; next != 0 && pages < options.MaxFrames && seen.Add(next) && pages < 65536; pages++)
        {
            next = data.NextIfdOf(next);
        }

        var maxBits = (int)bits.Max();
        var isFloat = sampleFormat == 3;
        var component = isFloat ? (maxBits <= 16 ? ComponentType.F16 : ComponentType.F32)
            : maxBits > 8 ? ComponentType.U16 : ComponentType.U8;
        var colorSamples = samples - extraSamples;
        var hasAlpha = extraSamples > 0;
        var model = photometric switch
        {
            0 or 1 or 4 => hasAlpha ? ColorModel.GrayAlpha : ColorModel.Gray,
            3 => ColorModel.Rgb,
            5 when colorSamples >= 4 => hasAlpha ? ColorModel.Rgba : ColorModel.Rgb,
            _ => hasAlpha ? ColorModel.Rgba : ColorModel.Rgb,
        };
        if (photometric == 3)
        {
            component = maxBits > 8 ? ComponentType.U16 : ComponentType.U8;
        }

        return new ImageInfo
        {
            Format = this,
            Width = width,
            Height = height,
            PixelFormat = new PixelFormat(model, component),
            BitsPerPixel = (int)bits.Sum(v => (long)v) * (bits.Length == 1 ? samples : 1),
            FrameCount = pages,
            Metadata = metadata,
        };
    }

    /// <summary>Reads classic TIFF structures in either byte order.</summary>
    private sealed class TiffReader
    {
        private readonly ImageSource _source;
        private readonly bool _bigEndian;

        public TiffReader(ImageSource source)
        {
            _source = source;
            Span<byte> header = stackalloc byte[4];
            source.ReadExactlyAt(0, header);
            _bigEndian = header[0] == (byte)'M';
            var magic = _bigEndian ? BinaryPrimitives.ReadUInt16BigEndian(header[2..]) : BinaryPrimitives.ReadUInt16LittleEndian(header[2..]);
            if (magic == 43)
            {
                throw new ImageFormatNotSupportedException("BigTIFF is not supported.");
            }
        }

        public ushort U16(long offset)
        {
            Span<byte> b = stackalloc byte[2];
            _source.ReadExactlyAt(offset, b);
            return _bigEndian ? BinaryPrimitives.ReadUInt16BigEndian(b) : BinaryPrimitives.ReadUInt16LittleEndian(b);
        }

        public uint U32(long offset)
        {
            Span<byte> b = stackalloc byte[4];
            _source.ReadExactlyAt(offset, b);
            return _bigEndian ? BinaryPrimitives.ReadUInt32BigEndian(b) : BinaryPrimitives.ReadUInt32LittleEndian(b);
        }

        public uint NextIfdOf(uint offset) => U32(offset + 2 + U16(offset) * 12L);

        public Ifd ReadIfd(uint offset, int maxBytes)
        {
            var count = U16(offset);
            var entries = new Dictionary<ushort, (ushort Type, uint Count, long ValueOffset)>();
            for (var i = 0; i < count; i++)
            {
                var e = offset + 2 + i * 12L;
                var tag = U16(e);
                var type = U16(e + 2);
                var n = U32(e + 4);
                var size = TypeSize(type) * (long)n;
                entries[tag] = (type, n, size <= 4 ? e + 8 : U32(e + 8));
            }

            return new Ifd(this, entries, U32(offset + 2 + count * 12L), maxBytes);
        }

        public static int TypeSize(ushort type) => type switch
        {
            1 or 2 or 6 or 7 => 1,
            3 or 8 => 2,
            4 or 9 or 11 or 13 => 4,
            5 or 10 or 12 => 8,
            _ => 1,
        };

        public ImageSource Source => _source;
    }

    private sealed class Ifd(TiffReader reader, Dictionary<ushort, (ushort Type, uint Count, long ValueOffset)> entries, uint next, int maxBytes)
    {
        public uint Next { get; } = next;

        public uint Get(ushort tag, uint fallback = 0) =>
            entries.TryGetValue(tag, out var e) && e.Count > 0 ? Value(e.Type, e.ValueOffset) : fallback;

        public uint[]? GetArray(ushort tag)
        {
            if (!entries.TryGetValue(tag, out var e) || e.Count > 1024)
            {
                return null;
            }

            var size = TiffReader.TypeSize(e.Type);
            return Enumerable.Range(0, (int)e.Count).Select(i => Value(e.Type, e.ValueOffset + i * size)).ToArray();
        }

        public double GetRational(ushort tag)
        {
            if (!entries.TryGetValue(tag, out var e) || e.Type != 5 || e.Count < 1)
            {
                return 0;
            }

            var denominator = reader.U32(e.ValueOffset + 4);
            return denominator == 0 ? 0 : (double)reader.U32(e.ValueOffset) / denominator;
        }

        public byte[]? GetBytes(ushort tag)
        {
            if (!entries.TryGetValue(tag, out var e))
            {
                return null;
            }

            var length = TiffReader.TypeSize(e.Type) * (long)e.Count;
            if (length > maxBytes || length > reader.Source.Length)
            {
                return null;
            }

            var bytes = new byte[length];
            return reader.Source.ReadAt(e.ValueOffset, bytes) == length ? bytes : null;
        }

        private uint Value(ushort type, long offset) => type switch
        {
            1 or 6 or 7 => Byte(offset),
            3 or 8 => reader.U16(offset),
            _ => reader.U32(offset),
        };

        private byte Byte(long offset)
        {
            Span<byte> b = stackalloc byte[1];
            reader.Source.ReadExactlyAt(offset, b);
            return b[0];
        }
    }
}

/// <summary>OpenEXR scanline and tiled images.</summary>
internal sealed class ExrFormat : ImageFormat
{
    public override string Name => "OpenEXR";

    public override IReadOnlyList<string> MimeTypes { get; } = ["image/x-exr"];

    public override IReadOnlyList<string> Extensions { get; } = ["exr"];

    public override int HeaderSize => 4;

    public override bool CanIdentify => true;

    public override bool IsMatch(ReadOnlySpan<byte> header) =>
        header.Length >= 4 && header[0] == 0x76 && header[1] == 0x2F && header[2] == 0x31 && header[3] == 0x01;

    internal override ImageInfo Identify(ImageSource source, LoadOptions options)
    {
        var reader = new SourceReader(source, 8);
        int width = 0, height = 0, bits = 0, widest = 0;
        var alpha = false;
        var channels = 0;
        while (true)
        {
            var name = ReadString(reader);
            if (name.Length == 0)
            {
                break;
            }

            var type = ReadString(reader);
            var size = (int)reader.ReadU32LE();
            var next = reader.Position + size;
            if (size < 0)
            {
                throw new InvalidImageContentException($"EXR attribute '{name}' has a negative size.");
            }

            if (name == "dataWindow" && type == "box2i" && size == 16)
            {
                var xMin = (int)reader.ReadU32LE();
                var yMin = (int)reader.ReadU32LE();
                var xMax = (int)reader.ReadU32LE();
                var yMax = (int)reader.ReadU32LE();
                width = xMax - xMin + 1;
                height = yMax - yMin + 1;
            }
            else if (name == "channels" && type == "chlist")
            {
                while (reader.Position < next)
                {
                    var channel = ReadString(reader);
                    if (channel.Length == 0)
                    {
                        break;
                    }

                    var pixelType = (int)reader.ReadU32LE();
                    reader.Skip(12); // pLinear, reserved, x and y sampling
                    var channelBits = pixelType == 1 ? 16 : 32;
                    bits += channelBits;
                    widest = Math.Max(widest, pixelType == 1 ? 16 : 32);
                    channels++;
                    alpha |= channel == "A";
                }
            }

            reader.Position = next;
        }

        if (width <= 0 || height <= 0 || channels == 0)
        {
            throw new InvalidImageContentException("The EXR header has no data window or no channels.");
        }

        var component = widest <= 16 ? ComponentType.F16 : ComponentType.F32;
        var model = channels == 1 ? ColorModel.Gray : alpha ? ColorModel.Rgba : ColorModel.Rgb;
        return new ImageInfo
        {
            Format = this,
            Width = width,
            Height = height,
            PixelFormat = new PixelFormat(model, component),
            BitsPerPixel = bits,
        };
    }

    private static string ReadString(SourceReader reader)
    {
        Span<byte> buffer = stackalloc byte[256];
        var length = 0;
        byte b;
        while ((b = reader.ReadByte()) != 0)
        {
            if (length == buffer.Length)
            {
                throw new InvalidImageContentException("An EXR attribute name exceeds 255 bytes.");
            }

            buffer[length++] = b;
        }

        return System.Text.Encoding.ASCII.GetString(buffer[..length]);
    }
}
