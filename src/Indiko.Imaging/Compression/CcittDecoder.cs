using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Indiko.Imaging.Compression;

/// <summary>
/// Decodes CCITT modified Huffman (TIFF Compression 2), ITU-T T.4 one- and two-dimensional
/// (Compression 3) and ITU-T T.6 (Compression 4) into packed bilevel rows.
/// </summary>
/// <remarks>
/// Rows are held as changing elements -- the positions where the colour changes, starting from
/// white -- as T.4 section 4.2.1.3.1 defines them. The two-dimensional modes work on those
/// positions only; pixels are written once per row, as runs.
/// </remarks>
internal static class CcittDecoder
{
    /// <summary>Total code length of the longest white and black run codes.</summary>
    private const int WhiteMaxBits = 12;
    private const int BlackMaxBits = 13;

    /// <summary>Length field value that marks a primary entry as a pointer to a second-level table.</summary>
    private const int Indirect = 31;

    /// <summary>
    /// Run tables. The first 256 entries are indexed by the next 8 bits; codes longer than 8 bits
    /// continue in a second-level table indexed by the bits that follow. Entry: run &lt;&lt; 5 | length;
    /// 0 is not a code; length <see cref="Indirect"/> means the run field is the offset of the second level.
    /// </summary>
    private static readonly int[] WhiteRuns = BuildRunTable(black: false);
    private static readonly int[] BlackRuns = BuildRunTable(black: true);

    /// <summary>Mode table, indexed by the next 7 bits: mode &lt;&lt; 3 | length; 0 for seven zeros (EOL, EOFB or damage).</summary>
    private static readonly byte[] Modes = BuildModeTable();

    /// <summary>Bit-reversal of every byte value, for FillOrder 2.</summary>
    internal static readonly byte[] ReversedBits = BuildReversal();

    /// <summary>
    /// Decodes up to <paramref name="rows"/> rows into packed 1-bit rows, most significant bit first, 1 = black,
    /// each row starting at row * <paramref name="stride"/> in <paramref name="output"/>.
    /// </summary>
    /// <returns>The number of rows decoded; fewer than requested means the data ended or was damaged at that row.</returns>
    /// <exception cref="InvalidImageContentException">The width is not positive or the stride is too small for it.</exception>
    public static int Decode(ReadOnlySpan<byte> data, in CcittParameters parameters, int rows, Span<byte> output, int stride)
    {
        var width = parameters.Width;
        if (width <= 0)
        {
            throw new InvalidImageContentException("A CCITT-coded image must be at least one pixel wide.");
        }

        var rowBytes = (width + 7) >> 3;
        if (stride < rowBytes)
        {
            throw new InvalidImageContentException("The row stride is too small for the CCITT image width.");
        }

        if (rows <= 0)
        {
            return 0;
        }

        if (output.Length < (long)(rows - 1) * stride + rowBytes)
        {
            throw new ArgumentException("The output is too small for the requested rows.", nameof(output));
        }

        byte[]? reversed = null;
        var changesA = ArrayPool<int>.Shared.Rent(width + 4);
        var changesB = ArrayPool<int>.Shared.Rent(width + 4);
        try
        {
            if (parameters.LsbFirst)
            {
                reversed = ArrayPool<byte>.Shared.Rent(data.Length);
                var table = ReversedBits;
                for (var i = 0; i < data.Length; i++)
                {
                    reversed[i] = table[data[i]];
                }

                data = reversed.AsSpan(0, data.Length);
            }

            return DecodeRows(data, parameters, rows, output, stride, changesA, changesB);
        }
        finally
        {
            ArrayPool<int>.Shared.Return(changesA);
            ArrayPool<int>.Shared.Return(changesB);
            if (reversed is not null)
            {
                ArrayPool<byte>.Shared.Return(reversed);
            }
        }
    }

    private static int DecodeRows(
        ReadOnlySpan<byte> data, in CcittParameters parameters, int rows, Span<byte> output, int stride, int[] changesA, int[] changesB)
    {
        var width = parameters.Width;
        var rowBytes = (width + 7) >> 3;
        var scheme = parameters.Scheme;
        var reader = new CcittBitReader(data);

        // The imaginary all-white reference row above the first.
        var reference = changesA;
        var coding = changesB;
        reference[0] = reference[1] = reference[2] = width;

        var row = 0;
        for (; row < rows; row++)
        {
            bool twoDimensional;
            if (scheme == CcittScheme.T6)
            {
                twoDimensional = true;
            }
            else if (scheme == CcittScheme.T4)
            {
                // Every row should follow an EOL; a missing one is tolerated.
                var endOfLine = reader.SkipEndOfLine();
                twoDimensional = parameters.TwoDimensional && reader.ReadBit() == 0;

                // A second EOL straight after the first is RTC: the end of the page.
                if (endOfLine && reader.AtEndOfLine())
                {
                    break;
                }
            }
            else
            {
                twoDimensional = false;
            }

            if (reader.PastEnd)
            {
                break;
            }

            var count = twoDimensional
                ? DecodeTwoDimensional(ref reader, reference, coding, width)
                : DecodeOneDimensional(ref reader, coding, width);
            if (count < 0 || reader.PastEnd)
            {
                break;
            }

            var target = output.Slice(row * stride, rowBytes);
            target.Clear();
            WriteRuns(target, coding, count, width);

            if (scheme == CcittScheme.ModifiedHuffman)
            {
                reader.AlignToByte();
            }

            (reference, coding) = (coding, reference);
        }

        return row;
    }

    /// <summary>Decodes one row of alternating white and black runs. Returns the number of changing elements, or -1.</summary>
    private static int DecodeOneDimensional(ref CcittBitReader reader, int[] coding, int width)
    {
        var a0 = 0;
        var n = 0;
        var black = false;
        while (a0 < width)
        {
            var run = ReadRun(ref reader, black ? BlackRuns : WhiteRuns, black ? BlackMaxBits : WhiteMaxBits, width);
            if (run < 0)
            {
                return -1;
            }

            a0 += run;
            if (a0 > width)
            {
                return -1;
            }

            if (a0 < width)
            {
                if (n == width)
                {
                    return -1;
                }

                coding[n++] = a0;
            }

            black = !black;
        }

        coding[n] = coding[n + 1] = coding[n + 2] = width;
        return n;
    }

    /// <summary>Decodes one row coded against <paramref name="reference"/>. Returns the number of changing elements, or -1.</summary>
    private static int DecodeTwoDimensional(ref CcittBitReader reader, int[] reference, int[] coding, int width)
    {
        // Positions are signed; a0 starts on the imaginary white element before the row.
        ref var refs = ref MemoryMarshal.GetArrayDataReference(reference);
        ref var codes = ref MemoryMarshal.GetArrayDataReference(coding);
        var modes = Modes;
        var a0 = -1;
        var colour = 0;
        var bi = 0;
        var n = 0;
        while (a0 < width)
        {
            reader.EnsureBits();
            var entry = modes[reader.Peek(7)];
            if (entry == 0)
            {
                return -1;
            }

            reader.Consume(entry & 7);
            var mode = (CcittCodes.Mode)(entry >> 3);

            // b1: the first changing element on the reference row to the right of a0 whose colour is
            // opposite to a0's; changing elements alternate, so its index parity equals a0's colour.
            while (Unsafe.Add(ref refs, bi) <= a0)
            {
                bi++;
            }

            bi += (bi & 1) ^ colour;
            var b1 = Unsafe.Add(ref refs, bi);

            if (mode == CcittCodes.Mode.Pass)
            {
                a0 = Unsafe.Add(ref refs, bi + 1);
                bi += 2;
                continue;
            }

            if (mode == CcittCodes.Mode.Horizontal)
            {
                var start = a0 < 0 ? 0 : a0;
                var first = ReadRun(ref reader, colour == 0 ? WhiteRuns : BlackRuns, colour == 0 ? WhiteMaxBits : BlackMaxBits, width);
                if (first < 0)
                {
                    return -1;
                }

                var second = ReadRun(ref reader, colour == 0 ? BlackRuns : WhiteRuns, colour == 0 ? BlackMaxBits : WhiteMaxBits, width);
                if (second < 0)
                {
                    return -1;
                }

                var a1 = start + first;
                var a2 = a1 + second;
                if (a2 > width || n > width - 1)
                {
                    return -1;
                }

                if (a1 < width)
                {
                    Unsafe.Add(ref codes, n++) = a1;
                    if (a2 < width)
                    {
                        Unsafe.Add(ref codes, n++) = a2;
                    }
                }

                a0 = a2;
                continue;
            }

            if (mode == CcittCodes.Mode.Extension)
            {
                // Uncompressed mode and other extensions are not supported.
                return -1;
            }

            // Vertical: a1 = b1 + delta, delta from VL3 to VR3.
            var v = b1 + VerticalDelta(mode);
            if (v < a0 || v < 0 || v > width || n > width)
            {
                return -1;
            }

            if (v < width)
            {
                Unsafe.Add(ref codes, n++) = v;
            }

            a0 = v;
            colour ^= 1;
            if (bi > 0)
            {
                bi--;
            }
        }

        Unsafe.Add(ref codes, n) = width;
        Unsafe.Add(ref codes, n + 1) = width;
        Unsafe.Add(ref codes, n + 2) = width;
        return n;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int VerticalDelta(CcittCodes.Mode mode) => mode switch
    {
        CcittCodes.Mode.Vertical0 => 0,
        CcittCodes.Mode.VerticalRight1 => 1,
        CcittCodes.Mode.VerticalRight2 => 2,
        CcittCodes.Mode.VerticalRight3 => 3,
        CcittCodes.Mode.VerticalLeft1 => -1,
        CcittCodes.Mode.VerticalLeft2 => -2,
        _ => -3,
    };

    /// <summary>Reads make-up codes and one terminating code. Returns the run length, or -1 for a bad code.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ReadRun(ref CcittBitReader reader, int[] table, int maxBits, int width)
    {
        var total = 0;
        while (true)
        {
            reader.EnsureBits();
            var entry = table[reader.Peek(8)];
            if ((entry & 31) == Indirect)
            {
                entry = table[(entry >> 5) + (reader.Peek(maxBits) & ((1 << (maxBits - 8)) - 1))];
            }

            var length = entry & 31;
            if (length == 0)
            {
                return -1;
            }

            reader.Consume(length);
            var run = entry >> 5;
            total += run;
            if (run < 64)
            {
                return total;
            }

            if (total > width)
            {
                return -1;
            }
        }
    }

    /// <summary>Sets the black runs -- from each even changing element to the next -- in a cleared row.</summary>
    private static void WriteRuns(Span<byte> row, int[] changes, int count, int width)
    {
        ref var start = ref MemoryMarshal.GetReference(row);
        for (var i = 0; i < count; i += 2)
        {
            var x0 = changes[i];
            var x1 = i + 1 < count ? changes[i + 1] : width;
            if (x1 <= x0)
            {
                continue;
            }

            var first = x0 >> 3;
            var last = (x1 - 1) >> 3;
            var headMask = (byte)(0xFF >> (x0 & 7));
            var tailMask = (byte)(0xFF << (7 - ((x1 - 1) & 7)));
            if (first == last)
            {
                Unsafe.Add(ref start, first) |= (byte)(headMask & tailMask);
                continue;
            }

            Unsafe.Add(ref start, first) |= headMask;
            var middle = last - first - 1;
            if (middle > 16)
            {
                row.Slice(first + 1, middle).Fill(0xFF);
            }
            else
            {
                for (var k = first + 1; k < last; k++)
                {
                    Unsafe.Add(ref start, k) = 0xFF;
                }
            }

            Unsafe.Add(ref start, last) |= tailMask;
        }
    }

    private static int[] BuildRunTable(bool black)
    {
        var maxBits = black ? BlackMaxBits : WhiteMaxBits;
        var subBits = maxBits - 8;
        var table = new List<int>(new int[256]);
        var terminating = black ? CcittCodes.BlackTerminating : CcittCodes.WhiteTerminating;
        var makeup = black ? CcittCodes.BlackMakeup : CcittCodes.WhiteMakeup;

        void Add(string text, int run)
        {
            var (bits, length) = CcittCodes.Parse(text);
            var entry = (run << 5) | length;
            if (length <= 8)
            {
                var first = bits << (8 - length);
                for (var k = 0; k < 1 << (8 - length); k++)
                {
                    table[first + k] = entry;
                }

                return;
            }

            var prefix = bits >> (length - 8);
            if (table[prefix] == 0)
            {
                table[prefix] = (table.Count << 5) | Indirect;
                table.AddRange(new int[1 << subBits]);
            }

            var offset = table[prefix] >> 5;
            var low = (bits << (maxBits - length)) & ((1 << subBits) - 1);
            for (var k = 0; k < 1 << (maxBits - length); k++)
            {
                table[offset + low + k] = entry;
            }
        }

        for (var run = 0; run < 64; run++)
        {
            Add(terminating[run], run);
        }

        for (var i = 0; i < makeup.Length; i++)
        {
            Add(makeup[i], (i + 1) * 64);
        }

        for (var i = 0; i < CcittCodes.ExtendedMakeup.Length; i++)
        {
            Add(CcittCodes.ExtendedMakeup[i], 1792 + i * 64);
        }

        return [.. table];
    }

    private static byte[] BuildModeTable()
    {
        var table = new byte[128];
        for (var mode = 0; mode < CcittCodes.ModeCodes.Length; mode++)
        {
            var (bits, length) = CcittCodes.Parse(CcittCodes.ModeCodes[mode]);
            var first = bits << (7 - length);
            for (var k = 0; k < 1 << (7 - length); k++)
            {
                table[first + k] = (byte)((mode << 3) | length);
            }
        }

        return table;
    }

    private static byte[] BuildReversal()
    {
        var table = new byte[256];
        for (var i = 0; i < 256; i++)
        {
            var r = 0;
            for (var b = 0; b < 8; b++)
            {
                r |= ((i >> b) & 1) << (7 - b);
            }

            table[i] = (byte)r;
        }

        return table;
    }
}

/// <summary>An MSB-first bit reader over a 64-bit buffer refilled eight bytes at a time; reads zeros past the end.</summary>
internal ref struct CcittBitReader
{
    private readonly ReadOnlySpan<byte> _data;
    private ulong _bits;
    private int _count;
    private int _position;

    public CcittBitReader(ReadOnlySpan<byte> data)
    {
        _data = data;
        Refill();
    }

    /// <summary>True when more bits have been consumed than the data holds.</summary>
    public readonly bool PastEnd => (long)_position * 8 - _count > (long)_data.Length * 8;

    /// <summary>Makes at least 32 bits available.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void EnsureBits()
    {
        if (_count < 32)
        {
            Refill();
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly int Peek(int bits) => (int)(_bits >> (64 - bits));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Consume(int bits)
    {
        _bits <<= bits;
        _count -= bits;
    }

    public int ReadBit()
    {
        EnsureBits();
        var bit = (int)(_bits >> 63);
        Consume(1);
        return bit;
    }

    /// <summary>Skips to the next byte boundary of the data.</summary>
    public void AlignToByte() => Consume(_count & 7);

    /// <summary>True when the next bits are an EOL, with or without fill before it (eleven or more zeros, then a one).</summary>
    public readonly bool AtEndOfLine()
    {
        var copy = this;
        return copy.SkipEndOfLine();
    }

    /// <summary>Skips fill bits and an EOL if one comes next; returns false and consumes nothing otherwise.</summary>
    public bool SkipEndOfLine()
    {
        EnsureBits();
        if (_bits >> 53 != 0)
        {
            return false;
        }

        // Eleven or more zeros: fill, then the one that ends the EOL.
        while (true)
        {
            EnsureBits();
            var zeros = BitOperations.LeadingZeroCount(_bits);
            if (zeros < _count)
            {
                Consume(zeros + 1);
                return true;
            }

            Consume(_count);
            if (PastEnd)
            {
                return false;
            }
        }
    }

    private void Refill()
    {
        if (_position + 8 <= _data.Length)
        {
            _bits |= BinaryPrimitives.ReadUInt64BigEndian(_data.Slice(_position)) >> _count;
            _position += (63 - _count) >> 3;
            _count |= 56;
            return;
        }

        while (_count <= 56)
        {
            ulong next = _position < _data.Length ? _data[_position] : (byte)0;
            _bits |= next << (56 - _count);
            _position++;
            _count += 8;
        }
    }
}
