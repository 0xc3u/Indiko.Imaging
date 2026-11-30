using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Indiko.Imaging.Memory;

namespace Indiko.Imaging.Formats.Gif;

/// <summary>
/// Decodes GIF87a and GIF89a. Every frame comes out as the whole logical screen, composed the way
/// a viewer shows it: the previous frame's disposal applied, then this frame drawn over it.
/// </summary>
internal sealed class GifDecoder
{
    /// <summary>A palette entry for indices beyond the colour table: opaque black.</summary>
    private const uint Black = 0xFF000000;

    private readonly LoadOptions _options;
    private readonly PixelBudget _budget;
    private readonly ImageMetadata _metadata = new();
    private readonly GifMetadata _gif = new();

    private GifDecoder(LoadOptions options)
    {
        _options = options;
        _budget = new PixelBudget(options);
    }

    /// <summary>What the file says about one image: placement, colours, and where its data is.</summary>
    private sealed class FrameInfo
    {
        public int Left, Top, Width, Height;
        public bool Interlaced;
        public uint[] Palette = null!;
        public int Transparent = -1;
        public int Disposal;
        public int DelayCentiseconds;
        public int MinCodeSize;
        public int LocalEntries;

        /// <summary>Offset of the first sub-block of image data.</summary>
        public int DataStart;

        /// <summary>The sub-blocks end before the file does.</summary>
        public bool DataComplete;
    }

    public static Image Decode(ReadOnlyMemory<byte> data, LoadOptions options) => new GifDecoder(options).Run(data);

    private Image Run(ReadOnlyMemory<byte> data)
    {
        var file = data.Span;
        var strict = _options.Integrity == DecodeIntegrity.Strict;
        if (file.Length < 13)
        {
            throw new InvalidImageContentException("The GIF ends inside its header.");
        }

        var width = BinaryPrimitives.ReadUInt16LittleEndian(file[6..]);
        var height = BinaryPrimitives.ReadUInt16LittleEndian(file[8..]);
        var packed = file[10];
        var offset = 13;
        uint[]? global = null;
        if ((packed & 0x80) != 0)
        {
            global = ReadPalette(file, ref offset, packed & 7);
        }

        _gif.BackgroundColorIndex = file[11];
        _gif.PixelAspectRatio = file[12];
        _metadata.SetFormatMetadata(_gif);

        var frames = ParseBlocks(file, offset, global, strict);
        if (frames.Count == 0)
        {
            throw new InvalidImageContentException("The GIF contains no image.");
        }

        if (global is not null)
        {
            var entries = 2 << (packed & 7);
            _metadata.Palette = ToRgba(global, entries, frames[0].LocalEntries == 0 ? frames[0].Transparent : -1);
            _metadata.BackgroundColor = file[11] < entries ? Unpack(global[file[11]]) : null;
        }

        var local = frames.TrueForAll(f => f.LocalEntries > 0);
        _gif.ColorTableMode = local ? ColorTableMode.Local : ColorTableMode.Global;
        _metadata.ColorTableMode = local ? ColorTableMode.Local : ColorTableMode.Global;

        if (width == 0 || height == 0)
        {
            // The logical screen is meant to enclose every image; size it to the first if it is unstated.
            width = (ushort)Math.Min(ushort.MaxValue, frames[0].Left + frames[0].Width);
            height = (ushort)Math.Min(ushort.MaxValue, frames[0].Top + frames[0].Height);
            if (width == 0 || height == 0)
            {
                throw new InvalidImageContentException("The GIF has an empty logical screen.");
            }
        }

        return Compose(data, frames, width, height);
    }

    private static uint[] ReadPalette(ReadOnlySpan<byte> file, ref int offset, int sizeBits)
    {
        var entries = 2 << sizeBits;
        if (offset + entries * 3 > file.Length)
        {
            throw new InvalidImageContentException("The GIF ends inside a colour table.");
        }

        var palette = new uint[256];
        palette.AsSpan().Fill(Black);
        var table = file.Slice(offset, entries * 3);
        for (var i = 0; i < entries; i++)
        {
            palette[i] = Pack(table[i * 3], table[i * 3 + 1], table[i * 3 + 2]);
        }

        offset += entries * 3;
        return palette;
    }

    private static Rgba8 Unpack(uint packed) => BitConverter.IsLittleEndian
        ? new Rgba8((byte)packed, (byte)(packed >> 8), (byte)(packed >> 16), 255)
        : new Rgba8((byte)(packed >> 24), (byte)(packed >> 16), (byte)(packed >> 8), 255);

    /// <summary>A colour table as RGBA, the transparent index (if any) with alpha 0.</summary>
    private static Rgba8[] ToRgba(uint[] palette, int entries, int transparent)
    {
        var result = new Rgba8[entries];
        for (var i = 0; i < entries; i++)
        {
            result[i] = Unpack(palette[i]);
        }

        if ((uint)transparent < (uint)entries)
        {
            result[transparent] = result[transparent] with { A = 0 };
        }

        return result;
    }

    /// <summary>The frame's timing, disposal, stored rectangle and local table, as the file stated them.</summary>
    private static FrameMetadata Describe(FrameInfo info, int width, int height)
    {
        var metadata = new FrameMetadata
        {
            Duration = TimeSpan.FromMilliseconds(info.DelayCentiseconds * 10.0),
            BlendMode = FrameBlendMode.Over,
            Disposal = info.Disposal switch
            {
                2 => FrameDisposal.Background,
                3 => FrameDisposal.Previous,
                _ => FrameDisposal.None,
            },
            EncodedBounds = info.Left == 0 && info.Top == 0 && info.Width == width && info.Height == height
                ? null
                : new Rectangle(info.Left, info.Top, info.Width, info.Height),
            Palette = info.LocalEntries > 0 ? ToRgba(info.Palette, info.LocalEntries, info.Transparent) : null,
        };
        metadata.SetFormatMetadata(new GifFrameMetadata
        {
            DisposalMethod = (byte)info.Disposal,
            TransparencyIndex = info.Transparent >= 0 ? (byte)info.Transparent : null,
            DelayCentiseconds = (ushort)info.DelayCentiseconds,
            HasLocalColorTable = info.LocalEntries > 0,
            Interlaced = info.Interlaced,
        });
        return metadata;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Pack(byte r, byte g, byte b) => BitConverter.IsLittleEndian
        ? r | ((uint)g << 8) | ((uint)b << 16) | 0xFF000000u
        : ((uint)r << 24) | ((uint)g << 16) | ((uint)b << 8) | 0xFFu;

    /// <summary>Walk the block structure: extensions into metadata, images into frame records.</summary>
    private List<FrameInfo> ParseBlocks(ReadOnlySpan<byte> file, int offset, uint[]? global, bool strict)
    {
        var frames = new List<FrameInfo>();
        var disposal = 0;
        var transparent = -1;
        var delay = 0;
        var maxFrames = Math.Max(1, _options.MaxFrames);
        var tolerateImage = _options.Integrity == DecodeIntegrity.TolerateImageData;

        while (true)
        {
            if (offset >= file.Length)
            {
                if (strict)
                {
                    throw new InvalidImageContentException("The GIF has no trailer.");
                }

                break;
            }

            var block = file[offset++];
            if (block == 0x3B)
            {
                break;
            }

            if (block == 0x21)
            {
                if (offset >= file.Length)
                {
                    if (strict)
                    {
                        throw new InvalidImageContentException("The GIF ends inside an extension.");
                    }

                    break;
                }

                var label = file[offset++];
                var start = offset;
                if (!SkipSubBlocks(file, ref offset))
                {
                    if (strict)
                    {
                        throw new InvalidImageContentException("The GIF ends inside an extension.");
                    }

                    break;
                }

                switch (label)
                {
                    case 0xF9 when file[start] >= 4:
                        var gce = file.Slice(start + 1, 4);
                        disposal = (gce[0] >> 2) & 7;
                        transparent = (gce[0] & 1) != 0 ? gce[3] : -1;
                        delay = BinaryPrimitives.ReadUInt16LittleEndian(gce[1..]);
                        break;
                    case 0xF9:
                        if (strict)
                        {
                            throw new InvalidImageContentException("A GIF graphic control extension is too short.");
                        }

                        break;
                    case 0xFF:
                        ReadApplication(file, start, offset);
                        break;
                    case 0xFE when !_options.SkipMetadata:
                        ReadComment(file, start, offset);
                        break;
                    case 0x01:
                        // A plain text extension is a graphic rendering block: it consumes the control.
                        disposal = 0;
                        transparent = -1;
                        delay = 0;
                        break;
                }

                continue;
            }

            if (block != 0x2C)
            {
                if (strict)
                {
                    throw new InvalidImageContentException($"Unexpected GIF block 0x{block:X2} at offset {offset - 1}.");
                }

                break;
            }

            if (offset + 10 > file.Length)
            {
                if (strict || frames.Count == 0)
                {
                    throw new InvalidImageContentException("The GIF ends inside an image descriptor.");
                }

                break;
            }

            var descriptor = file.Slice(offset, 9);
            var frame = new FrameInfo
            {
                Left = BinaryPrimitives.ReadUInt16LittleEndian(descriptor),
                Top = BinaryPrimitives.ReadUInt16LittleEndian(descriptor[2..]),
                Width = BinaryPrimitives.ReadUInt16LittleEndian(descriptor[4..]),
                Height = BinaryPrimitives.ReadUInt16LittleEndian(descriptor[6..]),
                Interlaced = (descriptor[8] & 0x40) != 0,
                Transparent = transparent,
                Disposal = disposal,
                DelayCentiseconds = delay,
            };
            offset += 9;

            // The frame's own indices are decoded at its declared size, which may exceed the screen.
            if ((long)frame.Width * frame.Height > _options.MaxPixels)
            {
                throw new InvalidImageContentException($"A GIF frame of {frame.Width}×{frame.Height} pixels is larger than LoadOptions.MaxPixels allows.");
            }

            if ((descriptor[8] & 0x80) != 0)
            {
                frame.Palette = ReadPalette(file, ref offset, descriptor[8] & 7);
                frame.LocalEntries = 2 << (descriptor[8] & 7);
            }
            else if (global is not null)
            {
                frame.Palette = global;
            }
            else if (strict)
            {
                throw new InvalidImageContentException("A GIF image has neither a local nor a global colour table.");
            }
            else
            {
                frame.Palette = DefaultPalette;
            }

            if (offset >= file.Length)
            {
                if (strict || frames.Count == 0 && !tolerateImage)
                {
                    throw new InvalidImageContentException("The GIF ends before an image's data.");
                }

                break;
            }

            frame.MinCodeSize = file[offset++];
            if (frame.MinCodeSize is < 1 or > 8)
            {
                throw new InvalidImageContentException($"A GIF image has an LZW minimum code size of {frame.MinCodeSize}.");
            }

            frame.DataStart = offset;
            frame.DataComplete = SkipSubBlocks(file, ref offset);
            frames.Add(frame);
            disposal = 0;
            transparent = -1;
            delay = 0;
            if (frames.Count >= maxFrames || !frame.DataComplete)
            {
                break;
            }
        }

        return frames;
    }

    /// <summary>Grey ramp for an image with no colour table, which a lenient read has to show somehow.</summary>
    private static readonly uint[] DefaultPalette = Enumerable.Range(0, 256).Select(i => Pack((byte)i, (byte)i, (byte)i)).ToArray();

    /// <summary>Skip a sequence of sub-blocks and its terminator. False if the file ends first.</summary>
    private static bool SkipSubBlocks(ReadOnlySpan<byte> file, ref int offset)
    {
        while (offset < file.Length)
        {
            var size = file[offset];
            offset += 1 + size;
            if (size == 0)
            {
                return true;
            }
        }

        offset = file.Length;
        return false;
    }

    /// <summary>A comment extension: its sub-blocks joined, as text.</summary>
    private void ReadComment(ReadOnlySpan<byte> file, int start, int end)
    {
        var text = new List<byte>();
        var p = start;
        while (p < end && file[p] != 0 && text.Count <= _options.MaxAncillaryBytes)
        {
            var size = file[p];
            text.AddRange(file.Slice(p + 1, Math.Min(size, end - p - 1)));
            p += 1 + size;
        }

        _gif.Comments.Add(System.Text.Encoding.Latin1.GetString([.. text]));
    }

    /// <summary>Loop count (NETSCAPE2.0 / ANIMEXTS1.0) and XMP ("XMP DataXMP").</summary>
    private void ReadApplication(ReadOnlySpan<byte> file, int start, int end)
    {
        if (file[start] != 11 || start + 12 > end)
        {
            return;
        }

        var identifier = file.Slice(start + 1, 11);
        var body = start + 12;
        if (identifier.SequenceEqual("NETSCAPE2.0"u8) || identifier.SequenceEqual("ANIMEXTS1.0"u8))
        {
            if (body + 4 <= end && file[body] >= 3 && file[body + 1] == 1)
            {
                // The file counts repetitions after the first showing; 0 is forever.
                var repeats = BinaryPrimitives.ReadUInt16LittleEndian(file[(body + 2)..]);
                _metadata.LoopCount = repeats == 0 ? 0 : repeats + 1;
            }
        }
        else if (identifier.SequenceEqual("XMP DataXMP"u8) && !_options.SkipMetadata)
        {
            // The packet is stored raw: its bytes double as sub-block lengths, and a 258-byte
            // trailer (1, 255, 254, ..., 1, 0, 0) brings any walk back to the terminator.
            var raw = file[body..(end - 1)];
            if (raw.Length >= 257 && raw[^257] == 1 && raw[^256] == 0xFF && raw[^1] == 0)
            {
                raw = raw[..^257];
            }

            if (raw.Length <= _options.MaxAncillaryBytes)
            {
                _metadata.Xmp = raw.ToArray();
            }
        }
    }

    // ---------------------------------------------------------------------------------------------

    /// <summary>Frames decoded in parallel this many at most, and to at most this many index bytes.</summary>
    private const long BatchBytes = 64L * 1024 * 1024;

    private Image Compose(ReadOnlyMemory<byte> data, List<FrameInfo> frames, int width, int height)
    {
        var configuration = _options.Configuration;
        var threads = Math.Max(1, configuration.MaxDegreeOfParallelism);
        var outputs = new List<ImageFrame>(frames.Count);
        PixelBuffer? previous = null;
        FrameInfo? previousInfo = null;
        uint[]? saved = null; // the region under a frame that restores to previous
        try
        {
            for (var batchStart = 0; batchStart < frames.Count;)
            {
                // Decode a batch of frames' indices in parallel; compose them in order.
                var batchEnd = batchStart;
                long bytes = 0;
                while (batchEnd < frames.Count && batchEnd - batchStart < threads * 2
                    && (batchEnd == batchStart || bytes + (long)frames[batchEnd].Width * frames[batchEnd].Height <= BatchBytes))
                {
                    bytes += (long)frames[batchEnd].Width * frames[batchEnd].Height;
                    batchEnd++;
                }

                var count = batchEnd - batchStart;
                if (count == 1 && threads > 1 && (long)frames[batchStart].Width * frames[batchStart].Height >= 256 * 1024)
                {
                    var info = frames[batchStart];
                    var output = DecodePipelined(data, previous, previousInfo, ref saved, info, outputs, batchStart, width, height);
                    previous = output;
                    previousInfo = info;
                    batchStart = batchEnd;
                    continue;
                }

                var indices = new byte[count][];
                var written = new int[count];
                var statuses = new LzwStatus[count];
                try
                {
                    var first = batchStart;
                    void DecodeOne(int i)
                    {
                        var info = frames[first + i];
                        var pixels = info.Width * info.Height;
                        indices[i] = ArrayPool<byte>.Shared.Rent(pixels + GifLzw.DecodeSlack);
                        statuses[i] = DecodeIndices(data.Span, info, indices[i], pixels, out written[i]);
                    }

                    if (count > 1 && threads > 1)
                    {
                        Parallel.For(0, count, new ParallelOptions { MaxDegreeOfParallelism = threads }, DecodeOne);
                    }
                    else
                    {
                        for (var i = 0; i < count; i++)
                        {
                            DecodeOne(i);
                        }
                    }

                    for (var i = 0; i < count; i++)
                    {
                        var info = frames[batchStart + i];
                        CheckStatus(statuses[i], info, written[i], batchStart + i);
                        var available = written[i];
                        var output = DrawFrame(previous, previousInfo, ref saved, info, indices[i], _ => available, parallel: true, width, height);
                        outputs.Add(new ImageFrame(output, Describe(info, width, height)));
                        previous = output;
                        previousInfo = info;
                    }
                }
                finally
                {
                    foreach (var buffer in indices)
                    {
                        if (buffer is not null)
                        {
                            ArrayPool<byte>.Shared.Return(buffer);
                        }
                    }
                }

                batchStart = batchEnd;
            }
        }
        catch
        {
            foreach (var frame in outputs)
            {
                frame.Dispose();
            }

            throw;
        }

        return new Image(configuration, outputs, _metadata);
    }

    /// <summary>
    /// One large frame: LZW on a worker, which is the sequential part, while this thread turns the
    /// rows into pixels as soon as their indices are final.
    /// </summary>
    private PixelBuffer DecodePipelined(ReadOnlyMemory<byte> data, PixelBuffer? previous, FrameInfo? previousInfo, ref uint[]? saved, FrameInfo info, List<ImageFrame> outputs, int index, int width, int height)
    {
        var pixels = info.Width * info.Height;
        var indices = ArrayPool<byte>.Shared.Rent(pixels + GifLzw.DecodeSlack);

        // [0]: indices final so far; [16]: 1 once done, a cache line away; [32]: the final count.
        var progress = new int[33];
        var status = LzwStatus.Complete;
        var worker = Task.Run(() =>
        {
            try
            {
                status = DecodeIndices(data.Span, info, indices, pixels, out var written, progress);
                progress[32] = written;
            }
            finally
            {
                Volatile.Write(ref progress[16], 1);
            }
        });

        try
        {
            int Wait(int needed)
            {
                var spin = default(SpinWait);
                while (true)
                {
                    if (Volatile.Read(ref progress[16]) != 0)
                    {
                        return progress[32];
                    }

                    var now = Volatile.Read(ref progress[0]);
                    if (now >= needed)
                    {
                        return now;
                    }

                    spin.SpinOnce(sleep1Threshold: -1);
                }
            }

            var output = DrawFrame(previous, previousInfo, ref saved, info, indices, Wait, parallel: false, width, height);
            outputs.Add(new ImageFrame(output, Describe(info, width, height)));
            worker.GetAwaiter().GetResult();
            CheckStatus(status, info, progress[32], index);
            return output;
        }
        finally
        {
            worker.Wait();
            ArrayPool<byte>.Shared.Return(indices);
        }
    }

    private void CheckStatus(LzwStatus status, FrameInfo info, int written, int index)
    {
        var pixels = info.Width * info.Height;
        if (written >= pixels || _options.Integrity == DecodeIntegrity.TolerateImageData)
        {
            return;
        }

        throw new InvalidImageContentException(status == LzwStatus.InvalidCode
            ? $"GIF frame {index} has an invalid LZW code after {written} of {pixels} pixels."
            : $"GIF frame {index} ends after {written} of {pixels} pixels.");
    }

    /// <summary>Gather the frame's sub-blocks into one run and decode the LZW stream.</summary>
    private static LzwStatus DecodeIndices(ReadOnlySpan<byte> file, FrameInfo info, byte[] indices, int pixels, out int written, int[]? progress = null)
    {
        // The payload is at most the sub-block bytes; collect it with the length bytes removed.
        var offset = info.DataStart;
        var limit = file.Length;
        var scan = offset;
        var total = 0;
        while (scan < limit && file[scan] != 0)
        {
            total += file[scan];
            scan += 1 + file[scan];
        }

        var data = ArrayPool<byte>.Shared.Rent(total + 8);
        try
        {
            var length = 0;
            while (offset < limit && file[offset] != 0)
            {
                var size = Math.Min(file[offset], limit - offset - 1);
                file.Slice(offset + 1, size).CopyTo(data.AsSpan(length));
                length += size;
                offset += 1 + file[offset];
            }

            data.AsSpan(length, 8).Clear();
            return GifLzw.Decode(data, length, info.MinCodeSize, indices, pixels, out written, progress);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(data);
        }
    }

    /// <summary>
    /// The next composed frame: the previous one with its disposal applied, this frame drawn over
    /// it. Rows are independent, so large frames are composed in parallel bands when
    /// <paramref name="parallel"/>. <paramref name="available"/> says how many indices are final,
    /// given how many a row needs; it may wait for them.
    /// </summary>
    private PixelBuffer DrawFrame(PixelBuffer? previous, FrameInfo? previousInfo, ref uint[]? saved, FrameInfo info, byte[] indices, Func<int, int> available, bool parallel, int width, int height)
    {
        // The frame's part of the canvas.
        var x0 = Math.Min(info.Left, width);
        var y0 = Math.Min(info.Top, height);
        var x1 = Math.Min(info.Left + info.Width, width);
        var y1 = Math.Min(info.Top + info.Height, height);

        // A first frame that covers the screen opaquely is not cleared first; what it leaves
        // undrawn (damaged data) is cleared row by row instead.
        var covers = previous is null && x0 == 0 && y0 == 0 && x1 == width && y1 == height && info.Transparent < 0;
        var output = _budget.Allocate(width, height, PixelFormat.Rgba8, clear: previous is null && !covers);

        // The previous frame's disposal, as a rectangle to clear or restore.
        int px0 = 0, py0 = 0, px1 = 0, py1 = 0, pw = 0;
        var previousDisposal = previousInfo?.Disposal ?? 0;
        if (previousInfo is not null)
        {
            px0 = Math.Min(previousInfo.Left, width);
            py0 = Math.Min(previousInfo.Top, height);
            px1 = Math.Min(previousInfo.Left + previousInfo.Width, width);
            py1 = Math.Min(previousInfo.Top + previousInfo.Height, height);
            pw = px1 - px0;
        }

        var restore = previousDisposal == 3 ? saved : null;
        var save = info.Disposal == 3 ? new uint[Math.Max(0, (x1 - x0) * (y1 - y0))] : null;

        var palette = info.Palette;
        var transparent = info.Transparent;
        var frameWidth = info.Width;
        var rowMap = info.Interlaced ? InterlaceRows(info.Height) : null;
        var bytesPerRow = (long)width * 4;

        void Rows(int from, int to)
        {
            for (var y = from; y < to; y++)
            {
                var row = MemoryMarshal.Cast<byte, uint>(output.GetRow(y));
                if (previous is not null)
                {
                    MemoryMarshal.Cast<byte, uint>(previous.GetRow(y)).CopyTo(row);
                    if (y >= py0 && y < py1 && pw > 0)
                    {
                        if (previousDisposal == 2)
                        {
                            row.Slice(px0, pw).Clear();
                        }
                        else if (restore is not null)
                        {
                            restore.AsSpan((y - py0) * pw, pw).CopyTo(row.Slice(px0, pw));
                        }
                    }
                }

                if (y < y0 || y >= y1 || x1 <= x0)
                {
                    continue;
                }

                if (save is not null)
                {
                    row[x0..x1].CopyTo(save.AsSpan((y - y0) * (x1 - x0), x1 - x0));
                }

                var sourceRow = rowMap is null ? y - info.Top : rowMap[y - info.Top];
                var start = sourceRow * frameWidth;
                var count = Math.Clamp(available(start + x1 - x0) - start, 0, x1 - x0);
                if (count > 0)
                {
                    Draw(indices.AsSpan(start, count), row.Slice(x0, count), palette, transparent);
                }

                if (covers && count < x1 - x0)
                {
                    row[(x0 + count)..x1].Clear();
                }
            }
        }

        if (parallel)
        {
            new Processing.PassContext(_options.Configuration).ForBands(height, bytesPerRow, Rows);
        }
        else
        {
            Rows(0, height);
        }

        saved = save;
        return output;
    }

    /// <summary>Palette lookup into the row; the transparent index leaves the canvas as it is.</summary>
    private static void Draw(ReadOnlySpan<byte> indices, Span<uint> row, uint[] palette, int transparent)
    {
        ref var p = ref MemoryMarshal.GetArrayDataReference(palette);
        ref var s = ref MemoryMarshal.GetReference(indices);
        ref var d = ref MemoryMarshal.GetReference(row);
        var n = indices.Length;
        if (transparent < 0)
        {
            var i = 0;
            for (; i + 4 <= n; i += 4)
            {
                Unsafe.Add(ref d, i) = Unsafe.Add(ref p, Unsafe.Add(ref s, i));
                Unsafe.Add(ref d, i + 1) = Unsafe.Add(ref p, Unsafe.Add(ref s, i + 1));
                Unsafe.Add(ref d, i + 2) = Unsafe.Add(ref p, Unsafe.Add(ref s, i + 2));
                Unsafe.Add(ref d, i + 3) = Unsafe.Add(ref p, Unsafe.Add(ref s, i + 3));
            }

            for (; i < n; i++)
            {
                Unsafe.Add(ref d, i) = Unsafe.Add(ref p, Unsafe.Add(ref s, i));
            }

            return;
        }

        for (var i = 0; i < n; i++)
        {
            int index = Unsafe.Add(ref s, i);
            if (index != transparent)
            {
                Unsafe.Add(ref d, i) = Unsafe.Add(ref p, index);
            }
        }
    }

    /// <summary>For each image row, the row of the stream that holds it (GIF89a appendix E).</summary>
    private static int[] InterlaceRows(int height)
    {
        var map = new int[height];
        var stream = 0;
        foreach (var (start, step) in new[] { (0, 8), (4, 8), (2, 4), (1, 2) })
        {
            for (var y = start; y < height; y += step)
            {
                map[y] = stream++;
            }
        }

        return map;
    }
}
