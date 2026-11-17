using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using Indiko.Imaging.Conversion;

namespace Indiko.Imaging.Formats.Exr;

/// <summary>Writes single-part scanline OpenEXR files (the OpenEXR file layout, version 2).</summary>
/// <remarks>
/// <para>
/// Channels follow the image: R, G and B for colour, Y for grey, and A when there is alpha.
/// OpenEXR colour is premultiplied by alpha, so colour is premultiplied on the way out.
/// </para>
/// <para>
/// Chunks are compressed in parallel. A chunk that would not get smaller is stored
/// uncompressed, as the format prescribes.
/// </para>
/// </remarks>
public sealed class ExrEncoder : ImageEncoder
{
    /// <inheritdoc/>
    public override ImageFormat Format => ImageFormats.Exr;

    /// <summary>
    /// The type every channel is written as. Null chooses 32-bit float for images stored as
    /// 32-bit float and half otherwise. <see cref="ExrPixelType.UnsignedInt"/> rounds each value to an
    /// integer and clamps it to 0..2³²−1: it is meant for IDs and counts, not pictures.
    /// </summary>
    public ExrPixelType? PixelType { get; init; }

    /// <summary>
    /// Compression: <see cref="ExrCompression.None"/>, <see cref="ExrCompression.Rle"/>,
    /// <see cref="ExrCompression.Zips"/> or <see cref="ExrCompression.Zip"/> (the default).
    /// </summary>
    public ExrCompression Compression { get; init; } = ExrCompression.Zip;

    /// <summary>zlib level for ZIP and ZIPS, 0 to 9; 4 by default.</summary>
    public int CompressionLevel { get; init; } = 4;

    /// <inheritdoc/>
    /// <exception cref="ArgumentOutOfRangeException">The compression or pixel type cannot be written.</exception>
    protected override void EncodeCore(Image image, Stream destination)
    {
        var compression = Compression;
        if (compression is not (ExrCompression.None or ExrCompression.Rle or ExrCompression.Zips or ExrCompression.Zip))
        {
            throw new ArgumentOutOfRangeException(nameof(image), $"OpenEXR {compression} compression cannot be written; use None, Rle, Zips or Zip.");
        }

        var source = image.Format;
        var type = PixelType ?? (source.Component == ComponentType.F32 ? ExrPixelType.SingleFloat : ExrPixelType.Half);
        if (type is not (ExrPixelType.Half or ExrPixelType.SingleFloat or ExrPixelType.UnsignedInt))
        {
            throw new ArgumentOutOfRangeException(nameof(image), $"OpenEXR pixel type {type} is unknown.");
        }

        var width = image.Width;
        var height = image.Height;

        // File channels in alphabetical order, each with its index in the converted pixel.
        var (names, indices) = source.Model switch
        {
            ColorModel.Alpha => (new[] { "A" }, new[] { 0 }),
            ColorModel.Gray => (["Y"], [0]),
            ColorModel.GrayAlpha => (["A", "Y"], [1, 0]),
            ColorModel.Rgb => (["B", "G", "R"], [2, 1, 0]),
            _ => (["A", "B", "G", "R"], [3, 2, 1, 0]),
        };

        var half = type == ExrPixelType.Half;
        var storage = new PixelFormat(source.Model, half ? ComponentType.F16 : ComponentType.F32, premultiplied: source.HasAlpha);
        var sampleBytes = half ? 2 : 4;
        var lineBytes = width * sampleBytes * names.Length;
        if ((long)lineBytes * ExrHeader.LinesPerChunk(compression) > int.MaxValue / 4)
        {
            throw new ArgumentException($"An image {width} pixels wide is too wide to write as OpenEXR.", nameof(image));
        }

        var lines = ExrHeader.LinesPerChunk(compression);
        var chunks = (height + lines - 1) / lines;
        var convert = PixelConverter.Resolve(source, storage);
        var pixels = image.Frames.Root.Pixels;
        var parts = new byte[chunks][];
        var level = Math.Clamp(CompressionLevel, 0, 9);

        void Run(int start, int end)
        {
            var row = ArrayPool<byte>.Shared.Rent(width * storage.BytesPerPixel);
            var standard = ArrayPool<byte>.Shared.Rent(lineBytes * lines);
            var tmp = compression == ExrCompression.None ? null : ArrayPool<byte>.Shared.Rent(lineBytes * lines);
            var packed = compression == ExrCompression.Rle ? ArrayPool<byte>.Shared.Rent(ExrCodecs.RleBound(lineBytes * lines)) : null;
            try
            {
                for (var chunk = start; chunk < end; chunk++)
                {
                    var y0 = chunk * lines;
                    var y1 = Math.Min(height, y0 + lines);
                    var raw = (y1 - y0) * lineBytes;
                    for (var y = y0; y < y1; y++)
                    {
                        convert(pixels.GetRow(y), row, width);
                        Separate(row, standard.AsSpan((y - y0) * lineBytes, lineBytes), indices, storage.Channels, type, width);
                    }

                    parts[chunk] = compression switch
                    {
                        ExrCompression.None => standard.AsSpan(0, raw).ToArray(),
                        ExrCompression.Rle => Rle(standard.AsSpan(0, raw), tmp!, packed!),
                        _ => Zip(standard.AsSpan(0, raw), tmp!, level),
                    };
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(row);
                ArrayPool<byte>.Shared.Return(standard);
                if (tmp is not null)
                {
                    ArrayPool<byte>.Shared.Return(tmp);
                }

                if (packed is not null)
                {
                    ArrayPool<byte>.Shared.Return(packed);
                }
            }
        }

        var threads = image.Configuration.MaxDegreeOfParallelism;
        if (threads <= 1 || chunks < 2 || (long)lineBytes * height < 256 * 1024)
        {
            Run(0, chunks);
        }
        else
        {
            var bands = Math.Min(chunks, threads * 4);
            var perBand = (chunks + bands - 1) / bands;
            bands = (chunks + perBand - 1) / perBand;
            Parallel.For(0, bands, new ParallelOptions { MaxDegreeOfParallelism = threads }, band =>
                Run(band * perBand, Math.Min(chunks, (band + 1) * perBand)));
        }

        var header = Header(image, names, type, compression, width, height);
        destination.Write(header);
        var table = new byte[8 * chunks];
        long offset = header.Length + table.Length;
        for (var i = 0; i < chunks; i++)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(table.AsSpan(8 * i), (ulong)offset);
            offset += 8 + parts[i].Length;
        }

        destination.Write(table);
        Span<byte> prefix = stackalloc byte[8];
        for (var i = 0; i < chunks; i++)
        {
            BinaryPrimitives.WriteInt32LittleEndian(prefix, i * lines);
            BinaryPrimitives.WriteInt32LittleEndian(prefix[4..], parts[i].Length);
            destination.Write(prefix);
            destination.Write(parts[i]);
        }
    }

    /// <summary>One converted row into the standard layout: each file channel's samples in turn.</summary>
    private static void Separate(ReadOnlySpan<byte> row, Span<byte> line, int[] indices, int stride, ExrPixelType type, int width)
    {
        for (var c = 0; c < indices.Length; c++)
        {
            var index = indices[c];
            switch (type)
            {
                case ExrPixelType.Half:
                {
                    var source = MemoryMarshal.Cast<byte, ushort>(row);
                    var target = MemoryMarshal.Cast<byte, ushort>(line.Slice(c * width * 2, width * 2));
                    for (var x = 0; x < width; x++)
                    {
                        target[x] = source[x * stride + index];
                    }

                    break;
                }

                case ExrPixelType.SingleFloat:
                {
                    var source = MemoryMarshal.Cast<byte, float>(row);
                    var target = MemoryMarshal.Cast<byte, float>(line.Slice(c * width * 4, width * 4));
                    for (var x = 0; x < width; x++)
                    {
                        target[x] = source[x * stride + index];
                    }

                    break;
                }

                default:
                {
                    var source = MemoryMarshal.Cast<byte, float>(row);
                    var target = MemoryMarshal.Cast<byte, uint>(line.Slice(c * width * 4, width * 4));
                    for (var x = 0; x < width; x++)
                    {
                        var v = source[x * stride + index];
                        target[x] = v > 0 ? (v >= 4294967295f ? uint.MaxValue : (uint)MathF.Round(v)) : 0;
                    }

                    break;
                }
            }
        }
    }

    private static byte[] Rle(ReadOnlySpan<byte> raw, byte[] tmp, byte[] packed)
    {
        var t = tmp.AsSpan(0, raw.Length);
        ExrCodecs.Split(raw, t);
        ExrCodecs.Predict(t);
        var length = ExrCodecs.RleEncode(t, packed);
        return length < raw.Length ? packed.AsSpan(0, length).ToArray() : raw.ToArray();
    }

    private static byte[] Zip(ReadOnlySpan<byte> raw, byte[] tmp, int level)
    {
        var t = tmp.AsSpan(0, raw.Length);
        ExrCodecs.Split(raw, t);
        ExrCodecs.Predict(t);
        var output = new MemoryStream(raw.Length / 2 + 64);
        using (var zlib = new ZLibStream(output, new ZLibCompressionOptions { CompressionLevel = level }, leaveOpen: true))
        {
            zlib.Write(t);
        }

        return output.Length < raw.Length ? output.ToArray() : raw.ToArray();
    }

    private byte[] Header(Image image, string[] names, ExrPixelType type, ExrCompression compression, int width, int height)
    {
        var header = new MemoryStream();
        Span<byte> b = stackalloc byte[32];
        BinaryPrimitives.WriteUInt32LittleEndian(b, ExrHeader.Magic);
        BinaryPrimitives.WriteUInt32LittleEndian(b[4..], 2);
        header.Write(b[..8]);

        var channels = new MemoryStream();
        foreach (var name in names)
        {
            channels.Write(Encoding.ASCII.GetBytes(name));
            b[..16].Clear();
            BinaryPrimitives.WriteInt32LittleEndian(b[1..], (int)type);
            BinaryPrimitives.WriteInt32LittleEndian(b[9..], 1);
            BinaryPrimitives.WriteInt32LittleEndian(b[13..], 1);
            channels.Write(b[..17]); // name terminator, type, pLinear + reserved, x and y sampling
        }

        channels.WriteByte(0);
        Attribute(header, "channels", "chlist", channels.ToArray());
        Attribute(header, "compression", "compression", [(byte)compression]);
        var box = new byte[16];
        BinaryPrimitives.WriteInt32LittleEndian(box.AsSpan(8), width - 1);
        BinaryPrimitives.WriteInt32LittleEndian(box.AsSpan(12), height - 1);
        Attribute(header, "dataWindow", "box2i", box);
        Attribute(header, "displayWindow", "box2i", box);
        Attribute(header, "lineOrder", "lineOrder", [(byte)ExrLineOrder.IncreasingY]);

        var resolution = image.Metadata.Resolution;
        var aspect = resolution.Horizontal > 0 && resolution.Vertical > 0 ? (float)(resolution.Vertical / resolution.Horizontal) : 1f;
        Attribute(header, "pixelAspectRatio", "float", Float(float.IsFinite(aspect) && aspect > 0 ? aspect : 1f));
        Attribute(header, "screenWindowCenter", "v2f", new byte[8]);
        Attribute(header, "screenWindowWidth", "float", Float(1f));

        if (!SkipMetadata && image.Metadata.GetFormatMetadata<ExrMetadata>() is { } exr)
        {
            if (exr.Chromaticities is { } c)
            {
                var (p, w) = (c.Primaries, c.White);
                float[] values = [(float)p.Red.X, (float)p.Red.Y, (float)p.Green.X, (float)p.Green.Y, (float)p.Blue.X, (float)p.Blue.Y, (float)w.X, (float)w.Y];
                var bytes = new byte[32];
                for (var i = 0; i < 8; i++)
                {
                    BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(4 * i), values[i]);
                }

                Attribute(header, "chromaticities", "chromaticities", bytes);
            }

            if (exr.WhiteLuminance is { } white)
            {
                Attribute(header, "whiteLuminance", "float", Float(white));
            }
        }

        header.WriteByte(0);
        return header.ToArray();

        static byte[] Float(float value)
        {
            var bytes = new byte[4];
            BinaryPrimitives.WriteSingleLittleEndian(bytes, value);
            return bytes;
        }
    }

    private static void Attribute(MemoryStream header, string name, string type, byte[] value)
    {
        header.Write(Encoding.ASCII.GetBytes(name));
        header.WriteByte(0);
        header.Write(Encoding.ASCII.GetBytes(type));
        header.WriteByte(0);
        Span<byte> size = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(size, value.Length);
        header.Write(size);
        header.Write(value);
    }
}
