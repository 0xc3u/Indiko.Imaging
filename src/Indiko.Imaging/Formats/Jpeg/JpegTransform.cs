using System.Buffers.Binary;

namespace Indiko.Imaging.Formats.Jpeg;

/// <summary>
/// Turns and mirrors the picture data of a JPEG without decoding it to pixels: the quantised DCT
/// coefficients are rearranged and coded again, so nothing of the picture is lost. This is what a
/// file needs for programs that ignore the EXIF orientation tag.
/// </summary>
/// <remarks>
/// <para>
/// A transform is exact when every edge the image's MCU grid cuts through ends up on the right
/// or at the bottom, where the grid's padding belongs; <see cref="IsExact"/> says whether it does.
/// Camera and phone pictures nearly always measure whole MCUs. Transposing (orientation 5) is
/// exact for every size.
/// </para>
/// <para>
/// The result is a sequential JPEG with optimised Huffman tables, whatever process the source
/// used. APPn and COM segments (EXIF, ICC, XMP, IPTC) are kept byte for byte: the EXIF
/// orientation tag still says what it said, and the caller sets it to <see cref="ExifOrientation.TopLeft"/>
/// once the picture is upright. Only 8-bit JPEG is transformed.
/// </para>
/// </remarks>
public static class JpegTransform
{
    /// <summary>
    /// Whether <see cref="Apply"/> can turn <paramref name="jpeg"/> as <paramref name="orientation"/>
    /// says without losing a pixel. False for anything that is not an 8-bit JPEG with a frame header.
    /// </summary>
    public static bool IsExact(ReadOnlySpan<byte> jpeg, ExifOrientation orientation)
    {
        if (!TryReadFrame(jpeg, out var width, out var height, out var hMax, out var vMax))
        {
            return false;
        }

        return IsExactFor(width, height, hMax, vMax, orientation);
    }

    /// <summary>
    /// Turn the picture data of <paramref name="jpeg"/> the way an EXIF orientation tag of
    /// <paramref name="orientation"/> asks a viewer to turn it, so that it is upright as stored.
    /// </summary>
    /// <returns>The transformed JPEG.</returns>
    /// <exception cref="InvalidOperationException">The transform is not exact for this image; see <see cref="IsExact"/>.</exception>
    /// <exception cref="ImageFormatNotSupportedException">The JPEG is not of 8-bit precision.</exception>
    /// <exception cref="InvalidImageContentException">The JPEG is damaged.</exception>
    public static byte[] Apply(ReadOnlyMemory<byte> jpeg, ExifOrientation orientation, LoadOptions? options = null)
    {
        options ??= LoadOptions.Default;
        var decoder = JpegDecoder.ReadCoefficients(jpeg, options with { Integrity = DecodeIntegrity.Strict });
        var (width, height, precision, hMax, vMax) = decoder.Frame;
        if (precision != 8)
        {
            throw new ImageFormatNotSupportedException($"Only 8-bit JPEG can be transformed; this one has {precision} bits.");
        }

        if (!IsExactFor(width, height, hMax, vMax, orientation))
        {
            throw new InvalidOperationException($"Turning this {width}×{height} JPEG as orientation {orientation} would move a cut MCU edge to the top or left.");
        }

        var transposes = Transposes(orientation);
        var source = decoder.Components;
        var components = new JpegFrameComponent[source.Length];
        var coefficients = new short[source.Length][];
        for (var i = 0; i < source.Length; i++)
        {
            var c = source[i];
            if (decoder.QuantizationTables[c.QuantTable] is null)
            {
                throw new InvalidImageContentException($"JPEG quantisation table {c.QuantTable} is not defined.");
            }

            components[i] = transposes ? new JpegFrameComponent(c.Id, c.V, c.H, c.QuantTable) : new JpegFrameComponent(c.Id, c.H, c.V, c.QuantTable);
            coefficients[i] = TransformBlocks(c.Coefficients, c.BlocksPerLine, c.BlocksPerColumn, orientation);
        }

        var (outWidth, outHeight) = transposes ? (height, width) : (width, height);
        var (outHMax, outVMax) = transposes ? (vMax, hMax) : (hMax, vMax);
        var mcusX = (outWidth + 8 * outHMax - 1) / (8 * outHMax);
        var mcusY = (outHeight + 8 * outVMax - 1) / (8 * outVMax);

        using var output = new MemoryStream(jpeg.Length + 1024);
        var writer = new JpegEncoder.JpegMarkerWriter(output);
        writer.Marker(0xD8);
        CopyAncillary(jpeg.Span, writer, transposes);
        WriteQuantization(writer, decoder.QuantizationTables, components, transposes);
        writer.Segment(0xC0, FrameHeader(outWidth, outHeight, components));

        var scan = new JpegScan([.. Enumerable.Range(0, components.Length)], 0, 63);
        var units = JpegScanEncoder.Units(scan, components, coefficients, mcusX, mcusY, outWidth, outHeight);

        // As the encoder does: restart markers on large images let the coding run in parallel.
        var interval = (long)outWidth * outHeight < 1 << 20 || mcusY < 8 ? 0 : Math.Min(65535, units.UnitsPerRow);
        if (interval > 0)
        {
            var dri = new byte[2];
            BinaryPrimitives.WriteUInt16BigEndian(dri, (ushort)interval);
            writer.Segment(0xDD, dri);
        }

        var encoder = new JpegScanEncoder(scan, units, interval, options.Configuration.MaxDegreeOfParallelism);
        var (dc, ac) = encoder.BuildTables();
        JpegEncoder.WriteTables(writer, dc, ac);
        writer.Segment(0xDA, JpegEncoder.ScanHeader(scan, components));
        encoder.Encode(dc, ac, output);
        writer.Marker(0xD9);
        return output.ToArray();
    }

    /// <summary>Whether the orientation exchanges rows and columns.</summary>
    private static bool Transposes(ExifOrientation orientation) => (int)orientation >= 5;

    private static bool IsExactFor(int width, int height, int hMax, int vMax, ExifOrientation orientation)
    {
        if (orientation is < ExifOrientation.Unknown or > ExifOrientation.LeftBottom)
        {
            return false;
        }

        // Where the image's right column and bottom row end up after the transform. A cut edge
        // must end up right or bottom, where the padding of the output grid belongs.
        var (right, bottom) = orientation switch
        {
            ExifOrientation.TopRight => (Edge.Left, Edge.Bottom),
            ExifOrientation.BottomRight => (Edge.Left, Edge.Top),
            ExifOrientation.BottomLeft => (Edge.Right, Edge.Top),
            ExifOrientation.LeftTop => (Edge.Bottom, Edge.Right),
            ExifOrientation.RightTop => (Edge.Bottom, Edge.Left),
            ExifOrientation.RightBottom => (Edge.Top, Edge.Left),
            ExifOrientation.LeftBottom => (Edge.Top, Edge.Right),
            _ => (Edge.Right, Edge.Bottom),
        };

        var cutRight = width % (8 * hMax) != 0;
        var cutBottom = height % (8 * vMax) != 0;
        return (!cutRight || right is Edge.Right or Edge.Bottom) && (!cutBottom || bottom is Edge.Right or Edge.Bottom);
    }

    private enum Edge
    {
        Left,
        Right,
        Top,
        Bottom,
    }

    /// <summary>
    /// Every block moved to its place in the turned grid and transformed within itself. In a block
    /// in natural order, row v holds vertical frequency v and column u horizontal frequency u:
    /// mirroring left to right negates the odd columns, top to bottom the odd rows, and transposing
    /// swaps u and v.
    /// </summary>
    private static short[] TransformBlocks(short[] source, int blocksPerLine, int blocksPerColumn, ExifOrientation orientation)
    {
        var transposes = Transposes(orientation);
        var (outPerLine, outPerColumn) = transposes ? (blocksPerColumn, blocksPerLine) : (blocksPerLine, blocksPerColumn);

        // In output coordinates: mirror horizontally and/or vertically after the optional transpose.
        var (flipX, flipY) = orientation switch
        {
            ExifOrientation.TopRight => (true, false),
            ExifOrientation.BottomRight => (true, true),
            ExifOrientation.BottomLeft => (false, true),
            ExifOrientation.RightTop => (true, false),
            ExifOrientation.RightBottom => (true, true),
            ExifOrientation.LeftBottom => (false, true),
            _ => (false, false),
        };

        var result = new short[source.Length];
        for (var oy = 0; oy < outPerColumn; oy++)
        {
            for (var ox = 0; ox < outPerLine; ox++)
            {
                // The output block before mirroring, then the source block it came from.
                var tx = flipX ? outPerLine - 1 - ox : ox;
                var ty = flipY ? outPerColumn - 1 - oy : oy;
                var (sx, sy) = transposes ? (ty, tx) : (tx, ty);
                var from = source.AsSpan((sy * blocksPerLine + sx) * 64, 64);
                var to = result.AsSpan((oy * outPerLine + ox) * 64, 64);
                for (var v = 0; v < 8; v++)
                {
                    for (var u = 0; u < 8; u++)
                    {
                        var value = transposes ? from[u * 8 + v] : from[v * 8 + u];
                        var negate = (flipX && (u & 1) != 0) ^ (flipY && (v & 1) != 0);
                        to[v * 8 + u] = negate ? (short)-value : value;
                    }
                }
            }
        }

        return result;
    }

    /// <summary>The quantisation tables the components use, transposed when the blocks are.</summary>
    private static void WriteQuantization(JpegEncoder.JpegMarkerWriter writer, ushort[]?[] tables, JpegFrameComponent[] components, bool transposes)
    {
        foreach (var id in components.Select(c => c.QuantTable).Distinct().Order())
        {
            var table = tables[id]!;
            var wide = table.Any(q => q > 255);
            var dqt = new byte[wide ? 129 : 65];
            dqt[0] = (byte)((wide ? 0x10 : 0) | id);
            for (var k = 0; k < 64; k++)
            {
                var natural = JpegConstants.NaturalOrder[k];
                var value = table[transposes ? (natural % 8) * 8 + natural / 8 : natural];
                if (wide)
                {
                    BinaryPrimitives.WriteUInt16BigEndian(dqt.AsSpan(1 + k * 2), value);
                }
                else
                {
                    dqt[1 + k] = (byte)value;
                }
            }

            writer.Segment(0xDB, dqt);
        }
    }

    private static byte[] FrameHeader(int width, int height, JpegFrameComponent[] components)
    {
        var sof = new byte[6 + components.Length * 3];
        sof[0] = 8;
        BinaryPrimitives.WriteUInt16BigEndian(sof.AsSpan(1), (ushort)height);
        BinaryPrimitives.WriteUInt16BigEndian(sof.AsSpan(3), (ushort)width);
        sof[5] = (byte)components.Length;
        for (var i = 0; i < components.Length; i++)
        {
            var c = components[i];
            sof[6 + i * 3] = (byte)c.Id;
            sof[7 + i * 3] = (byte)((c.H << 4) | c.V);
            sof[8 + i * 3] = (byte)c.QuantTable;
        }

        return sof;
    }

    /// <summary>
    /// Copy the APPn and COM segments in front of the picture data, in their order. JFIF's pixel
    /// aspect ratio is turned with the picture.
    /// </summary>
    private static void CopyAncillary(ReadOnlySpan<byte> jpeg, JpegEncoder.JpegMarkerWriter writer, bool transposes)
    {
        var position = 2;
        while (position + 4 <= jpeg.Length && jpeg[position] == 0xFF)
        {
            var marker = jpeg[position + 1];
            if (marker == 0xFF)
            {
                position++;
                continue;
            }

            if (marker is 0xDA or 0xD9)
            {
                return;
            }

            var length = BinaryPrimitives.ReadUInt16BigEndian(jpeg[(position + 2)..]);
            if (length < 2 || position + 2 + length > jpeg.Length)
            {
                return;
            }

            var body = jpeg.Slice(position + 4, length - 2);
            if (marker is (>= 0xE0 and <= 0xEF) or 0xFE)
            {
                if (transposes && marker == 0xE0 && body.Length >= 12 && body.StartsWith("JFIF\0"u8))
                {
                    var jfif = body.ToArray();
                    (jfif[8], jfif[9], jfif[10], jfif[11]) = (jfif[10], jfif[11], jfif[8], jfif[9]);
                    writer.Segment(marker, jfif);
                }
                else
                {
                    writer.Segment(marker, body);
                }
            }

            position += 2 + length;
        }
    }

    /// <summary>Size and largest sampling factors from the frame header, without decoding.</summary>
    private static bool TryReadFrame(ReadOnlySpan<byte> jpeg, out int width, out int height, out int hMax, out int vMax)
    {
        (width, height, hMax, vMax) = (0, 0, 0, 0);
        if (jpeg.Length < 4 || jpeg[0] != 0xFF || jpeg[1] != 0xD8)
        {
            return false;
        }

        var position = 2;
        while (position + 4 <= jpeg.Length && jpeg[position] == 0xFF)
        {
            var marker = jpeg[position + 1];
            if (marker == 0xFF)
            {
                position++;
                continue;
            }

            var length = BinaryPrimitives.ReadUInt16BigEndian(jpeg[(position + 2)..]);
            if (length < 2 || position + 2 + length > jpeg.Length || marker is 0xDA or 0xD9)
            {
                return false;
            }

            if (marker is 0xC0 or 0xC1 or 0xC2 or 0xC9 or 0xCA)
            {
                var sof = jpeg.Slice(position + 4, length - 2);
                if (sof.Length < 6 || sof[0] != 8 || sof.Length < 6 + sof[5] * 3 || sof[5] == 0)
                {
                    return false;
                }

                height = BinaryPrimitives.ReadUInt16BigEndian(sof[1..]);
                width = BinaryPrimitives.ReadUInt16BigEndian(sof[3..]);
                for (var i = 0; i < sof[5]; i++)
                {
                    hMax = Math.Max(hMax, sof[7 + i * 3] >> 4);
                    vMax = Math.Max(vMax, sof[7 + i * 3] & 15);
                }

                return width > 0 && height > 0 && hMax is >= 1 and <= 4 && vMax is >= 1 and <= 4;
            }

            position += 2 + length;
        }

        return false;
    }
}
