using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using Indiko.Imaging.Memory;

namespace Indiko.Imaging.Formats.Qoi;

/// <summary>Constants and helpers of the QOI specification 1.0 (qoiformat.org).</summary>
internal static class Qoi
{
    public const int HeaderSize = 14;

    public const byte OpIndex = 0x00;
    public const byte OpDiff = 0x40;
    public const byte OpLuma = 0x80;
    public const byte OpRun = 0xC0;
    public const byte OpRgb = 0xFE;
    public const byte OpRgba = 0xFF;

    /// <summary>Seven zero bytes and a one.</summary>
    public static ReadOnlySpan<byte> EndMarker => [0, 0, 0, 0, 0, 0, 0, 1];

    /// <summary>
    /// (r × 3 + g × 5 + b × 7 + a × 11) mod 64 for a pixel held as R, G, B, A in memory order
    /// (a little-endian word). The four bytes are spread into 16-bit lanes and one
    /// multiplication sums the weighted lanes into the top lane; no lane can carry into another.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Hash(uint px)
    {
        var lanes = (px & 0x00FF00FFu) | ((ulong)(px & 0xFF00FF00u) << 24);
        return (int)((lanes * 0x0003_0007_0005_000BUL) >> 48) & 63;
    }

    /// <summary>Byte-wise addition modulo 256, without carries between bytes.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint AddBytes(uint x, uint y) => ((x & 0x7F7F7F7Fu) + (y & 0x7F7F7F7Fu)) ^ ((x ^ y) & 0x80808080u);
}

/// <summary>Decodes QOI (the QOI specification 1.0).</summary>
internal static class QoiDecoder
{
    /// <summary>The byte-wise deltas of every QOI_OP_DIFF, indexed by its low six bits.</summary>
    private static readonly uint[] DiffDeltas = BuildDiffDeltas();

    public static Image Decode(ImageSource source, LoadOptions options, ImageFormat format)
    {
        var data = source.GetAllMemory().Span;
        if (data.Length < Qoi.HeaderSize)
        {
            throw new InvalidImageContentException("The QOI header is incomplete.");
        }

        var width = BinaryPrimitives.ReadUInt32BigEndian(data[4..]);
        var height = BinaryPrimitives.ReadUInt32BigEndian(data[8..]);
        var channels = data[12];
        if (width == 0 || height == 0 || width > int.MaxValue || height > int.MaxValue || channels is not (3 or 4) || data[13] > 1)
        {
            throw new InvalidImageContentException($"The QOI header ({width}×{height}, {channels} channels, colour space {data[13]}) is invalid.");
        }

        // The pixel data ends where the end marker begins. A stream without one is damaged; the
        // pixels can still be read as far as they go when damage to non-pixel data is tolerated.
        var integrity = options.Integrity;
        var marked = data.Length >= Qoi.HeaderSize + Qoi.EndMarker.Length && data[^Qoi.EndMarker.Length..].SequenceEqual(Qoi.EndMarker);
        if (!marked && integrity == DecodeIntegrity.Strict)
        {
            throw new InvalidImageContentException("The QOI stream does not end with the end marker.");
        }

        var limit = marked ? data.Length - Qoi.EndMarker.Length : data.Length;
        var configuration = options.Configuration;
        var rgba = channels == 4;
        var storage = rgba ? PixelFormat.Rgba8 : PixelFormat.Rgb8;
        new PixelBudget(options).Claim(width, height, storage);

        // One byte of QOI holds at most 62 pixels (a run): data that cannot fill the image is
        // known to be short before anything is allocated.
        if ((long)width * height > 62L * Math.Max(0, limit - Qoi.HeaderSize) && integrity != DecodeIntegrity.TolerateImageData)
        {
            throw new InvalidImageContentException($"The QOI data cannot hold {width}×{height} pixels.");
        }

        var pixels = PixelBuffer.Allocate(configuration.Allocator, (int)width, (int)height, storage, clear: false, configuration.PreferContiguousBuffers);
        try
        {
            var rows = rgba
                ? Run<Rgba>(data[..limit], pixels)
                : Run<Rgb>(data[..limit], pixels);
            if (rows < pixels.Height && integrity != DecodeIntegrity.TolerateImageData)
            {
                throw new InvalidImageContentException($"The QOI data ends in row {rows} of {pixels.Height}.");
            }
        }
        catch
        {
            pixels.Dispose();
            throw;
        }

        var metadata = new ImageMetadata { SourceFormat = format };
        metadata.SetFormatMetadata(new QoiMetadata { Channels = rgba ? QoiChannels.Rgba : QoiChannels.Rgb, ColorSpace = (QoiColorSpace)data[13] });
        return new Image(configuration, [new ImageFrame(pixels)], metadata);
    }

    /// <summary>Decode every pixel. Returns the number of complete rows; the rest are blank.</summary>
    /// <remarks>
    /// Ops are tested in the order photographs use them: LUMA far most often, then RGB, DIFF and
    /// INDEX. Bounds are checked per op only within the last few bytes of the data.
    /// </remarks>
    private static unsafe int Run<TStore>(ReadOnlySpan<byte> data, PixelBuffer pixels)
        where TStore : struct, IPixelStore
    {
        var width = pixels.Width;
        var height = pixels.Height;
        var last = width - 1;
        var index = stackalloc uint[64];
        new Span<uint>(index, 64).Clear();
        var diffs = DiffDeltas;
        uint px = 0xFF000000; // r = g = b = 0, a = 255
        var run = 0;

        fixed (byte* start = data)
        {
            var p = start + Qoi.HeaderSize;
            var end = start + data.Length;

            // Before this point every op, at most five bytes, lies wholly inside the data.
            var safe = end - 4;
            for (var y = 0; y < height; y++)
            {
                fixed (byte* row = pixels.GetRow(y))
                {
                    // A run may continue from the previous row.
                    var x = Math.Min(run, width);
                    if (x > 0)
                    {
                        TStore.Fill(row, 0, x, last, px);
                        run -= x;
                    }

                    while (x < width)
                    {
                        if (p >= safe && (p >= end || p + OpLength(*p) > end))
                        {
                            return Blank(pixels, y, x);
                        }

                        var op = *p++;
                        if ((op & 0xC0) == Qoi.OpLuma)
                        {
                            int second = *p++;
                            var vg = (op & 0x3F) - 32;
                            var dr = vg - 8 + (second >> 4);
                            var db = vg - 8 + (second & 0x0F);
                            px = Qoi.AddBytes(px, (uint)(dr & 0xFF) | ((uint)(vg & 0xFF) << 8) | ((uint)(db & 0xFF) << 16));
                        }
                        else if (op == Qoi.OpRgb)
                        {
                            px = (px & 0xFF000000) | p[0] | ((uint)p[1] << 8) | ((uint)p[2] << 16);
                            p += 3;
                        }
                        else if (op < Qoi.OpLuma)
                        {
                            if (op >= Qoi.OpDiff)
                            {
                                px = Qoi.AddBytes(px, diffs[op & 0x3F]);
                            }
                            else
                            {
                                // The pixel is already at its place in the index.
                                px = index[op];
                                TStore.Store(row, x++, last, px);
                                continue;
                            }
                        }
                        else if (op == Qoi.OpRgba)
                        {
                            px = Unsafe.ReadUnaligned<uint>(p);
                            if (!BitConverter.IsLittleEndian)
                            {
                                px = BinaryPrimitives.ReverseEndianness(px);
                            }

                            p += 4;
                        }
                        else
                        {
                            // A run repeats the previous pixel, which is then seen and indexed
                            // like any other.
                            index[Qoi.Hash(px)] = px;
                            run = (op & 0x3F) + 1;
                            var n = Math.Min(run, width - x);
                            TStore.Fill(row, x, n, last, px);
                            x += n;
                            run -= n;
                            continue;
                        }

                        index[Qoi.Hash(px)] = px;
                        TStore.Store(row, x++, last, px);
                    }
                }
            }
        }

        return height;
    }

    /// <summary>Bytes of the op starting with <paramref name="op"/>.</summary>
    private static int OpLength(byte op) => op switch
    {
        Qoi.OpRgba => 5,
        Qoi.OpRgb => 4,
        _ when (op & 0xC0) == Qoi.OpLuma => 2,
        _ => 1,
    };

    /// <summary>Blank the rest of the image from pixel <paramref name="x"/> of row <paramref name="y"/>.</summary>
    private static int Blank(PixelBuffer pixels, int y, int x)
    {
        var bytes = pixels.Format.BytesPerPixel;
        pixels.GetRow(y)[(x * bytes)..].Clear();
        for (var r = y + 1; r < pixels.Height; r++)
        {
            pixels.GetRow(r).Clear();
        }

        return y;
    }

    private static uint[] BuildDiffDeltas()
    {
        var table = new uint[64];
        for (var i = 0; i < 64; i++)
        {
            var dr = ((i >> 4) & 3) - 2;
            var dg = ((i >> 2) & 3) - 2;
            var db = (i & 3) - 2;
            table[i] = (uint)(dr & 0xFF) | ((uint)(dg & 0xFF) << 8) | ((uint)(db & 0xFF) << 16);
        }

        return table;
    }

    /// <summary>Writes decoded pixels into a row of storage.</summary>
    private interface IPixelStore
    {
        /// <summary>Write <paramref name="px"/> at <paramref name="x"/>; <paramref name="last"/> is the row's last index.</summary>
        static abstract unsafe void Store(byte* row, int x, int last, uint px);

        /// <summary>Write <paramref name="px"/> to <paramref name="count"/> pixels from <paramref name="x"/>.</summary>
        static abstract unsafe void Fill(byte* row, int x, int count, int last, uint px);
    }

    private struct Rgba : IPixelStore
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static unsafe void Store(byte* row, int x, int last, uint px) =>
            Unsafe.WriteUnaligned(row + x * 4, BitConverter.IsLittleEndian ? px : BinaryPrimitives.ReverseEndianness(px));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static unsafe void Fill(byte* row, int x, int count, int last, uint px)
        {
            if (count < 8)
            {
                for (var i = 0; i < count; i++)
                {
                    Store(row, x + i, last, px);
                }

                return;
            }

            new Span<uint>(row + x * 4, count).Fill(BitConverter.IsLittleEndian ? px : BinaryPrimitives.ReverseEndianness(px));
        }
    }

    private struct Rgb : IPixelStore
    {
        /// <summary>
        /// A four-byte store whose fourth byte the next pixel overwrites; the last pixel of a row is
        /// written byte by byte, since the next row may live in another block.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static unsafe void Store(byte* row, int x, int last, uint px)
        {
            var d = row + x * 3;
            if (x < last && BitConverter.IsLittleEndian)
            {
                Unsafe.WriteUnaligned(d, px);
            }
            else
            {
                d[0] = (byte)px;
                d[1] = (byte)(px >> 8);
                d[2] = (byte)(px >> 16);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static unsafe void Fill(byte* row, int x, int count, int last, uint px)
        {
            for (var i = 0; i < count; i++)
            {
                Store(row, x + i, last, px);
            }
        }
    }
}
