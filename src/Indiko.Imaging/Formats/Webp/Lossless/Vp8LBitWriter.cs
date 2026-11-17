using System.Buffers.Binary;
using System.Runtime.CompilerServices;

namespace Indiko.Imaging.Formats.Webp.Lossless;

/// <summary>Least-significant-bit-first writer into a growable buffer.</summary>
internal sealed class Vp8LBitWriter(int capacity = 4096)
{
    private byte[] _buffer = new byte[Math.Max(capacity, 64)];
    private int _pos;
    private ulong _acc;
    private int _count;

    /// <summary>Bits written so far.</summary>
    public long BitLength => (long)_pos * 8 + _count;

    /// <summary>Writes up to 32 bits.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Write(uint value, int bits)
    {
        _acc |= (ulong)value << _count;
        _count += bits;
        if (_count >= 32)
        {
            Flush32();
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void Flush32()
    {
        if (_pos + 4 > _buffer.Length)
        {
            Array.Resize(ref _buffer, _buffer.Length * 2);
        }

        BinaryPrimitives.WriteUInt32LittleEndian(_buffer.AsSpan(_pos), (uint)_acc);
        _pos += 4;
        _acc >>= 32;
        _count -= 32;
    }

    /// <summary>Appends everything another writer holds, at the current bit position.</summary>
    public void Append(Vp8LBitWriter other)
    {
        var bytes = other._buffer.AsSpan(0, other._pos);
        var i = 0;
        if (_count == 0 && (_pos & 3) == 0)
        {
            Ensure(bytes.Length);
            bytes.CopyTo(_buffer.AsSpan(_pos));
            _pos += bytes.Length;
            i = bytes.Length;
        }

        for (; i + 4 <= bytes.Length; i += 4)
        {
            Write(BinaryPrimitives.ReadUInt32LittleEndian(bytes[i..]), 32);
        }

        for (; i < bytes.Length; i++)
        {
            Write(bytes[i], 8);
        }

        var acc = other._acc;
        var count = other._count;
        while (count > 0)
        {
            var n = Math.Min(count, 32);
            Write((uint)(acc & ((1ul << n) - 1)), n);
            acc >>= n;
            count -= n;
        }
    }

    private void Ensure(int extra)
    {
        if (_pos + extra + 8 > _buffer.Length)
        {
            Array.Resize(ref _buffer, Math.Max(_buffer.Length * 2, _pos + extra + 8));
        }
    }

    /// <summary>The bytes written, the last one padded with zero bits.</summary>
    public byte[] ToArray()
    {
        var result = new byte[_pos + (_count + 7) / 8];
        _buffer.AsSpan(0, _pos).CopyTo(result);
        var acc = _acc;
        for (var i = _pos; i < result.Length; i++)
        {
            result[i] = (byte)acc;
            acc >>= 8;
        }

        return result;
    }
}
