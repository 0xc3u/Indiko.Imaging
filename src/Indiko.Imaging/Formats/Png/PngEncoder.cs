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

    /// <summary>No gAMA, cHRM, sRGB or cICP.</summary>
    ExcludeGamma = 2,

    /// <summary>No eXIf.</summary>
    ExcludeExif = 4,

    /// <summary>No tEXt, zTXt or iTXt (text entries and XMP).</summary>
    ExcludeText = 8,

    /// <summary>No iCCP.</summary>
    ExcludeIcc = 16,

    /// <summary>Nothing but what the pixels need.</summary>
    ExcludeAll = ExcludeResolution | ExcludeGamma | ExcludeExif | ExcludeText | ExcludeIcc,
}

/// <summary>Writes PNG, and APNG for images with more than one frame.</summary>
/// <remarks>
/// Settings not set explicitly come from the image's <see cref="PngMetadata"/> where that keeps the
/// pixels unchanged, then from the format-neutral metadata (a palette the image still fits, the
/// background colour, cICP), then from the image itself. An animation keeps each frame's
/// disposal and stored rectangle when the frames still agree with them, so a decoded APNG or GIF
/// is written with its own frame structure; frames are written whole otherwise.
/// </remarks>
public sealed class PngEncoder : ImageEncoder
{
    private readonly bool? _interlace;
    private readonly ColorQuantizer? _quantizer;

    /// <inheritdoc/>
    public override ImageFormat Format => ImageFormats.Png;

    /// <summary>The colour type; null takes it from the metadata where the image still fits it, and otherwise chooses by the image's storage.</summary>
    public PngColorType? ColorType { get; init; }

    /// <summary>Bits per sample, 8 or 16 (1, 2, 4 or 8 for palettes); null takes the metadata's where the samples fit, and otherwise chooses by the image.</summary>
    public int? BitDepth { get; init; }

    /// <summary>Row filtering.</summary>
    public PngFilterChoice Filter { get; init; } = PngFilterChoice.Adaptive;

    /// <summary>zlib level 0 (store) to 9 (smallest).</summary>
    public int CompressionLevel { get; init; } = 6;

    /// <summary>Write Adam7-interlaced. Not set, as the metadata says, and otherwise not.</summary>
    public bool Interlace { get => _interlace ?? false; init => _interlace = value; }

    /// <summary>A gAMA chunk with this gamma; null writes the metadata's, if any.</summary>
    public float? Gamma { get; init; }

    /// <summary>Chunks to leave out.</summary>
    public PngChunkFilter ChunkFilter { get; init; }

    /// <summary>Text (XMP and text entries) longer than this many bytes is compressed.</summary>
    public int TextCompressionThreshold { get; init; } = 1024;

    /// <summary>
    /// The quantiser for <see cref="PngColorType.Palette"/>. Not set, an image that still fits its
    /// metadata's palette is mapped onto that palette exactly; otherwise a <see cref="WuQuantizer"/>.
    /// </summary>
    public ColorQuantizer Quantizer { get => _quantizer ?? DefaultQuantizer; init => _quantizer = value; }

    private static readonly WuQuantizer DefaultQuantizer = new();

    /// <summary>
    /// For animations: how many times to play; 0 loops forever. Null takes
    /// <see cref="ImageMetadata.LoopCount"/>, and loops forever when that is not set either.
    /// </summary>
    public int? LoopCount { get; init; }

    /// <inheritdoc/>
    protected override void EncodeCore(Image image, Stream destination)
    {
        var metadata = image.Metadata;
        var png = metadata.GetFormatMetadata<PngMetadata>();
        var (colorType, depth, quantizer) = Choose(image, png);
        Validate(colorType, depth);
        var interlace = _interlace ?? png?.Interlaced ?? false;

        var output = new ChunkWriter(destination);
        destination.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);

        // Palettes come from the first frame: one PLTE serves every frame.
        IndexedFrame? indexed = null;
        if (colorType == PngColorType.Palette)
        {
            indexed = quantizer.Quantize(image.Frames.Root.Pixels, image.Configuration);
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
        ihdr[12] = interlace ? (byte)1 : (byte)0;
        output.Write(PngChunk.Ihdr, ihdr);

        var animated = image.Frames.Count > 1;
        if (animated)
        {
            Span<byte> actl = stackalloc byte[8];
            BinaryPrimitives.WriteUInt32BigEndian(actl, (uint)image.Frames.Count);
            BinaryPrimitives.WriteUInt32BigEndian(actl[4..], (uint)Math.Max(0, LoopCount ?? image.Metadata.LoopCount ?? 0));
            output.Write(PngChunk.Actl, actl);
        }

        if (!SkipMetadata)
        {
            WriteMetadata(output, image, png);
        }

        if (indexed is not null)
        {
            WritePalette(output, indexed.Palette);
        }

        if (!SkipMetadata && metadata.BackgroundColor is { } background)
        {
            WriteBackground(output, background, colorType, depth, indexed?.Palette);
        }

        var regions = animated ? Regions(image) : null;
        var sequence = 0u;
        for (var f = 0; f < image.Frames.Count; f++)
        {
            var frame = image.Frames[f];
            var region = regions?[f].Region ?? new Rectangle(0, 0, image.Width, image.Height);
            if (animated)
            {
                WriteFrameControl(output, ref sequence, frame, region, regions![f].Disposal);
            }

            var frameIndexed = f == 0 ? indexed : indexed is null ? null
                : quantizer.Map(frame.Pixels, indexed.Palette, image.Configuration);
            var raw = Filtered(image, frame, colorType, depth, frameIndexed, region, interlace);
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

    /// <summary>
    /// Colour type, depth and quantiser: the explicit settings, then what the metadata says where
    /// the image still fits it, then the image's natural layout.
    /// </summary>
    private (PngColorType ColorType, int Depth, ColorQuantizer Quantizer) Choose(Image image, PngMetadata? png)
    {
        var format = image.Format;
        var naturalDepth = format.Component == ComponentType.U8 ? 8 : 16;
        var palette = image.Metadata.Palette;
        var reuse = _quantizer is null && (ColorType is PngColorType.Palette || (ColorType is null && (png is null || png.ColorType == PngColorType.Palette)))
            && palette is { Length: > 0 and <= 256 } && EncodingDefaults.FitsPalette(image, palette);
        var quantizer = reuse ? EncodingDefaults.ExactPalette(palette!) : Quantizer;

        if (ColorType is { } explicitType)
        {
            return (explicitType, BitDepth ?? (explicitType == PngColorType.Palette ? 8 : naturalDepth), quantizer);
        }

        if (reuse)
        {
            return (PngColorType.Palette, BitDepth ?? 8, quantizer);
        }

        var colorType = Natural(format);
        if (png is not null && png.ColorType != PngColorType.Palette && Holds(png.ColorType, format.Model))
        {
            colorType = png.ColorType;
        }

        var depth = BitDepth ?? naturalDepth;
        if (BitDepth is null && png is not null && png.ColorType == colorType)
        {
            if (png.BitDepth > depth)
            {
                depth = png.BitDepth;
            }
            else if (png.BitDepth < 8 && colorType == PngColorType.Grayscale && EncodingDefaults.FitsGrayDepth(image, png.BitDepth))
            {
                depth = png.BitDepth;
            }
        }

        return (colorType, depth, quantizer);
    }

    /// <summary>Whether a colour type holds every pixel of a colour model.</summary>
    private static bool Holds(PngColorType type, ColorModel model) => type switch
    {
        PngColorType.Grayscale => model == ColorModel.Gray,
        PngColorType.GrayscaleAlpha => model is ColorModel.Gray or ColorModel.GrayAlpha or ColorModel.Alpha,
        PngColorType.Rgb => model is ColorModel.Gray or ColorModel.Rgb,
        _ => true,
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
    private byte[] Filtered(Image image, ImageFrame frame, PngColorType colorType, int depth, IndexedFrame? indexed, Rectangle region, bool interlace)
    {
        var width = region.Width;
        var height = region.Height;
        var left = region.X;
        var top = region.Y;
        var passes = interlace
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
                var sampled = new byte[frame.Width * storageBpp];
                var current = new byte[rowBytes + PngFilters.Pad];
                var above = new byte[rowBytes + PngFilters.Pad];
                var candidate = new byte[rowBytes];
                if (from > 0)
                {
                    Samples(frame, indexed, convert, top + py + (from - 1) * dy, left + px, dx, pw, depth, storage, sampled, above.AsSpan(0, rowBytes));
                }

                for (var r = from; r < to; r++)
                {
                    Samples(frame, indexed, convert, top + py + r * dy, left + px, dx, pw, depth, storage, sampled, current.AsSpan(0, rowBytes));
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
            if (depth == 8 && dx == 1)
            {
                source.Slice(px, pw).CopyTo(row);
                return;
            }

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
        if (dx == 1 && px == 0 && pw == frame.Width)
        {
            pixels = depth < 8 ? sampled : row;
            convert(frame.GetRow(y), pixels, frame.Width);
        }
        else if (dx == 1)
        {
            // A part of the row: convert from its first pixel.
            var sourceBpp = frame.Format.BytesPerPixel;
            pixels = depth < 8 ? sampled : row;
            convert(frame.GetRow(y)[(px * sourceBpp)..], pixels, pw);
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

    private void WriteMetadata(ChunkWriter output, Image image, PngMetadata? png)
    {
        var metadata = image.Metadata;
        var colorChunks = !ChunkFilter.HasFlag(PngChunkFilter.ExcludeGamma);
        var icc = !ChunkFilter.HasFlag(PngChunkFilter.ExcludeIcc) ? metadata.Icc : null;

        // PNG 3rd edition, 4.3: cICP takes precedence over iCCP, sRGB, gAMA and cHRM; matrix coefficients must be 0.
        if (colorChunks && metadata.Cicp is { MatrixCoefficients: 0 } cicp)
        {
            output.Write(PngChunk.Cicp, [cicp.ColorPrimaries, cicp.TransferCharacteristics, 0, cicp.FullRange ? (byte)1 : (byte)0]);
        }

        if (colorChunks && (Gamma ?? png?.Gamma) is { } gamma)
        {
            Span<byte> g = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(g, (uint)Math.Round(gamma * 100000));
            output.Write(PngChunk.Gama, g);
        }

        if (colorChunks && png?.Chromaticities is { } c)
        {
            Span<byte> chrm = stackalloc byte[32];
            var (p, w) = (c.Primaries, c.White);
            ReadOnlySpan<double> values = [w.X, w.Y, p.Red.X, p.Red.Y, p.Green.X, p.Green.Y, p.Blue.X, p.Blue.Y];
            for (var i = 0; i < 8; i++)
            {
                BinaryPrimitives.WriteUInt32BigEndian(chrm[(i * 4)..], (uint)Math.Clamp(Math.Round(values[i] * 100000), 0, uint.MaxValue));
            }

            output.Write(PngChunk.Chrm, chrm);
        }

        // An embedded profile and an sRGB chunk must not both be present.
        if (colorChunks && png?.SrgbIntent is { } intent && icc is not { Length: > 0 })
        {
            output.Write(PngChunk.Srgb, [(byte)intent]);
        }

        if (icc is { Length: > 0 })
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
            output.Write(PngChunk.Exif, EncodingDefaults.Exif(exif, image.Width, image.Height));
        }

        if (ChunkFilter.HasFlag(PngChunkFilter.ExcludeText))
        {
            return;
        }

        if (metadata.Xmp is { Length: > 0 } xmp)
        {
            WriteInternationalText(output, "XML:com.adobe.xmp"u8, xmp, xmp.Length > TextCompressionThreshold, "", "");
        }

        foreach (var entry in png?.TextEntries ?? [])
        {
            WriteText(output, entry);
        }
    }

    /// <summary>A text entry in its chunk; text that ISO 8859-1 cannot hold goes to iTXt.</summary>
    private void WriteText(ChunkWriter output, PngTextEntry entry)
    {
        var keyword = entry.Keyword;
        if (keyword.Length is < 1 or > 79 || !CanLatin1(keyword))
        {
            return; // not a keyword PNG can store
        }

        var keywordBytes = System.Text.Encoding.Latin1.GetBytes(keyword);
        var kind = entry.Kind != PngTextKind.InternationalText && !CanLatin1(entry.Value) ? PngTextKind.InternationalText : entry.Kind;
        switch (kind)
        {
            case PngTextKind.Text:
                output.Write(PngChunk.Text, [.. keywordBytes, 0, .. System.Text.Encoding.Latin1.GetBytes(entry.Value)]);
                break;
            case PngTextKind.CompressedText:
                output.Write(PngChunk.Ztxt, [.. keywordBytes, 0, 0, .. Deflate(System.Text.Encoding.Latin1.GetBytes(entry.Value))]);
                break;
            default:
                var text = System.Text.Encoding.UTF8.GetBytes(entry.Value);
                WriteInternationalText(output, keywordBytes, text, entry.Compressed || text.Length > TextCompressionThreshold, entry.LanguageTag, entry.TranslatedKeyword);
                break;
        }
    }

    private static bool CanLatin1(string text)
    {
        foreach (var c in text)
        {
            if (c > 0xFF)
            {
                return false;
            }
        }

        return true;
    }

    private static void WriteInternationalText(ChunkWriter output, ReadOnlySpan<byte> keyword, byte[] text, bool compress, string language, string translated)
    {
        using var buffer = new MemoryStream();
        buffer.Write(keyword);
        buffer.WriteByte(0);
        buffer.WriteByte(compress ? (byte)1 : (byte)0);
        buffer.WriteByte(0); // method
        buffer.Write(System.Text.Encoding.ASCII.GetBytes(language));
        buffer.WriteByte(0);
        buffer.Write(System.Text.Encoding.UTF8.GetBytes(translated));
        buffer.WriteByte(0);
        buffer.Write(compress ? Deflate(text) : text);
        output.Write(PngChunk.Itxt, buffer.ToArray());
    }

    private static byte[] Deflate(byte[] data)
    {
        using var buffer = new MemoryStream();
        using (var z = new ZLibStream(buffer, System.IO.Compression.CompressionLevel.Optimal, leaveOpen: true))
        {
            z.Write(data);
        }

        return buffer.ToArray();
    }

    /// <summary>bKGD (PNG 11.3.2.1), in the image's colour type and depth; left out when it cannot be expressed.</summary>
    private static void WriteBackground(ChunkWriter output, Rgba8 color, PngColorType colorType, int depth, IReadOnlyList<Rgba8>? palette)
    {
        ushort Sample(byte value) => depth switch
        {
            16 => (ushort)(value * 257),
            8 => value,
            _ => (ushort)(value >> (8 - depth)),
        };

        switch (colorType)
        {
            case PngColorType.Palette:
                for (var i = 0; palette is not null && i < palette.Count; i++)
                {
                    if (palette[i].R == color.R && palette[i].G == color.G && palette[i].B == color.B)
                    {
                        output.Write(PngChunk.Bkgd, [(byte)i]);
                        return;
                    }
                }

                return;
            case PngColorType.Grayscale or PngColorType.GrayscaleAlpha:
                if (color.R != color.G || color.G != color.B)
                {
                    return;
                }

                var g = Sample(color.R);
                output.Write(PngChunk.Bkgd, [(byte)(g >> 8), (byte)g]);
                return;
            default:
                var r = Sample(color.R);
                var gr = Sample(color.G);
                var b = Sample(color.B);
                output.Write(PngChunk.Bkgd, [(byte)(r >> 8), (byte)r, (byte)(gr >> 8), (byte)gr, (byte)(b >> 8), (byte)b]);
                return;
        }
    }

    /// <summary>
    /// The rectangle and disposal of every animation frame. Each frame keeps its
    /// <see cref="FrameMetadata.EncodedBounds"/> and <see cref="FrameMetadata.Disposal"/> when the
    /// screen a decoder would show outside that rectangle is exactly the frame's pixels there;
    /// otherwise the frame is written whole and left in place. Every rectangle is written with
    /// blending off (source), so its pixels replace the screen's: what a decoder shows is then
    /// exactly the frame.
    /// </summary>
    private static (Rectangle Region, FrameDisposal Disposal)[] Regions(Image image)
    {
        var frames = image.Frames;
        var width = image.Width;
        var height = image.Height;
        var full = new Rectangle(0, 0, width, height);
        var result = new (Rectangle, FrameDisposal)[frames.Count];
        var bpp = image.Format.BytesPerPixel;
        var clearable = image.Format.HasAlpha; // disposal to the background clears to transparent black
        var anyStructure = false;
        for (var f = 0; f < frames.Count; f++)
        {
            anyStructure |= frames[f].Metadata.EncodedBounds is not null || frames[f].Metadata.Disposal != FrameDisposal.None;
        }

        if (!anyStructure)
        {
            for (var f = 0; f < frames.Count; f++)
            {
                result[f] = (full, FrameDisposal.None);
            }

            return result;
        }

        // The decoder's screen after the previous frame's disposal, in the image's layout.
        var stride = width * bpp;
        var screen = new byte[(long)stride * height > Array.MaxLength ? throw new NotSupportedException("The animation is too large.") : stride * height];
        for (var f = 0; f < frames.Count; f++)
        {
            var frame = frames[f];
            var region = f == 0 ? full : Clip(frame.Metadata.EncodedBounds ?? full, width, height);
            if (region != full && !OutsideMatches(frame, screen, region, stride, bpp))
            {
                region = full;
            }

            var disposal = frame.Metadata.Disposal;
            if (disposal == FrameDisposal.Background && !clearable)
            {
                disposal = FrameDisposal.None;
            }

            if (disposal == FrameDisposal.Previous && f == 0)
            {
                disposal = clearable ? FrameDisposal.Background : FrameDisposal.None; // PNG: Previous on the first frame acts as Background
            }

            result[f] = (region, disposal);

            // What the screen shows next: this frame, then its disposal.
            byte[]? before = disposal == FrameDisposal.Previous ? (byte[])screen.Clone() : null;
            for (var y = 0; y < height; y++)
            {
                frame.GetRow(y)[..stride].CopyTo(screen.AsSpan(y * stride, stride));
            }

            if (disposal == FrameDisposal.Background)
            {
                for (var y = region.Y; y < region.Y + region.Height; y++)
                {
                    screen.AsSpan(y * stride + region.X * bpp, region.Width * bpp).Clear();
                }
            }
            else if (before is not null)
            {
                screen = before;
            }
        }

        return result;
    }

    private static Rectangle Clip(Rectangle r, int width, int height)
    {
        var x0 = Math.Clamp(r.X, 0, width);
        var y0 = Math.Clamp(r.Y, 0, height);
        var x1 = Math.Clamp(r.X + r.Width, x0, width);
        var y1 = Math.Clamp(r.Y + r.Height, y0, height);
        return x1 > x0 && y1 > y0 ? new Rectangle(x0, y0, x1 - x0, y1 - y0) : new Rectangle(0, 0, width, height);
    }

    /// <summary>Whether the frame's pixels outside <paramref name="region"/> are exactly the screen's.</summary>
    private static bool OutsideMatches(ImageFrame frame, byte[] screen, Rectangle region, int stride, int bpp)
    {
        for (var y = 0; y < frame.Height; y++)
        {
            ReadOnlySpan<byte> row = frame.GetRow(y)[..stride];
            var shown = screen.AsSpan(y * stride, stride);
            if (y < region.Y || y >= region.Y + region.Height)
            {
                if (!row.SequenceEqual(shown))
                {
                    return false;
                }

                continue;
            }

            var left = region.X * bpp;
            var right = (region.X + region.Width) * bpp;
            if (!row[..left].SequenceEqual(shown[..left]) || !row[right..].SequenceEqual(shown[right..]))
            {
                return false;
            }
        }

        return true;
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

    private static void WriteFrameControl(ChunkWriter output, ref uint sequence, ImageFrame frame, Rectangle region, FrameDisposal disposal)
    {
        Span<byte> fctl = stackalloc byte[26];
        BinaryPrimitives.WriteUInt32BigEndian(fctl, sequence++);
        BinaryPrimitives.WriteUInt32BigEndian(fctl[4..], (uint)region.Width);
        BinaryPrimitives.WriteUInt32BigEndian(fctl[8..], (uint)region.Height);
        BinaryPrimitives.WriteUInt32BigEndian(fctl[12..], (uint)region.X);
        BinaryPrimitives.WriteUInt32BigEndian(fctl[16..], (uint)region.Y);
        var (numerator, denominator) = Delay(frame.Metadata);
        BinaryPrimitives.WriteUInt16BigEndian(fctl[20..], numerator);
        BinaryPrimitives.WriteUInt16BigEndian(fctl[22..], denominator);
        fctl[24] = disposal switch
        {
            FrameDisposal.Background => 1,
            FrameDisposal.Previous => 2,
            _ => 0,
        };
        fctl[25] = 0; // blend: source -- the rectangle holds the frame's own pixels
        output.Write(PngChunk.Fctl, fctl);
    }

    /// <summary>The fcTL delay: the file's own fraction when it still gives the duration, else hundredths or thousandths of a second.</summary>
    private static (ushort Numerator, ushort Denominator) Delay(FrameMetadata metadata)
    {
        var duration = metadata.Duration;
        if (metadata.GetFormatMetadata<PngFrameMetadata>() is { } stated
            && TimeSpan.FromSeconds(stated.DelayNumerator / (double)(stated.DelayDenominator == 0 ? 100 : stated.DelayDenominator)) == duration)
        {
            return (stated.DelayNumerator, stated.DelayDenominator);
        }

        var milliseconds = Math.Clamp(duration.TotalMilliseconds, 0, 65535);
        return milliseconds % 10 == 0 && milliseconds / 10 <= ushort.MaxValue
            ? ((ushort)(milliseconds / 10), (ushort)100)
            : ((ushort)Math.Round(milliseconds), (ushort)1000);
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
