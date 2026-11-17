using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace Indiko.Imaging.Formats.Tiff;

/// <summary>
/// LZW as TIFF 6.0 section 13 defines it: codes of 9 to 12 bits, most significant bit first,
/// Clear = 256, EndOfInformation = 257, and the code width growing one code early.
/// </summary>
/// <remarks>
/// <para>The decoder keeps no prefix chains. Every string in the table was written to the output
/// once, so each code records where it was last written and how long it is, and decoding a code
/// copies that span of earlier output. A new entry is the previous string plus the first byte of
/// the current one, which is exactly the previous output extended by one byte, so its position is
/// known without building anything.</para>
/// <para>Files written before TIFF 6.0 used the opposite bit order and grew the width one code
/// later. They start with the bytes 0x00 0x01 (Clear, least significant bit first), which a 6.0
/// stream never does, and are decoded by that variant.</para>
/// </remarks>
internal static class TiffLzw
{
    private const int Clear = 256;
    private const int EndOfInformation = 257;
    private const int FirstCode = 258;
    private const int MaxCodes = 4096;

    /// <summary>Decode into <paramref name="output"/>; returns the bytes written. Never writes past its end.</summary>
    public static int Decode(ReadOnlySpan<byte> input, Span<byte> output)
    {
        if (input.Length >= 2 && input[0] == 0 && (input[1] & 1) == 1)
        {
            return DecodeOldStyle(input, output);
        }

        var offsets = new int[MaxCodes];
        var lengths = new int[MaxCodes];
        ref var src = ref MemoryMarshal.GetReference(input);
        ref var dst = ref MemoryMarshal.GetReference(output);
        var inLength = input.Length;
        var capacity = output.Length;

        ulong buffer = 0;
        var bits = 0;
        var position = 0;
        var width = 9;
        var next = FirstCode;
        var pos = 0;
        var previousPos = -1;
        var previousLength = 0;

        while (pos < capacity)
        {
            if (bits < width)
            {
                if (position + 8 <= inLength)
                {
                    buffer |= BinaryPrimitives.ReverseEndianness(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref src, position))) >> bits;
                    var take = (63 - bits) >> 3;
                    position += take;
                    bits += take << 3;
                }
                else
                {
                    while (bits <= 56 && position < inLength)
                    {
                        buffer |= (ulong)Unsafe.Add(ref src, position++) << (56 - bits);
                        bits += 8;
                    }

                    if (bits < width)
                    {
                        break; // the data ended without EndOfInformation
                    }
                }
            }

            var code = (int)(buffer >> (64 - width));
            buffer <<= width;
            bits -= width;

            if (code == Clear)
            {
                width = 9;
                next = FirstCode;
                previousPos = -1;
                continue;
            }

            if (code == EndOfInformation)
            {
                break;
            }

            int length;
            if (code < 256)
            {
                Unsafe.Add(ref dst, pos) = (byte)code;
                length = 1;
            }
            else if (code < next && previousPos >= 0)
            {
                length = lengths[code];
                if (!CopyString(ref dst, offsets[code], pos, length, capacity))
                {
                    return capacity;
                }
            }
            else if (code == next && previousPos >= 0)
            {
                // The string being defined: the previous one and its own first byte.
                length = previousLength + 1;
                var first = Unsafe.Add(ref dst, previousPos);
                if (!CopyString(ref dst, previousPos, pos, previousLength, capacity))
                {
                    return capacity;
                }

                if (pos + previousLength >= capacity)
                {
                    return capacity;
                }

                Unsafe.Add(ref dst, pos + previousLength) = first;
            }
            else
            {
                break; // an undefined code: the data is damaged from here
            }

            if (previousPos >= 0 && next < MaxCodes)
            {
                offsets[next] = previousPos;
                lengths[next] = previousLength + 1;
                next++;
                width = next >= 2047 ? 12 : next >= 1023 ? 11 : next >= 511 ? 10 : 9;
            }

            previousPos = pos;
            previousLength = length;
            pos += length;
        }

        return Math.Min(pos, capacity);
    }

    /// <summary>Copy <paramref name="length"/> bytes of earlier output; false if the output is full.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool CopyString(ref byte dst, int from, int to, int length, int capacity)
    {
        // The source span ends at or before 'to', so wide copies only ever read bytes already
        // final: anything they read past the string is overwritten by later output.
        if (to + length + 32 <= capacity)
        {
            var offset = 0;
            do
            {
                Vector128.LoadUnsafe(ref dst, (nuint)(from + offset)).StoreUnsafe(ref dst, (nuint)(to + offset));
                offset += 16;
            }
            while (offset < length);
            return true;
        }

        var n = Math.Min(length, capacity - to);
        for (var i = 0; i < n; i++)
        {
            Unsafe.Add(ref dst, to + i) = Unsafe.Add(ref dst, from + i);
        }

        return n == length;
    }

    /// <summary>The pre-6.0 variant: least significant bit first, the width growing on reaching a power of two.</summary>
    private static int DecodeOldStyle(ReadOnlySpan<byte> input, Span<byte> output)
    {
        var offsets = new int[MaxCodes];
        var lengths = new int[MaxCodes];
        ulong buffer = 0;
        var bits = 0;
        var position = 0;
        var width = 9;
        var next = FirstCode;
        var pos = 0;
        var previousPos = -1;
        var previousLength = 0;
        ref var dst = ref MemoryMarshal.GetReference(output);
        var capacity = output.Length;

        while (pos < capacity)
        {
            while (bits < width && position < input.Length)
            {
                buffer |= (ulong)input[position++] << bits;
                bits += 8;
            }

            if (bits < width)
            {
                break;
            }

            var code = (int)(buffer & ((1u << width) - 1));
            buffer >>= width;
            bits -= width;
            if (code == Clear)
            {
                width = 9;
                next = FirstCode;
                previousPos = -1;
                continue;
            }

            if (code == EndOfInformation)
            {
                break;
            }

            int length;
            if (code < 256)
            {
                output[pos] = (byte)code;
                length = 1;
            }
            else if (code < next && previousPos >= 0)
            {
                length = lengths[code];
                if (!CopyString(ref dst, offsets[code], pos, length, capacity))
                {
                    return capacity;
                }
            }
            else if (code == next && previousPos >= 0)
            {
                length = previousLength + 1;
                var first = output[previousPos];
                if (!CopyString(ref dst, previousPos, pos, previousLength, capacity) || pos + previousLength >= capacity)
                {
                    return capacity;
                }

                output[pos + previousLength] = first;
            }
            else
            {
                break;
            }

            if (previousPos >= 0 && next < MaxCodes)
            {
                offsets[next] = previousPos;
                lengths[next] = previousLength + 1;
                next++;
                width = next >= 2048 ? 12 : next >= 1024 ? 11 : next >= 512 ? 10 : 9;
            }

            previousPos = pos;
            previousLength = length;
            pos += length;
        }

        return Math.Min(pos, capacity);
    }

    /// <summary>
    /// Encode <paramref name="input"/> as one TIFF LZW stream, Clear first and EndOfInformation
    /// last, into <paramref name="output"/>, which is replaced by a larger array when needed.
    /// Returns the bytes written.
    /// </summary>
    public static int Encode(ReadOnlySpan<byte> input, ref byte[] output)
    {
        // Open addressing over (prefix code, byte) keys. Each key carries a generation number,
        // so a Clear starts a fresh table without wiping it.
        const int HashBits = 13;
        const int HashSize = 1 << HashBits;
        var keys = new int[HashSize];
        var codes = new short[HashSize];
        var generation = 1;

        var writer = new CodeWriter(output, input.Length / 2 + 64);
        var next = FirstCode;
        writer.Put(Clear, 9);
        if (input.IsEmpty)
        {
            writer.Put(EndOfInformation, 9);
            return writer.Finish(out output);
        }

        int prefix = input[0];
        for (var i = 1; i < input.Length; i++)
        {
            int c = input[i];
            var pair = (prefix << 8) | c;
            var key = (generation << 20) | pair;
            var h = (int)((uint)(pair * -1640531535) >> (32 - HashBits));
            var found = false;
            while (true)
            {
                var k = keys[h];
                if (k == key)
                {
                    prefix = codes[h];
                    found = true;
                    break;
                }

                if (k >>> 20 != generation)
                {
                    break;
                }

                h = (h + 1) & (HashSize - 1);
            }

            if (found)
            {
                continue;
            }

            writer.Put(prefix, Width(next));
            keys[h] = key;
            codes[h] = (short)next;
            if (++next == 4094)
            {
                // Full. The decoder, one entry behind, still reads 12 bits here.
                writer.Put(Clear, 12);
                next = FirstCode;
                if (++generation == 2048)
                {
                    Array.Clear(keys);
                    generation = 1;
                }
            }

            prefix = c;
        }

        writer.Put(prefix, Width(next));
        writer.Put(EndOfInformation, Width(next + 1));
        return writer.Finish(out output);
    }

    /// <summary>
    /// The width the encoder writes a code in, given the next free code before the entry that
    /// code defines. The decoder adds that entry only on reading the following code, so it sees
    /// one entry fewer: with its switch at 511, 1023 and 2047, the encoder switches at 512, 1024
    /// and 2048.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Width(int next) => next >= 2048 ? 12 : next >= 1024 ? 11 : next >= 512 ? 10 : 9;

    /// <summary>Most-significant-bit-first code output.</summary>
    private struct CodeWriter(byte[] output, int estimate)
    {
        private byte[] _output = output.Length >= estimate ? output : new byte[estimate];
        private int _length;
        private ulong _buffer;
        private int _bits;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Put(int code, int width)
        {
            _buffer |= (ulong)(uint)code << (64 - width - _bits);
            _bits += width;
            if (_bits >= 32)
            {
                if (_length + 8 > _output.Length)
                {
                    Array.Resize(ref _output, Math.Max(_output.Length * 2, _length + 64));
                }

                BinaryPrimitives.WriteUInt32BigEndian(_output.AsSpan(_length), (uint)(_buffer >> 32));
                _length += 4;
                _buffer <<= 32;
                _bits -= 32;
            }
        }

        public int Finish(out byte[] output)
        {
            while (_bits > 0)
            {
                if (_length >= _output.Length)
                {
                    Array.Resize(ref _output, _output.Length + 64);
                }

                _output[_length++] = (byte)(_buffer >> 56);
                _buffer <<= 8;
                _bits -= 8;
            }

            output = _output;
            return _length;
        }
    }
}
