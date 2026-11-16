namespace Indiko.Imaging.Formats;

/// <summary>JPEG (ITU-T T.81) with JFIF (T.871), EXIF, ICC, XMP and Photoshop IPTC segments.</summary>
internal sealed class JpegFormat : ImageFormat
{
    public override string Name => "JPEG";

    public override IReadOnlyList<string> MimeTypes { get; } = ["image/jpeg"];

    public override IReadOnlyList<string> Extensions { get; } = ["jpg", "jpeg", "jpe", "jfif"];

    public override int HeaderSize => 3;

    public override bool CanIdentify => true;

    public override bool CanDecode => true;

    public override bool CanEncode => true;

    public override ImageEncoder CreateEncoder() => new Jpeg.JpegEncoder();

    internal override Image Decode(ImageSource source, LoadOptions options) =>
        Jpeg.JpegDecoder.Decode(source.GetAllMemory(), options);

    public override bool IsMatch(ReadOnlySpan<byte> header) =>
        header.Length >= 3 && header[0] == 0xFF && header[1] == 0xD8 && header[2] == 0xFF;

    internal override ImageInfo Identify(ImageSource source, LoadOptions options)
    {
        var reader = new SourceReader(source, 2);
        var metadata = new ImageMetadata();
        SortedDictionary<int, byte[]>? iccChunks = null;
        int width = 0, height = 0, components = 0, precision = 0;

        while (!reader.AtEnd)
        {
            // Markers may be preceded by any number of fill bytes.
            if (reader.ReadByte() != 0xFF)
            {
                continue;
            }

            var marker = reader.ReadByte();
            while (marker == 0xFF)
            {
                marker = reader.ReadByte();
            }

            if (marker is 0x00 or 0x01 || marker is >= 0xD0 and <= 0xD7)
            {
                continue; // stuffed byte, TEM, restart: no length
            }

            if (marker is 0xD9 or 0xDA)
            {
                break; // EOI or start of scan: everything identify needs is behind us
            }

            var length = reader.ReadU16BE() - 2;
            if (length < 0)
            {
                throw new InvalidImageContentException($"JPEG segment 0x{marker:X2} has an invalid length.");
            }

            var next = reader.Position + length;
            if (IsStartOfFrame(marker))
            {
                precision = reader.ReadByte();
                height = reader.ReadU16BE();
                width = reader.ReadU16BE();
                components = reader.ReadByte();
            }
            else if (!options.SkipMetadata && length <= options.MaxAncillaryBytes)
            {
                switch (marker)
                {
                    case 0xE0:
                        ReadJfif(reader, length, metadata);
                        break;
                    case 0xE1:
                        ReadApp1(reader, length, metadata);
                        break;
                    case 0xE2:
                        ReadIcc(reader, length, ref iccChunks);
                        break;
                    case 0xED:
                        ReadPhotoshop(reader, length, metadata);
                        break;
                }
            }

            reader.Position = next;
        }

        if (width == 0 || components == 0)
        {
            throw new InvalidImageContentException("The JPEG has no frame header before its first scan.");
        }

        if (height == 0)
        {
            throw new InvalidImageContentException("The JPEG defines its height in a DNL segment, which is not supported.");
        }

        if (iccChunks is not null)
        {
            metadata.Icc = iccChunks.Values.SelectMany(b => b).ToArray();
        }

        var deep = precision > 8;
        var format = components == 1
            ? (deep ? PixelFormat.Gray16 : PixelFormat.Gray8)
            : (deep ? PixelFormat.Rgb16 : PixelFormat.Rgb8);

        return new ImageInfo
        {
            Format = this,
            Width = width,
            Height = height,
            PixelFormat = format,
            BitsPerPixel = components * precision,
            Metadata = metadata,
        };
    }

    private static bool IsStartOfFrame(byte marker) =>
        marker is >= 0xC0 and <= 0xCF && marker is not (0xC4 or 0xC8 or 0xCC);

    private static void ReadJfif(SourceReader reader, int length, ImageMetadata metadata)
    {
        if (length < 12)
        {
            return;
        }

        Span<byte> id = stackalloc byte[5];
        reader.Read(id);
        if (!id.SequenceEqual("JFIF\0"u8))
        {
            return;
        }

        reader.Skip(2); // version
        var units = reader.ReadByte();
        var x = reader.ReadU16BE();
        var y = reader.ReadU16BE();
        if (x > 0 && y > 0)
        {
            metadata.Resolution = new Resolution(x, y, units switch
            {
                1 => ResolutionUnit.PerInch,
                2 => ResolutionUnit.PerCentimeter,
                _ => ResolutionUnit.AspectRatio,
            });
        }
    }

    private static readonly byte[] XmpId = "http://ns.adobe.com/xap/1.0/\0"u8.ToArray();

    private static void ReadApp1(SourceReader reader, int length, ImageMetadata metadata)
    {
        var data = reader.ReadBytes(length, length);
        if (data.AsSpan().StartsWith("Exif\0\0"u8))
        {
            metadata.Exif = data[6..];
        }
        else if (data.AsSpan().StartsWith(XmpId))
        {
            metadata.Xmp = data[XmpId.Length..];
        }
    }

    private static void ReadIcc(SourceReader reader, int length, ref SortedDictionary<int, byte[]>? chunks)
    {
        if (length < 14)
        {
            return;
        }

        var data = reader.ReadBytes(length, length);
        if (!data.AsSpan().StartsWith("ICC_PROFILE\0"u8))
        {
            return;
        }

        chunks ??= [];
        chunks[data[12]] = data[14..];
    }

    private static void ReadPhotoshop(SourceReader reader, int length, ImageMetadata metadata)
    {
        var data = reader.ReadBytes(length, length).AsSpan();
        if (!data.StartsWith("Photoshop 3.0\0"u8))
        {
            return;
        }

        // Image resource blocks: "8BIM", id, padded Pascal name, size, padded data.
        var p = 14;
        while (p + 12 <= data.Length && data.Slice(p, 4).SequenceEqual("8BIM"u8))
        {
            var id = (data[p + 4] << 8) | data[p + 5];
            var nameLength = data[p + 6];
            var q = p + 6 + ((nameLength + 2) & ~1);
            if (q + 4 > data.Length)
            {
                return;
            }

            var size = (data[q] << 24) | (data[q + 1] << 16) | (data[q + 2] << 8) | data[q + 3];
            q += 4;
            if (size < 0 || q + size > data.Length)
            {
                return;
            }

            if (id == 0x0404)
            {
                metadata.Iptc = data.Slice(q, size).ToArray();
                return;
            }

            p = q + ((size + 1) & ~1);
        }
    }
}
