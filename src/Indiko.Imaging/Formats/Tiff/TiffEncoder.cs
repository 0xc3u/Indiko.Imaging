using System.Buffers;
using System.IO.Compression;
using System.Runtime.InteropServices;
using Indiko.Imaging.Compression;
using Indiko.Imaging.Conversion;
using Indiko.Imaging.Formats.Jpeg;
using Indiko.Imaging.Processing.Quantization;

namespace Indiko.Imaging.Formats.Tiff;

/// <summary>How a <see cref="TiffEncoder"/> compresses strips.</summary>
public enum TiffCompression
{
    /// <summary>Uncompressed.</summary>
    None,

    /// <summary>LZW (TIFF 6.0 section 13).</summary>
    Lzw,

    /// <summary>PackBits run-length coding, row by row.</summary>
    PackBits,

    /// <summary>Deflate (zlib), at <see cref="TiffEncoder.CompressionLevel"/>.</summary>
    Deflate,

    /// <summary>ITU-T T.4, two-dimensional, for bilevel images.</summary>
    CcittT4,

    /// <summary>ITU-T T.6 (Group 4), for bilevel images.</summary>
    CcittT6,

    /// <summary>JPEG, one self-contained stream per strip (TIFF technical note 2), for 8-bit grey or RGB.</summary>
    Jpeg,
}

/// <summary>Prediction applied before compression.</summary>
public enum TiffPredictor
{
    /// <summary>None.</summary>
    None,

    /// <summary>
    /// Horizontal differencing (TIFF 6.0 section 14) for 8- and 16-bit samples; floating-point samples
    /// get the floating-point predictor of Adobe technical note 3 instead. Used with LZW and Deflate
    /// only, and not for samples of fewer than 8 bits.
    /// </summary>
    Horizontal,
}

/// <summary>The photometric interpretation a <see cref="TiffEncoder"/> writes.</summary>
public enum TiffPhotometric
{
    /// <summary>Grey, 0 is white.</summary>
    WhiteIsZero,

    /// <summary>Grey, 0 is black.</summary>
    BlackIsZero,

    /// <summary>Red, green, blue.</summary>
    Rgb,

    /// <summary>Indices into a colour map of at most 2^bits colours, made by <see cref="TiffEncoder.Quantizer"/>.</summary>
    Palette,

    /// <summary>Cyan, magenta, yellow, black ink (InkSet 1), by the simple complement with full black generation.</summary>
    Separated,
}

/// <summary>
/// Writes TIFF 6.0. Every frame of an image becomes a page; <see cref="Encode(IEnumerable{Image}, Stream)"/> writes
/// images of different sizes as the pages of one file. Strips are compressed in parallel.
/// </summary>
/// <remarks>
/// Settings not set explicitly follow each frame's <see cref="TiffFrameMetadata"/> where the
/// pixels still fit it: its compression (CCITT only for a page that is still black and white,
/// JPEG only for 8-bit pixels without alpha), predictor, grey or RGB interpretation, a grey depth
/// below 8 bits when the samples still have that few levels, and a palette when every pixel is
/// still in the frame's or the image's palette (<see cref="FrameMetadata.Palette"/>,
/// <see cref="ImageMetadata.Palette"/>), which is then written unquantised. An image from another
/// format with an opaque palette it still fits is written as a palette page too.
/// </remarks>
public sealed class TiffEncoder : ImageEncoder
{
    private readonly TiffCompression? _compression;
    private readonly TiffPredictor? _predictor;
    private readonly ColorQuantizer? _quantizer;

    /// <inheritdoc/>
    public override ImageFormat Format => ImageFormats.Tiff;

    /// <summary>The compression. Default: the frame's metadata's, otherwise LZW.</summary>
    public TiffCompression Compression { get => _compression ?? TiffCompression.Lzw; init => _compression = value; }

    /// <summary>The predictor, for <see cref="TiffCompression.Lzw"/> and <see cref="TiffCompression.Deflate"/>. Default: the frame's metadata's, otherwise none.</summary>
    public TiffPredictor Predictor { get => _predictor ?? TiffPredictor.None; init => _predictor = value; }

    /// <summary>zlib level 0 (store) to 9 (smallest), for <see cref="TiffCompression.Deflate"/>.</summary>
    public int CompressionLevel { get; init; } = 6;

    /// <summary>
    /// Bits per pixel: 1, 4 or 8 (grey or palette), 16 (16-bit grey, or 8-bit grey and alpha when the
    /// image has alpha), 24 (RGB), 32 (RGBA, CMYK, or 16-bit grey and alpha), 48 (16-bit RGB) or 64
    /// (16-bit RGBA or CMYK). Null chooses by the image's storage.
    /// </summary>
    public int? BitsPerPixel { get; init; }

    /// <summary>Write 32-bit IEEE floating-point samples (grey or RGB, with alpha when the image has it). Overrides <see cref="BitsPerPixel"/>.</summary>
    public bool FloatingPoint { get; init; }

    /// <summary>The photometric interpretation; null takes the metadata's where the image fits it, and otherwise chooses by the image and the other settings.</summary>
    public TiffPhotometric? Photometric { get; init; }

    /// <summary>The quantiser for <see cref="TiffPhotometric.Palette"/>. Default: the metadata's palette when the pixels fit it, otherwise a <see cref="WuQuantizer"/>.</summary>
    public ColorQuantizer Quantizer { get => _quantizer ?? DefaultQuantizer; init => _quantizer = value; }

    private static readonly WuQuantizer DefaultQuantizer = new();

    /// <summary>Quality 1–100 for <see cref="TiffCompression.Jpeg"/>.</summary>
    public int JpegQuality { get; init; } = 75;

    /// <summary>Rows per strip; 0 chooses strips of about 256 KiB, which compress in parallel.</summary>
    public int RowsPerStrip { get; init; }

    /// <inheritdoc/>
    protected override void EncodeCore(Image image, Stream destination) => Encode([image], destination);

    /// <summary>Write several images as the pages of one file: every frame of each, in order.</summary>
    public void Encode(IEnumerable<Image> images, Stream destination)
    {
        ArgumentNullException.ThrowIfNull(images);
        ArgumentNullException.ThrowIfNull(destination);
        var list = images.SelectMany(image => image.Frames.Select((frame, i) => (Image: image, Frame: frame, First: i == 0))).ToList();
        if (list.Count == 0)
        {
            throw new ArgumentException("There are no pages to write.", nameof(images));
        }

        destination.Write("II\x2A\0\x08\0\0\0"u8);
        long position = 8;
        for (var i = 0; i < list.Count; i++)
        {
            var (image, frame, first) = list[i];
            position = For(image, frame).WritePage(image, frame, first, i, list.Count, destination, position);
        }
    }

    /// <summary>
    /// The encoder for one page: this one when every setting is explicit, otherwise one with the
    /// settings the frame's metadata gives where the pixels still fit them.
    /// </summary>
    private TiffEncoder For(Image image, ImageFrame frame)
    {
        if (_compression is not null && _predictor is not null && Photometric is not null && _quantizer is not null)
        {
            return this;
        }

        var tiff = frame.Metadata.GetFormatMetadata<TiffFrameMetadata>();
        var pixels = frame.Pixels;
        var format = pixels.Format;
        var compression = _compression ?? tiff?.Compression switch
        {
            TiffCompression.Jpeg when format.Component == ComponentType.U8 && !format.HasAlpha => TiffCompression.Jpeg,
            TiffCompression.CcittT4 or TiffCompression.CcittT6 when EncodingDefaults.FitsGrayDepth(pixels, 1) => tiff.Compression.Value,
            TiffCompression.None or TiffCompression.Lzw or TiffCompression.PackBits or TiffCompression.Deflate => tiff.Compression.Value,
            _ => TiffCompression.Lzw,
        };
        var predictor = _predictor ?? tiff?.Predictor ?? TiffPredictor.None;

        var photometric = Photometric;
        var bits = BitsPerPixel;
        var quantizer = _quantizer;
        var palette = frame.Metadata.Palette ?? image.Metadata.Palette;
        var ccitt = compression is TiffCompression.CcittT4 or TiffCompression.CcittT6;
        if (photometric is null && !ccitt && compression != TiffCompression.Jpeg)
        {
            switch (tiff?.Photometric)
            {
                case TiffPhotometric.WhiteIsZero or TiffPhotometric.BlackIsZero when !format.IsColor && !format.HasAlpha:
                    photometric = tiff.Photometric;
                    if (bits is null && tiff.SamplesPerPixel == 1 && tiff.BitsPerSample is 1 or 4 && EncodingDefaults.FitsGrayDepth(pixels, tiff.BitsPerSample))
                    {
                        bits = tiff.BitsPerSample;
                    }

                    break;
                case TiffPhotometric.Rgb when format.IsColor:
                    photometric = TiffPhotometric.Rgb;
                    break;
                case TiffPhotometric.Palette or null when palette is { Length: > 0 and <= 256 } && EncodingDefaults.IsOpaque(palette)
                    && (tiff is not null || format.IsColor) && EncodingDefaults.FitsPalette(pixels, palette):
                    photometric = TiffPhotometric.Palette;
                    quantizer ??= EncodingDefaults.ExactPalette(palette);
                    bits ??= palette.Length <= 2 ? 1 : palette.Length <= 16 ? 4 : 8;
                    break;
            }
        }

        return new TiffEncoder
        {
            Compression = compression,
            Predictor = predictor,
            CompressionLevel = CompressionLevel,
            BitsPerPixel = bits,
            FloatingPoint = FloatingPoint,
            Photometric = photometric,
            Quantizer = quantizer ?? DefaultQuantizer,
            JpegQuality = JpegQuality,
            RowsPerStrip = RowsPerStrip,
            SkipMetadata = SkipMetadata,
        };
    }

    // ---------------- layout ----------------

    private enum RowKind
    {
        Direct,
        Bilevel,
        Nibble,
        Palette,
        Cmyk,
    }

    private sealed record Layout(
        TiffPhotometricValue Photometric,
        int Bits,
        int Samples,
        bool Alpha,
        bool Float,
        PixelFormat RowStorage,
        RowKind Kind,
        int Compression)
    {
        public int RowBytes(int width) => (int)(((long)width * Samples * Bits + 7) / 8);
    }

    private Layout Choose(PixelFormat source)
    {
        var compression = Compression switch
        {
            TiffCompression.None => TiffCompressionValue.None,
            TiffCompression.Lzw => TiffCompressionValue.Lzw,
            TiffCompression.PackBits => TiffCompressionValue.PackBits,
            TiffCompression.Deflate => TiffCompressionValue.Deflate,
            TiffCompression.CcittT4 => TiffCompressionValue.CcittT4,
            TiffCompression.CcittT6 => TiffCompressionValue.CcittT6,
            _ => TiffCompressionValue.Jpeg,
        };
        var ccitt = Compression is TiffCompression.CcittT4 or TiffCompression.CcittT6;
        var bpp = ccitt ? 1 : BitsPerPixel;
        var floating = FloatingPoint || (bpp is null && source.Component is ComponentType.F16 or ComponentType.F32);
        if (Compression == TiffCompression.Jpeg)
        {
            floating = false;
            bpp ??= source.IsColor ? 24 : 8;
        }

        var photometric = Photometric ?? (ccitt ? TiffPhotometric.WhiteIsZero
            : bpp is 1 or 4 ? TiffPhotometric.BlackIsZero
            : bpp == 8 ? (source.IsColor ? TiffPhotometric.Palette : TiffPhotometric.BlackIsZero)
            : bpp == 16 ? TiffPhotometric.BlackIsZero
            : bpp is null && !source.IsColor ? TiffPhotometric.BlackIsZero
            : TiffPhotometric.Rgb);
        var value = photometric switch
        {
            TiffPhotometric.WhiteIsZero => TiffPhotometricValue.WhiteIsZero,
            TiffPhotometric.BlackIsZero => TiffPhotometricValue.BlackIsZero,
            TiffPhotometric.Rgb => TiffPhotometricValue.Rgb,
            TiffPhotometric.Palette => TiffPhotometricValue.Palette,
            _ => TiffPhotometricValue.Separated,
        };
        var grey = photometric is TiffPhotometric.WhiteIsZero or TiffPhotometric.BlackIsZero;
        var alpha = source.HasAlpha;

        Layout Fail(string why) => throw new ImageFormatNotSupportedException($"TIFF cannot be written {why}.");

        if (ccitt && (!grey || BitsPerPixel is not (null or 1)))
        {
            return Fail("with CCITT compression except as 1-bit grey");
        }

        if (floating)
        {
            if (!grey && photometric != TiffPhotometric.Rgb)
            {
                return Fail($"as floating point with photometric {photometric}");
            }

            var model = grey ? (alpha ? ColorModel.GrayAlpha : ColorModel.Gray) : alpha ? ColorModel.Rgba : ColorModel.Rgb;
            var f = new PixelFormat(model, ComponentType.F32);
            return new Layout(value, 32, f.Channels, alpha, true, f, RowKind.Direct, compression);
        }

        var wide = source.Component != ComponentType.U8;
        switch (photometric)
        {
            case TiffPhotometric.Palette:
                if (bpp is not (null or 1 or 4 or 8))
                {
                    return Fail($"as a palette of {bpp} bits");
                }

                return new Layout(value, bpp ?? 0, 1, false, false, PixelFormat.Rgba8, RowKind.Palette, compression);

            case TiffPhotometric.Separated:
                return (bpp ?? (wide ? 64 : 32)) switch
                {
                    32 => new Layout(value, 8, 4, false, false, PixelFormat.Rgb8, RowKind.Cmyk, compression),
                    64 => new Layout(value, 16, 4, false, false, PixelFormat.Rgb16, RowKind.Cmyk, compression),
                    var b => Fail($"as CMYK of {b} bits per pixel"),
                };

            case TiffPhotometric.Rgb:
                return (bpp ?? (wide ? 16 : 8) * (alpha ? 4 : 3)) switch
                {
                    24 => new Layout(value, 8, 3, false, false, PixelFormat.Rgb8, RowKind.Direct, compression),
                    32 => new Layout(value, 8, 4, true, false, PixelFormat.Rgba8, RowKind.Direct, compression),
                    48 => new Layout(value, 16, 3, false, false, PixelFormat.Rgb16, RowKind.Direct, compression),
                    64 => new Layout(value, 16, 4, true, false, PixelFormat.Rgba16, RowKind.Direct, compression),
                    var b => Fail($"as RGB of {b} bits per pixel"),
                };

            default:
                var ga16 = new PixelFormat(ColorModel.GrayAlpha, ComponentType.U16);
                return (bpp ?? (wide ? 16 : 8) * (alpha ? 2 : 1)) switch
                {
                    1 => new Layout(value, 1, 1, false, false, PixelFormat.Gray8, RowKind.Bilevel, compression),
                    4 => new Layout(value, 4, 1, false, false, PixelFormat.Gray8, RowKind.Nibble, compression),
                    8 => new Layout(value, 8, 1, false, false, PixelFormat.Gray8, RowKind.Direct, compression),
                    16 when alpha => new Layout(value, 8, 2, true, false, PixelFormat.GrayAlpha8, RowKind.Direct, compression),
                    16 => new Layout(value, 16, 1, false, false, PixelFormat.Gray16, RowKind.Direct, compression),
                    32 => new Layout(value, 16, 2, true, false, ga16, RowKind.Direct, compression),
                    var b => Fail($"as grey of {b} bits per pixel"),
                };
        }
    }

    // ---------------- one page ----------------

    private long WritePage(Image image, ImageFrame frame, bool first, int index, int count, Stream destination, long position)
    {
        var layout = Choose(frame.Format);
        if (layout.Compression == TiffCompressionValue.Jpeg && (layout.Bits != 8 || layout.Alpha || layout.Kind != RowKind.Direct))
        {
            throw new ImageFormatNotSupportedException("JPEG compression in TIFF needs 8-bit grey or RGB without alpha.");
        }

        IndexedFrame? indexed = null;
        if (layout.Kind == RowKind.Palette)
        {
            indexed = Quantizer.Quantize(frame.Pixels, image.Configuration);
            var colours = indexed.Palette.Count;
            var bits = layout.Bits == 0 ? (colours <= 16 ? 4 : 8) : layout.Bits;
            if (colours > 1 << bits)
            {
                throw new ImageFormatNotSupportedException($"A palette of {colours} colours does not fit {bits} bits; limit the quantiser's MaxColors.");
            }

            layout = layout with { Bits = bits };
        }

        var width = frame.Width;
        var height = frame.Height;
        var rowBytes = layout.RowBytes(width);
        var rowsPerStrip = RowsPerStrip > 0 ? Math.Min(RowsPerStrip, height) : Math.Clamp((256 * 1024) / Math.Max(1, rowBytes), 1, height);
        if (layout.Compression == TiffCompressionValue.Jpeg && rowsPerStrip < height)
        {
            rowsPerStrip = Math.Min(height, (rowsPerStrip + 15) / 16 * 16);
        }

        var strips = (height + rowsPerStrip - 1) / rowsPerStrip;
        var predictor = Predictor == TiffPredictor.Horizontal && layout.Compression is TiffCompressionValue.Lzw or TiffCompressionValue.Deflate
            ? layout.Float ? 3 : layout.Bits is 8 or 16 ? 2 : 1
            : 1;

        var data = new byte[strips][];
        var lengths = new int[strips];
        var options = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, image.Configuration.MaxDegreeOfParallelism) };
        try
        {
            Parallel.For(0, strips, options, s =>
            {
                var y0 = s * rowsPerStrip;
                var rows = Math.Min(rowsPerStrip, height - y0);
                var raw = ArrayPool<byte>.Shared.Rent(rowBytes * rows);
                try
                {
                    Fill(frame, indexed, layout, y0, rows, rowBytes, raw, predictor);
                    (data[s], lengths[s]) = Compress(raw.AsSpan(0, rowBytes * rows), rowBytes, rows, width, layout, image.Configuration);
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(raw);
                }
            });
        }
        catch (AggregateException e) when (e.InnerExceptions.Count >= 1)
        {
            // Report what went wrong in a strip, not that something did in parallel.
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e.InnerExceptions[0]).Throw();
            throw;
        }

        // The directory comes first, then the strips; the next page's directory follows them.
        var ifd = new TiffIfdBuilder(bigEndian: false);
        if (count > 1)
        {
            ifd.AddLongs(TiffTag.NewSubfileType, 2);
            ifd.AddShorts(TiffTag.PageNumber, (ushort)index, (ushort)Math.Min(count, ushort.MaxValue));
        }

        ifd.AddInts(TiffTag.ImageWidth, width);
        ifd.AddInts(TiffTag.ImageLength, height);
        ifd.AddShorts(TiffTag.BitsPerSample, Enumerable.Repeat((ushort)layout.Bits, layout.Samples).ToArray());
        ifd.AddShorts(TiffTag.Compression, (ushort)layout.Compression);
        var photometric = layout.Compression == TiffCompressionValue.Jpeg && layout.Samples == 3 ? TiffPhotometricValue.YCbCr : layout.Photometric;
        ifd.AddShorts(TiffTag.Photometric, (ushort)photometric);
        ifd.AddShorts(TiffTag.SamplesPerPixel, (ushort)layout.Samples);
        ifd.AddInts(TiffTag.RowsPerStrip, rowsPerStrip);
        ifd.AddShorts(TiffTag.PlanarConfiguration, 1);
        if (predictor != 1)
        {
            ifd.AddShorts(TiffTag.Predictor, (ushort)predictor);
        }

        if (layout.Alpha)
        {
            ifd.AddShorts(TiffTag.ExtraSamples, 2);
        }

        if (layout.Float)
        {
            ifd.AddShorts(TiffTag.SampleFormat, Enumerable.Repeat((ushort)3, layout.Samples).ToArray());
        }

        if (layout.Photometric == TiffPhotometricValue.Separated)
        {
            ifd.AddShorts(TiffTag.InkSet, 1);
        }

        if (layout.Compression == TiffCompressionValue.CcittT4)
        {
            ifd.AddLongs(TiffTag.T4Options, 1);
        }
        else if (layout.Compression == TiffCompressionValue.CcittT6)
        {
            ifd.AddLongs(TiffTag.T6Options, 0);
        }

        if (photometric == TiffPhotometricValue.YCbCr)
        {
            ifd.AddShorts(TiffTag.YCbCrSubSampling, 2, 2);
        }

        if (indexed is not null)
        {
            var n = 1 << layout.Bits;
            var map = new ushort[3 * n];
            for (var i = 0; i < indexed.Palette.Count; i++)
            {
                var c = indexed.Palette[i];
                map[i] = (ushort)(c.R * 257);
                map[n + i] = (ushort)(c.G * 257);
                map[2 * n + i] = (ushort)(c.B * 257);
            }

            ifd.AddShorts(TiffTag.ColorMap, map);
        }

        if (!SkipMetadata)
        {
            AddMetadata(ifd, image.Metadata, first, frame.Width, frame.Height);
        }

        // Offsets are LONGs whatever their values, so the size is known before they are.
        var counts = lengths.Select(l => (uint)l).ToArray();
        ifd.AddLongs(TiffTag.StripByteCounts, counts);
        ifd.AddLongs(TiffTag.StripOffsets, new uint[strips]);
        var ifdSize = ifd.Size(position);
        var offsets = new uint[strips];
        var at = position + ifdSize;
        for (var s = 0; s < strips; s++)
        {
            if (at + lengths[s] > uint.MaxValue)
            {
                throw new ImageFormatNotSupportedException("The TIFF would exceed 4 GiB, which classic TIFF cannot address.");
            }

            offsets[s] = (uint)at;
            at += lengths[s];
        }

        var end = (at + 1) & ~1L;
        ifd.AddLongs(TiffTag.StripOffsets, offsets);
        destination.Write(ifd.Build(position, index + 1 < count ? end : 0));
        for (var s = 0; s < strips; s++)
        {
            destination.Write(data[s], 0, lengths[s]);
        }

        if (end != at)
        {
            destination.WriteByte(0);
        }

        return end;
    }

    private static void AddMetadata(TiffIfdBuilder ifd, ImageMetadata metadata, bool first, int width, int height)
    {
        var resolution = metadata.Resolution;
        var (x, y, unit) = resolution.Unit switch
        {
            ResolutionUnit.PerInch => (resolution.Horizontal, resolution.Vertical, 2),
            ResolutionUnit.PerCentimeter => (resolution.Horizontal, resolution.Vertical, 3),
            ResolutionUnit.PerMeter => (resolution.Horizontal / 100, resolution.Vertical / 100, 3),
            _ => (resolution.Horizontal, resolution.Vertical, 1),
        };
        if (x > 0 && y > 0)
        {
            ifd.AddRational(TiffTag.XResolution, x);
            ifd.AddRational(TiffTag.YResolution, y);
            ifd.AddShorts(TiffTag.ResolutionUnit, (ushort)unit);
        }

        if (!first)
        {
            return;
        }

        if (metadata.Icc is { Length: > 0 } icc)
        {
            ifd.Add(TiffTag.Icc, TiffType.Undefined, icc.Length, icc);
        }

        if (metadata.Xmp is { Length: > 0 } xmp)
        {
            ifd.Add(TiffTag.Xmp, TiffType.Byte, xmp.Length, xmp);
        }

        if (metadata.Iptc is { Length: > 0 } iptc)
        {
            ifd.Add(TiffTag.Iptc, TiffType.Undefined, iptc.Length, iptc);
        }

        if (metadata.Exif is { Length: > 8 } exif)
        {
            TiffExif.Merge(EncodingDefaults.Exif(exif, width, height), ifd, int.MaxValue);
        }
    }

    /// <summary>The file bytes of rows <paramref name="y0"/> onwards, predictor applied.</summary>
    private static void Fill(ImageFrame frame, IndexedFrame? indexed, Layout layout, int y0, int rows, int rowBytes, byte[] raw, int predictor)
    {
        var width = frame.Width;
        var convert = layout.Kind == RowKind.Palette ? null : PixelConverter.Resolve(frame.Format, layout.RowStorage);
        var scratch = layout.Kind is RowKind.Direct or RowKind.Palette ? null : new byte[width * layout.RowStorage.BytesPerPixel];
        var floatScratch = predictor == 3 ? new byte[rowBytes] : null;
        var white = layout.Photometric == TiffPhotometricValue.WhiteIsZero;
        for (var r = 0; r < rows; r++)
        {
            var row = raw.AsSpan(r * rowBytes, rowBytes);
            var source = frame.GetRow(y0 + r);
            switch (layout.Kind)
            {
                case RowKind.Direct:
                    convert!(source, row, width);
                    if (white)
                    {
                        InvertGrey(row, width, layout.Samples, layout.Bits, layout.Float);
                    }

                    break;

                case RowKind.Bilevel:
                    convert!(source, scratch, width);
                    row.Clear();
                    for (var x = 0; x < width; x++)
                    {
                        // BlackIsZero sets light pixels; WhiteIsZero sets dark ones.
                        if (scratch![x] >= 128 != white)
                        {
                            row[x >> 3] |= (byte)(0x80 >> (x & 7));
                        }
                    }

                    break;

                case RowKind.Nibble:
                    convert!(source, scratch, width);
                    row.Clear();
                    for (var x = 0; x < width; x++)
                    {
                        var v = (scratch![x] * 15 + 127) / 255;
                        if (white)
                        {
                            v = 15 - v;
                        }

                        row[x >> 1] |= (byte)((x & 1) == 0 ? v << 4 : v);
                    }

                    break;

                case RowKind.Palette:
                    var indices = indexed!.Row(y0 + r);
                    switch (layout.Bits)
                    {
                        case 8:
                            indices.CopyTo(row);
                            break;
                        default:
                            row.Clear();
                            var perByte = 8 / layout.Bits;
                            for (var x = 0; x < width; x++)
                            {
                                row[x / perByte] |= (byte)(indices[x] << (8 - layout.Bits * (x % perByte + 1)));
                            }

                            break;
                    }

                    break;

                case RowKind.Cmyk:
                    convert!(source, scratch, width);
                    if (layout.Bits == 8)
                    {
                        for (var x = 0; x < width; x++)
                        {
                            int rr = scratch![x * 3], g = scratch[x * 3 + 1], b = scratch[x * 3 + 2];
                            var max = Math.Max(rr, Math.Max(g, b));
                            row[x * 4 + 3] = (byte)(255 - max);
                            row[x * 4] = (byte)(max == 0 ? 0 : 255 - (rr * 255 + max / 2) / max);
                            row[x * 4 + 1] = (byte)(max == 0 ? 0 : 255 - (g * 255 + max / 2) / max);
                            row[x * 4 + 2] = (byte)(max == 0 ? 0 : 255 - (b * 255 + max / 2) / max);
                        }
                    }
                    else
                    {
                        var s16 = MemoryMarshal.Cast<byte, ushort>(scratch);
                        var o16 = MemoryMarshal.Cast<byte, ushort>(row);
                        for (var x = 0; x < width; x++)
                        {
                            long rr = s16[x * 3], g = s16[x * 3 + 1], b = s16[x * 3 + 2];
                            var max = Math.Max(rr, Math.Max(g, b));
                            o16[x * 4 + 3] = (ushort)(65535 - max);
                            o16[x * 4] = (ushort)(max == 0 ? 0 : 65535 - (rr * 65535 + max / 2) / max);
                            o16[x * 4 + 1] = (ushort)(max == 0 ? 0 : 65535 - (g * 65535 + max / 2) / max);
                            o16[x * 4 + 2] = (ushort)(max == 0 ? 0 : 65535 - (b * 65535 + max / 2) / max);
                        }
                    }

                    break;
            }

            if (predictor == 2)
            {
                TiffPrediction.ApplyHorizontal(row, layout.Samples, layout.Bits);
            }
            else if (predictor == 3)
            {
                TiffPrediction.ApplyFloat(row, floatScratch, layout.Samples);
            }
        }
    }

    private static void InvertGrey(Span<byte> row, int width, int samples, int bits, bool isFloat)
    {
        for (var x = 0; x < width; x++)
        {
            var i = x * samples;
            if (isFloat)
            {
                var f = MemoryMarshal.Cast<byte, float>(row);
                f[i] = 1 - f[i];
            }
            else if (bits == 16)
            {
                var u = MemoryMarshal.Cast<byte, ushort>(row);
                u[i] = (ushort)~u[i];
            }
            else
            {
                row[i] = (byte)~row[i];
            }
        }
    }

    private (byte[] Data, int Length) Compress(Span<byte> raw, int rowBytes, int rows, int width, Layout layout, ImagingConfiguration configuration)
    {
        switch (layout.Compression)
        {
            case TiffCompressionValue.None:
                return (raw.ToArray(), raw.Length);

            case TiffCompressionValue.Lzw:
            {
                var output = Array.Empty<byte>();
                var n = TiffLzw.Encode(raw, ref output);
                return (output, n);
            }

            case TiffCompressionValue.PackBits:
            {
                var output = new byte[raw.Length + raw.Length / 128 + rows * 2 + 16];
                var length = 0;
                for (var r = 0; r < rows; r++)
                {
                    TiffPackBits.EncodeRow(raw.Slice(r * rowBytes, rowBytes), ref output, ref length);
                }

                return (output, length);
            }

            case TiffCompressionValue.Deflate:
            {
                using var stream = new MemoryStream(raw.Length / 2 + 64);
                using (var zlib = new ZLibStream(stream, new ZLibCompressionOptions { CompressionLevel = Math.Clamp(CompressionLevel, 0, 9) }, leaveOpen: true))
                {
                    zlib.Write(raw);
                }

                return (stream.GetBuffer(), (int)stream.Length);
            }

            case TiffCompressionValue.CcittT4 or TiffCompressionValue.CcittT6:
            {
                // The coded bits are the stored samples, as the decoder reads them.
                var parameters = new CcittParameters(
                    layout.Compression == TiffCompressionValue.CcittT4 ? CcittScheme.T4 : CcittScheme.T6, width,
                    TwoDimensional: layout.Compression == TiffCompressionValue.CcittT4, ByteAlignedEol: false, LsbFirst: false);
                var writer = new ArrayBufferWriter<byte>(raw.Length / 8 + 64);
                CcittEncoder.Encode(raw, rowBytes, rows, parameters, writer);
                return (writer.WrittenSpan.ToArray(), writer.WrittenCount);
            }

            default:
            {
                var format = layout.Samples == 1 ? PixelFormat.Gray8 : PixelFormat.Rgb8;
                var pixels = raw.ToArray();
                using var strip = Image.Wrap(pixels, width, rows, format, configuration: configuration);
                using var stream = new MemoryStream();
                strip.Save(stream, new JpegEncoder
                {
                    Quality = JpegQuality,
                    ColorType = layout.Samples == 1 ? JpegColorType.Luminance : JpegColorType.YCbCr,
                    Subsampling = JpegSubsampling.Ratio420,
                    SkipMetadata = true,
                });
                return (stream.GetBuffer(), (int)stream.Length);
            }
        }
    }

}
