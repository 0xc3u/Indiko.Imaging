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
        var collector = new Jpeg.JpegMetadataReader(options);
        int width = 0, height = 0, components = 0, precision = 0;

        // Frame headers, quantisation tables and the small APP0/APP14 segments are read into the
        // stack; only metadata blocks need arrays of their own.
        Span<byte> small = stackalloc byte[1024];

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
            if (IsStartOfFrame(marker) && length <= small.Length)
            {
                var frame = small[..length];
                reader.Read(frame);
                if (frame.Length >= 6)
                {
                    precision = frame[0];
                    height = (frame[1] << 8) | frame[2];
                    width = (frame[3] << 8) | frame[4];
                    components = frame[5];
                }

                collector.Segment(marker, frame);
            }
            else if (marker is 0xDB or 0xE0 or 0xEE && length <= small.Length)
            {
                var body = small[..length];
                reader.Read(body);
                collector.Segment(marker, body);
            }
            else if (marker is 0xDB or 0xE0 or 0xEE || (!options.SkipMetadata && length <= options.MaxAncillaryBytes && marker is 0xE1 or 0xE2 or 0xED or 0xFE))
            {
                collector.Segment(marker, reader.ReadBytes(length, length));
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

        var metadata = collector.Finish();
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
}
