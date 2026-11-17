using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Indiko.Imaging.Formats.Gif;

/// <summary>How an LZW image data stream ended.</summary>
internal enum LzwStatus
{
    /// <summary>Every pixel was decoded.</summary>
    Complete,

    /// <summary>The data ran out before every pixel was decoded.</summary>
    Truncated,

    /// <summary>A code that cannot occur at that point: the data is damaged.</summary>
    InvalidCode,
}

/// <summary>
/// The variable-length-code LZW of GIF89a (appendix F): codes are packed least significant bit
/// first, start one bit wider than the minimum code size, widen when the next free code reaches
/// the next power of two, and stop widening at 12 bits.
/// </summary>
internal static class GifLzw
{
    /// <summary>Bytes a decode buffer needs beyond the pixel count: one string's overrun plus a copy word.</summary>
    public const int DecodeSlack = 4096 + 32;

    private const int MaxCodes = 4096;

    /// <summary>
    /// Decode an LZW stream into <paramref name="output"/>, at most <paramref name="pixels"/>
    /// indices. <paramref name="data"/> holds the concatenated sub-block payload followed by at
    /// least eight readable bytes. <paramref name="output"/> must have <see cref="DecodeSlack"/>
    /// bytes beyond <paramref name="pixels"/>. When <paramref name="progress"/> is given, its first
    /// element is kept up to date with how many indices are final, for a reader on another thread.
    /// </summary>
    /// <remarks>
    /// Every table entry is the previous string plus one byte, and the previous string was
    /// written to the output just before; so an entry is stored as where its bytes already are
    /// in the output and how many there are, and emitting it is a copy from earlier output.
    /// </remarks>
    public static LzwStatus Decode(ReadOnlySpan<byte> data, int dataLength, int minCodeSize, Span<byte> output, int pixels, out int written, int[]? progress = null)
    {
        const int PublishEvery = 32 * 1024;
        var publishAt = progress is null ? int.MaxValue : PublishEvery;
        var clear = 1 << minCodeSize;
        var end = clear + 1;
        var width = minCodeSize + 1;
        var mask = (1 << width) - 1;
        var next = clear + 2;
        var totalBits = (long)dataLength * 8;
        long bit = 0;

        Span<int> offsets = stackalloc int[MaxCodes];
        Span<short> lengths = stackalloc short[MaxCodes];
        ref var src = ref MemoryMarshal.GetReference(data);
        ref var dst = ref MemoryMarshal.GetReference(output);
        ref var offs = ref MemoryMarshal.GetReference(offsets);
        ref var lens = ref MemoryMarshal.GetReference(lengths);

        var pos = 0;
        var previousOffset = -1; // -1: no previous string (start, or just after a clear code)
        var previousLength = 0;
        var status = LzwStatus.Truncated;

        while (pos < pixels)
        {
            if (bit + width > totalBits)
            {
                status = LzwStatus.Truncated;
                break;
            }

            var word = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref src, (nint)(bit >> 3)));
            if (!BitConverter.IsLittleEndian)
            {
                word = BinaryPrimitives.ReverseEndianness(word);
            }

            var code = (int)(word >> (int)(bit & 7)) & mask;
            bit += width;

            if (code == clear)
            {
                width = minCodeSize + 1;
                mask = (1 << width) - 1;
                next = clear + 2;
                previousOffset = -1;
                continue;
            }

            if (code == end)
            {
                status = LzwStatus.Complete;
                break;
            }

            int length;
            if (code < clear)
            {
                Unsafe.Add(ref dst, pos) = (byte)code;
                length = 1;
            }
            else if (previousOffset < 0)
            {
                written = pos;
                return LzwStatus.InvalidCode;
            }
            else if (code < next)
            {
                length = Unsafe.Add(ref lens, code);
                Copy(ref dst, Unsafe.Add(ref offs, code), pos, length);
            }
            else if (code == next && next < MaxCodes)
            {
                // The string being defined: the previous one plus its own first byte.
                Copy(ref dst, previousOffset, pos, previousLength);
                Unsafe.Add(ref dst, pos + previousLength) = Unsafe.Add(ref dst, previousOffset);
                length = previousLength + 1;
            }
            else
            {
                written = pos;
                return LzwStatus.InvalidCode;
            }

            if (previousOffset >= 0 && next < MaxCodes)
            {
                Unsafe.Add(ref offs, next) = previousOffset;
                Unsafe.Add(ref lens, next) = (short)(previousLength + 1);
                next++;
            }

            if (next >= mask + 1 && width < 12)
            {
                width++;
                mask = (1 << width) - 1;
            }

            previousOffset = pos;
            previousLength = length;
            pos += length;
            if (pos >= publishAt)
            {
                // Everything before pos is final: copies only ever write at or after it.
                Volatile.Write(ref progress![0], Math.Min(pos, pixels));
                publishAt = pos + PublishEvery;
            }
        }

        if (pos >= pixels)
        {
            status = LzwStatus.Complete;
        }

        written = Math.Min(pos, pixels);
        return status;
    }

    /// <summary>
    /// Copy <paramref name="length"/> bytes from earlier output. The source ends at or before
    /// <paramref name="to"/>, so whole words may be moved: each word is read before it is written,
    /// and what lands past the string is overwritten by the next one.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Copy(ref byte buffer, int from, int to, int length)
    {
        ref var s = ref Unsafe.Add(ref buffer, from);
        ref var d = ref Unsafe.Add(ref buffer, to);
        if (length <= 8)
        {
            Unsafe.WriteUnaligned(ref d, Unsafe.ReadUnaligned<ulong>(ref s));
            return;
        }

        if (to - from >= 16)
        {
            for (var i = 0; i < length; i += 16)
            {
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref d, i), Unsafe.ReadUnaligned<System.Runtime.Intrinsics.Vector128<byte>>(ref Unsafe.Add(ref s, i)));
            }

            return;
        }

        for (var i = 0; i < length; i += 8)
        {
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref d, i), Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref s, i)));
        }
    }

    /// <summary>
    /// Encode the first <paramref name="count"/> of <paramref name="indices"/> as one LZW stream (without sub-block framing), starting
    /// with a clear code and ending with the end code. Long inputs are cut into pieces encoded in
    /// parallel, each starting from a fresh table behind a clear code.
    /// </summary>
    public static byte[] Encode(byte[] indices, int count, int minCodeSize, int maxDegreeOfParallelism, out int length)
    {
        const int Piece = 256 * 1024;
        var pieces = maxDegreeOfParallelism <= 1 ? 1 : Math.Min(64, Math.Max(1, count / Piece));
        if (pieces == 1)
        {
            var writer = new BitWriter(count / 2 + 64);
            EncodePiece(indices.AsSpan(0, count), minCodeSize, ref writer, first: true, last: true);
            length = writer.Flush();
            return writer.Buffer;
        }

        var results = new (byte[] Buffer, long Bits)[pieces];
        var size = (count + pieces - 1) / pieces;
        Parallel.For(0, pieces, new ParallelOptions { MaxDegreeOfParallelism = maxDegreeOfParallelism }, p =>
        {
            var start = p * size;
            var n = Math.Min(size, count - start);
            var writer = new BitWriter(n / 2 + 64);
            EncodePiece(indices.AsSpan(start, n), minCodeSize, ref writer, first: p == 0, last: p == pieces - 1);
            var bits = writer.BitCount;
            writer.Flush();
            results[p] = (writer.Buffer, bits);
        });

        // Join the pieces bit by bit: each ends wherever its last code ends.
        long totalBits = 0;
        foreach (var r in results)
        {
            totalBits += r.Bits;
        }

        var joined = new BitWriter((int)((totalBits + 7) / 8) + 16);
        foreach (var (buffer, bits) in results)
        {
            joined.Append(buffer, bits);
        }

        length = joined.Flush();
        return joined.Buffer;
    }

    /// <summary>
    /// One piece: the codes, then the end code, or a clear code when another piece follows. Only
    /// the first piece starts with a clear code; the others start where the previous one's
    /// closing clear code leaves the decoder.
    /// </summary>
    private static void EncodePiece(ReadOnlySpan<byte> input, int minCodeSize, ref BitWriter writer, bool first, bool last)
    {
        var clear = 1 << minCodeSize;
        var end = clear + 1;
        var width = minCodeSize + 1;
        if (first)
        {
            writer.Write(clear, width);
        }

        if (input.IsEmpty)
        {
            writer.Write(last ? end : clear, width);
            return;
        }

        // Open addressing on (prefix << 8 | byte). A key carries a generation in its top bits so
        // that a reset is a counter increment, not a clear of the table.
        const int TableBits = 13;
        const int TableSize = 1 << TableBits;
        var keys = ArrayPool<uint>.Shared.Rent(TableSize);
        var codes = ArrayPool<short>.Shared.Rent(TableSize);
        try
        {
            Array.Clear(keys, 0, TableSize);
            ref var keyRef = ref MemoryMarshal.GetArrayDataReference(keys);
            ref var codeRef = ref MemoryMarshal.GetArrayDataReference(codes);
            uint generation = 1;
            var next = clear + 2;
            ref var inRef = ref MemoryMarshal.GetReference(input);
            int prefix = Unsafe.Add(ref inRef, 0);

            for (var i = 1; i < input.Length; i++)
            {
                int c = Unsafe.Add(ref inRef, i);
                var key = (generation << 20) | (uint)(prefix << 8) | (uint)c;
                var slot = (int)((key * 2654435761u) >> (32 - TableBits));
                while (true)
                {
                    var k = Unsafe.Add(ref keyRef, slot);
                    if (k == key)
                    {
                        prefix = Unsafe.Add(ref codeRef, slot);
                        goto found;
                    }

                    if (k >> 20 != generation)
                    {
                        break;
                    }

                    slot = (slot + 1) & (TableSize - 1);
                }

                writer.Write(prefix, width);
                if (next < MaxCodes)
                {
                    Unsafe.Add(ref keyRef, slot) = key;
                    Unsafe.Add(ref codeRef, slot) = (short)next;
                    next++;
                    if (next > (1 << width) && width < 12)
                    {
                        width++;
                    }
                }
                else
                {
                    // The table is full: start again behind a clear code.
                    writer.Write(clear, width);
                    width = minCodeSize + 1;
                    next = clear + 2;
                    if (++generation == 1 << 12)
                    {
                        Array.Clear(keys, 0, TableSize);
                        generation = 1;
                    }
                }

                prefix = c;
            found:;
            }

            writer.Write(prefix, width);

            // The decoder adds an entry for the code just written; keep the width in step with it.
            if (next < MaxCodes)
            {
                next++;
                if (next > (1 << width) && width < 12)
                {
                    width++;
                }
            }

            writer.Write(last ? end : clear, width);
        }
        finally
        {
            ArrayPool<uint>.Shared.Return(keys);
            ArrayPool<short>.Shared.Return(codes);
        }
    }

    /// <summary>Packs codes least significant bit first.</summary>
    private struct BitWriter(int capacity)
    {
        public byte[] Buffer = new byte[Math.Max(capacity, 64)];
        private int _position;
        private ulong _bits;
        private int _count;

        public readonly long BitCount => (long)_position * 8 + _count;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Write(int code, int width)
        {
            _bits |= (ulong)(uint)code << _count;
            _count += width;
            if (_count >= 32)
            {
                if (_position + 8 > Buffer.Length)
                {
                    Grow();
                }

                BinaryPrimitives.WriteUInt32LittleEndian(Buffer.AsSpan(_position), (uint)_bits);
                _position += 4;
                _bits >>= 32;
                _count -= 32;
            }
        }

        /// <summary>Append <paramref name="bits"/> bits from a flushed buffer.</summary>
        public void Append(byte[] source, long bits)
        {
            var whole = (int)(bits >> 5);
            for (var i = 0; i < whole; i++)
            {
                Write32(BinaryPrimitives.ReadUInt32LittleEndian(source.AsSpan(i * 4)));
            }

            var rest = (int)(bits & 31);
            if (rest > 0)
            {
                var offset = whole * 4;
                uint tail = 0;
                for (var b = 0; b * 8 < rest; b++)
                {
                    tail |= (uint)source[offset + b] << (b * 8);
                }

                Write((int)(tail & (uint)((1L << rest) - 1)), rest);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void Write32(uint value)
        {
            _bits |= (ulong)value << _count;
            if (_position + 8 > Buffer.Length)
            {
                Grow();
            }

            BinaryPrimitives.WriteUInt32LittleEndian(Buffer.AsSpan(_position), (uint)_bits);
            _position += 4;
            _bits >>= 32;
        }

        /// <summary>Write out the bits still held; returns the length in bytes.</summary>
        public int Flush()
        {
            while (_count > 0)
            {
                if (_position + 1 > Buffer.Length)
                {
                    Grow();
                }

                Buffer[_position++] = (byte)_bits;
                _bits >>= 8;
                _count -= 8;
            }

            _count = 0;
            return _position;
        }

        private void Grow() => Array.Resize(ref Buffer, Buffer.Length * 2);
    }
}
