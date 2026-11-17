namespace Indiko.Imaging.Formats;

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
