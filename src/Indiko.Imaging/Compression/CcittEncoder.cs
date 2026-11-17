using System.Buffers;
using System.Numerics;

namespace Indiko.Imaging.Compression;

/// <summary>
/// Encodes packed bilevel rows as CCITT modified Huffman (TIFF Compression 2), ITU-T T.4 one- or
/// two-dimensional (Compression 3) or ITU-T T.6 (Compression 4).
/// </summary>
/// <remarks>
/// Each row is first reduced to its changing elements; the coding procedures of T.4 section 4.2
/// (one-dimensional runs) and 4.2.1.3 (pass, vertical and horizontal modes) then work on those
/// positions alone.
/// </remarks>
internal static class CcittEncoder
{
    /// <summary>The K parameter of T.4 two-dimensional coding: one 1D row, then K - 1 2D rows.</summary>
    private const int K = 4;

    /// <summary>Code words as bits &lt;&lt; 4 | length: terminating codes 0-63, then make-up codes 64-2560 by index run / 64 - 1 + 64.</summary>
    private static readonly int[] WhiteCodes = BuildRunCodes(black: false);
    private static readonly int[] BlackCodes = BuildRunCodes(black: true);
    private static readonly int[] ModeCodes = BuildModeCodes();

    /// <summary>
    /// Encodes <paramref name="rows"/> packed 1-bit rows (MSB first, 1 = black, row r at r * <paramref name="stride"/>)
    /// and appends the coded bytes to <paramref name="output"/>.
    /// </summary>
    public static void Encode(ReadOnlySpan<byte> input, int stride, int rows, in CcittParameters parameters, IBufferWriter<byte> output)
    {
        ArgumentNullException.ThrowIfNull(output);
        var width = parameters.Width;
        if (width <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(parameters), "The width must be positive.");
        }

        var rowBytes = (width + 7) >> 3;
        if (stride < rowBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(stride), "The stride is too small for the width.");
        }

        if (rows <= 0)
        {
            return;
        }

        if (input.Length < (long)(rows - 1) * stride + rowBytes)
        {
            throw new ArgumentException("The input is too small for the rows.", nameof(input));
        }

        var reference = ArrayPool<int>.Shared.Rent(width + 4);
        var coding = ArrayPool<int>.Shared.Rent(width + 4);
        var sink = new BitSink(output, parameters.LsbFirst);
        try
        {
            reference[0] = reference[1] = reference[2] = width;
            var scheme = parameters.Scheme;
            for (var row = 0; row < rows; row++)
            {
                FindChanges(input.Slice(row * stride, rowBytes), width, coding);
                switch (scheme)
                {
                    case CcittScheme.ModifiedHuffman:
                        EncodeOneDimensional(sink, coding, width);
                        sink.AlignToByte();
                        break;
                    case CcittScheme.T4:
                        if (parameters.ByteAlignedEol)
                        {
                            // Fill so that the EOL ends on a byte boundary.
                            sink.Write(0, (int)((8 - ((sink.BitPosition + 12) & 7)) & 7));
                        }

                        sink.Write(1, 12);
                        if (parameters.TwoDimensional)
                        {
                            var oneDimensional = row % K == 0;
                            sink.Write(oneDimensional ? 1 : 0, 1);
                            if (oneDimensional)
                            {
                                EncodeOneDimensional(sink, coding, width);
                            }
                            else
                            {
                                EncodeTwoDimensional(sink, reference, coding, width);
                            }
                        }
                        else
                        {
                            EncodeOneDimensional(sink, coding, width);
                        }

                        break;
                    default:
                        EncodeTwoDimensional(sink, reference, coding, width);
                        break;
                }

                (reference, coding) = (coding, reference);
            }

            if (scheme == CcittScheme.T6)
            {
                // EOFB: two EOLs.
                sink.Write(1, 12);
                sink.Write(1, 12);
            }

            sink.AlignToByte();
            sink.Flush();
        }
        finally
        {
            ArrayPool<int>.Shared.Return(reference);
            ArrayPool<int>.Shared.Return(coding);
        }
    }

    /// <summary>Writes the changing elements of a row into <paramref name="changes"/>, followed by three sentinels equal to the width.</summary>
    private static void FindChanges(ReadOnlySpan<byte> row, int width, int[] changes)
    {
        var n = 0;
        var x = 0;
        var invert = 0;
        var last = (width - 1) >> 3;
        while (true)
        {
            // Find the first pixel at or after x that differs from the current colour.
            var i = x >> 3;
            var b = (row[i] ^ invert) & (0xFF >> (x & 7));
            while (b == 0)
            {
                if (++i > last)
                {
                    goto Done;
                }

                b = row[i] ^ invert;
            }

            x = (i << 3) + BitOperations.LeadingZeroCount((uint)b) - 24;
            if (x >= width)
            {
                break;
            }

            changes[n++] = x;
            invert ^= 0xFF;
        }

    Done:
        changes[n] = changes[n + 1] = changes[n + 2] = width;
    }

    private static void EncodeOneDimensional(BitSink sink, int[] changes, int width)
    {
        var previous = 0;
        var black = false;
        for (var i = 0; ; i++)
        {
            var x = changes[i];
            WriteRun(sink, black ? BlackCodes : WhiteCodes, x - previous);
            if (x >= width)
            {
                return;
            }

            previous = x;
            black = !black;
        }
    }

    private static void EncodeTwoDimensional(BitSink sink, int[] reference, int[] coding, int width)
    {
        var a0 = -1;
        var colour = 0;
        var ai = 0;
        var bi = 0;
        while (a0 < width)
        {
            while (coding[ai] <= a0)
            {
                ai++;
            }

            var a1 = coding[ai];
            while (reference[bi] <= a0)
            {
                bi++;
            }

            bi += (bi & 1) ^ colour;
            var b1 = reference[bi];
            var b2 = reference[bi + 1];

            if (b2 < a1)
            {
                sink.WriteCode(ModeCodes[(int)CcittCodes.Mode.Pass]);
                a0 = b2;
                continue;
            }

            var delta = a1 - b1;
            if (delta is >= -3 and <= 3)
            {
                sink.WriteCode(ModeCodes[VerticalMode(delta)]);
                a0 = a1;
                colour ^= 1;
                if (bi > 0)
                {
                    bi--;
                }

                continue;
            }

            var a2 = coding[ai + 1];
            var start = a0 < 0 ? 0 : a0;
            sink.WriteCode(ModeCodes[(int)CcittCodes.Mode.Horizontal]);
            WriteRun(sink, colour == 0 ? WhiteCodes : BlackCodes, a1 - start);
            WriteRun(sink, colour == 0 ? BlackCodes : WhiteCodes, a2 - a1);
            a0 = a2;
        }
    }

    private static int VerticalMode(int delta) => delta switch
    {
        0 => (int)CcittCodes.Mode.Vertical0,
        1 => (int)CcittCodes.Mode.VerticalRight1,
        2 => (int)CcittCodes.Mode.VerticalRight2,
        3 => (int)CcittCodes.Mode.VerticalRight3,
        -1 => (int)CcittCodes.Mode.VerticalLeft1,
        -2 => (int)CcittCodes.Mode.VerticalLeft2,
        _ => (int)CcittCodes.Mode.VerticalLeft3,
    };

    /// <summary>Writes a run as make-up codes (2560 as often as needed, then the largest that fits) and a terminating code.</summary>
    private static void WriteRun(BitSink sink, int[] codes, int run)
    {
        while (run >= 2560 + 64)
        {
            sink.WriteCode(codes[64 + 39]);
            run -= 2560;
        }

        if (run >= 64)
        {
            sink.WriteCode(codes[64 + run / 64 - 1]);
            run &= 63;
        }

        sink.WriteCode(codes[run]);
    }

    private static int[] BuildRunCodes(bool black)
    {
        var codes = new int[64 + 40];
        for (var run = 0; run < 64; run++)
        {
            codes[run] = Pack(CcittCodes.RunCode(black, run));
        }

        for (var i = 0; i < 40; i++)
        {
            codes[64 + i] = Pack(CcittCodes.RunCode(black, (i + 1) * 64));
        }

        return codes;
    }

    private static int[] BuildModeCodes()
    {
        var codes = new int[CcittCodes.ModeCodes.Length];
        for (var i = 0; i < codes.Length; i++)
        {
            codes[i] = Pack(CcittCodes.ModeCodes[i]);
        }

        return codes;
    }

    private static int Pack(string code)
    {
        var (bits, length) = CcittCodes.Parse(code);
        return (bits << 4) | length;
    }

    /// <summary>Collects bits MSB first and hands whole bytes to the output in blocks.</summary>
    private sealed class BitSink(IBufferWriter<byte> output, bool lsbFirst)
    {
        private readonly byte[] _buffer = new byte[8192];
        private ulong _bits;
        private int _count;
        private int _length;
        private long _flushed;

        /// <summary>Bits written so far.</summary>
        public long BitPosition => (_flushed + _length) * 8 + _count;

        public void WriteCode(int packed) => Write(packed >> 4, packed & 15);

        public void Write(int bits, int length)
        {
            if (length == 0)
            {
                return;
            }

            _bits |= (ulong)(uint)bits << (64 - _count - length);
            _count += length;
            if (_count >= 32)
            {
                Drain();
            }
        }

        public void AlignToByte()
        {
            _count = (_count + 7) & ~7;
            Drain();
        }

        public void Flush()
        {
            Drain();
            FlushBuffer();
        }

        private void FlushBuffer()
        {
            if (_length > 0)
            {
                var span = output.GetSpan(_length);
                _buffer.AsSpan(0, _length).CopyTo(span);
                output.Advance(_length);
                _flushed += _length;
                _length = 0;
            }
        }

        private void Drain()
        {
            while (_count >= 8)
            {
                var b = (byte)(_bits >> 56);
                _buffer[_length++] = lsbFirst ? CcittDecoder.ReversedBits[b] : b;
                _bits <<= 8;
                _count -= 8;
                if (_length == _buffer.Length)
                {
                    FlushBuffer();
                }
            }
        }
    }
}
