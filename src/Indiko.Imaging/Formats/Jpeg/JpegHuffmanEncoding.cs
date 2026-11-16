using System.Numerics;
using System.Runtime.CompilerServices;

namespace Indiko.Imaging.Formats.Jpeg;

/// <summary>A Huffman table for encoding: the DHT form (counts per length, symbols) and the code of each symbol.</summary>
internal sealed class HuffmanEncodeTable
{
    public byte[] Counts { get; } = new byte[16];

    public byte[] Symbols { get; private set; } = [];

    /// <summary>Per symbol: code in the low 16 bits, length in the high 16; 0 when unused.</summary>
    public int[] Codes { get; } = new int[256];

    /// <summary>
    /// The optimal table for these symbol frequencies, limited to 16-bit codes, with the all-ones
    /// code reserved (T.81 Annex K.2).
    /// </summary>
    public static HuffmanEncodeTable Optimal(ReadOnlySpan<long> frequencies)
    {
        var freq = new long[257];
        frequencies.CopyTo(freq);
        freq[256] = 1; // reserves one code point so no code is all ones
        var codeSize = new int[257];
        var others = new int[257];
        Array.Fill(others, -1);

        while (true)
        {
            // The two least frequent remaining symbols; ties go to the larger symbol value.
            int c1 = -1, c2 = -1;
            long v1 = long.MaxValue, v2 = long.MaxValue;
            for (var i = 0; i <= 256; i++)
            {
                if (freq[i] != 0 && freq[i] <= v1)
                {
                    v1 = freq[i];
                    c1 = i;
                }
            }

            for (var i = 0; i <= 256; i++)
            {
                if (freq[i] != 0 && freq[i] <= v2 && i != c1)
                {
                    v2 = freq[i];
                    c2 = i;
                }
            }

            if (c2 < 0)
            {
                break;
            }

            freq[c1] += freq[c2];
            freq[c2] = 0;
            codeSize[c1]++;
            while (others[c1] >= 0)
            {
                c1 = others[c1];
                codeSize[c1]++;
            }

            others[c1] = c2;
            codeSize[c2]++;
            while (others[c2] >= 0)
            {
                c2 = others[c2];
                codeSize[c2]++;
            }
        }

        var bits = new int[33];
        for (var i = 0; i <= 256; i++)
        {
            if (codeSize[i] > 0)
            {
                bits[Math.Min(codeSize[i], 32)]++;
            }
        }

        // Limit code lengths to 16 (K.2, Figure K.3).
        for (var i = 32; i > 16; i--)
        {
            while (bits[i] > 0)
            {
                var j = i - 2;
                while (bits[j] == 0)
                {
                    j--;
                }

                bits[i] -= 2;
                bits[i - 1]++;
                bits[j + 1] += 2;
                bits[j]--;
            }
        }

        // Remove the reserved code point from the longest length.
        var last = 16;
        while (bits[last] == 0)
        {
            last--;
        }

        bits[last]--;

        var table = new HuffmanEncodeTable();
        for (var i = 1; i <= 16; i++)
        {
            table.Counts[i - 1] = (byte)bits[i];
        }

        var symbols = new List<byte>();
        for (var length = 1; length <= 32; length++)
        {
            for (var s = 0; s < 256; s++)
            {
                if (codeSize[s] == length)
                {
                    symbols.Add((byte)s);
                }
            }
        }

        table.Symbols = [.. symbols.Take(table.Counts.Sum(b => b))];
        table.AssignCodes();
        return table;
    }

    /// <summary>Canonical codes from counts and symbols (T.81 Annex C).</summary>
    private void AssignCodes()
    {
        var code = 0;
        var k = 0;
        for (var length = 1; length <= 16; length++)
        {
            for (var i = 0; i < Counts[length - 1]; i++)
            {
                Codes[Symbols[k++]] = (length << 16) | code;
                code++;
            }

            code <<= 1;
        }
    }
}

/// <summary>Writes entropy-coded bits with 0xFF byte stuffing into a growable buffer.</summary>
internal sealed class JpegBitWriter
{
    private byte[] _buffer;
    private int _length;
    private ulong _bits;
    private int _count;

    public JpegBitWriter(int capacity)
    {
        _buffer = new byte[Math.Max(capacity, 256)];
    }

    public ReadOnlySpan<byte> Written => _buffer.AsSpan(0, _length);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Write(int value, int length)
    {
        _bits = (_bits << length) | ((uint)value & ((1u << length) - 1));
        _count += length;
        if (_count >= 32)
        {
            Drain();
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteCode(HuffmanEncodeTable table, int symbol)
    {
        var code = table.Codes[symbol];
        Write(code & 0xFFFF, code >> 16);
    }

    private void Drain()
    {
        if (_length + 16 > _buffer.Length)
        {
            Array.Resize(ref _buffer, _buffer.Length * 2);
        }

        while (_count >= 8)
        {
            var b = (byte)(_bits >> (_count - 8));
            _buffer[_length++] = b;
            if (b == 0xFF)
            {
                _buffer[_length++] = 0;
            }

            _count -= 8;
        }
    }

    /// <summary>Pad the last byte with 1 bits.</summary>
    public void Flush()
    {
        if (_count % 8 != 0)
        {
            Write((1 << (8 - _count % 8)) - 1, 8 - _count % 8);
        }

        Drain();
    }

    /// <summary>Number of magnitude bits of a coefficient (its JPEG "size" category).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Size(int value)
    {
        var magnitude = (uint)(value < 0 ? -value : value);
        return magnitude == 0 ? 0 : 32 - BitOperations.LeadingZeroCount(magnitude);
    }
}
