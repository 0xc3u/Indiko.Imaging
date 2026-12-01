using System.Buffers.Binary;
using Indiko.Imaging.Conversion;

namespace Indiko.Imaging.Formats.Jpeg;

/// <summary>Chroma subsampling of a YCbCr JPEG: horizontal × vertical reduction of the colour planes.</summary>
public enum JpegSubsampling
{
    /// <summary>Full resolution chroma.</summary>
    Ratio444,

    /// <summary>Half horizontal resolution.</summary>
    Ratio422,

    /// <summary>Half resolution both ways; the usual choice for photographs.</summary>
    Ratio420,

    /// <summary>Quarter horizontal resolution.</summary>
    Ratio411,

    /// <summary>Quarter horizontal, half vertical resolution.</summary>
    Ratio410,
}

/// <summary>What a JPEG stores.</summary>
public enum JpegColorType
{
    /// <summary>Luma and chroma (JFIF).</summary>
    YCbCr,

    /// <summary>Luma only.</summary>
    Luminance,

    /// <summary>Red, green and blue, untransformed (Adobe transform 0).</summary>
    Rgb,

    /// <summary>Cyan, magenta, yellow and black, stored inverted as Adobe applications do.</summary>
    Cmyk,

    /// <summary>YCbCr of inverted CMY, plus black (Adobe transform 2).</summary>
    Ycck,
}

/// <summary>Writes baseline or progressive JPEG (ITU-T T.81) with optimised Huffman tables.</summary>
/// <remarks>
/// Settings not set explicitly follow the image's metadata: the quality from
/// <see cref="ImageMetadata.Quality"/> (a decoded JPEG's estimate, so that re-encoding keeps its
/// quality), and colour type, subsampling and progression from <see cref="JpegMetadata"/>. Grey
/// coding is taken from the metadata only for an image that is still grey.
/// </remarks>
public sealed class JpegEncoder : ImageEncoder
{
    private readonly int? _quality;
    private readonly JpegColorType? _colorType;
    private readonly JpegSubsampling? _subsampling;
    private readonly bool? _progressive;

    /// <inheritdoc/>
    public override ImageFormat Format => ImageFormats.Jpeg;

    /// <summary>Quality 1–100; scales the tables of T.81 Annex K as most encoders do. Default: the metadata's, otherwise 75.</summary>
    public int Quality { get => _quality ?? 75; init => _quality = value; }

    /// <summary>The colour model written. Default: the metadata's, otherwise YCbCr.</summary>
    public JpegColorType ColorType { get => _colorType ?? JpegColorType.YCbCr; init => _colorType = value; }

    /// <summary>Chroma subsampling for <see cref="JpegColorType.YCbCr"/> and <see cref="JpegColorType.Ycck"/>. Default: the metadata's, otherwise 4:2:0.</summary>
    public JpegSubsampling Subsampling { get => _subsampling ?? JpegSubsampling.Ratio420; init => _subsampling = value; }

    /// <summary>Write a progressive JPEG (spectral selection). Default: as the metadata says, otherwise baseline.</summary>
    public bool Progressive { get => _progressive ?? false; init => _progressive = value; }

    /// <summary>The settings for one image: explicit, else from its metadata, else the defaults.</summary>
    private readonly record struct Settings(int Quality, JpegColorType ColorType, JpegSubsampling Subsampling, bool Progressive);

    private Settings Resolve(Image image)
    {
        var metadata = image.Metadata;
        var jpeg = metadata.GetFormatMetadata<JpegMetadata>();
        var color = _colorType
            ?? (jpeg?.ColorType is { } c && (c != JpegColorType.Luminance || !image.Format.IsColor) ? c : JpegColorType.YCbCr);
        return new Settings(
            Math.Clamp(_quality ?? metadata.Quality ?? jpeg?.Quality ?? 75, 1, 100),
            color,
            _subsampling ?? jpeg?.Subsampling ?? JpegSubsampling.Ratio420,
            _progressive ?? jpeg?.Progressive ?? false);
    }

    /// <summary>
    /// Restart markers every this many MCU rows; they let the entropy coding run in parallel at a
    /// cost of a few bytes each. 0 chooses automatically: none for small images.
    /// </summary>
    public int RestartRows { get; init; }

    internal static readonly byte[] LumaBase =
    [
        16, 11, 10, 16, 24, 40, 51, 61, 12, 12, 14, 19, 26, 58, 60, 55,
        14, 13, 16, 24, 40, 57, 69, 56, 14, 17, 22, 29, 51, 87, 80, 62,
        18, 22, 37, 56, 68, 109, 103, 77, 24, 35, 55, 64, 81, 104, 113, 92,
        49, 64, 78, 87, 103, 121, 120, 101, 72, 92, 95, 98, 112, 100, 103, 99,
    ];

    internal static readonly byte[] ChromaBase =
    [
        17, 18, 24, 47, 99, 99, 99, 99, 18, 21, 26, 66, 99, 99, 99, 99,
        24, 26, 56, 99, 99, 99, 99, 99, 47, 66, 99, 99, 99, 99, 99, 99,
        99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99,
        99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99,
    ];

    /// <summary>An Annex K table scaled for a quality (natural order).</summary>
    internal static ushort[] ScaledTable(byte[] baseTable, int quality)
    {
        quality = Math.Clamp(quality, 1, 100);
        var scale = quality < 50 ? 5000 / quality : 200 - quality * 2;
        var table = new ushort[64];
        for (var i = 0; i < 64; i++)
        {
            table[i] = (ushort)Math.Clamp((baseTable[i] * scale + 50) / 100, 1, 255);
        }

        return table;
    }

    /// <inheritdoc/>
    protected override void EncodeCore(Image image, Stream destination)
    {
        var configuration = image.Configuration;
        var settings = Resolve(image);
        var color = settings.ColorType;
        var progressive = settings.Progressive;
        var (components, quant) = Layout(color, settings);

        var planes = new JpegPlanes(image, color, components, configuration);
        var coefficients = planes.Transform(quant, configuration);

        var mcusX = planes.McusX;
        var mcusY = planes.McusY;
        var restartRows = RestartRows > 0 ? RestartRows
            : (long)image.Width * image.Height < 1 << 20 || mcusY < 8 ? 0
            : 1;

        var output = new JpegMarkerWriter(destination);
        output.Marker(0xD8);
        WriteHeaders(output, image, color, quant, components);
        output.Segment(progressive ? (byte)0xC2 : (byte)0xC0, Frame(image, components));

        var scans = progressive ? ProgressiveScript(components.Length) : [new JpegScan([.. Enumerable.Range(0, components.Length)], 0, 63)];
        var restartUnits = 0;
        foreach (var scan in scans)
        {
            var units = JpegScanEncoder.Units(scan, components, coefficients, mcusX, mcusY, image.Width, image.Height);
            var interval = Math.Min(65535, restartRows > 0 ? units.UnitsPerRow * restartRows : 0);
            if (interval != restartUnits)
            {
                var dri = new byte[2];
                BinaryPrimitives.WriteUInt16BigEndian(dri, (ushort)interval);
                output.Segment(0xDD, dri);
                restartUnits = interval;
            }

            var encoder = new JpegScanEncoder(scan, units, restartUnits, configuration.MaxDegreeOfParallelism);
            var (dcTables, acTables) = encoder.BuildTables();
            WriteTables(output, dcTables, acTables);
            output.Segment(0xDA, ScanHeader(scan, components));
            encoder.Encode(dcTables, acTables, destination);
        }

        output.Marker(0xD9);
    }

    private static (JpegFrameComponent[] Components, ushort[][] Quant) Layout(JpegColorType color, Settings settings)
    {
        var luma = ScaledTable(LumaBase, settings.Quality);
        var chroma = ScaledTable(ChromaBase, settings.Quality);
        var (h, v) = settings.Subsampling switch
        {
            JpegSubsampling.Ratio444 => (1, 1),
            JpegSubsampling.Ratio422 => (2, 1),
            JpegSubsampling.Ratio420 => (2, 2),
            JpegSubsampling.Ratio411 => (4, 1),
            _ => (4, 2),
        };

        return color switch
        {
            JpegColorType.Luminance => ([new JpegFrameComponent(1, 1, 1, 0)], [luma]),
            JpegColorType.YCbCr => ([new(1, h, v, 0), new(2, 1, 1, 1), new(3, 1, 1, 1)], [luma, chroma]),
            JpegColorType.Rgb => ([new('R', 1, 1, 0), new('G', 1, 1, 0), new('B', 1, 1, 0)], [luma]),
            JpegColorType.Cmyk => ([new('C', 1, 1, 0), new('M', 1, 1, 0), new('Y', 1, 1, 0), new('K', 1, 1, 0)], [luma]),
            _ => ([new(1, h, v, 0), new(2, 1, 1, 1), new(3, 1, 1, 1), new(4, h, v, 0)], [luma, chroma]),
        };
    }

    private static JpegScan[] ProgressiveScript(int count)
    {
        // DC of everything first, then low and high frequencies of luma, then the chroma ACs.
        var scans = new List<JpegScan> { new([.. Enumerable.Range(0, count)], 0, 0) };
        scans.Add(new JpegScan([0], 1, 5));
        for (var c = 1; c < count; c++)
        {
            scans.Add(new JpegScan([c], 1, 63));
        }

        scans.Add(new JpegScan([0], 6, 63));
        return [.. scans];
    }

    private void WriteHeaders(JpegMarkerWriter output, Image image, JpegColorType color, ushort[][] quant, JpegFrameComponent[] components)
    {
        _ = components;
        var metadata = image.Metadata;
        if (color is JpegColorType.YCbCr or JpegColorType.Luminance)
        {
            // JFIF 1.02 with the density, or an aspect ratio of 1:1.
            var jfif = new byte[14];
            "JFIF\0"u8.CopyTo(jfif);
            jfif[5] = 1;
            jfif[6] = 2;
            var r = metadata.Resolution;
            var (unit, x, y) = r.Unit switch
            {
                ResolutionUnit.PerInch => ((byte)1, r.Horizontal, r.Vertical),
                ResolutionUnit.PerCentimeter => ((byte)2, r.Horizontal, r.Vertical),
                ResolutionUnit.PerMeter => ((byte)2, r.Horizontal / 100, r.Vertical / 100),
                _ => ((byte)0, r.Horizontal, r.Vertical),
            };
            jfif[7] = unit;
            BinaryPrimitives.WriteUInt16BigEndian(jfif.AsSpan(8), (ushort)Math.Clamp(Math.Round(x), 1, 65535));
            BinaryPrimitives.WriteUInt16BigEndian(jfif.AsSpan(10), (ushort)Math.Clamp(Math.Round(y), 1, 65535));
            output.Segment(0xE0, jfif);
        }

        if (!SkipMetadata)
        {
            if (metadata.Exif is { Length: > 0 } exif && EncodingDefaults.Exif(exif, image.Width, image.Height) is { Length: <= 65527 } written)
            {
                output.Segment(0xE1, [.. "Exif\0\0"u8, .. written]);
            }

            if (metadata.Xmp is { Length: > 0 } xmp)
            {
                WriteXmp(output, xmp);
            }

            if (metadata.Icc is { Length: > 0 } icc)
            {
                const int Chunk = 65519;
                var count = (icc.Length + Chunk - 1) / Chunk;
                for (var i = 0; i < count && count < 256; i++)
                {
                    var part = icc.AsSpan(i * Chunk, Math.Min(Chunk, icc.Length - i * Chunk));
                    output.Segment(0xE2, [.. "ICC_PROFILE\0"u8, (byte)(i + 1), (byte)count, .. part]);
                }
            }

            var jpeg = metadata.GetFormatMetadata<JpegMetadata>();
            WritePhotoshop(output, metadata.Iptc, jpeg?.PhotoshopResources);
            foreach (var comment in jpeg?.Comments ?? [])
            {
                var text = System.Text.Encoding.Latin1.GetBytes(comment);
                if (text.Length <= 65533)
                {
                    output.Segment(0xFE, text);
                }
            }
        }

        if (color is JpegColorType.Rgb or JpegColorType.Cmyk or JpegColorType.Ycck)
        {
            byte[] adobe = [.. "Adobe"u8, 0, 100, 0, 0, 0, 0, color == JpegColorType.Ycck ? (byte)2 : (byte)0];
            output.Segment(0xEE, adobe);
        }

        for (var t = 0; t < quant.Length; t++)
        {
            var dqt = new byte[65];
            dqt[0] = (byte)t;
            for (var k = 0; k < 64; k++)
            {
                dqt[1 + k] = (byte)quant[t][JpegConstants.NaturalOrder[k]];
            }

            output.Segment(0xDB, dqt);
        }
    }

    /// <summary>XMP in APP1; a packet too large for one segment is split into a main packet and extended XMP (XMP part 3, 1.1.3.1).</summary>
    private static void WriteXmp(JpegMarkerWriter output, byte[] xmp)
    {
        var standardId = "http://ns.adobe.com/xap/1.0/\0"u8;
        if (xmp.Length <= Metadata.XmpProfile.MaxStandardPacket)
        {
            output.Segment(0xE1, [.. standardId, .. xmp]);
            return;
        }

        if (Metadata.XmpProfile.Split(xmp) is not var (main, extended, guid))
        {
            return; // not XML: no way to split it, and too large for one segment
        }

        output.Segment(0xE1, [.. standardId, .. main]);
        var header = new byte[35 + 32 + 8];
        "http://ns.adobe.com/xmp/extension/\0"u8.CopyTo(header);
        System.Text.Encoding.ASCII.GetBytes(guid, header.AsSpan(35));
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(67), (uint)extended.Length);
        for (var offset = 0; offset < extended.Length; offset += Metadata.XmpProfile.MaxExtendedChunk)
        {
            BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(71), (uint)offset);
            var part = extended.AsSpan(offset, Math.Min(Metadata.XmpProfile.MaxExtendedChunk, extended.Length - offset));
            output.Segment(0xE1, [.. header, .. part]);
        }
    }

    /// <summary>
    /// APP13 "Photoshop 3.0": the image resources kept from the source, then the IPTC records as
    /// resource 0x0404. Resources larger than one segment continue in further APP13 segments.
    /// </summary>
    private static void WritePhotoshop(JpegMarkerWriter output, byte[]? iptc, byte[]? resources)
    {
        if (iptc is not { Length: > 0 } && resources is not { Length: > 0 })
        {
            return;
        }

        using var blocks = new MemoryStream();
        if (resources is { Length: > 0 })
        {
            blocks.Write(resources);
        }

        if (iptc is { Length: > 0 })
        {
            blocks.Write("8BIM"u8);
            blocks.Write([0x04, 0x04, 0, 0]);
            blocks.Write([(byte)(iptc.Length >> 24), (byte)(iptc.Length >> 16), (byte)(iptc.Length >> 8), (byte)iptc.Length]);
            blocks.Write(iptc);
            if (iptc.Length % 2 == 1)
            {
                blocks.WriteByte(0);
            }
        }

        const int Chunk = 65533 - 14;
        var all = blocks.GetBuffer().AsSpan(0, (int)blocks.Length);
        for (var offset = 0; offset < all.Length; offset += Chunk)
        {
            output.Segment(0xED, [.. "Photoshop 3.0\0"u8, .. all.Slice(offset, Math.Min(Chunk, all.Length - offset))]);
        }
    }

    private static byte[] Frame(Image image, JpegFrameComponent[] components)
    {
        var sof = new byte[6 + components.Length * 3];
        sof[0] = 8;
        BinaryPrimitives.WriteUInt16BigEndian(sof.AsSpan(1), (ushort)image.Height);
        BinaryPrimitives.WriteUInt16BigEndian(sof.AsSpan(3), (ushort)image.Width);
        sof[5] = (byte)components.Length;
        for (var i = 0; i < components.Length; i++)
        {
            sof[6 + i * 3] = (byte)components[i].Id;
            sof[7 + i * 3] = (byte)((components[i].H << 4) | components[i].V);
            sof[8 + i * 3] = (byte)components[i].QuantTable;
        }

        return sof;
    }

    internal static void WriteTables(JpegMarkerWriter output, HuffmanEncodeTable?[] dc, HuffmanEncodeTable?[] ac)
    {
        var dht = new List<byte>();
        for (var i = 0; i < dc.Length; i++)
        {
            Append(dht, 0x00 | i, dc[i]);
        }

        for (var i = 0; i < ac.Length; i++)
        {
            Append(dht, 0x10 | i, ac[i]);
        }

        if (dht.Count > 0)
        {
            output.Segment(0xC4, [.. dht]);
        }

        static void Append(List<byte> dht, int id, HuffmanEncodeTable? table)
        {
            if (table is null)
            {
                return;
            }

            dht.Add((byte)id);
            dht.AddRange(table.Counts);
            dht.AddRange(table.Symbols);
        }
    }

    internal static byte[] ScanHeader(JpegScan scan, JpegFrameComponent[] components)
    {
        var sos = new byte[4 + scan.Components.Length * 2];
        sos[0] = (byte)scan.Components.Length;
        for (var i = 0; i < scan.Components.Length; i++)
        {
            var c = scan.Components[i];
            sos[1 + i * 2] = (byte)components[c].Id;
            sos[2 + i * 2] = (byte)((JpegScan.TableIndex(c, components) << 4) | JpegScan.TableIndex(c, components));
        }

        sos[1 + scan.Components.Length * 2] = (byte)scan.Start;
        sos[2 + scan.Components.Length * 2] = (byte)scan.End;
        sos[3 + scan.Components.Length * 2] = 0;
        return sos;
    }

    /// <summary>Writes markers and length-prefixed segments.</summary>
    internal sealed class JpegMarkerWriter(Stream stream)
    {
        public void Marker(byte marker) => stream.Write([0xFF, marker]);

        public void Segment(byte marker, ReadOnlySpan<byte> body)
        {
            Span<byte> header = [0xFF, marker, (byte)((body.Length + 2) >> 8), (byte)(body.Length + 2)];
            stream.Write(header);
            stream.Write(body);
        }
    }
}

/// <summary>A component of the frame being written.</summary>
internal sealed record JpegFrameComponent(int Id, int H, int V, int QuantTable);

/// <summary>One scan: which components, which band of coefficients (zig-zag indices).</summary>
internal sealed record JpegScan(int[] Components, int Start, int End)
{
    public bool IsDc => Start == 0;

    /// <summary>Huffman tables: 0 for luma-like components (quantisation table 0), 1 for chroma.</summary>
    public static int TableIndex(int component, JpegFrameComponent[] components) => components[component].QuantTable == 0 ? 0 : 1;
}

/// <summary>
/// The image as component planes, padded to whole MCUs by edge replication, then transformed
/// into quantised coefficient blocks.
/// </summary>
internal sealed class JpegPlanes
{
    private readonly JpegFrameComponent[] _components;
    private readonly byte[][] _planes;
    private readonly int[] _strides;
    private readonly int[] _blocksPerLine;
    private readonly int[] _blocksPerColumn;

    public int McusX { get; }

    public int McusY { get; }

    public JpegPlanes(Image image, JpegColorType color, JpegFrameComponent[] components, ImagingConfiguration configuration)
    {
        _components = components;
        var hMax = components.Max(c => c.H);
        var vMax = components.Max(c => c.V);
        McusX = (image.Width + 8 * hMax - 1) / (8 * hMax);
        McusY = (image.Height + 8 * vMax - 1) / (8 * vMax);
        var fullWidth = McusX * 8 * hMax;
        var fullHeight = McusY * 8 * vMax;

        _planes = new byte[components.Length][];
        _strides = new int[components.Length];
        _blocksPerLine = new int[components.Length];
        _blocksPerColumn = new int[components.Length];
        for (var i = 0; i < components.Length; i++)
        {
            _blocksPerLine[i] = McusX * components[i].H;
            _blocksPerColumn[i] = McusY * components[i].V;
            _strides[i] = _blocksPerLine[i] * 8;
            _planes[i] = GC.AllocateUninitializedArray<byte>(_strides[i] * _blocksPerColumn[i] * 8);
        }

        // Full-resolution component rows, converted and padded, then reduced into each plane.
        var width = image.Width;
        var height = image.Height;
        var source = image.Frames.Root.Pixels;
        var rgb = color == JpegColorType.Luminance ? PixelFormat.Gray8 : PixelFormat.Rgb8;
        var convert = PixelConverter.Resolve(source.Format, rgb);
        var bandRows = 8 * vMax;

        new Processing.PassContext(configuration).ForBands(McusY, (long)fullWidth * bandRows * 8, (from, to) =>
        {
            var row = new byte[width * rgb.BytesPerPixel];
            var full = new byte[components.Length][];
            for (var i = 0; i < full.Length; i++)
            {
                full[i] = new byte[fullWidth * bandRows];
            }

            for (var mcuRow = from; mcuRow < to; mcuRow++)
            {
                for (var r = 0; r < bandRows; r++)
                {
                    var y = Math.Min(mcuRow * bandRows + r, height - 1);
                    convert(source.GetRow(y), row, width);
                    Separate(color, row, width, fullWidth, full, r * fullWidth);
                }

                for (var i = 0; i < components.Length; i++)
                {
                    Reduce(full[i], fullWidth, bandRows, hMax / components[i].H, vMax / components[i].V,
                        _planes[i], _strides[i], mcuRow * components[i].V * 8);
                }
            }
        });

        _ = fullHeight;
    }

    private const int Fix = 16;

    private static int F(double x) => (int)(x * (1 << Fix) + 0.5);

    private static readonly int RY = F(0.29900), GY = F(0.58700), BY = F(0.11400);
    private static readonly int RCb = F(0.16874), GCb = F(0.33126), BCb = F(0.5);
    private static readonly int RCr = F(0.5), GCr = F(0.41869), BCr = F(0.08131);
    private const int CenterRound = (128 << Fix) + (1 << (Fix - 1)) - 1;
    private const int Round = (1 << (Fix - 1)) - 1;

    /// <summary>One image row into the full-resolution rows of each component, padding to the right by replication.</summary>
    private static void Separate(JpegColorType color, byte[] row, int width, int fullWidth, byte[][] full, int offset)
    {
        for (var x = 0; x < fullWidth; x++)
        {
            var sx = Math.Min(x, width - 1);
            switch (color)
            {
                case JpegColorType.Luminance:
                    full[0][offset + x] = row[sx];
                    break;
                case JpegColorType.Rgb:
                    full[0][offset + x] = row[sx * 3];
                    full[1][offset + x] = row[sx * 3 + 1];
                    full[2][offset + x] = row[sx * 3 + 2];
                    break;
                case JpegColorType.Cmyk:
                case JpegColorType.Ycck:
                {
                    int r = row[sx * 3], g = row[sx * 3 + 1], b = row[sx * 3 + 2];

                    // Naive separation: black is what all three lack in common; inks fill the rest.
                    var k = 255 - Math.Max(r, Math.Max(g, b));
                    var scale = 255 - k;
                    var c = scale == 0 ? 0 : (255 - r - k) * 255 / scale;
                    var m = scale == 0 ? 0 : (255 - g - k) * 255 / scale;
                    var yel = scale == 0 ? 0 : (255 - b - k) * 255 / scale;
                    if (color == JpegColorType.Cmyk)
                    {
                        // Adobe stores 255 - ink.
                        full[0][offset + x] = (byte)(255 - c);
                        full[1][offset + x] = (byte)(255 - m);
                        full[2][offset + x] = (byte)(255 - yel);
                        full[3][offset + x] = (byte)(255 - k);
                    }
                    else
                    {
                        // A decoder's YCC-to-RGB gives the ink amounts back, so encode the inks as RGB.
                        WriteYcc(c, m, yel, full, offset + x);
                        full[3][offset + x] = (byte)(255 - k);
                    }

                    break;
                }

                default:
                    WriteYcc(row[sx * 3], row[sx * 3 + 1], row[sx * 3 + 2], full, offset + x);
                    break;
            }
        }
    }

    private static void WriteYcc(int r, int g, int b, byte[][] full, int index)
    {
        full[0][index] = (byte)((RY * r + GY * g + BY * b + Round) >> Fix);
        full[1][index] = (byte)((-RCb * r - GCb * g + BCb * b + CenterRound) >> Fix);
        full[2][index] = (byte)((RCr * r - GCr * g - BCr * b + CenterRound) >> Fix);
    }

    /// <summary>Average <paramref name="hf"/>×<paramref name="vf"/> boxes of a band into plane rows.</summary>
    private static void Reduce(byte[] full, int fullWidth, int bandRows, int hf, int vf, byte[] plane, int stride, int planeRow)
    {
        var rows = bandRows / vf;
        var columns = fullWidth / hf;
        var area = hf * vf;
        for (var y = 0; y < rows; y++)
        {
            var target = plane.AsSpan((planeRow + y) * stride, columns);
            if (hf == 1 && vf == 1)
            {
                full.AsSpan(y * fullWidth, columns).CopyTo(target);
                continue;
            }

            for (var x = 0; x < columns; x++)
            {
                var sum = 0;
                for (var dy = 0; dy < vf; dy++)
                {
                    var o = (y * vf + dy) * fullWidth + x * hf;
                    for (var dx = 0; dx < hf; dx++)
                    {
                        sum += full[o + dx];
                    }
                }

                // Alternate the rounding bias so the reduction does not drift up or down.
                target[x] = (byte)((sum + area / 2 - 1 + (x & 1)) / area);
            }
        }
    }

    /// <summary>Forward DCT and quantisation of every block, in parallel by block row.</summary>
    public short[][] Transform(ushort[][] quant, ImagingConfiguration configuration)
    {
        var result = new short[_components.Length][];
        var work = new List<(int Component, int Row)>();
        var divisors = quant.Select(q => JpegFdct.PrepareDivisors(q)).ToArray();
        for (var i = 0; i < _components.Length; i++)
        {
            result[i] = GC.AllocateUninitializedArray<short>(_blocksPerLine[i] * _blocksPerColumn[i] * 64);
            for (var r = 0; r < _blocksPerColumn[i]; r++)
            {
                work.Add((i, r));
            }
        }

        Parallel.For(0, work.Count, new ParallelOptions { MaxDegreeOfParallelism = configuration.MaxDegreeOfParallelism }, w =>
        {
            var (i, r) = work[w];
            var table = divisors[_components[i].QuantTable];
            for (var col = 0; col < _blocksPerLine[i]; col++)
            {
                JpegFdct.Forward(
                    _planes[i].AsSpan(r * 8 * _strides[i] + col * 8),
                    _strides[i],
                    table,
                    result[i].AsSpan((r * _blocksPerLine[i] + col) * 64, 64));
            }
        });

        return result;
    }

    public int BlocksPerLine(int component) => _blocksPerLine[component];
}
