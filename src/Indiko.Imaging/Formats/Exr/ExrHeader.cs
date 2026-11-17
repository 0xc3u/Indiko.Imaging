using System.Buffers.Binary;
using Indiko.Imaging.ColorSpaces;

namespace Indiko.Imaging.Formats.Exr;

/// <summary>One entry of the <c>channels</c> attribute.</summary>
internal readonly record struct ExrChannel(string Name, ExrPixelType Type, bool PerceptuallyLinear, int XSampling, int YSampling)
{
    /// <summary>Bytes per sample.</summary>
    public int Size => Type == ExrPixelType.Half ? 2 : 4;
}

/// <summary>
/// The header of a single-part OpenEXR file (the OpenEXR file layout: magic number, version
/// field, attributes up to an empty name).
/// </summary>
internal sealed class ExrHeader
{
    public const uint Magic = 20000630;

    private const int TiledFlag = 0x200;
    private const int DeepFlag = 0x800;
    private const int MultipartFlag = 0x1000;

    public required ExrChannel[] Channels { get; init; }

    public ExrCompression Compression { get; init; }

    public ExrLineOrder LineOrder { get; init; }

    /// <summary>Data window, inclusive bounds.</summary>
    public int DataXMin { get; init; }

    public int DataYMin { get; init; }

    public int DataXMax { get; init; }

    public int DataYMax { get; init; }

    /// <summary>Display window, inclusive bounds.</summary>
    public int DisplayXMin { get; init; }

    public int DisplayYMin { get; init; }

    public int DisplayXMax { get; init; }

    public int DisplayYMax { get; init; }

    public float PixelAspectRatio { get; init; } = 1;

    public Chromaticities? Chromaticities { get; init; }

    public float? WhiteLuminance { get; init; }

    /// <summary>Where the line offset table starts.</summary>
    public long TableOffset { get; init; }

    public int DataWidth => DataXMax - DataXMin + 1;

    public int DataHeight => DataYMax - DataYMin + 1;

    public int DisplayWidth => DisplayXMax - DisplayXMin + 1;

    public int DisplayHeight => DisplayYMax - DisplayYMin + 1;

    /// <summary>Scanlines per chunk for a compression (the OpenEXR file layout).</summary>
    public static int LinesPerChunk(ExrCompression compression) => compression switch
    {
        ExrCompression.Zip or ExrCompression.Pxr24 => 16,
        ExrCompression.Piz or ExrCompression.B44 or ExrCompression.B44A or ExrCompression.Dwaa => 32,
        ExrCompression.Dwab => 256,
        _ => 1,
    };

    public int LinesPerChunkOfFile => LinesPerChunk(Compression);

    public int ChunkCount => (int)(((long)DataHeight + LinesPerChunkOfFile - 1) / LinesPerChunkOfFile);

    /// <summary>Read the header. Tiled, deep and multi-part files are refused.</summary>
    public static ExrHeader Read(ImageSource source)
    {
        var reader = new SourceReader(source);
        if (reader.Length < 8 || reader.ReadU32LE() != Magic)
        {
            throw new InvalidImageContentException("This is not an OpenEXR file.");
        }

        var version = (int)reader.ReadU32LE();
        if ((version & 0xFF) != 2)
        {
            throw new ImageFormatNotSupportedException($"OpenEXR version {version & 0xFF} is not supported; only version 2 is.");
        }

        if ((version & MultipartFlag) != 0)
        {
            throw new ImageFormatNotSupportedException("Multi-part OpenEXR files are not supported; only single-part scanline images are.");
        }

        if ((version & DeepFlag) != 0)
        {
            throw new ImageFormatNotSupportedException("Deep OpenEXR data is not supported; only scanline images are.");
        }

        if ((version & TiledFlag) != 0)
        {
            throw new ImageFormatNotSupportedException("Tiled OpenEXR files are not supported; only scanline images are.");
        }

        // Names longer than 31 bytes need the long-names flag; readers accept them regardless.
        const int maxName = 255;
        ExrChannel[]? channels = null;
        int? compression = null;
        int[]? data = null;
        int[]? display = null;
        var lineOrder = 0;
        var aspect = 1f;
        Chromaticities? chromaticities = null;
        float? whiteLuminance = null;
        Span<byte> value = stackalloc byte[32];
        while (true)
        {
            var name = ReadString(reader, maxName);
            if (name.Length == 0)
            {
                break;
            }

            var type = ReadString(reader, maxName);
            var size = (int)reader.ReadU32LE();
            if (size < 0 || size > reader.Remaining)
            {
                throw new InvalidImageContentException($"The OpenEXR attribute '{name}' has an invalid size.");
            }

            var next = reader.Position + size;
            switch (name, type)
            {
                case ("channels", "chlist"):
                    channels = ReadChannels(reader, next, maxName);
                    break;
                case ("compression", "compression") when size == 1:
                    compression = reader.ReadByte();
                    break;
                case ("dataWindow", "box2i") when size == 16:
                    data = ReadBox(reader);
                    break;
                case ("displayWindow", "box2i") when size == 16:
                    display = ReadBox(reader);
                    break;
                case ("lineOrder", "lineOrder") when size == 1:
                    lineOrder = reader.ReadByte();
                    break;
                case ("pixelAspectRatio", "float") when size == 4:
                    aspect = BitConverter.UInt32BitsToSingle(reader.ReadU32LE());
                    break;
                case ("chromaticities", "chromaticities") when size == 32:
                    reader.Read(value);
                    chromaticities = ColorSpaces.Chromaticities.FromXy(F(value, 0), F(value, 1), F(value, 2), F(value, 3), F(value, 4), F(value, 5), F(value, 6), F(value, 7));
                    break;
                case ("whiteLuminance", "float") when size == 4:
                    whiteLuminance = BitConverter.UInt32BitsToSingle(reader.ReadU32LE());
                    break;
            }

            reader.Position = next;
        }

        if (channels is null || channels.Length == 0 || compression is null || data is null)
        {
            throw new InvalidImageContentException("The OpenEXR header lacks channels, compression or the data window.");
        }

        display ??= data;
        if (compression > (int)ExrCompression.Dwab)
        {
            throw new ImageFormatNotSupportedException($"OpenEXR compression {compression} is unknown.");
        }

        if (lineOrder > 2)
        {
            throw new InvalidImageContentException($"OpenEXR line order {lineOrder} is unknown.");
        }

        CheckBox(data, "data");
        CheckBox(display, "display");
        return new ExrHeader
        {
            Channels = channels,
            Compression = (ExrCompression)compression.Value,
            LineOrder = (ExrLineOrder)lineOrder,
            DataXMin = data[0],
            DataYMin = data[1],
            DataXMax = data[2],
            DataYMax = data[3],
            DisplayXMin = display[0],
            DisplayYMin = display[1],
            DisplayXMax = display[2],
            DisplayYMax = display[3],
            PixelAspectRatio = aspect,
            Chromaticities = chromaticities,
            WhiteLuminance = whiteLuminance,
            TableOffset = reader.Position,
        };

        static float F(ReadOnlySpan<byte> b, int i) => BinaryPrimitives.ReadSingleLittleEndian(b[(i * 4)..]);
    }

    /// <summary>Bytes of one scanline of the standard layout: every channel sampled on it, one after another.</summary>
    public int LineBytes(int y)
    {
        var bytes = 0;
        foreach (var c in Channels)
        {
            if (FloorMod(y, c.YSampling) == 0)
            {
                bytes += SamplesInRow(c) * c.Size;
            }
        }

        return bytes;
    }

    /// <summary>Samples of a channel on one scanline of the data window.</summary>
    public int SamplesInRow(ExrChannel c) => c.XSampling == 1 ? DataWidth : CountMultiples(DataXMin, DataXMax, c.XSampling);

    /// <summary>Lines of a channel within rows [y0, y1].</summary>
    public static int LinesIn(ExrChannel c, int y0, int y1) => c.YSampling == 1 ? y1 - y0 + 1 : CountMultiples(y0, y1, c.YSampling);

    public static int FloorMod(int a, int b)
    {
        var m = a % b;
        return m < 0 ? m + b : m;
    }

    /// <summary>How many multiples of <paramref name="step"/> lie in [a, b].</summary>
    private static int CountMultiples(int a, int b, int step) =>
        (int)(Math.Floor((double)b / step) - Math.Floor((double)(a - 1) / step));

    private static ExrChannel[] ReadChannels(SourceReader reader, long end, int maxName)
    {
        var list = new List<ExrChannel>();
        while (reader.Position < end)
        {
            var name = ReadString(reader, maxName);
            if (name.Length == 0)
            {
                break;
            }

            var type = (int)reader.ReadU32LE();
            var linear = reader.ReadByte() != 0;
            reader.Skip(3);
            var xs = (int)reader.ReadU32LE();
            var ys = (int)reader.ReadU32LE();
            if (type is < 0 or > 2)
            {
                throw new InvalidImageContentException($"The OpenEXR channel '{name}' has an unknown pixel type {type}.");
            }

            if (xs < 1 || ys < 1)
            {
                throw new InvalidImageContentException($"The OpenEXR channel '{name}' has an invalid sampling rate.");
            }

            list.Add(new ExrChannel(name, (ExrPixelType)type, linear, xs, ys));
        }

        return [.. list];
    }

    private static int[] ReadBox(SourceReader reader) =>
        [(int)reader.ReadU32LE(), (int)reader.ReadU32LE(), (int)reader.ReadU32LE(), (int)reader.ReadU32LE()];

    private static void CheckBox(int[] box, string what)
    {
        var width = (long)box[2] - box[0] + 1;
        var height = (long)box[3] - box[1] + 1;
        if (width < 1 || height < 1 || width > int.MaxValue / 16 || height > int.MaxValue / 16)
        {
            throw new InvalidImageContentException($"The OpenEXR {what} window ({box[0]}, {box[1]})–({box[2]}, {box[3]}) is invalid.");
        }
    }

    private static string ReadString(SourceReader reader, int max)
    {
        Span<byte> buffer = stackalloc byte[256];
        var length = 0;
        byte b;
        while ((b = reader.ReadByte()) != 0)
        {
            if (length == max)
            {
                throw new InvalidImageContentException($"An OpenEXR attribute or channel name exceeds {max} bytes.");
            }

            buffer[length++] = b;
        }

        return System.Text.Encoding.ASCII.GetString(buffer[..length]);
    }
}
