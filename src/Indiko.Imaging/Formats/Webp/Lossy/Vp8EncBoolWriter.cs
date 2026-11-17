// The interval arithmetic (split, renormalisation) is ported from the boolean encoder in RFC 6386
// "VP8 Data Format and Decoding Guide" (IETF, 2011), section 7.3 (write_bool). Copyright (c) 2010,
// 2011, Google Inc.; the code components of the RFC are under the Revised BSD licence (IETF Trust).
// See NOTICE. The byte output and carry handling are this library's own.

using System.Numerics;
using System.Runtime.CompilerServices;

namespace Indiko.Imaging.Formats.Webp.Lossy;

/// <summary>
/// The boolean entropy encoder of RFC 6386, section 7. The interval arithmetic (split, range,
/// renormalisation below 128) is the specification's; the byte output is buffered differently:
/// a run of 0xFF bytes is held back until it is known whether a carry turns it into zeros, so a
/// carry never has to walk back through bytes already written.
/// </summary>
internal sealed class Vp8EncBoolWriter
{
    private byte[] _buffer;
    private int _position;

    // The range minus one (127 … 254 between calls), the low end of the interval (bits above the
    // current byte boundary are pending output), and the number of bits that low end holds beyond
    // a whole byte (negative while it holds less).
    private int _range = 254;
    private int _value;
    private int _bits = -8;
    private int _run;

    public Vp8EncBoolWriter(int capacity) => _buffer = new byte[Math.Max(capacity, 256)];

    /// <summary>Bytes written so far (pending bytes excluded).</summary>
    public int Length => _position;

    /// <summary>Writes one bool whose probability of being zero is <paramref name="probability"/>/256.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void PutBit(int bit, int probability)
    {
        var split = (_range * probability) >> 8;
        if (bit != 0)
        {
            _value += split + 1;
            _range -= split + 1;
        }
        else
        {
            _range = split;
        }

        if (_range < 127)
        {
            var shift = 7 - BitOperations.Log2((uint)_range + 1);
            _range = ((_range + 1) << shift) - 1;
            _value <<= shift;
            _bits += shift;
            if (_bits > 0)
            {
                Flush();
            }
        }
    }

    /// <summary>Writes recorded token bools (see <see cref="Vp8EncTokenBuffer"/>) with the given coefficient probabilities.</summary>
    public void PutTokens(ReadOnlySpan<ushort> tokens, ReadOnlySpan<byte> probs)
    {
        var range = _range;
        var value = _value;
        var bits = _bits;
        foreach (var token in tokens)
        {
            var probability = (token & 0x4000) != 0 ? token & 0xFF : probs[token & 0x3FFF];
            var split = (range * probability) >> 8;
            if ((token & 0x8000) != 0)
            {
                value += split + 1;
                range -= split + 1;
            }
            else
            {
                range = split;
            }

            if (range < 127)
            {
                var shift = 7 - BitOperations.Log2((uint)range + 1);
                range = ((range + 1) << shift) - 1;
                value <<= shift;
                bits += shift;
                if (bits > 0)
                {
                    _value = value;
                    _bits = bits;
                    Flush();
                    value = _value;
                    bits = _bits;
                }
            }
        }

        _range = range;
        _value = value;
        _bits = bits;
    }

    /// <summary>Writes an unsigned literal of <paramref name="count"/> bits, most significant first, at probability one half.</summary>
    public void PutLiteral(int value, int count)
    {
        for (var bit = count - 1; bit >= 0; bit--)
        {
            PutBit((value >> bit) & 1, 128);
        }
    }

    /// <summary>A flag, and when <paramref name="value"/> is not zero its magnitude and sign (the header's optional signed fields).</summary>
    public void PutOptionalSigned(int value, int count)
    {
        PutBit(value != 0 ? 1 : 0, 128);
        if (value != 0)
        {
            PutLiteral(Math.Abs(value), count);
            PutBit(value < 0 ? 1 : 0, 128);
        }
    }

    /// <summary>Pushes out every remaining bit of the interval's low end and returns the written bytes.</summary>
    public ReadOnlySpan<byte> Finish()
    {
        for (var i = 0; i < 2; i++)
        {
            _value <<= 8;
            _bits += 8;
            while (_bits > 0)
            {
                Flush();
            }
        }

        Ensure(_run);
        for (; _run > 0; _run--)
        {
            _buffer[_position++] = 0xFF;
        }

        return _buffer.AsSpan(0, _position);
    }

    private void Flush()
    {
        var shift = 8 + _bits;
        var bits = _value >> shift;
        _value -= bits << shift;
        _bits -= 8;

        Ensure(_run + 1);
        if ((bits & 0x100) != 0)
        {
            // The carry ripples through the held-back 0xFF bytes into the last byte written.
            if (_position > 0)
            {
                _buffer[_position - 1]++;
            }

            for (; _run > 0; _run--)
            {
                _buffer[_position++] = 0;
            }

            bits &= 0xFF;
        }

        if (bits == 0xFF)
        {
            _run++;
            return;
        }

        for (; _run > 0; _run--)
        {
            _buffer[_position++] = 0xFF;
        }

        _buffer[_position++] = (byte)bits;
    }

    private void Ensure(int extra)
    {
        if (_position + extra > _buffer.Length)
        {
            Array.Resize(ref _buffer, Math.Max(_buffer.Length * 2, _position + extra + 256));
        }
    }
}
