using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Indiko.Imaging.Conversion;

namespace Indiko.Imaging.Formats.Tga;

/// <summary>The pixel depths a TGA can be written with.</summary>
public enum TgaBitsPerPixel
{
    /// <summary>8-bit grey (image type 3, or 11 with run-length encoding).</summary>
    Bit8 = 8,

    /// <summary>16-bit A1R5G5B5. The top bit is alpha when the image has alpha, and set otherwise.</summary>
    Bit16 = 16,

    /// <summary>24-bit B, G, R.</summary>
    Bit24 = 24,

    /// <summary>32-bit B, G, R, A, with eight attribute (alpha) bits.</summary>
    Bit32 = 32,
}

/// <summary>TGA pixel data compression.</summary>
public enum TgaCompression
{
    /// <summary>Uncompressed (image types 2 and 3).</summary>
    None,

    /// <summary>Run-length encoded (image types 10 and 11). Packets never run from one row into the next.</summary>
    RunLength,
}

/// <summary>Where the first stored pixel of a TGA sits.</summary>
public enum TgaOrigin
{
    /// <summary>Rows are stored bottom to top: the specification's original order, read by every reader.</summary>
    BottomLeft,

    /// <summary>Rows are stored top to bottom.</summary>
    TopLeft,
}

/// <summary>Writes TGA (Truevision TGA File Format Specification 2.0), with the version 2.0 footer.</summary>
public sealed class TgaEncoder : ImageEncoder
{
    /// <summary>Bytes of pixel data converted per step before writing.</summary>
    private const int ChunkBytes = 2 * 1024 * 1024;

    /// <inheritdoc/>
    public override ImageFormat Format => ImageFormats.Tga;

    /// <summary>
    /// Bits per pixel. Null chooses by the image: 8 for grey without alpha, 32 when it has alpha,
    /// 24 otherwise.
    /// </summary>
    public TgaBitsPerPixel? BitsPerPixel { get; init; }

    /// <summary>Compression; none by default.</summary>
    public TgaCompression Compression { get; init; } = TgaCompression.None;

    /// <summary>Row order; bottom-left by default, which every reader understands.</summary>
    public TgaOrigin Origin { get; init; } = TgaOrigin.BottomLeft;

    /// <inheritdoc/>
    /// <exception cref="ArgumentException">The image is wider or taller than 65535 pixels.</exception>
    protected override void EncodeCore(Image image, Stream destination)
    {
        var width = image.Width;
        var height = image.Height;
        if (width > ushort.MaxValue || height > ushort.MaxValue)
        {
            throw new ArgumentException($"A TGA holds at most 65535×65535 pixels, not {width}×{height}.", nameof(image));
        }

        var format = image.Format;
        var bits = (int)(BitsPerPixel ?? (format.HasAlpha ? TgaBitsPerPixel.Bit32
            : format.IsColor ? TgaBitsPerPixel.Bit24
            : TgaBitsPerPixel.Bit8));
        if (bits is not (8 or 16 or 24 or 32))
        {
            throw new ArgumentOutOfRangeException(nameof(image), $"TGA cannot be written with {bits} bits per pixel.");
        }

        var rle = Compression == TgaCompression.RunLength;
        var topLeft = Origin == TgaOrigin.TopLeft;
        var alphaBits = bits == 32 ? 8 : bits == 16 && format.HasAlpha ? 1 : 0;

        Span<byte> header = stackalloc byte[TgaHeader.Size];
        header.Clear();
        header[2] = (byte)((bits == 8 ? 3 : 2) + (rle ? 8 : 0));
        BinaryPrimitives.WriteUInt16LittleEndian(header[12..], (ushort)width);
        BinaryPrimitives.WriteUInt16LittleEndian(header[14..], (ushort)height);
        header[16] = (byte)bits;
        header[17] = (byte)(alphaBits | (topLeft ? 0x20 : 0));
        destination.Write(header);

        var stored = bits / 8;
        var rowBytes = width * stored;

        // Run-length rows are at most one header byte per 128 pixels longer than raw rows.
        var slot = rle ? rowBytes + (width + 127) / 128 : rowBytes;
        var convert = bits switch
        {
            8 => PixelConverter.Resolve(format, ExchangeFormat.Gray8),
            24 => PixelConverter.Resolve(format, ExchangeFormat.Bgr8),
            32 => PixelConverter.Resolve(format, ExchangeFormat.Bgra8),
            _ => PixelConverter.Resolve(format, ExchangeFormat.Rgba8),
        };

        var pixels = image.Frames.Root.Pixels;
        var threads = image.Configuration.MaxDegreeOfParallelism;

        // Convert file rows [first, first + rows) into buffer slots of 'slot' bytes from 'offset'.
        void Fill(byte[] buffer, int offset, int first, int rows, int[]? lengths) => ForRows(threads, rows, (long)rowBytes, (start, end) =>
        {
            // Raw rows are converted in place; others need their own scratch.
            var scratch = rle || bits == 16 ? ArrayPool<byte>.Shared.Rent(width * 4) : null;
            try
            {
                for (var r = start; r < end; r++)
                {
                    var file = first + r;
                    var y = topLeft ? file : height - 1 - file;
                    var target = buffer.AsSpan(offset + r * slot, slot);
                    var raw = rle ? scratch.AsSpan(0, rowBytes) : target[..rowBytes];
                    if (bits == 16)
                    {
                        convert(pixels.GetRow(y), scratch, width);
                        Pack16(scratch, raw, width, alphaBits != 0);
                    }
                    else
                    {
                        convert(pixels.GetRow(y), raw, width);
                    }

                    if (lengths is not null)
                    {
                        lengths[r] = CompressRow(raw, target, width, stored);
                    }
                }
            }
            finally
            {
                if (scratch is not null)
                {
                    ArrayPool<byte>.Shared.Return(scratch);
                }
            }
        });

        if (!rle && TryReserve(destination, (long)rowBytes * height, TgaHeader.FooterSize, out var reserved, out var at))
        {
            // Straight into a memory stream's own buffer, each row by the thread that converts it.
            // Converting into a chunk that one thread then copies was measured up to three times
            // slower: that thread has to fetch every line from the caches of the others.
            Fill(reserved, at, 0, height, null);
        }
        else
        {
            // Rows are converted in parallel into a chunk that stays in cache, then written.
            // (Writing while the next chunk is converted was measured slower.)
            var rowsPerChunk = Math.Clamp(ChunkBytes / slot, 1, height);
            var chunk = ArrayPool<byte>.Shared.Rent(rowsPerChunk * slot);
            var lengths = rle ? new int[rowsPerChunk] : null;
            try
            {
                for (var first = 0; first < height; first += rowsPerChunk)
                {
                    var rows = Math.Min(rowsPerChunk, height - first);
                    Fill(chunk, 0, first, rows, lengths);
                    if (lengths is not null)
                    {
                        for (var r = 0; r < rows; r++)
                        {
                            destination.Write(chunk, r * slot, lengths[r]);
                        }
                    }
                    else
                    {
                        destination.Write(chunk, 0, rows * rowBytes);
                    }
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(chunk);
            }
        }

        // TGA 2.0 footer: no extension area, no developer directory.
        Span<byte> footer = stackalloc byte[TgaHeader.FooterSize];
        footer[..8].Clear();
        TgaHeader.Signature.CopyTo(footer[8..]);
        destination.Write(footer);
    }

    /// <summary>
    /// When <paramref name="destination"/> is a memory stream that exposes its buffer, extend it by
    /// <paramref name="bytes"/>, with capacity for <paramref name="more"/> after them, and return
    /// where they start, so they can be written in place.
    /// </summary>
    private static bool TryReserve(Stream destination, long bytes, int more, out byte[] buffer, out int offset)
    {
        buffer = [];
        offset = 0;
        if (destination is not MemoryStream stream || !stream.CanWrite || !stream.TryGetBuffer(out _))
        {
            return false;
        }

        var position = stream.Position;
        var end = position + bytes;
        if (end + more > Array.MaxLength)
        {
            return false;
        }

        if (stream.Capacity < end + more)
        {
            try
            {
                stream.Capacity = (int)(end + more);
            }
            catch (NotSupportedException)
            {
                // A stream over a fixed array cannot grow.
                return false;
            }
        }

        if (stream.Length < end)
        {
            stream.SetLength(end);
        }

        stream.TryGetBuffer(out var segment);
        buffer = segment.Array!;
        offset = segment.Offset + (int)position;
        stream.Position = end;
        return true;
    }

    /// <summary>RGBA to little-endian A1R5G5B5, each component rounded to the nearest of 32 levels.</summary>
    private static void Pack16(ReadOnlySpan<byte> rgba, Span<byte> destination, int count, bool alpha)
    {
        for (var i = 0; i < count; i++)
        {
            var p = rgba.Slice(i * 4, 4);
            var a = alpha ? p[3] >= 128 : true;
            var w = (a ? 0x8000 : 0) | (To5(p[0]) << 10) | (To5(p[1]) << 5) | To5(p[2]);
            BinaryPrimitives.WriteUInt16LittleEndian(destination[(i * 2)..], (ushort)w);
        }

        static int To5(byte v) => (v * 31 + 127) / 255;
    }

    /// <summary>Run-length encode one row. Returns the bytes written.</summary>
    /// <remarks>
    /// A repeat packet is used for runs that make it at least one byte shorter than raw: two
    /// pixels, or three of one byte. That byte pays for the header of the raw packet it
    /// interrupts, so a row never grows by more than one header per 128 pixels.
    /// </remarks>
    private static int CompressRow(ReadOnlySpan<byte> row, Span<byte> output, int width, int stored)
    {
        var minimum = stored == 1 ? 3 : 2;
        var o = 0;
        var i = 0;
        while (i < width)
        {
            var run = RunAt(row, i, width, stored, 128);
            if (run >= minimum)
            {
                output[o++] = (byte)(0x80 | (run - 1));
                row.Slice(i * stored, stored).CopyTo(output[o..]);
                o += stored;
                i += run;
                continue;
            }

            // A raw packet runs until the next run worth a repeat packet, or 128 pixels.
            var start = i++;
            while (i < width && i - start < 128 && RunAt(row, i, width, stored, minimum) < minimum)
            {
                i++;
            }

            var n = i - start;
            output[o++] = (byte)(n - 1);
            row.Slice(start * stored, n * stored).CopyTo(output[o..]);
            o += n * stored;
        }

        return o;
    }

    /// <summary>How many pixels from <paramref name="i"/> equal it, counting no further than <paramref name="limit"/>.</summary>
    private static int RunAt(ReadOnlySpan<byte> row, int i, int width, int stored, int limit)
    {
        var run = 1;
        while (i + run < width && run < limit && Same(row, i, i + run, stored))
        {
            run++;
        }

        return run;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Same(ReadOnlySpan<byte> row, int a, int b, int stored)
    {
        ref var r = ref MemoryMarshal.GetReference(row);
        return stored switch
        {
            1 => Unsafe.Add(ref r, a) == Unsafe.Add(ref r, b),
            2 => Unsafe.ReadUnaligned<ushort>(ref Unsafe.Add(ref r, a * 2)) == Unsafe.ReadUnaligned<ushort>(ref Unsafe.Add(ref r, b * 2)),
            4 => Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref r, a * 4)) == Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref r, b * 4)),
            _ => Unsafe.ReadUnaligned<ushort>(ref Unsafe.Add(ref r, a * 3)) == Unsafe.ReadUnaligned<ushort>(ref Unsafe.Add(ref r, b * 3))
                && Unsafe.Add(ref r, a * 3 + 2) == Unsafe.Add(ref r, b * 3 + 2),
        };
    }

    private static void ForRows(int threads, int rows, long workPerRow, Action<int, int> body)
    {
        if (threads <= 1 || rows < 2 || workPerRow * rows < 256 * 1024)
        {
            body(0, rows);
            return;
        }

        // One band per thread: more, smaller bands were measured slower.
        var bands = Math.Min(rows, threads);
        var rowsPerBand = (rows + bands - 1) / bands;
        bands = (rows + rowsPerBand - 1) / rowsPerBand;
        Parallel.For(0, bands, new ParallelOptions { MaxDegreeOfParallelism = threads }, band =>
        {
            var start = band * rowsPerBand;
            body(start, Math.Min(rows, start + rowsPerBand));
        });
    }
}
