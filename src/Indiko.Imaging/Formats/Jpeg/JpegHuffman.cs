using System.Buffers.Binary;
using System.Runtime.CompilerServices;

namespace Indiko.Imaging.Formats.Jpeg;

/// <summary>Constants of ITU-T T.81.</summary>
internal static class JpegConstants
{
    /// <summary>Zig-zag position to natural (row-major) position, with 16 spare entries for corrupt run lengths.</summary>
    public static readonly byte[] NaturalOrder =
    [
        0, 1, 8, 16, 9, 2, 3, 10, 17, 24, 32, 25, 18, 11, 4, 5,
        12, 19, 26, 33, 40, 48, 41, 34, 27, 20, 13, 6, 7, 14, 21, 28,
        35, 42, 49, 56, 57, 50, 43, 36, 29, 22, 15, 23, 30, 37, 44, 51,
        58, 59, 52, 45, 38, 31, 39, 46, 53, 60, 61, 54, 47, 55, 62, 63,
        63, 63, 63, 63, 63, 63, 63, 63, 63, 63, 63, 63, 63, 63, 63, 63,
    ];
}

/// <summary>
/// A decoding table built from a DHT segment: a direct lookup for codes up to
/// <see cref="LookupBits"/> bits, and the canonical-code limits of T.81 Annex F.2.2.3 for longer ones.
/// </summary>
internal sealed class HuffmanDecodeTable
{
    public const int LookupBits = 9;

    /// <summary>Per <see cref="LookupBits"/>-bit prefix: code length in the high byte, symbol in the low byte; 0 when longer.</summary>
    public readonly ushort[] Lookup = new ushort[1 << LookupBits];

    /// <summary>Largest code of each length, left-aligned in 32 bits... stored right-aligned per length; -1 when none.</summary>
    public readonly int[] MaxCode = new int[18];

    /// <summary>Offset from a code of each length to its symbol index.</summary>
    public readonly int[] ValueOffset = new int[18];

    public readonly byte[] Values = new byte[256];

    public const int FastBits = 10;

    /// <summary>
    /// For AC tables: per <see cref="FastBits"/>-bit prefix that holds a whole code and its
    /// additional bits, the decoded result packed as value (high 16 bits, signed), run (bits 8-11),
    /// size (bits 12-15) and bits consumed (bits 0-7). 0 when the prefix does not hold both.
    /// </summary>
    public readonly int[] FastAc = new int[1 << FastBits];

    public HuffmanDecodeTable(ReadOnlySpan<byte> counts, ReadOnlySpan<byte> symbols)
    {
        symbols.CopyTo(Values);
        var code = 0;
        var k = 0;
        for (var length = 1; length <= 16; length++)
        {
            var n = counts[length - 1];
            ValueOffset[length] = k - code;
            for (var i = 0; i < n; i++, k++, code++)
            {
                if (code >= 1 << length)
                {
                    throw new InvalidImageContentException("A JPEG Huffman table is over-subscribed.");
                }

                if (length <= LookupBits)
                {
                    // Every prefix that starts with this code maps to it.
                    var shift = LookupBits - length;
                    var start = code << shift;
                    for (var fill = 0; fill < 1 << shift; fill++)
                    {
                        Lookup[start + fill] = (ushort)((length << 8) | symbols[k]);
                    }
                }
            }

            MaxCode[length] = n > 0 ? code - 1 : -1;
            if (code > 1 << length)
            {
                throw new InvalidImageContentException("A JPEG Huffman table is over-subscribed.");
            }

            code <<= 1;
        }

        MaxCode[17] = int.MaxValue;
        BuildFastAc();
    }

    private void BuildFastAc()
    {
        for (var prefix = 0; prefix < 1 << FastBits; prefix++)
        {
            var entry = Lookup[prefix >> (FastBits - LookupBits)];
            if (entry == 0)
            {
                continue;
            }

            var length = entry >> 8;
            var symbol = entry & 0xFF;
            var run = symbol >> 4;
            var size = symbol & 15;
            if (length + size > FastBits)
            {
                continue;
            }

            var value = 0;
            if (size > 0)
            {
                var bits = (prefix >> (FastBits - length - size)) & ((1 << size) - 1);
                value = bits < 1 << (size - 1) ? bits - (1 << size) + 1 : bits;
            }

            FastAc[prefix] = (value << 16) | (size << 12) | (run << 8) | (length + size);
        }
    }
}

/// <summary>
/// Reads entropy-coded data: a 64-bit buffer refilled a byte at a time, with byte stuffing
/// (0xFF 0x00) removed. At a marker it supplies zero bits and remembers the marker.
/// </summary>
internal ref struct JpegBitReader
{
    private readonly ReadOnlySpan<byte> _data;
    private int _position;
    private ulong _bits;
    private int _count;

    public JpegBitReader(ReadOnlySpan<byte> data, int position)
    {
        _data = data;
        _position = position;
        _bits = 0;
        _count = 0;
        Marker = 0;
    }

    /// <summary>The marker that stopped the data, or 0.</summary>
    public byte Marker { get; private set; }

    /// <summary>Where reading continues after this scan.</summary>
    public readonly int Position => _position;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Fill()
    {
        // Fast path: eight bytes ahead without a 0xFF need no unstuffing; take as many as fit.
        if (Marker == 0 && _position + 8 <= _data.Length)
        {
            var word = BinaryPrimitives.ReadUInt64BigEndian(_data[_position..]);
            var inverted = ~word;
            if (((inverted - 0x0101010101010101UL) & ~inverted & 0x8080808080808080UL) == 0)
            {
                var n = (63 - _count) >> 3;
                _bits |= (word >> (64 - n * 8)) << (64 - _count - n * 8);
                _count += n * 8;
                _position += n;
                return;
            }
        }

        while (_count <= 56)
        {
            uint b = 0;
            if (Marker == 0 && _position < _data.Length)
            {
                b = _data[_position];
                if (b == 0xFF)
                {
                    var next = _position + 1 < _data.Length ? _data[_position + 1] : (byte)0xD9;
                    if (next == 0x00)
                    {
                        _position += 2;
                    }
                    else
                    {
                        // A marker: the data ends here; pad with zeros.
                        Marker = next;
                        b = 0;
                    }
                }
                else
                {
                    _position++;
                }
            }

            _bits |= (ulong)b << (56 - _count);
            _count += 8;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Peek(int n)
    {
        if (_count < n)
        {
            Fill();
        }

        return (int)(_bits >> (64 - n));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Skip(int n)
    {
        _bits <<= n;
        _count -= n;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int ReadBits(int n)
    {
        if (n == 0)
        {
            return 0;
        }

        var v = Peek(n);
        Skip(n);
        return v;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int ReadBit() => ReadBits(1);

    /// <summary>Decode one Huffman symbol.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Decode(HuffmanDecodeTable table)
    {
        if (_count < 16)
        {
            Fill();
        }

        var entry = table.Lookup[(int)(_bits >> (64 - HuffmanDecodeTable.LookupBits))];
        if (entry != 0)
        {
            Skip(entry >> 8);
            return entry & 0xFF;
        }

        return DecodeSlow(table);
    }

    private int DecodeSlow(HuffmanDecodeTable table)
    {
        var length = HuffmanDecodeTable.LookupBits + 1;
        var code = (int)(_bits >> (64 - length));
        while (length <= 16 && code > table.MaxCode[length])
        {
            length++;
            code = (int)(_bits >> (64 - length));
        }

        if (length > 16)
        {
            // Corrupt data: consume nothing useful, yield symbol 0 (end of block).
            Skip(16);
            return 0;
        }

        Skip(length);
        return table.Values[(table.ValueOffset[length] + code) & 0xFF];
    }

    /// <summary>
    /// The packed <see cref="HuffmanDecodeTable.FastAc"/> entry for the next bits, consumed; or 0,
    /// consuming nothing, when the code and its value do not fit the fast table.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int DecodeFastAc(HuffmanDecodeTable table)
    {
        if (_count < 16)
        {
            Fill();
        }

        var entry = table.FastAc[(int)(_bits >> (64 - HuffmanDecodeTable.FastBits))];
        if (entry != 0)
        {
            Skip(entry & 0xFF);
        }

        return entry;
    }

    /// <summary>The signed value of <paramref name="size"/> additional bits (T.81 F.2.2.1, EXTEND).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int ReceiveExtend(int size)
    {
        if (size == 0)
        {
            return 0;
        }

        var v = ReadBits(size);
        return v < 1 << (size - 1) ? v - (1 << size) + 1 : v;
    }

    /// <summary>Discard buffered bits and consume the restart marker that ends an interval.</summary>
    public void Restart()
    {
        _bits = 0;
        _count = 0;
        if (Marker is >= 0xD0 and <= 0xD7)
        {
            _position += 2;
            Marker = 0;
            return;
        }

        // Tolerate a missing marker: look ahead for the next restart marker.
        while (_position + 1 < _data.Length)
        {
            if (_data[_position] == 0xFF && _data[_position + 1] is >= 0xD0 and <= 0xD7)
            {
                _position += 2;
                break;
            }

            _position++;
        }

        Marker = 0;
    }
}
