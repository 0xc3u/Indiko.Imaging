using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Indiko.Imaging.Memory;

namespace Indiko.Imaging.Formats.Exr;

/// <summary>
/// Which channels of a file become which channels of the image, and in what storage.
/// </summary>
/// <remarks>
/// <para>
/// R, G and B make an RGB image, with A an RGBA one; Y alone a grey image, with A grey and
/// alpha; A alone an alpha image; a file of one channel of any other name a grey image. Every
/// other channel is ignored. Luminance/chroma files (Y with RY and BY) are refused rather than
/// shown as grey, which would silently lose their colour.
/// </para>
/// <para>
/// Storage is half float when every channel used is half, otherwise 32-bit float; a uint
/// channel's integer values are stored as they are, not scaled. OpenEXR colour is
/// premultiplied by alpha, so images with alpha are decoded as premultiplied storage.
/// </para>
/// </remarks>
internal sealed class ExrLayout
{
    private ExrLayout(PixelFormat format, int[] slots)
    {
        Format = format;
        Slots = slots;
    }

    public PixelFormat Format { get; }

    /// <summary>For each file channel, its index in the image's pixel, or -1 if it is ignored.</summary>
    public int[] Slots { get; }

    /// <summary>Whether some channel of the image has no source in the file and stays zero.</summary>
    public bool HasMissingChannels { get; private init; }

    public static ExrLayout Plan(ExrHeader header)
    {
        var channels = header.Channels;
        int Find(string name) => Array.FindIndex(channels, c => c.Name == name);
        int r = Find("R"), g = Find("G"), b = Find("B"), a = Find("A"), y = Find("Y");
        var slots = new int[channels.Length];
        Array.Fill(slots, -1);
        ColorModel model;
        var missing = false;
        if (r >= 0 || g >= 0 || b >= 0)
        {
            model = a >= 0 ? ColorModel.Rgba : ColorModel.Rgb;
            Assign(r, 0);
            Assign(g, 1);
            Assign(b, 2);
            Assign(a, 3);
            missing = r < 0 || g < 0 || b < 0;
        }
        else if (y >= 0)
        {
            if (Find("RY") >= 0 || Find("BY") >= 0)
            {
                throw new ImageFormatNotSupportedException("OpenEXR luminance/chroma images (Y, RY, BY) are not supported.");
            }

            model = a >= 0 ? ColorModel.GrayAlpha : ColorModel.Gray;
            Assign(y, 0);
            Assign(a, 1);
        }
        else if (a >= 0)
        {
            model = ColorModel.Alpha;
            Assign(a, 0);
        }
        else if (channels.Length == 1)
        {
            model = ColorModel.Gray;
            Assign(0, 0);
        }
        else
        {
            throw new ImageFormatNotSupportedException(
                $"The OpenEXR channels ({string.Join(", ", channels.Select(c => c.Name))}) include no R, G, B, Y or A.");
        }

        var half = true;
        for (var i = 0; i < channels.Length; i++)
        {
            if (slots[i] < 0)
            {
                continue;
            }

            if (channels[i].XSampling != 1 || channels[i].YSampling != 1)
            {
                throw new ImageFormatNotSupportedException($"The OpenEXR channel '{channels[i].Name}' is subsampled, which is supported only for ignored channels.");
            }

            half &= channels[i].Type == ExrPixelType.Half;
        }

        var hasAlpha = model is ColorModel.Rgba or ColorModel.GrayAlpha;
        var format = new PixelFormat(model, half ? ComponentType.F16 : ComponentType.F32, premultiplied: hasAlpha);
        return new ExrLayout(format, slots) { HasMissingChannels = missing };

        void Assign(int channel, int slot)
        {
            if (channel >= 0)
            {
                slots[channel] = slot;
            }
        }
    }
}

/// <summary>Decodes single-part scanline OpenEXR images (the OpenEXR file layout).</summary>
/// <remarks>
/// Chunks are independent: they are decompressed in parallel, each straight into the rows of the
/// image it covers. The image covers the display window; data outside it is dropped, and display
/// pixels the data window does not reach are zero.
/// </remarks>
internal static class ExrDecoder
{
    public static ExrMetadata MetadataOf(ExrHeader header) => new()
    {
        Compression = header.Compression,
        LineOrder = header.LineOrder,
        DataWindow = new Rectangle(header.DataXMin, header.DataYMin, header.DataWidth, header.DataHeight),
        DisplayWindow = new Rectangle(header.DisplayXMin, header.DisplayYMin, header.DisplayWidth, header.DisplayHeight),
        PixelAspectRatio = header.PixelAspectRatio,
        Chromaticities = header.Chromaticities,
        WhiteLuminance = header.WhiteLuminance,
        Channels = [.. header.Channels.Select(c => (c.Name, c.Type))],
    };

    /// <summary>The pixel aspect ratio as a resolution, if pixels are not square.</summary>
    public static void ApplyAspect(ExrHeader header, ImageMetadata metadata)
    {
        var aspect = header.PixelAspectRatio;
        if (float.IsFinite(aspect) && aspect > 0 && aspect != 1)
        {
            // Wide pixels are fewer per unit of width: the vertical density is the larger.
            metadata.Resolution = new Resolution(1, aspect, ResolutionUnit.AspectRatio);
        }
    }

    public static Image Decode(ImageSource source, LoadOptions options, ImageFormat format)
    {
        var header = ExrHeader.Read(source);
        if (header.Compression is ExrCompression.Piz or ExrCompression.Dwaa or ExrCompression.Dwab)
        {
            throw new ImageFormatNotSupportedException($"OpenEXR {header.Compression.ToString().ToUpperInvariant()} compression is not supported.");
        }

        var layout = ExrLayout.Plan(header);

        // Decoding works on whole lines of the data window, which may be far larger than the
        // display window the result has: it is held to the limit too.
        new PixelBudget(options).Claim((long)header.DataXMax - header.DataXMin + 1, (long)header.DataYMax - header.DataYMin + 1, layout.Format);

        var width = header.DisplayWidth;
        var height = header.DisplayHeight;
        var maxLine = 0L;
        foreach (var c in header.Channels)
        {
            maxLine += (long)header.SamplesInRow(c) * c.Size;
        }

        var linesPerChunk = header.LinesPerChunkOfFile;
        if (maxLine * linesPerChunk > int.MaxValue / 4)
        {
            throw new ImageFormatNotSupportedException("The OpenEXR chunks are too large to decode.");
        }

        var data = source.GetAllMemory();
        var tolerant = options.Integrity == DecodeIntegrity.TolerateImageData;
        var offsets = ReadOffsets(data.Span, header, tolerant);

        var covers = header.DataXMin <= header.DisplayXMin && header.DataXMax >= header.DisplayXMax
            && header.DataYMin <= header.DisplayYMin && header.DataYMax >= header.DisplayYMax;
        var clear = !covers || layout.HasMissingChannels || tolerant;
        var configuration = options.Configuration;
        var pixels = PixelBudget.AllocateSingle(options, width, height, layout.Format, clear);
        try
        {
            var context = new Context(header, layout, pixels, data, offsets, (int)maxLine);
            var chunks = offsets.Length;
            var threads = configuration.MaxDegreeOfParallelism;
            if (threads <= 1 || chunks < 2 || maxLine * header.DataHeight < 256 * 1024)
            {
                context.Run(0, chunks, stopOnError: !tolerant);
            }
            else
            {
                var bands = Math.Min(chunks, threads * 2);
                var perBand = (chunks + bands - 1) / bands;
                bands = (chunks + perBand - 1) / perBand;
                Parallel.For(0, bands, new ParallelOptions { MaxDegreeOfParallelism = threads }, band =>
                {
                    var start = band * perBand;
                    context.Run(start, Math.Min(chunks, start + perBand), stopOnError: !tolerant);
                });
            }

            if (!tolerant && context.Error is { } error)
            {
                throw new InvalidImageContentException(error);
            }
        }
        catch
        {
            pixels.Dispose();
            throw;
        }

        var metadata = new ImageMetadata { SourceFormat = format };
        if (!options.SkipMetadata)
        {
            ApplyAspect(header, metadata);
            metadata.SetFormatMetadata(MetadataOf(header));
        }

        return new Image(configuration, [new ImageFrame(pixels)], metadata);
    }

    /// <summary>
    /// The line offset table. Entries that point nowhere are an error, or, when damaged data is
    /// tolerated, rebuilt by walking the chunks that follow the table.
    /// </summary>
    private static long[] ReadOffsets(ReadOnlySpan<byte> data, ExrHeader header, bool tolerant)
    {
        var count = header.ChunkCount;
        if (header.TableOffset + 8L * count > data.Length && !tolerant || 8L * count > data.Length)
        {
            throw new InvalidImageContentException($"The OpenEXR file is too short for its {count} chunks.");
        }

        var tableEnd = header.TableOffset + 8L * count;
        var offsets = new long[count];
        var broken = false;
        for (var i = 0; i < count; i++)
        {
            var at = header.TableOffset + 8L * i;
            var offset = at + 8 <= data.Length ? (long)BinaryPrimitives.ReadUInt64LittleEndian(data[(int)at..]) : -1;
            if (offset < tableEnd || offset > data.Length - 8)
            {
                if (!tolerant)
                {
                    throw new InvalidImageContentException($"The OpenEXR line offset table entry {i} of {count} is invalid.");
                }

                offset = -1;
                broken = true;
            }

            offsets[i] = offset;
        }

        if (broken)
        {
            // Chunks carry their own y: walk them in file order and put each where it belongs.
            var position = tableEnd;
            var lines = header.LinesPerChunkOfFile;
            while (position >= 0 && position <= data.Length - 8)
            {
                var y = BinaryPrimitives.ReadInt32LittleEndian(data[(int)position..]);
                var size = BinaryPrimitives.ReadInt32LittleEndian(data[(int)(position + 4)..]);
                var index = ((long)y - header.DataYMin) / lines;
                if (size < 0 || y < header.DataYMin || ((long)y - header.DataYMin) % lines != 0 || index >= count)
                {
                    break;
                }

                if (offsets[index] < 0)
                {
                    offsets[index] = position;
                }

                position += 8L + size;
            }
        }

        return offsets;
    }

    private sealed class Context(ExrHeader header, ExrLayout layout, PixelBuffer pixels, ReadOnlyMemory<byte> data, long[] offsets, int maxLine)
    {
        /// <summary>The largest chunk buffer taken from the shared pool.</summary>
        private const int PoolLimit = 1 << 20;

        private readonly int _channels = layout.Format.Channels;
        private readonly bool _half = layout.Format.Component == ComponentType.F16;
        private readonly int _first = Math.Max(header.DataXMin, header.DisplayXMin);
        private readonly int _last = Math.Min(header.DataXMax, header.DisplayXMax);
        private string? _error;

        public string? Error => _error;

        public void Run(int start, int end, bool stopOnError)
        {
            // A chunk holds at most as many lines as the data window has. Buffers past the pooling
            // limit are allocated for this decode alone: the pool would round them up to a power
            // of two and keep them after the decode.
            var lines = (int)Math.Min(header.LinesPerChunkOfFile, (long)header.DataYMax - header.DataYMin + 1);
            var compressed = header.Compression != ExrCompression.None;
            var chunkBytes = (long)maxLine * lines;
            if (chunkBytes > Array.MaxLength)
            {
                throw new InvalidImageContentException($"An OpenEXR chunk of {lines} lines would hold {chunkBytes:N0} bytes.");
            }

            var bytes = (int)Math.Max(1, chunkBytes);
            var pooled = bytes <= PoolLimit;
            var standard = !compressed ? null : pooled ? ArrayPool<byte>.Shared.Rent(bytes) : GC.AllocateUninitializedArray<byte>(bytes);
            var scratch = !compressed ? null : pooled ? ArrayPool<byte>.Shared.Rent(bytes) : GC.AllocateUninitializedArray<byte>(bytes);
            try
            {
                for (var i = start; i < end; i++)
                {
                    if (stopOnError && _error is not null)
                    {
                        return;
                    }

                    if (DecodeChunk(i, standard, scratch) is { } error)
                    {
                        Interlocked.CompareExchange(ref _error, error, null);
                    }
                }
            }
            finally
            {
                if (standard is not null && pooled)
                {
                    ArrayPool<byte>.Shared.Return(standard);
                    ArrayPool<byte>.Shared.Return(scratch!);
                }
            }
        }

        private string? DecodeChunk(int index, byte[]? standard, byte[]? scratch)
        {
            var offset = offsets[index];
            if (offset < 0)
            {
                return $"OpenEXR chunk {index} is missing.";
            }

            var file = data.Span;
            var y0 = BinaryPrimitives.ReadInt32LittleEndian(file[(int)offset..]);
            var size = BinaryPrimitives.ReadInt32LittleEndian(file[(int)(offset + 4)..]);
            var lines = header.LinesPerChunkOfFile;
            var expected = header.DataYMin + (long)index * lines;
            if (y0 != expected || size < 0)
            {
                return $"OpenEXR chunk {index} starts at line {y0}, not {expected}, or has a negative size.";
            }

            var y1 = (int)Math.Min((long)y0 + lines - 1, header.DataYMax);
            var raw = 0;
            for (var y = y0; y <= y1; y++)
            {
                raw += header.LineBytes(y);
            }

            var start = (int)offset + 8;
            var available = (int)Math.Min(size, file.Length - start);
            var truncated = available < size;
            var chunk = data.Slice(start, available);

            // A chunk that would not get smaller is stored uncompressed, whatever the compression.
            if (header.Compression == ExrCompression.None || size == raw)
            {
                if (size < raw && !truncated)
                {
                    return $"OpenEXR chunk {index} holds {size} bytes, not {raw}.";
                }

                Scatter(chunk.Span, y0, y1);
                return truncated ? $"OpenEXR chunk {index} ends early." : null;
            }

            if (truncated)
            {
                return $"OpenEXR chunk {index} ends early.";
            }

            var output = standard.AsSpan(0, raw);
            var ok = true;
            switch (header.Compression)
            {
                case ExrCompression.Zips or ExrCompression.Zip:
                {
                    var tmp = scratch.AsSpan(0, raw);
                    ok = ExrCodecs.Inflate(chunk, tmp) == raw;
                    if (ok)
                    {
                        ExrCodecs.Unpredict(tmp);
                        ExrCodecs.Interleave(tmp, output);
                    }

                    break;
                }

                case ExrCompression.Rle:
                {
                    var tmp = scratch.AsSpan(0, raw);
                    ok = ExrCodecs.RleDecode(chunk.Span, tmp) == raw;
                    if (ok)
                    {
                        ExrCodecs.Unpredict(tmp);
                        ExrCodecs.Interleave(tmp, output);
                    }

                    break;
                }

                case ExrCompression.Pxr24:
                {
                    var tmp = scratch.AsSpan(0, ExrCodecs.Pxr24Size(header, y0, y1));
                    ok = ExrCodecs.Inflate(chunk, tmp) == tmp.Length && ExrCodecs.Pxr24(header, y0, y1, tmp, output);
                    break;
                }

                case ExrCompression.B44 or ExrCompression.B44A:
                    ok = ExrCodecs.B44(header, y0, y1, chunk.Span, output, scratch.AsSpan(0, ExrCodecs.B44PlaneSize(header, y0, y1)));
                    break;
            }

            if (!ok)
            {
                return $"OpenEXR chunk {index} is damaged.";
            }

            Scatter(output, y0, y1);
            return null;
        }

        /// <summary>Lines [y0, y1] of the standard layout into the image, as far as whole lines are present.</summary>
        private void Scatter(ReadOnlySpan<byte> source, int y0, int y1)
        {
            var channels = header.Channels;
            var slots = layout.Slots;
            var position = 0;
            var count = _last - _first + 1;
            var skip = _first - header.DataXMin;
            var at = _first - header.DisplayXMin;
            for (var y = y0; y <= y1; y++)
            {
                var lineBytes = header.LineBytes(y);
                if (position + lineBytes > source.Length)
                {
                    return;
                }

                var row = y - header.DisplayYMin;
                if (row >= 0 && row < pixels.Height && count > 0)
                {
                    var destination = pixels.GetRow(row);
                    var p = position;
                    for (var ci = 0; ci < channels.Length; ci++)
                    {
                        var c = channels[ci];
                        if (ExrHeader.FloorMod(y, c.YSampling) != 0)
                        {
                            continue;
                        }

                        var bytes = header.SamplesInRow(c) * c.Size;
                        if (slots[ci] >= 0)
                        {
                            var line = source.Slice(p + skip * c.Size, count * c.Size);
                            Place(line, c.Type, destination, at, slots[ci], count);
                        }

                        p += bytes;
                    }
                }

                position += lineBytes;
            }
        }

        private void Place(ReadOnlySpan<byte> line, ExrPixelType type, Span<byte> row, int at, int slot, int count)
        {
            var stride = _channels;
            if (_half)
            {
                var source = MemoryMarshal.Cast<byte, ushort>(line);
                ref var d = ref Unsafe.Add(ref MemoryMarshal.GetReference(MemoryMarshal.Cast<byte, ushort>(row)), at * stride + slot);
                for (var x = 0; x < count; x++)
                {
                    Unsafe.Add(ref d, x * stride) = source[x];
                }

                return;
            }

            ref var f = ref Unsafe.Add(ref MemoryMarshal.GetReference(MemoryMarshal.Cast<byte, float>(row)), at * stride + slot);
            switch (type)
            {
                case ExrPixelType.Half:
                {
                    var source = MemoryMarshal.Cast<byte, Half>(line);
                    for (var x = 0; x < count; x++)
                    {
                        Unsafe.Add(ref f, x * stride) = (float)source[x];
                    }

                    break;
                }

                case ExrPixelType.SingleFloat:
                {
                    var source = MemoryMarshal.Cast<byte, float>(line);
                    for (var x = 0; x < count; x++)
                    {
                        Unsafe.Add(ref f, x * stride) = source[x];
                    }

                    break;
                }

                default:
                {
                    var source = MemoryMarshal.Cast<byte, uint>(line);
                    for (var x = 0; x < count; x++)
                    {
                        Unsafe.Add(ref f, x * stride) = source[x];
                    }

                    break;
                }
            }
        }
    }
}
