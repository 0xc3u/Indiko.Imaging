using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Runtime.InteropServices;
using Indiko.Imaging.Compression;
using Indiko.Imaging.Memory;

namespace Indiko.Imaging.Formats.Png;

/// <summary>Decodes PNG and APNG (W3C PNG Specification, third edition).</summary>
internal sealed class PngDecoder
{
    private readonly LoadOptions _options;
    private readonly PixelBudget _budget;
    private readonly ImageFormat _format;
    private PngHeader _header;
    private byte[]? _palette; // RGBA per entry
    private byte[]? _transparency; // raw tRNS payload
    private int _paletteCount;
    private byte[]? _background; // raw bKGD payload
    private readonly ImageMetadata _metadata = new();

    private PngDecoder(LoadOptions options, ImageFormat format)
    {
        _options = options;
        _budget = new PixelBudget(options);
        _format = format;
    }

    public static Image Decode(ReadOnlyMemory<byte> data, LoadOptions options, ImageFormat format) =>
        new PngDecoder(options, format).Run(data);

    private sealed class AnimationFrame
    {
        public required int Width, Height, X, Y;
        public required TimeSpan Delay;
        public required ushort DelayNumerator, DelayDenominator;
        public required byte Dispose, Blend;
        public List<ReadOnlyMemory<byte>> Data { get; } = [];
    }

    private Image Run(ReadOnlyMemory<byte> data)
    {
        var span = data.Span;
        var strict = _options.Integrity == DecodeIntegrity.Strict;
        var idat = new List<ReadOnlyMemory<byte>>();
        var frames = new List<AnimationFrame>();
        AnimationFrame? current = null;
        var defaultIsFrame = false;
        var animated = false;
        var seenIdat = false;
        var offset = 8;

        while (offset + 12 <= span.Length)
        {
            var length = BinaryPrimitives.ReadUInt32BigEndian(span[offset..]);
            var type = BinaryPrimitives.ReadUInt32BigEndian(span[(offset + 4)..]);
            if (length > int.MaxValue || offset + 12L + length > span.Length)
            {
                if (strict || !seenIdat)
                {
                    throw new InvalidImageContentException($"PNG chunk {PngFormat.ChunkName(type)} at offset {offset} runs past the end.");
                }

                break;
            }

            var body = data.Slice(offset + 8, (int)length);
            if (strict)
            {
                var expected = BinaryPrimitives.ReadUInt32BigEndian(span[(offset + 8 + (int)length)..]);
                if (Crc32.Update(0, span.Slice(offset + 4, 4 + (int)length)) != expected)
                {
                    throw new InvalidImageContentException($"PNG chunk {PngFormat.ChunkName(type)} at offset {offset} fails its CRC.");
                }
            }

            switch (type)
            {
                case PngChunk.Ihdr:
                    _header = PngHeader.Parse(body.Span);
                    var png = PngFormat.FormatMetadata(_metadata);
                    png.ColorType = (PngColorType)_header.ColorType;
                    png.BitDepth = _header.BitDepth;
                    png.Interlaced = _header.Interlaced;
                    break;
                case PngChunk.Bkgd:
                    _background = body.ToArray();
                    break;
                case PngChunk.Plte:
                    ReadPalette(body.Span);
                    break;
                case PngChunk.Trns:
                    _transparency = body.ToArray();
                    break;
                case PngChunk.Idat:
                    seenIdat = true;
                    idat.Add(body);
                    if (current is not null && frames.Count == 1 && !defaultIsFrame)
                    {
                        defaultIsFrame = true;
                    }

                    break;
                case PngChunk.Actl:
                    animated = true;
                    if (body.Length >= 8)
                    {
                        _metadata.LoopCount = (int)Math.Min(int.MaxValue, BinaryPrimitives.ReadUInt32BigEndian(body.Span[4..]));
                    }

                    break;
                case PngChunk.Fctl when body.Length >= 26:
                {
                    var b = body.Span;
                    var numerator = BinaryPrimitives.ReadUInt16BigEndian(b[20..]);
                    var denominator = BinaryPrimitives.ReadUInt16BigEndian(b[22..]);
                    current = new AnimationFrame
                    {
                        Width = (int)BinaryPrimitives.ReadUInt32BigEndian(b[4..]),
                        Height = (int)BinaryPrimitives.ReadUInt32BigEndian(b[8..]),
                        X = (int)BinaryPrimitives.ReadUInt32BigEndian(b[12..]),
                        Y = (int)BinaryPrimitives.ReadUInt32BigEndian(b[16..]),
                        Delay = TimeSpan.FromSeconds(numerator / (double)(denominator == 0 ? 100 : denominator)),
                        DelayNumerator = numerator,
                        DelayDenominator = denominator,
                        Dispose = b[24],
                        Blend = b[25],
                    };
                    frames.Add(current);
                    break;
                }

                case PngChunk.Fdat when current is not null && body.Length >= 4:
                    current.Data.Add(body[4..]);
                    break;
                case PngChunk.Iend:
                    offset = span.Length;
                    continue;
                default:
                    if (!_options.SkipMetadata)
                    {
                        PngFormat.ReadMetadataChunk(type, body.Span, _metadata, _options);
                    }

                    break;
            }

            offset += 12 + (int)length;
        }

        if (_header.Width == 0)
        {
            throw new InvalidImageContentException("The PNG has no IHDR chunk.");
        }

        if (idat.Count == 0)
        {
            throw new InvalidImageContentException("The PNG has no image data.");
        }

        if (_header.ColorType == 3)
        {
            if (_palette is null)
            {
                throw new InvalidImageContentException("An indexed PNG has no palette.");
            }

            if (_transparency is { } alpha)
            {
                for (var i = 0; i < Math.Min(alpha.Length, 256); i++)
                {
                    _palette[i * 4 + 3] = alpha[i];
                }
            }

            var palette = new Rgba8[_paletteCount];
            for (var i = 0; i < palette.Length; i++)
            {
                palette[i] = new Rgba8(_palette[i * 4], _palette[i * 4 + 1], _palette[i * 4 + 2], _palette[i * 4 + 3]);
            }

            _metadata.Palette = palette;
        }
        else if (_transparency is { } key)
        {
            // tRNS of grey (one sample) or RGB (three samples), each two bytes.
            if (_header.ColorType == 0 && key.Length >= 2)
            {
                var g = BinaryPrimitives.ReadUInt16BigEndian(key);
                PngFormat.FormatMetadata(_metadata).TransparentColor = (g, g, g);
            }
            else if (_header.ColorType == 2 && key.Length >= 6)
            {
                PngFormat.FormatMetadata(_metadata).TransparentColor = (
                    BinaryPrimitives.ReadUInt16BigEndian(key), BinaryPrimitives.ReadUInt16BigEndian(key.AsSpan(2)), BinaryPrimitives.ReadUInt16BigEndian(key.AsSpan(4)));
            }
        }

        if (_background is { } background && !_options.SkipMetadata)
        {
            _metadata.BackgroundColor = Background(background);
        }

        var storage = StorageFormat();
        var configuration = _options.Configuration;
        var root = _budget.Allocate(_header.Width, _header.Height, storage, clear: false);
        try
        {
            DecodeImage(idat, _header.Width, _header.Height, root, 0, 0, blend: false);
        }
        catch
        {
            root.Dispose();
            throw;
        }

        var image = new Image(configuration, [new ImageFrame(root)], _metadata);
        if (animated && frames.Count > 0 && _options.MaxFrames > 1)
        {
            try
            {
                ComposeAnimation(image, frames, defaultIsFrame);
            }
            catch
            {
                image.Dispose();
                throw;
            }
        }

        return image;
    }

    /// <summary>The bKGD colour (PNG 11.3.2.1) as 8-bit RGBA, or null when it does not fit the image.</summary>
    private Rgba8? Background(byte[] data)
    {
        byte Scale(ushort sample) => _header.BitDepth switch
        {
            16 => (byte)(sample >> 8),
            8 => (byte)sample,
            var d => (byte)(Math.Min(sample, (1 << d) - 1) * 255 / ((1 << d) - 1)),
        };

        switch (_header.ColorType)
        {
            case 3 when data.Length >= 1 && _palette is not null && data[0] < _paletteCount:
                var i = data[0] * 4;
                return new Rgba8(_palette[i], _palette[i + 1], _palette[i + 2], 255);
            case 0 or 4 when data.Length >= 2:
                var g = Scale(BinaryPrimitives.ReadUInt16BigEndian(data));
                return new Rgba8(g, g, g, 255);
            case 2 or 6 when data.Length >= 6:
                return new Rgba8(
                    Scale(BinaryPrimitives.ReadUInt16BigEndian(data)),
                    Scale(BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(2))),
                    Scale(BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(4))),
                    255);
            default:
                return null;
        }
    }

    private void ReadPalette(ReadOnlySpan<byte> body)
    {
        var entries = Math.Min(256, body.Length / 3);
        _paletteCount = entries;
        _palette = new byte[256 * 4];
        for (var i = 0; i < entries; i++)
        {
            _palette[i * 4] = body[i * 3];
            _palette[i * 4 + 1] = body[i * 3 + 1];
            _palette[i * 4 + 2] = body[i * 3 + 2];
            _palette[i * 4 + 3] = 255;
        }
    }

    private PixelFormat StorageFormat()
    {
        var t = _transparency is not null;
        return (_header.ColorType, _header.BitDepth) switch
        {
            (0, 16) => t ? new PixelFormat(ColorModel.GrayAlpha, ComponentType.U16) : PixelFormat.Gray16,
            (0, _) => t ? PixelFormat.GrayAlpha8 : PixelFormat.Gray8,
            (2, 16) => t ? PixelFormat.Rgba16 : PixelFormat.Rgb16,
            (2, _) => t ? PixelFormat.Rgba8 : PixelFormat.Rgb8,
            (3, _) => t ? PixelFormat.Rgba8 : PixelFormat.Rgb8,
            (4, 16) => new PixelFormat(ColorModel.GrayAlpha, ComponentType.U16),
            (4, _) => PixelFormat.GrayAlpha8,
            (6, 16) => PixelFormat.Rgba16,
            _ => PixelFormat.Rgba8,
        };
    }

    private static readonly (int X, int Y, int Dx, int Dy)[] Adam7 =
        [(0, 0, 8, 8), (4, 0, 8, 8), (0, 4, 4, 8), (2, 0, 4, 4), (0, 2, 2, 4), (1, 0, 2, 2), (0, 1, 1, 2)];

    /// <summary>
    /// Inflate and reconstruct one image of <paramref name="width"/> × <paramref name="height"/>
    /// into <paramref name="target"/> at (<paramref name="left"/>, <paramref name="top"/>).
    /// </summary>
    private void DecodeImage(List<ReadOnlyMemory<byte>> data, int width, int height, PixelBuffer target, int left, int top, bool blend)
    {
        using var inflater = new ZLibStream(new SegmentStream(data), CompressionMode.Decompress);
        var bitsPerPixel = _header.BitsPerPixel;
        var filterBpp = Math.Max(1, bitsPerPixel / 8);
        var storage = target.Format;
        var outBpp = storage.BytesPerPixel;
        var maxRow = (int)(((long)width * bitsPerPixel + 7) / 8);

        if (!_header.Interlaced && !blend && height >= 64 && (long)maxRow * height > 1 << 20
            && _options.Configuration.MaxDegreeOfParallelism > 1)
        {
            DecodePipelined(inflater, width, height, target, left, top, maxRow, filterBpp, outBpp);
            return;
        }

        // Interlaced and blended images reconstruct row by row in pass order; inflating ahead on
        // another thread still hides most of the reconstruction behind it.
        using var ahead = (long)maxRow * height > 1 << 20 && _options.Configuration.MaxDegreeOfParallelism > 1
            ? new ReadAheadStream(inflater)
            : null;
        Stream input = ahead ?? (Stream)inflater;

        var rentA = ArrayPool<byte>.Shared.Rent(maxRow + 1 + PngFilters.Pad);
        var rentB = ArrayPool<byte>.Shared.Rent(maxRow + 1 + PngFilters.Pad);
        var converted = ArrayPool<byte>.Shared.Rent(width * outBpp + PngFilters.Pad);
        try
        {
            var passes = _header.Interlaced ? Adam7 : [(0, 0, 1, 1)];
            foreach (var (px, py, dx, dy) in passes)
            {
                var passWidth = (width - px + dx - 1) / dx;
                var passHeight = (height - py + dy - 1) / dy;
                if (passWidth <= 0 || passHeight <= 0)
                {
                    continue;
                }

                var rowBytes = (int)(((long)passWidth * bitsPerPixel + 7) / 8);
                var previous = rentA.AsSpan(0, rowBytes + 1 + PngFilters.Pad);
                var row = rentB.AsSpan(0, rowBytes + 1 + PngFilters.Pad);
                previous.Clear();

                for (var r = 0; r < passHeight; r++)
                {
                    var y = top + py + r * dy;
                    if (!ReadRow(input, row[..(rowBytes + 1)]))
                    {
                        if (_options.Integrity != DecodeIntegrity.TolerateImageData)
                        {
                            throw new InvalidImageContentException($"The PNG image data ends at row {r} of {passHeight}.");
                        }

                        ClearRest(target, y, top + height, left, width, outBpp, dy == 1);
                        return;
                    }

                    PngFilters.Unfilter(row[0], row.Slice(1, rowBytes), previous[1..], filterBpp);

                    var line = target.GetRow(y);
                    if (dx == 1 && !blend)
                    {
                        ExpandRow(row.Slice(1, rowBytes), line.Slice(left * outBpp, passWidth * outBpp), passWidth);
                    }
                    else
                    {
                        var expanded = converted.AsSpan(0, passWidth * outBpp);
                        ExpandRow(row.Slice(1, rowBytes), expanded, passWidth);
                        if (blend)
                        {
                            for (var i = 0; i < passWidth; i++)
                            {
                                BlendOver(expanded.Slice(i * outBpp, outBpp), line.Slice((left + px + i * dx) * outBpp, outBpp), storage);
                            }
                        }
                        else
                        {
                            Scatter(expanded, line[((left + px) * outBpp)..], passWidth, dx, outBpp);
                        }
                    }

                    var swap = previous;
                    previous = row;
                    row = swap;
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rentA);
            ArrayPool<byte>.Shared.Return(rentB);
            ArrayPool<byte>.Shared.Return(converted);
        }
    }

    /// <summary>Pixel <c>i</c> of <paramref name="pixels"/> to pixel <c>i·step</c> of <paramref name="line"/>.</summary>
    private static void Scatter(ReadOnlySpan<byte> pixels, Span<byte> line, int count, int step, int bpp)
    {
        switch (bpp)
        {
            case 3:
                for (int i = 0, s = 0, d = 0; i < count; i++, s += 3, d += step * 3)
                {
                    line[d + 2] = pixels[s + 2];
                    line[d] = pixels[s];
                    line[d + 1] = pixels[s + 1];
                }

                break;
            case 4:
                Scatter(MemoryMarshal.Cast<byte, uint>(pixels), MemoryMarshal.Cast<byte, uint>(line), count, step);
                break;
            case 8:
                Scatter(MemoryMarshal.Cast<byte, ulong>(pixels), MemoryMarshal.Cast<byte, ulong>(line), count, step);
                break;
            default:
                for (var i = 0; i < count; i++)
                {
                    pixels.Slice(i * bpp, bpp).CopyTo(line[(i * step * bpp)..]);
                }

                break;
        }
    }

    private static void Scatter<T>(ReadOnlySpan<T> pixels, Span<T> line, int count, int step)
        where T : unmanaged
    {
        for (int i = 0, d = 0; i < count; i++, d += step)
        {
            line[d] = pixels[i];
        }
    }

    private const int RowsPerBatch = 32;

    /// <summary>
    /// Inflation on a worker thread, reconstruction on this one. Inflating is the larger share of
    /// the work and inherently sequential; this way the rest of the work hides behind it.
    /// </summary>
    private void DecodePipelined(Stream inflater, int width, int height, PixelBuffer target, int left, int top, int rowBytes, int filterBpp, int outBpp)
    {
        var stride = rowBytes + 1 + PngFilters.Pad;
        using var batches = new System.Collections.Concurrent.BlockingCollection<(byte[] Rows, int Count)>(boundedCapacity: 8);
        var tolerate = _options.Integrity == DecodeIntegrity.TolerateImageData;

        var producer = Task.Run(() =>
        {
            try
            {
                for (var y = 0; y < height; y += RowsPerBatch)
                {
                    var count = Math.Min(RowsPerBatch, height - y);
                    var rows = ArrayPool<byte>.Shared.Rent(count * stride);
                    var read = 0;
                    while (read < count && ReadRow(inflater, rows.AsSpan(read * stride, rowBytes + 1)))
                    {
                        read++;
                    }

                    batches.Add((rows, read));
                    if (read < count)
                    {
                        return;
                    }
                }
            }
            finally
            {
                batches.CompleteAdding();
            }
        });

        var previous = ArrayPool<byte>.Shared.Rent(stride);
        try
        {
            previous.AsSpan(0, stride).Clear();
            var y = 0;
            foreach (var (rows, count) in batches.GetConsumingEnumerable())
            {
                try
                {
                    for (var i = 0; i < count; i++, y++)
                    {
                        var row = rows.AsSpan(i * stride, stride);
                        ReadOnlySpan<byte> above = i == 0
                            ? previous.AsSpan(1, rowBytes + PngFilters.Pad)
                            : rows.AsSpan((i - 1) * stride + 1, rowBytes + PngFilters.Pad);
                        PngFilters.Unfilter(row[0], row.Slice(1, rowBytes), above, filterBpp);
                        ExpandRow(row.Slice(1, rowBytes), target.GetRow(top + y).Slice(left * outBpp, width * outBpp), width);
                    }

                    if (count > 0)
                    {
                        rows.AsSpan((count - 1) * stride, stride).CopyTo(previous);
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(rows);
                }
            }

            producer.GetAwaiter().GetResult();
            if (y < height)
            {
                if (!tolerate)
                {
                    throw new InvalidImageContentException($"The PNG image data ends at row {y} of {height}.");
                }

                ClearRest(target, top + y, top + height, left, width, outBpp, sequential: true);
            }
        }
        finally
        {
            // Drain so the producer is never left blocked on a full queue.
            foreach (var (rows, _) in batches.GetConsumingEnumerable())
            {
                ArrayPool<byte>.Shared.Return(rows);
            }

            producer.Wait();
            ArrayPool<byte>.Shared.Return(previous);
        }
    }

    private static bool ReadRow(Stream inflater, Span<byte> row)
    {
        try
        {
            return inflater.ReadAtLeast(row, row.Length, throwOnEndOfStream: false) == row.Length;
        }
        catch (Exception e) when (Compression.Zlib.IsDamage(e))
        {
            return false;
        }
    }

    private static void ClearRest(PixelBuffer target, int y, int end, int left, int width, int bpp, bool sequential)
    {
        if (!sequential)
        {
            return; // an interlaced pass left blank stays as far as earlier passes filled it
        }

        for (; y < end; y++)
        {
            target.GetRow(y).Slice(left * bpp, width * bpp).Clear();
        }
    }

    /// <summary>Reconstructed raw samples to storage pixels.</summary>
    private void ExpandRow(ReadOnlySpan<byte> raw, Span<byte> output, int width)
    {
        var depth = _header.BitDepth;
        switch (_header.ColorType)
        {
            case 3:
                ExpandIndexed(raw, output, width, depth);
                return;
            case 0 when depth < 8:
                ExpandLowGray(raw, output, width, depth);
                return;
        }

        var channels = _header.Channels;
        if (depth == 16)
        {
            var samples = MemoryMarshal.Cast<byte, ushort>(output);
            var trns = _transparency;
            if (trns is null)
            {
                // Big-endian file samples to native order, vectorised by the runtime.
                BinaryPrimitives.ReverseEndianness(MemoryMarshal.Cast<byte, ushort>(raw[..(width * channels * 2)]), samples[..(width * channels)]);
                return;
            }

            // tRNS on grey or RGB: one exact sample value is transparent; add an alpha channel.
            for (var p = 0; p < width; p++)
            {
                var opaque = false;
                for (var c = 0; c < channels; c++)
                {
                    var v = BinaryPrimitives.ReadUInt16BigEndian(raw[((p * channels + c) * 2)..]);
                    samples[p * (channels + 1) + c] = v;
                    opaque |= trns.Length >= c * 2 + 2 && v != BinaryPrimitives.ReadUInt16BigEndian(trns.AsSpan(c * 2));
                }

                samples[p * (channels + 1) + channels] = opaque ? (ushort)65535 : (ushort)0;
            }

            return;
        }

        if (_transparency is null || _header.ColorType is 4 or 6)
        {
            raw[..(width * channels)].CopyTo(output);
            return;
        }

        var key = _transparency;
        for (var p = 0; p < width; p++)
        {
            var opaque = false;
            for (var c = 0; c < channels; c++)
            {
                var v = raw[p * channels + c];
                output[p * (channels + 1) + c] = v;
                opaque |= key.Length >= c * 2 + 2 && v != BinaryPrimitives.ReadUInt16BigEndian(key.AsSpan(c * 2));
            }

            output[p * (channels + 1) + channels] = opaque ? (byte)255 : (byte)0;
        }
    }

    private void ExpandIndexed(ReadOnlySpan<byte> raw, Span<byte> output, int width, int depth)
    {
        var palette = _palette!;
        var withAlpha = _transparency is not null;
        var bpp = withAlpha ? 4 : 3;
        var perByte = 8 / depth;
        var mask = (1 << depth) - 1;
        for (var x = 0; x < width; x++)
        {
            var index = depth == 8 ? raw[x] : (raw[x / perByte] >> ((perByte - 1 - x % perByte) * depth)) & mask;
            var entry = palette.AsSpan(index * 4, bpp);
            entry.CopyTo(output.Slice(x * bpp, bpp));
        }
    }

    private void ExpandLowGray(ReadOnlySpan<byte> raw, Span<byte> output, int width, int depth)
    {
        var perByte = 8 / depth;
        var mask = (1 << depth) - 1;
        var scale = 255 / mask;
        var key = _transparency is { Length: >= 2 } t ? BinaryPrimitives.ReadUInt16BigEndian(t) : -1;
        var bpp = key >= 0 ? 2 : 1;
        for (var x = 0; x < width; x++)
        {
            var v = (raw[x / perByte] >> ((perByte - 1 - x % perByte) * depth)) & mask;
            output[x * bpp] = (byte)(v * scale);
            if (bpp == 2)
            {
                output[x * 2 + 1] = v == key ? (byte)0 : (byte)255;
            }
        }
    }

    private static void BlendOver(ReadOnlySpan<byte> source, Span<byte> destination, PixelFormat format)
    {
        if (format.Component == ComponentType.U8)
        {
            int a = source[3];
            if (a == 255)
            {
                source.CopyTo(destination);
                return;
            }

            if (a == 0)
            {
                return;
            }

            int da = destination[3];
            var outA = a * 255 + da * (255 - a);
            for (var c = 0; c < 3; c++)
            {
                destination[c] = (byte)((source[c] * a * 255 + destination[c] * da * (255 - a) + outA / 2) / outA);
            }

            destination[3] = (byte)((outA + 127) / 255);
            return;
        }

        var s = MemoryMarshal.Cast<byte, ushort>(source);
        var d = MemoryMarshal.Cast<byte, ushort>(destination);
        double sa = s[3] / 65535.0, dA = d[3] / 65535.0;
        var oa = sa + dA * (1 - sa);
        if (oa <= 0)
        {
            d.Clear();
            return;
        }

        for (var c = 0; c < 3; c++)
        {
            d[c] = (ushort)Math.Round((s[c] * sa + d[c] * dA * (1 - sa)) / oa);
        }

        d[3] = (ushort)Math.Round(oa * 65535);
    }

    /// <summary>
    /// Render every APNG frame onto a canvas following its blend and dispose operations, so each
    /// frame of the result is a full picture.
    /// </summary>
    private void ComposeAnimation(Image image, List<AnimationFrame> frames, bool defaultIsFrame)
    {
        var configuration = _options.Configuration;
        var canvasFormat = _header.BitDepth == 16 ? PixelFormat.Rgba16 : PixelFormat.Rgba8;
        var bpp = canvasFormat.BytesPerPixel;
        var width = _header.Width;
        var height = _header.Height;

        // Work in RGBA throughout; the root frame converts once.
        var rootRgba = image.Format == canvasFormat ? null : image.ConvertTo(canvasFormat);
        PixelBuffer canvas;
        try
        {
            canvas = PixelBuffer.Allocate(configuration.Allocator, width, height, canvasFormat, clear: true);
        }
        catch
        {
            rootRgba?.Dispose();
            throw;
        }

        var outputs = new List<(PixelBuffer Pixels, AnimationFrame Frame)>();
        try
        {
            var limit = Math.Min(frames.Count, _options.MaxFrames);
            for (var f = 0; f < limit; f++)
            {
                var frame = frames[f];
                if (frame.Width <= 0 || frame.Height <= 0 || frame.X < 0 || frame.Y < 0
                    || frame.X + (long)frame.Width > width || frame.Y + (long)frame.Height > height)
                {
                    throw new InvalidImageContentException($"APNG frame {f} lies outside the canvas.");
                }

                var previous = frame.Dispose == 2 ? Snapshot(canvas, frame, bpp) : null;

                if (f == 0 && defaultIsFrame)
                {
                    var source = (rootRgba ?? image).Frames.Root.Pixels;
                    for (var y = 0; y < height; y++)
                    {
                        source.GetRow(y).CopyTo(canvas.GetRow(y));
                    }
                }
                else
                {
                    if (frame.Blend == 0)
                    {
                        ClearRegion(canvas, frame, bpp);
                    }

                    DecodeIntoCanvas(frame, canvas, canvasFormat);
                }

                _budget.Claim(width, height, canvasFormat);
                var copy = canvas.Clone(configuration.Allocator);
                outputs.Add((copy, frame));

                if (frame.Dispose == 1)
                {
                    ClearRegion(canvas, frame, bpp);
                }
                else if (previous is not null)
                {
                    Restore(canvas, frame, bpp, previous);
                }
            }
        }
        catch
        {
            foreach (var (pixels, _) in outputs)
            {
                pixels.Dispose();
            }

            throw;
        }
        finally
        {
            canvas.Dispose();
            rootRgba?.Dispose();
        }

        // The result's frames are the composed ones; the default image goes when it is not part of the animation.
        var frameList = image.Frames;
        var root = frameList.Root;
        root.Pixels.Dispose();
        root.Pixels = outputs[0].Pixels;
        Describe(root.Metadata, outputs[0].Frame, width, height);
        for (var i = 1; i < outputs.Count; i++)
        {
            var metadata = new FrameMetadata();
            Describe(metadata, outputs[i].Frame, width, height);
            frameList.Add(outputs[i].Pixels, metadata);
        }
    }

    /// <summary>The frame's timing, disposal, blending and rectangle, as the file stated them.</summary>
    private static void Describe(FrameMetadata metadata, AnimationFrame frame, int width, int height)
    {
        metadata.Duration = frame.Delay;
        metadata.Disposal = frame.Dispose switch
        {
            1 => FrameDisposal.Background,
            2 => FrameDisposal.Previous,
            _ => FrameDisposal.None,
        };
        metadata.BlendMode = frame.Blend == 1 ? FrameBlendMode.Over : FrameBlendMode.Source;
        metadata.EncodedBounds = frame.X == 0 && frame.Y == 0 && frame.Width == width && frame.Height == height
            ? null
            : new Rectangle(frame.X, frame.Y, frame.Width, frame.Height);
        metadata.SetFormatMetadata(new PngFrameMetadata { DelayNumerator = frame.DelayNumerator, DelayDenominator = frame.DelayDenominator });
    }

    private void DecodeIntoCanvas(AnimationFrame frame, PixelBuffer canvas, PixelFormat canvasFormat)
    {
        // A frame decodes in the file's sample layout; expand into a temporary of the frame's
        // size, convert to the canvas format, then blend or copy into place.
        var storage = StorageFormat();
        using var temporary = PixelBuffer.Allocate(_options.Configuration.Allocator, frame.Width, frame.Height, storage, clear: true);
        DecodeImage(frame.Data, frame.Width, frame.Height, temporary, 0, 0, blend: false);
        var bpp = canvasFormat.BytesPerPixel;
        var row = new byte[frame.Width * bpp];
        for (var y = 0; y < frame.Height; y++)
        {
            Conversion.PixelConverter.Convert(storage, temporary.GetRow(y), canvasFormat, row, frame.Width);
            var line = canvas.GetRow(frame.Y + y);
            for (var x = 0; x < frame.Width; x++)
            {
                var source = row.AsSpan(x * bpp, bpp);
                var destination = line.Slice((frame.X + x) * bpp, bpp);
                if (frame.Blend == 1)
                {
                    BlendOver(source, destination, canvasFormat);
                }
                else
                {
                    source.CopyTo(destination);
                }
            }
        }
    }

    private static byte[] Snapshot(PixelBuffer canvas, AnimationFrame frame, int bpp)
    {
        var bytes = new byte[frame.Width * frame.Height * bpp];
        for (var y = 0; y < frame.Height; y++)
        {
            canvas.GetRow(frame.Y + y).Slice(frame.X * bpp, frame.Width * bpp).CopyTo(bytes.AsSpan(y * frame.Width * bpp));
        }

        return bytes;
    }

    private static void Restore(PixelBuffer canvas, AnimationFrame frame, int bpp, byte[] bytes)
    {
        for (var y = 0; y < frame.Height; y++)
        {
            bytes.AsSpan(y * frame.Width * bpp, frame.Width * bpp).CopyTo(canvas.GetRow(frame.Y + y).Slice(frame.X * bpp));
        }
    }

    private static void ClearRegion(PixelBuffer canvas, AnimationFrame frame, int bpp)
    {
        for (var y = 0; y < frame.Height; y++)
        {
            canvas.GetRow(frame.Y + y).Slice(frame.X * bpp, frame.Width * bpp).Clear();
        }
    }

    /// <summary>The image data of several chunks read as one stream, without copying them together.</summary>
    private sealed class SegmentStream(List<ReadOnlyMemory<byte>> segments) : Stream
    {
        private int _segment;
        private int _offset;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(Span<byte> buffer)
        {
            var total = 0;
            while (total < buffer.Length && _segment < segments.Count)
            {
                var available = segments[_segment].Span[_offset..];
                var n = Math.Min(available.Length, buffer.Length - total);
                available[..n].CopyTo(buffer[total..]);
                total += n;
                _offset += n;
                if (_offset == segments[_segment].Length)
                {
                    _segment++;
                    _offset = 0;
                }
            }

            return total;
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

/// <summary>The IHDR fields.</summary>
internal readonly record struct PngHeader(int Width, int Height, byte BitDepth, byte ColorType, bool Interlaced)
{
    public int Channels => ColorType switch
    {
        0 or 3 => 1,
        2 => 3,
        4 => 2,
        _ => 4,
    };

    public int BitsPerPixel => Channels * BitDepth;

    public static PngHeader Parse(ReadOnlySpan<byte> body)
    {
        if (body.Length < 13)
        {
            throw new InvalidImageContentException("The PNG IHDR chunk is too short.");
        }

        var header = new PngHeader(
            (int)BinaryPrimitives.ReadUInt32BigEndian(body),
            (int)BinaryPrimitives.ReadUInt32BigEndian(body[4..]),
            body[8],
            body[9],
            body[12] == 1);

        var validDepth = header.ColorType switch
        {
            0 => header.BitDepth is 1 or 2 or 4 or 8 or 16,
            3 => header.BitDepth is 1 or 2 or 4 or 8,
            2 or 4 or 6 => header.BitDepth is 8 or 16,
            _ => false,
        };

        if (!validDepth || header.Width <= 0 || header.Height <= 0 || body[10] != 0 || body[11] != 0 || body[12] > 1)
        {
            throw new InvalidImageContentException(
                $"The PNG header is invalid: {header.Width}×{header.Height}, colour type {header.ColorType}, depth {header.BitDepth}.");
        }

        return header;
    }
}

/// <summary>Chunk types as big-endian integers.</summary>
internal static class PngChunk
{
    public const uint Ihdr = 0x49484452, Plte = 0x504C5445, Idat = 0x49444154, Iend = 0x49454E44, Trns = 0x74524E53;
    public const uint Actl = 0x6163544C, Fctl = 0x6663544C, Fdat = 0x66644154;
    public const uint Phys = 0x70485973, Exif = 0x65584966, Iccp = 0x69434350, Itxt = 0x69545874, Text = 0x74455874, Ztxt = 0x7A545874;
    public const uint Gama = 0x67414D41, Chrm = 0x6348524D, Srgb = 0x73524742, Cicp = 0x63494350, Bkgd = 0x624B4744;
}
