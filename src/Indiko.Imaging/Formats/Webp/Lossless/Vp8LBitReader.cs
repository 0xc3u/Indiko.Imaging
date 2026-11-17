using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Indiko.Imaging.Formats.Webp.Lossless;

/// <summary>
/// Least-significant-bit-first reader over a 64-bit window. Reading past the end yields zero bits
/// and is detected by <see cref="Overrun"/>, so the hot loop needs no end checks.
/// </summary>
internal ref struct Vp8LBitReader
{
    private readonly ReadOnlySpan<byte> _data;
    private ulong _bits;
    private int _count;
    private int _pos;

    public Vp8LBitReader(ReadOnlySpan<byte> data)
    {
        _data = data;
        Refill();
    }

    /// <summary>The buffered bits; at least 32 are valid after <see cref="Refill"/>.</summary>
    public readonly ulong Bits
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _bits;
    }

    /// <summary>True once more bits were consumed than the data holds.</summary>
    public readonly bool Overrun => (long)_pos * 8 - _count > (long)_data.Length * 8;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Refill()
    {
        if (_count < 32)
        {
            if (_pos + 8 <= _data.Length)
            {
                _bits |= Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref MemoryMarshal.GetReference(_data), _pos)) << _count;
                var bytes = (63 - _count) >> 3;
                _pos += bytes;
                _count += bytes << 3;
            }
            else
            {
                RefillSlow();
            }
        }
    }

    private void RefillSlow()
    {
        while (_count <= 56)
        {
            if (_pos < _data.Length)
            {
                _bits |= (ulong)_data[_pos] << _count;
            }

            _pos++;
            _count += 8;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Skip(int n)
    {
        _bits >>= n;
        _count -= n;
    }

    /// <summary>Reads up to 32 bits.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public uint ReadBits(int n)
    {
        Refill();
        var value = (uint)(_bits & ((1ul << n) - 1));
        _bits >>= n;
        _count -= n;
        return value;
    }

    /// <summary>Decodes one symbol with a table built by <see cref="Vp8LHuffman"/>; needs 15 valid bits.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int ReadSymbol(ref uint table)
    {
        var bits = (uint)_bits;
        var e = Unsafe.Add(ref table, (int)(bits & Vp8LHuffman.RootMask));
        var n = (int)(e & 0xFF);
        if (n > Vp8LHuffman.RootBits)
        {
            e = Unsafe.Add(ref table, (int)(e >> 16) + (int)((bits >> Vp8LHuffman.RootBits) & ((1u << (n - Vp8LHuffman.RootBits)) - 1)));
            n = Vp8LHuffman.RootBits + (int)(e & 0xFF);
        }

        _bits >>= n;
        _count -= n;
        return (int)(e >> 16);
    }
}
