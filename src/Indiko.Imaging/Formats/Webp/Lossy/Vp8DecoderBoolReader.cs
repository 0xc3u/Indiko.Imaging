// Portions of this file are derived from the reference decoder in RFC 6386 ("VP8 Data Format and
// Decoding Guide", section 7 and bool_decoder.h in section 20.2), Revised BSD licence (IETF Trust).
// See NOTICE.

using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace Indiko.Imaging.Formats.Webp.Lossy;

/// <summary>
/// The boolean entropy decoder of RFC 6386 section 7, with a 64-bit window: up to seven bytes are
/// shifted in at once instead of one byte every eight bits. Past the end of its data it reads
/// zeros, as the reference decoder does.
/// </summary>
/// <remarks>
/// The state is three numbers and a read position. Hot loops copy them into locals and decode
/// with <see cref="Bit"/>, so they stay in registers; <see cref="GetBit(int)"/> serves the rest.
/// </remarks>
internal struct Vp8DecBoolReader
{
    /// <summary>Holds <see cref="Bits"/> + 8 significant bits; the top eight are compared with the split.</summary>
    public ulong Value;

    /// <summary>How far the comparison window sits above bit 0 of <see cref="Value"/>.</summary>
    public int Bits;

    /// <summary>The current range, 128–255 between calls.</summary>
    public uint Range;

    /// <summary>The next byte to read; past <see cref="End"/> once zeros have been read in.</summary>
    public int Position;

    public readonly int End;

    public readonly byte[] Data;

    public Vp8DecBoolReader(byte[] data, int offset, int length)
    {
        Data = data;
        Position = offset;
        End = offset + length;
        Range = 255;
        Value = 0;
        Bits = -8;
        (Value, Bits, Position) = Refill(data, Position, End, Value, Bits);
    }

    /// <summary>Bytes read past the end of the partition (zeros were used instead). Several is a sign of truncation.</summary>
    public readonly int Overrun => Math.Max(0, Position - End);

    /// <summary>Decode one bool at <paramref name="probability"/>/256 of being 0.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int GetBit(int probability) => Bit(ref Value, ref Bits, ref Range, ref Position, Data, End, probability);

    /// <summary>One bit at probability ½: a sign, or a bit of a literal.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int GetBit() => GetBit(128);

    /// <summary>Decode one bool on state held by the caller.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Bit(ref ulong value, ref int bits, ref uint range, ref int position, byte[] data, int end, int probability)
    {
        var split = 1 + (((range - 1) * (uint)probability) >> 8);
        var big = (ulong)split << bits;
        int bit;
        if (value >= big)
        {
            range -= split;
            value -= big;
            bit = 1;
        }
        else
        {
            range = split;
            bit = 0;
        }

        var shift = BitOperations.LeadingZeroCount(range) - 24;
        range <<= shift;
        bits -= shift;
        if (bits < 0)
        {
            if (position + 8 <= end)
            {
                // Seven more bytes below the window.
                var next = BinaryPrimitives.ReadUInt64BigEndian(data.AsSpan(position, 8));
                value = (value << 56) | (next >> 8);
                position += 7;
                bits += 56;
            }
            else
            {
                (value, bits, position) = Refill(data, position, end, value, bits);
            }
        }

        return bit;
    }

    /// <summary>Negate <paramref name="v"/> if the next bool at probability ½ is set.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Sign(ref ulong value, ref int bits, ref uint range, ref int position, byte[] data, int end, int v)
    {
        // Probability 128: split = 1 + ((range - 1) >> 1).
        var split = (range + 1) >> 1;
        var big = (ulong)split << bits;
        if (value >= big)
        {
            range -= split;
            value -= big;
            v = -v;
        }
        else
        {
            range = split;
        }

        var shift = BitOperations.LeadingZeroCount(range) - 24;
        range <<= shift;
        bits -= shift;
        if (bits < 0)
        {
            if (position + 8 <= end)
            {
                var next = BinaryPrimitives.ReadUInt64BigEndian(data.AsSpan(position, 8));
                value = (value << 56) | (next >> 8);
                position += 7;
                bits += 56;
            }
            else
            {
                (value, bits, position) = Refill(data, position, end, value, bits);
            }
        }

        return v;
    }

    /// <summary>An unsigned literal of <paramref name="bits"/> bits, most significant first (L(n) in RFC 6386).</summary>
    public int GetLiteral(int bits)
    {
        var v = 0;
        while (bits-- > 0)
        {
            v = (v << 1) | GetBit(128);
        }

        return v;
    }

    /// <summary>A magnitude of <paramref name="bits"/> bits followed by a sign bit.</summary>
    public int GetSigned(int bits)
    {
        var v = GetLiteral(bits);
        return GetBit(128) != 0 ? -v : v;
    }

    /// <summary>A flag, and if it is set, a signed value of <paramref name="bits"/> bits; 0 otherwise.</summary>
    public int GetOptionalSigned(int bits) => GetBit(128) != 0 ? GetSigned(bits) : 0;

    /// <summary>A value coded with a tree: positive entries index further pairs, the rest are negated leaves.</summary>
    public int ReadTree(ReadOnlySpan<sbyte> tree, ReadOnlySpan<byte> probabilities)
    {
        var i = 0;
        while ((i = tree[i + GetBit(probabilities[i >> 1])]) > 0)
        {
        }

        return -i;
    }

    /// <summary>Shift in bytes one at a time near the end, zeros past it (counted by the position running on).</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (ulong Value, int Bits, int Position) Refill(byte[] data, int position, int end, ulong value, int bits)
    {
        if (position + 8 <= end)
        {
            var next = BinaryPrimitives.ReadUInt64BigEndian(data.AsSpan(position, 8));
            return ((value << 56) | (next >> 8), bits + 56, position + 7);
        }

        while (bits <= 48)
        {
            if (position < end)
            {
                value = (value << 8) | data[position];
            }
            else if (bits < 0)
            {
                value <<= 8;
            }
            else
            {
                break;
            }

            position++;
            bits += 8;
        }

        return (value, bits, position);
    }
}
