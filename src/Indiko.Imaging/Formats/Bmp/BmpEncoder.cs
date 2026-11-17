using System.Buffers;
using System.Buffers.Binary;
using Indiko.Imaging.Conversion;
using Indiko.Imaging.Memory;
using Indiko.Imaging.Processing.Quantization;

namespace Indiko.Imaging.Formats.Bmp;

/// <summary>How 16-bit bitmaps store a pixel.</summary>
public enum BmpSixteenBitLayout
{
    /// <summary>Five bits each of red, green and blue; no bitfields needed.</summary>
    Rgb555,

    /// <summary>Five bits of red and blue, six of green, through bitfields.</summary>
    Rgb565,

    /// <summary>One bit of alpha and five each of red, green and blue, through bitfields. Alpha below one half is transparent.</summary>
    Argb1555,
}

/// <summary>
/// Writes Windows bitmaps: 1, 2, 4 and 8 bits with a colour table, 16 bits as RGB555, RGB565 or
/// ARGB1555, 24 bits, and 32 bits with or without alpha. Written from Microsoft's published
/// descriptions of the bitmap file and information headers.
/// </summary>
/// <remarks>
/// Opaque 24- and 32-bit and RGB555 bitmaps get a BITMAPINFOHEADER; RGB565 adds three masks after
/// it. A bitmap with alpha gets a BITMAPV4HEADER with an alpha mask; one with an ICC profile, a
/// BITMAPV5HEADER with the profile embedded. A colour table holds no alpha, so 1- to 8-bit
/// bitmaps are opaque.
/// </remarks>
public sealed class BmpEncoder : ImageEncoder
{
    private const uint SrgbColorSpace = 0x73524742; // "sRGB"

    /// <inheritdoc/>
    public override ImageFormat Format => ImageFormats.Bmp;

    /// <summary>
    /// Bits per pixel: 1, 2, 4, 8, 16, 24 or 32. Null chooses 32 for an image with alpha when
    /// <see cref="KeepTransparency"/> is set, and 24 otherwise.
    /// </summary>
    public int? BitsPerPixel { get; init; }

    /// <summary>Whether a 32-bit bitmap keeps the image's alpha. When not, it is written opaque.</summary>
    public bool KeepTransparency { get; init; } = true;

    /// <summary>The layout of 16-bit pixels. Default: the metadata's masks, otherwise RGB555.</summary>
    public BmpSixteenBitLayout SixteenBitLayout { get => _sixteenBitLayout ?? BmpSixteenBitLayout.Rgb555; init => _sixteenBitLayout = value; }

    private readonly BmpSixteenBitLayout? _sixteenBitLayout;
    private readonly bool? _topDown;

    /// <summary>
    /// The quantiser for 1- to 8-bit bitmaps. Its palette must fit the depth. Null uses a
    /// <see cref="WuQuantizer"/> with as many colours as the depth holds. An 8-bit grey image is
    /// written through a grey colour table without quantising.
    /// </summary>
    public ColorQuantizer? Quantizer { get; init; }

    /// <summary>Store rows top to bottom (negative height) instead of the usual bottom to top. Default: as the metadata says.</summary>
    public bool TopDown { get => _topDown ?? false; init => _topDown = value; }

    /// <inheritdoc/>
    protected override void EncodeCore(Image image, Stream destination)
    {
        if (BitsPerPixel is null || _sixteenBitLayout is null || _topDown is null || Quantizer is null)
        {
            // The settings the metadata gives, in an encoder of their own so that this one stays shareable.
            var resolved = Resolve(image);
            if (resolved is not null)
            {
                resolved.EncodeCore(image, destination);
                return;
            }
        }

        var bits = BitsPerPixel ?? (KeepTransparency && image.Format.HasAlpha ? 32 : 24);
        if (bits is not (1 or 2 or 4 or 8 or 16 or 24 or 32))
        {
            throw new NotSupportedException($"A bitmap cannot have {bits} bits per pixel; it has 1, 2, 4, 8, 16, 24 or 32.");
        }

        var plan = Plan(image.Frames.Root.Pixels, image.Metadata, image.Configuration, bits, includeFileHeader: true, iconMask: false);
        destination.Write(plan.Prefix);
        StreamRows(plan, destination, image.Configuration);
        if (plan.Icc is not null)
        {
            destination.Write(plan.Icc);
        }
    }

    /// <summary>
    /// An encoder with the settings <see cref="BmpMetadata"/> and the palette give where the image
    /// fits them, or null when the metadata changes nothing.
    /// </summary>
    private BmpEncoder? Resolve(Image image)
    {
        var bmp = image.Metadata.GetFormatMetadata<BmpMetadata>();
        var palette = image.Metadata.Palette;
        var format = image.Format;
        var bits = BitsPerPixel;
        var quantizer = Quantizer;
        var reusable = palette is { Length: > 0 and <= 256 } && EncodingDefaults.IsOpaque(palette) && EncodingDefaults.FitsPalette(image, palette);
        if (bits is null)
        {
            var wanted = bmp?.BitsPerPixel;
            if (wanted is <= 8 && reusable && palette!.Length <= 1 << wanted.Value)
            {
                bits = wanted;
            }
            else if (wanted is null && reusable && format.IsColor)
            {
                // A palette from another format the image still fits: the smallest depth that holds it.
                bits = palette!.Length <= 2 ? 1 : palette.Length <= 4 ? 2 : palette.Length <= 16 ? 4 : 8;
            }
            else if (wanted is 16 or 24 || (wanted == 32 && !(KeepTransparency && format.HasAlpha)))
            {
                bits = format.HasAlpha && KeepTransparency ? 32 : wanted;
            }
        }

        if (quantizer is null && reusable && bits is <= 8)
        {
            quantizer = EncodingDefaults.ExactPalette(palette!);
        }

        var layout = _sixteenBitLayout ?? bmp?.Masks switch
        {
            { Red: 0xF800, Green: 0x07E0, Blue: 0x001F } => BmpSixteenBitLayout.Rgb565,
            { Alpha: 0x8000 } => BmpSixteenBitLayout.Argb1555,
            _ => BmpSixteenBitLayout.Rgb555,
        };
        var topDown = _topDown ?? bmp?.TopDown ?? false;
        if (bits == BitsPerPixel && quantizer == Quantizer && layout == SixteenBitLayout && topDown == TopDown)
        {
            return null;
        }

        return new BmpEncoder
        {
            BitsPerPixel = bits ?? (KeepTransparency && format.HasAlpha ? 32 : 24),
            KeepTransparency = KeepTransparency,
            SixteenBitLayout = layout,
            Quantizer = quantizer,
            TopDown = topDown,
            SkipMetadata = SkipMetadata,
        };
    }

    /// <summary>
    /// A bitmap without the file header, with a doubled height and an AND mask after the pixels:
    /// an icon entry.
    /// </summary>
    internal byte[] EncodeIconEntry(PixelBuffer pixels, ImagingConfiguration configuration, int bits)
    {
        var plan = Plan(pixels, new ImageMetadata(), configuration, bits, includeFileHeader: false, iconMask: true);
        var maskStride = ((pixels.Width + 31) / 32) * 4;
        var pixelBytes = (int)plan.Stride * pixels.Height;
        var output = new byte[plan.Prefix.Length + pixelBytes + (maskStride * pixels.Height)];
        plan.Prefix.CopyTo(output, 0);
        WriteRows(plan, output, plan.Prefix.Length, 0, pixels.Height, configuration.MaxDegreeOfParallelism);
        WriteAndMask(pixels, output.AsSpan(plan.Prefix.Length + pixelBytes), maskStride);
        return output;
    }

    /// <summary>What a bitmap holds before its pixels, and how its rows are written.</summary>
    private sealed class Layout
    {
        public required PixelBuffer Pixels { get; init; }

        public required int Bits { get; init; }

        public required bool Alpha { get; init; }

        public required bool TopDown { get; init; }

        public required long Stride { get; init; }

        public required byte[] Prefix { get; init; }

        public IndexedFrame? Indexed { get; init; }

        public byte[]? Icc { get; init; }
    }

    private Layout Plan(PixelBuffer pixels, ImageMetadata metadata, ImagingConfiguration configuration, int bits, bool includeFileHeader, bool iconMask)
    {
        var width = pixels.Width;
        var height = pixels.Height;
        var alpha = (bits == 32 && KeepTransparency && pixels.Format.HasAlpha) || (bits == 16 && SixteenBitLayout == BmpSixteenBitLayout.Argb1555);
        var icc = !SkipMetadata && !iconMask ? metadata.Icc : null;

        // Icons use a plain BITMAPINFOHEADER: their 32-bit alpha needs no mask.
        var headerSize = iconMask ? 40 : icc is not null ? 124 : alpha ? 108 : 40;
        var bitfields = !iconMask && ((bits == 16 && SixteenBitLayout != BmpSixteenBitLayout.Rgb555) || (alpha && bits == 32));
        var extraMasks = bitfields && headerSize == 40 ? 12 : 0;

        IndexedFrame? indexed = null;
        uint[]? palette = null;
        if (bits <= 8)
        {
            (indexed, palette) = Index(pixels, bits, configuration);
        }

        var paletteCount = palette?.Length ?? 0;
        var stride = (((long)width * bits) + 31) / 32 * 4;
        var maskStride = ((width + 31) / 32) * 4L;
        var fileHeader = includeFileHeader ? 14 : 0;
        var pixelOffset = fileHeader + headerSize + extraMasks + (paletteCount * 4);
        var pixelBytes = stride * height;
        var maskBytes = iconMask ? maskStride * height : 0;
        var profileOffset = pixelOffset + pixelBytes + maskBytes;
        var total = profileOffset + (icc?.Length ?? 0);
        if (total > uint.MaxValue || stride > Array.MaxLength / 2)
        {
            throw new InvalidOperationException("The bitmap would be larger than 4 GiB.");
        }

        var prefix = new byte[pixelOffset];
        var span = prefix.AsSpan();
        if (includeFileHeader)
        {
            span[0] = (byte)'B';
            span[1] = (byte)'M';
            BinaryPrimitives.WriteUInt32LittleEndian(span[2..], (uint)total);
            BinaryPrimitives.WriteUInt32LittleEndian(span[10..], (uint)pixelOffset);
        }

        var h = span[fileHeader..];
        BinaryPrimitives.WriteInt32LittleEndian(h, headerSize);
        BinaryPrimitives.WriteInt32LittleEndian(h[4..], width);
        BinaryPrimitives.WriteInt32LittleEndian(h[8..], iconMask ? height * 2 : TopDown ? -height : height);
        BinaryPrimitives.WriteUInt16LittleEndian(h[12..], 1);
        BinaryPrimitives.WriteUInt16LittleEndian(h[14..], (ushort)bits);
        BinaryPrimitives.WriteUInt32LittleEndian(h[16..], bitfields ? 3u : 0u);
        BinaryPrimitives.WriteUInt32LittleEndian(h[20..], (uint)(pixelBytes + maskBytes));
        if (!iconMask && !SkipMetadata && metadata.Resolution.PerInch is { } dpi)
        {
            BinaryPrimitives.WriteInt32LittleEndian(h[24..], (int)Math.Round(dpi.Horizontal / 0.0254));
            BinaryPrimitives.WriteInt32LittleEndian(h[28..], (int)Math.Round(dpi.Vertical / 0.0254));
        }

        BinaryPrimitives.WriteInt32LittleEndian(h[32..], paletteCount);
        if (bitfields)
        {
            var (r, g, b, a) = Masks(bits);
            var masks = h[40..];
            BinaryPrimitives.WriteUInt32LittleEndian(masks, r);
            BinaryPrimitives.WriteUInt32LittleEndian(masks[4..], g);
            BinaryPrimitives.WriteUInt32LittleEndian(masks[8..], b);
            if (headerSize >= 108)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(masks[12..], a);
            }
        }

        if (headerSize >= 108)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(h[56..], icc is null ? SrgbColorSpace : DibHeader.ProfileEmbedded);
        }

        if (headerSize >= 124)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(h[108..], 4); // LCS_GM_IMAGES: perceptual
            BinaryPrimitives.WriteInt32LittleEndian(h[112..], (int)(profileOffset - fileHeader));
            BinaryPrimitives.WriteInt32LittleEndian(h[116..], icc!.Length);
        }

        if (palette is not null)
        {
            var table = span[(fileHeader + headerSize + extraMasks)..];
            for (var i = 0; i < palette.Length; i++)
            {
                // RGBQUAD: blue, green, red, reserved.
                var c = palette[i];
                table[i * 4] = (byte)(c >> 16);
                table[(i * 4) + 1] = (byte)(c >> 8);
                table[(i * 4) + 2] = (byte)c;
            }
        }

        return new Layout
        {
            Pixels = pixels,
            Bits = bits,
            Alpha = alpha,
            TopDown = TopDown && !iconMask,
            Stride = stride,
            Prefix = prefix,
            Indexed = indexed,
            Icc = icc,
        };
    }

    /// <summary>
    /// Write the stored rows to a stream through a chunk of about half a megabyte, converted in
    /// parallel: the chunk stays in cache, so copying it into the stream costs less than copying
    /// a whole converted image would.
    /// </summary>
    private void StreamRows(Layout plan, Stream destination, ImagingConfiguration configuration)
    {
        var height = plan.Pixels.Height;
        var stride = (int)plan.Stride;
        var rowsPerChunk = (int)Math.Clamp((512L * 1024) / stride, 1, height);
        var chunk = ArrayPool<byte>.Shared.Rent(stride * rowsPerChunk);
        try
        {
            for (var first = 0; first < height; first += rowsPerChunk)
            {
                var count = Math.Min(rowsPerChunk, height - first);
                WriteRows(plan, chunk, 0, first, count, configuration.MaxDegreeOfParallelism);
                destination.Write(chunk, 0, count * stride);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk);
        }
    }

    /// <summary>Write <paramref name="count"/> stored rows from <paramref name="firstStored"/> into <paramref name="output"/> at <paramref name="offset"/>.</summary>
    private void WriteRows(Layout plan, byte[] output, int offset, int firstStored, int count, int threads)
    {
        var pixels = plan.Pixels;
        var width = pixels.Width;
        var height = pixels.Height;
        var bits = plan.Bits;
        var stride = (int)plan.Stride;
        var topDown = plan.TopDown;
        var alpha = plan.Alpha;
        var indexed = plan.Indexed;
        var format = pixels.Format;
        var layout = SixteenBitLayout;
        var used = (int)((((long)width * bits) + 7) / 8);
        var total = (long)stride * count;
        var bands = threads <= 1 || total < 256 * 1024 ? 1 : (int)Math.Min(count, Math.Min(threads * 2L, total / (64 * 1024)));
        var perBand = (count + bands - 1) / bands;

        void Band(int band)
        {
            byte[]? scratch = bits == 16 ? ArrayPool<byte>.Shared.Rent(width * 4) : null;
            var end = Math.Min(count, (band + 1) * perBand);
            for (var i = band * perBand; i < end; i++)
            {
                var stored = firstStored + i;
                var y = topDown ? stored : height - 1 - stored;
                var row = output.AsSpan(offset + (i * stride), stride);
                row[used..].Clear();
                switch (bits)
                {
                    case 24 when format == PixelFormat.Rgb8:
                        FastPaths.SwapRb3(pixels.GetRow(y), row, width);
                        break;
                    case 24 when format == PixelFormat.Rgba8:
                        DibRowDecoder.BgrxToRgb(pixels.GetRow(y), row, width);
                        break;
                    case 24:
                        PixelConverter.Convert(format, pixels.GetRow(y), ExchangeFormat.Bgr8, row, width);
                        break;
                    case 32 when format == PixelFormat.Rgb8:
                        FastPaths.Rgb8ToRgba8(pixels.GetRow(y), row, width);
                        FastPaths.SwapRb4(row, row, width);
                        break;
                    case 32:
                        PixelConverter.Convert(format, pixels.GetRow(y), ExchangeFormat.Bgra8, row, width);
                        if (!alpha && format.HasAlpha)
                        {
                            DibRowDecoder.SetOpaque(row, width);
                        }

                        break;
                    case 16:
                        PixelConverter.Convert(format, pixels.GetRow(y), ExchangeFormat.Rgba8, scratch, width);
                        Pack16(scratch, row, width, layout);
                        break;
                    default:
                        PackIndices(indexed is null ? pixels.GetRow(y) : indexed.Row(y), row, width, bits);
                        break;
                }
            }

            if (scratch is not null)
            {
                ArrayPool<byte>.Shared.Return(scratch);
            }
        }

        if (bands == 1)
        {
            Band(0);
        }
        else
        {
            Parallel.For(0, bands, new ParallelOptions { MaxDegreeOfParallelism = threads }, Band);
        }
    }

    private (uint R, uint G, uint B, uint A) Masks(int bits) => bits == 32
        ? (0x00FF0000u, 0x0000FF00u, 0x000000FFu, 0xFF000000u)
        : SixteenBitLayout switch
        {
            BmpSixteenBitLayout.Rgb565 => (0xF800u, 0x07E0u, 0x001Fu, 0u),
            BmpSixteenBitLayout.Argb1555 => (0x7C00u, 0x03E0u, 0x001Fu, 0x8000u),
            _ => (0x7C00u, 0x03E0u, 0x001Fu, 0u),
        };

    private (IndexedFrame? Indexed, uint[] Palette) Index(PixelBuffer pixels, int bits, ImagingConfiguration configuration)
    {
        var limit = 1 << bits;
        if (Quantizer is null && bits == 8 && pixels.Format == PixelFormat.Gray8)
        {
            var grey = new uint[256];
            for (var i = 0; i < 256; i++)
            {
                grey[i] = (uint)(i | (i << 8) | (i << 16));
            }

            return (null, grey);
        }

        var quantizer = Quantizer ?? new WuQuantizer { MaxColors = limit };
        var indexed = quantizer.Quantize(pixels, configuration);
        if (indexed.Palette.Count > limit)
        {
            throw new InvalidOperationException($"The quantiser chose {indexed.Palette.Count} colours; {bits} bits per pixel hold {limit}.");
        }

        var palette = new uint[indexed.Palette.Count];
        for (var i = 0; i < palette.Length; i++)
        {
            var c = indexed.Palette[i];
            palette[i] = c.R | ((uint)c.G << 8) | ((uint)c.B << 16);
        }

        return (indexed, palette);
    }

    private static void Pack16(ReadOnlySpan<byte> rgba, Span<byte> row, int width, BmpSixteenBitLayout layout)
    {
        for (var x = 0; x < width; x++)
        {
            int r = rgba[x * 4], g = rgba[(x * 4) + 1], b = rgba[(x * 4) + 2], a = rgba[(x * 4) + 3];
            var v = layout switch
            {
                BmpSixteenBitLayout.Rgb565 => (To(r, 31) << 11) | (To(g, 63) << 5) | To(b, 31),
                BmpSixteenBitLayout.Argb1555 => (a >= 128 ? 0x8000 : 0) | (To(r, 31) << 10) | (To(g, 31) << 5) | To(b, 31),
                _ => (To(r, 31) << 10) | (To(g, 31) << 5) | To(b, 31),
            };
            BinaryPrimitives.WriteUInt16LittleEndian(row[(x * 2)..], (ushort)v);
        }

        static int To(int v, int max) => ((v * max) + 127) / 255;
    }

    private static void PackIndices(ReadOnlySpan<byte> indices, Span<byte> row, int width, int bits)
    {
        if (bits == 8)
        {
            indices[..width].CopyTo(row);
            return;
        }

        var perByte = 8 / bits;
        for (var i = 0; i < (width + perByte - 1) / perByte; i++)
        {
            var b = 0;
            for (var k = 0; k < perByte; k++)
            {
                var x = (i * perByte) + k;
                if (x < width)
                {
                    b |= indices[x] << ((perByte - 1 - k) * bits);
                }
            }

            row[i] = (byte)b;
        }
    }

    private static void WriteAndMask(PixelBuffer pixels, Span<byte> mask, int stride)
    {
        mask.Clear();
        if (!pixels.Format.HasAlpha)
        {
            return;
        }

        var height = pixels.Height;
        var rgba = new byte[pixels.Width * 4];
        for (var y = 0; y < height; y++)
        {
            PixelConverter.Convert(pixels.Format, pixels.GetRow(y), ExchangeFormat.Rgba8, rgba, pixels.Width);
            var row = mask.Slice((height - 1 - y) * stride, stride);
            for (var x = 0; x < pixels.Width; x++)
            {
                if (rgba[(x * 4) + 3] < 128)
                {
                    row[x >> 3] |= (byte)(0x80 >> (x & 7));
                }
            }
        }
    }
}
