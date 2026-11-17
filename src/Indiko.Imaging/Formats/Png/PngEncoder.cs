using System.Buffers.Binary;
using System.IO.Compression;
using System.Runtime.InteropServices;
using Indiko.Imaging.Compression;
using Indiko.Imaging.Conversion;
using Indiko.Imaging.Processing;
using Indiko.Imaging.Processing.Quantization;

namespace Indiko.Imaging.Formats.Png;

/// <summary>PNG colour types.</summary>
public enum PngColorType
{
    /// <summary>Grey.</summary>
    Grayscale = 0,

    /// <summary>Red, green, blue.</summary>
    Rgb = 2,

    /// <summary>Indices into a palette of at most 256 colours.</summary>
    Palette = 3,

    /// <summary>Grey and alpha.</summary>
    GrayscaleAlpha = 4,

    /// <summary>Red, green, blue, alpha.</summary>
    Rgba = 6,
}

/// <summary>Which PNG row filter to use.</summary>
public enum PngFilterChoice
{
    /// <summary>Per row, the filter whose output has the smallest sum of absolute values.</summary>
    Adaptive,

    /// <summary>No filtering.</summary>
    None,

    /// <summary>Difference to the left.</summary>
    Sub,

    /// <summary>Difference to above.</summary>
    Up,

    /// <summary>Difference to the mean of left and above.</summary>
    Average,

    /// <summary>Difference to the Paeth predictor.</summary>
    Paeth,
}

/// <summary>Ancillary chunks a <see cref="PngEncoder"/> leaves out.</summary>
[Flags]
public enum PngChunkFilter
{
    /// <summary>Write all metadata.</summary>
    None = 0,

    /// <summary>No pHYs.</summary>
    ExcludeResolution = 1,

    /// <summary>No gAMA.</summary>
    ExcludeGamma = 2,

    /// <summary>No eXIf.</summary>
    ExcludeExif = 4,

    /// <summary>No iTXt (XMP).</summary>
    ExcludeText = 8,

    /// <summary>No iCCP.</summary>
    ExcludeIcc = 16,

    /// <summary>Nothing but what the pixels need.</summary>
    ExcludeAll = ExcludeResolution | ExcludeGamma | ExcludeExif | ExcludeText | ExcludeIcc,
}

/// <summary>Writes PNG, and APNG for images with more than one frame.</summary>
public sealed class PngEncoder : ImageEncoder
{
    /// <inheritdoc/>
    public override ImageFormat Format => ImageFormats.Png;

    /// <summary>The colour type; null chooses by the image's storage.</summary>
    public PngColorType? ColorType { get; init; }

    /// <summary>Bits per sample, 8 or 16 (1, 2, 4 or 8 for palettes); null chooses by the image.</summary>
    public int? BitDepth { get; init; }

    /// <summary>Row filtering.</summary>
    public PngFilterChoice Filter { get; init; } = PngFilterChoice.Adaptive;

    /// <summary>zlib level 0 (store) to 9 (smallest).</summary>
    public int CompressionLevel { get; init; } = 6;

    /// <summary>Write Adam7-interlaced.</summary>
    public bool Interlace { get; init; }

    /// <summary>A gAMA chunk with this gamma, or none.</summary>
    public float? Gamma { get; init; }

    /// <summary>Chunks to leave out.</summary>
    public PngChunkFilter ChunkFilter { get; init; }

    /// <summary>Text (XMP) longer than this many bytes is compressed.</summary>
    public int TextCompressionThreshold { get; init; } = 1024;

    /// <summary>The quantiser for <see cref="PngColorType.Palette"/>.</summary>
    public ColorQuantizer Quantizer { get; init; } = new WuQuantizer();

    /// <summary>
    /// For animations: how many times to play; 0 loops forever. Null takes
    /// <see cref="ImageMetadata.LoopCount"/>, and loops forever when that is not set either.
    /// </summary>
    public int? RepeatCount { get; init; }

    /// <inheritdoc/>
    protected override void EncodeCore(Image image, Stream destination)
    {
        var colorType = ColorType ?? Natural(image.Format);
        var depth = BitDepth ?? (colorType == PngColorType.Palette ? 8 : image.Format.Component == ComponentType.U8 ? 8 : 16);
        Validate(colorType, depth);

        var output = new ChunkWriter(destination);
        destination.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);

        // Palettes come from the first frame: one PLTE serves every frame.
        IndexedFrame? indexed = null;
        if (colorType == PngColorType.Palette)
        {
            indexed = Quantizer.Quantize(image.Frames.Root.Pixels, image.Configuration);
            if (BitDepth is null)
            {
                var n = indexed.Palette.Count;
                depth = n <= 2 ? 1 : n <= 4 ? 2 : n <= 16 ? 4 : 8;
            }
        }

        Span<byte> ihdr = stackalloc byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(ihdr, (uint)image.Width);
        BinaryPrimitives.WriteUInt32BigEndian(ihdr[4..], (uint)image.Height);
        ihdr[8] = (byte)depth;
        ihdr[9] = (byte)colorType;
        ihdr[12] = Interlace ? (byte)1 : (byte)0;
        output.Write(PngChunk.Ihdr, ihdr);

        var animated = image.Frames.Count > 1;
        if (animated)
        {
            Span<byte> actl = stackalloc byte[8];
            BinaryPrimitives.WriteUInt32BigEndian(actl, (uint)image.Frames.Count);
            BinaryPrimitives.WriteUInt32BigEndian(actl[4..], (uint)Math.Max(0, RepeatCount ?? image.Metadata.LoopCount ?? 0));
            output.Write(PngChunk.Actl, actl);
        }

        if (!SkipMetadata)
        {
            WriteMetadata(output, image.Metadata);
        }

        if (indexed is not null)
        {
            WritePalette(output, indexed.Palette);
        }

        var sequence = 0u;
        for (var f = 0; f < image.Frames.Count; f++)
        {
            var frame = image.Frames[f];
            if (animated)
            {
                WriteFrameControl(output, ref sequence, image, frame);
            }

            var frameIndexed = f == 0 ? indexed : indexed is null ? null
                : Quantizer.Map(frame.Pixels, indexed.Palette, image.Configuration);
            var raw = Filtered(image, frame, colorType, depth, frameIndexed);
            var compressed = ParallelZlib.Compress(raw, CompressionLevel, image.Configuration.MaxDegreeOfParallelism);
            WriteData(output, compressed, f == 0 ? null : (uint?)sequence);
            if (f > 0)
            {
                sequence += (uint)((compressed.Length + MaxChunk - 1) / MaxChunk);
            }
        }

        output.Write(PngChunk.Iend, []);
    }

    private const int MaxChunk = 1 << 20;

    private static PngColorType Natural(PixelFormat format) => format.Model switch
    {
        ColorModel.Gray => PngColorType.Grayscale,
        ColorModel.GrayAlpha or ColorModel.Alpha => PngColorType.GrayscaleAlpha,
        ColorModel.Rgb => PngColorType.Rgb,
        _ => PngColorType.Rgba,
    };

    private static void Validate(PngColorType colorType, int depth)
    {
        var ok = colorType switch
        {
            PngColorType.Grayscale => depth is 1 or 2 or 4 or 8 or 16,
            PngColorType.Palette => depth is 1 or 2 or 4 or 8,
            _ => depth is 8 or 16,
        };
        if (!ok)
        {
            throw new ArgumentException($"PNG colour type {colorType} does not allow {depth} bits.");
        }
    }

    /// <summary>The frame's rows in the file's sample layout, each preceded by its filter type.</summary>
    private byte[] Filtered(Image image, ImageFrame frame, PngColorType colorType, int depth, IndexedFrame? indexed)
    {
        var width = frame.Width;
        var height = frame.Height;
        var passes = Interlace
            ? new[] { (0, 0, 8, 8), (4, 0, 8, 8), (0, 4, 4, 8), (2, 0, 4, 4), (0, 2, 2, 4), (1, 0, 2, 2), (0, 1, 1, 2) }
            : [(0, 0, 1, 1)];

        var channels = colorType switch
        {
            PngColorType.Grayscale or PngColorType.Palette => 1,
            PngColorType.GrayscaleAlpha => 2,
            PngColorType.Rgb => 3,
            _ => 4,
        };
        var bitsPerPixel = channels * depth;
        var bpp = Math.Max(1, bitsPerPixel / 8);

        long total = 0;
        foreach (var (px, py, dx, dy) in passes)
        {
            var pw = (width - px + dx - 1) / dx;
            var ph = (height - py + dy - 1) / dy;
            if (pw > 0 && ph > 0)
            {
                total += ph * (1 + ((long)pw * bitsPerPixel + 7) / 8);
            }
        }

        if (total > Array.MaxLength)
        {
            throw new NotSupportedException("The image is too large to encode as PNG in memory.");
        }

        var output = GC.AllocateUninitializedArray<byte>((int)total);
        long offset = 0;
        var storage = colorType switch
        {
            PngColorType.Grayscale => depth == 16 ? PixelFormat.Gray16 : PixelFormat.Gray8,
            PngColorType.GrayscaleAlpha => depth == 16 ? new PixelFormat(ColorModel.GrayAlpha, ComponentType.U16) : PixelFormat.GrayAlpha8,
            PngColorType.Rgb => depth == 16 ? PixelFormat.Rgb16 : PixelFormat.Rgb8,
            PngColorType.Rgba => depth == 16 ? PixelFormat.Rgba16 : PixelFormat.Rgba8,
            _ => PixelFormat.Gray8,
        };
        var convert = PixelConverter.Resolve(frame.Format, storage);

        foreach (var (px, py, dx, dy) in passes)
        {
            var pw = (width - px + dx - 1) / dx;
            var ph = (height - py + dy - 1) / dy;
            if (pw <= 0 || ph <= 0)
            {
                continue;
            }

            var rowBytes = (int)(((long)pw * bitsPerPixel + 7) / 8);
            var passStart = offset;
            var storageBpp = storage.BytesPerPixel;

            // Every row's samples depend only on the image, and its filter only on itself and the row
            // above, so rows are prepared and filtered in parallel bands.
            new Processing.PassContext(image.Configuration).ForBands(ph, rowBytes * 6L, (from, to) =>
            {
                var sampled = new byte[width * storageBpp];
                var current = new byte[rowBytes + PngFilters.Pad];
                var above = new byte[rowBytes + PngFilters.Pad];
                var candidate = new byte[rowBytes];
                if (from > 0)
                {
                    Samples(frame, indexed, convert, py + (from - 1) * dy, px, dx, pw, depth, storage, sampled, above.AsSpan(0, rowBytes));
                }

                for (var r = from; r < to; r++)
                {
                    Samples(frame, indexed, convert, py + r * dy, px, dx, pw, depth, storage, sampled, current.AsSpan(0, rowBytes));
                    var target = output.AsSpan((int)(passStart + (long)r * (rowBytes + 1)), rowBytes + 1);
                    ChooseAndFilter(current.AsSpan(0, rowBytes), above, target, candidate, bpp, colorType, depth);
                    (current, above) = (above, current);
                }
            });

            offset += (long)ph * (rowBytes + 1);
        }

        return output;
    }

    /// <summary>One row of a pass in the file's sample layout.</summary>
    private static void Samples(ImageFrame frame, IndexedFrame? indexed, RowConversion convert, int y, int px, int dx, int pw, int depth,
        PixelFormat storage, byte[] sampled, Span<byte> row)
    {
        if (indexed is not null)
        {
            var source = indexed.Row(y);
            if (depth == 8)
            {
                for (var i = 0; i < pw; i++)
                {
                    row[i] = source[px + i * dx];
                }

                return;
            }

            row.Clear();
            var perByte = 8 / depth;
            for (var i = 0; i < pw; i++)
            {
                row[i / perByte] |= (byte)(source[px + i * dx] << ((perByte - 1 - i % perByte) * depth));
            }

            return;
        }

        var bpp = storage.BytesPerPixel;
        Span<byte> pixels;
        if (dx == 1)
        {
            pixels = depth < 8 ? sampled : row;
            convert(frame.GetRow(y), pixels, frame.Width);
        }
        else
        {
            convert(frame.GetRow(y), sampled, frame.Width);
            pixels = depth < 8 ? sampled : row;
            for (var i = 0; i < pw; i++)
            {
                sampled.AsSpan((px + i * dx) * bpp, bpp).CopyTo(pixels.Slice(i * bpp, bpp));
            }
        }

        if (depth == 16)
        {
            var samples = MemoryMarshal.Cast<byte, ushort>(row[..(pw * bpp)]);
            BinaryPrimitives.ReverseEndianness(samples, samples);
        }
        else if (depth < 8)
        {
            // Grey at 1, 2 or 4 bits: keep the top bits of each 8-bit sample.
            row.Clear();
            var perByte = 8 / depth;
            for (var i = 0; i < pw; i++)
            {
                row[i / perByte] |= (byte)((pixels[i] >> (8 - depth)) << ((perByte - 1 - i % perByte) * depth));
            }
        }
    }

    private void ChooseAndFilter(ReadOnlySpan<byte> row, ReadOnlySpan<byte> above, Span<byte> target, byte[] candidate, int bpp, PngColorType colorType, int depth)
    {
        var body = target[1..];
        var choice = Filter;

        // The specification's advice: palettes and sub-byte depths compress best unfiltered.
        if (choice == PngFilterChoice.Adaptive && (colorType == PngColorType.Palette || depth < 8))
        {
            choice = PngFilterChoice.None;
        }

        if (choice != PngFilterChoice.Adaptive)
        {
            var type = (byte)(choice - 1);
            target[0] = type;
            PngFilters.Filter(type, row, above, body, bpp);
            return;
        }

        var bestCost = long.MaxValue;
        for (byte type = 0; type <= 4; type++)
        {
            PngFilters.Filter(type, row, above, candidate, bpp);
            var cost = PngFilters.Cost(candidate);
            if (cost < bestCost)
            {
                bestCost = cost;
                target[0] = type;
                candidate.CopyTo(body);
            }
        }
    }

    private void WriteMetadata(ChunkWriter output, ImageMetadata metadata)
    {
        if (Gamma is { } gamma && !ChunkFilter.HasFlag(PngChunkFilter.ExcludeGamma))
        {
            Span<byte> g = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(g, (uint)Math.Round(gamma * 100000));
            output.Write(PngChunk.Gama, g);
        }

        if (!ChunkFilter.HasFlag(PngChunkFilter.ExcludeIcc) && metadata.Icc is { Length: > 0 } icc)
        {
            using var buffer = new MemoryStream();
            buffer.Write("ICC profile\0\0"u8);
            using (var z = new ZLibStream(buffer, System.IO.Compression.CompressionLevel.Optimal, leaveOpen: true))
            {
                z.Write(icc);
            }

            output.Write(PngChunk.Iccp, buffer.ToArray());
        }

        if (!ChunkFilter.HasFlag(PngChunkFilter.ExcludeResolution) && metadata.Resolution != Resolution.Default)
        {
            var r = metadata.Resolution;
            var (x, y, unit) = r.PerInch is { } perInch
                ? (perInch.Horizontal / 0.0254, perInch.Vertical / 0.0254, (byte)1)
                : (r.Horizontal, r.Vertical, (byte)0);
            Span<byte> p = stackalloc byte[9];
            BinaryPrimitives.WriteUInt32BigEndian(p, (uint)Math.Round(x));
            BinaryPrimitives.WriteUInt32BigEndian(p[4..], (uint)Math.Round(y));
            p[8] = unit;
            output.Write(PngChunk.Phys, p);
        }

        if (!ChunkFilter.HasFlag(PngChunkFilter.ExcludeExif) && metadata.Exif is { Length: > 0 } exif)
        {
            output.Write(PngChunk.Exif, exif);
        }

        if (!ChunkFilter.HasFlag(PngChunkFilter.ExcludeText) && metadata.Xmp is { Length: > 0 } xmp)
        {
            using var buffer = new MemoryStream();
            buffer.Write("XML:com.adobe.xmp\0"u8);
            var compress = xmp.Length > TextCompressionThreshold;
            buffer.WriteByte(compress ? (byte)1 : (byte)0);
            buffer.Write([0, 0, 0]); // method, empty language, empty translated keyword
            if (compress)
            {
                using var z = new ZLibStream(buffer, System.IO.Compression.CompressionLevel.Optimal, leaveOpen: true);
                z.Write(xmp);
            }
            else
            {
                buffer.Write(xmp);
            }

            output.Write(PngChunk.Itxt, buffer.ToArray());
        }
    }

    private static void WritePalette(ChunkWriter output, IReadOnlyList<Rgba8> palette)
    {
        var plte = new byte[palette.Count * 3];
        var alpha = new byte[palette.Count];
        var lastTranslucent = -1;
        for (var i = 0; i < palette.Count; i++)
        {
            plte[i * 3] = palette[i].R;
            plte[i * 3 + 1] = palette[i].G;
            plte[i * 3 + 2] = palette[i].B;
            alpha[i] = palette[i].A;
            if (palette[i].A != 255)
            {
                lastTranslucent = i;
            }
        }

        output.Write(PngChunk.Plte, plte);
        if (lastTranslucent >= 0)
        {
            output.Write(PngChunk.Trns, alpha.AsSpan(0, lastTranslucent + 1));
        }
    }

    private static void WriteFrameControl(ChunkWriter output, ref uint sequence, Image image, ImageFrame frame)
    {
        Span<byte> fctl = stackalloc byte[26];
        BinaryPrimitives.WriteUInt32BigEndian(fctl, sequence++);
        BinaryPrimitives.WriteUInt32BigEndian(fctl[4..], (uint)image.Width);
        BinaryPrimitives.WriteUInt32BigEndian(fctl[8..], (uint)image.Height);
        var milliseconds = (int)Math.Clamp(frame.Metadata.Duration.TotalMilliseconds, 0, 65535);
        BinaryPrimitives.WriteUInt16BigEndian(fctl[20..], (ushort)milliseconds);
        BinaryPrimitives.WriteUInt16BigEndian(fctl[22..], 1000);
        fctl[24] = 0; // dispose: none -- every frame is a full picture
        fctl[25] = 0; // blend: source
        output.Write(PngChunk.Fctl, fctl);
    }

    private static void WriteData(ChunkWriter output, byte[] compressed, uint? sequence)
    {
        var next = sequence ?? 0;
        for (var offset = 0; offset < compressed.Length; offset += MaxChunk)
        {
            var part = compressed.AsSpan(offset, Math.Min(MaxChunk, compressed.Length - offset));
            if (sequence is null)
            {
                output.Write(PngChunk.Idat, part);
            }
            else
            {
                output.WriteSequenced(PngChunk.Fdat, next++, part);
            }
        }
    }

    /// <summary>Writes length, type, data and CRC.</summary>
    private sealed class ChunkWriter(Stream stream)
    {
        public void Write(uint type, ReadOnlySpan<byte> data)
        {
            Span<byte> header = stackalloc byte[8];
            BinaryPrimitives.WriteUInt32BigEndian(header, (uint)data.Length);
            BinaryPrimitives.WriteUInt32BigEndian(header[4..], type);
            stream.Write(header);
            stream.Write(data);
            var crc = Crc32.Update(Crc32.Update(0, header[4..]), data);
            Span<byte> trailer = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(trailer, crc);
            stream.Write(trailer);
        }

        public void WriteSequenced(uint type, uint sequence, ReadOnlySpan<byte> data)
        {
            var body = new byte[data.Length + 4];
            BinaryPrimitives.WriteUInt32BigEndian(body, sequence);
            data.CopyTo(body.AsSpan(4));
            Write(type, body);
        }
    }
}
