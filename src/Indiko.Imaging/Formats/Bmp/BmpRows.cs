using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using Indiko.Imaging.Conversion;

namespace Indiko.Imaging.Formats.Bmp;

/// <summary>How one stored row of an uncompressed bitmap becomes a row of RGB or RGBA bytes.</summary>
internal enum DibRowKind
{
    Indexed,
    Bgr24,
    Bgrx32,
    Bgra32,
    Bitfields16,
    Bitfields32,
}

/// <summary>
/// One channel of a bitfield pixel: the bits a mask selects, scaled to 8 bits exactly as
/// v × 255 / max, rounded. Wide masks keep a lookup table; masks over 16 bits compute.
/// </summary>
internal sealed class DibChannel
{
    private readonly uint _mask;
    private readonly int _shift;
    private readonly ulong _max;
    private readonly byte[]? _lut;
    private readonly byte _empty;

    public DibChannel(uint mask, byte empty)
    {
        _mask = mask;
        _empty = empty;
        if (mask == 0)
        {
            return;
        }

        _shift = BitOperations.TrailingZeroCount(mask);
        _max = mask >> _shift;
        if (_max <= 0xFFFF)
        {
            _lut = new byte[_max + 1];
            for (ulong v = 0; v <= _max; v++)
            {
                _lut[v] = (byte)(((v * 255) + (_max / 2)) / _max);
            }
        }
    }

    public bool IsEmpty => _mask == 0;

    /// <summary>Whether this channel is exactly the byte at <paramref name="byteIndex"/> of a 32-bit pixel.</summary>
    public bool IsByte(int byteIndex) => _mask == 0xFFu << (byteIndex * 8);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public byte Scale(uint pixel)
    {
        if (_mask == 0)
        {
            return _empty;
        }

        var v = (pixel & _mask) >> _shift;
        return _lut is not null ? _lut[v] : (byte)(((v * 255UL) + (_max / 2)) / _max);
    }
}

/// <summary>Converts stored rows to RGB or RGBA.</summary>
internal sealed class DibRowDecoder
{
    private readonly DibRowKind _kind;
    private readonly int _bits;
    private readonly int _outputBytes;
    private readonly uint[]? _palette;
    private readonly DibChannel? _r, _g, _b, _a;

    public DibRowDecoder(in DibHeader header, uint[]? palette, bool rgba, bool iconAlpha)
    {
        _bits = header.BitsPerPixel;
        _outputBytes = rgba ? 4 : 3;
        _palette = palette;
        if (_bits <= 8)
        {
            _kind = DibRowKind.Indexed;
            return;
        }

        if (_bits == 24)
        {
            _kind = DibRowKind.Bgr24;
            return;
        }

        // An icon's 32-bit image always carries alpha in its fourth byte.
        var alphaMask = iconAlpha && _bits == 32 && header.Compression == DibCompression.Rgb ? 0xFF000000u : header.AlphaMask;
        _r = new DibChannel(header.RedMask, 0);
        _g = new DibChannel(header.GreenMask, 0);
        _b = new DibChannel(header.BlueMask, 0);
        _a = new DibChannel(rgba ? alphaMask : 0, 255);
        if (_bits == 32 && _r.IsByte(2) && _g.IsByte(1) && _b.IsByte(0) && (_a.IsEmpty || _a.IsByte(3)))
        {
            _kind = rgba && !_a.IsEmpty ? DibRowKind.Bgra32 : DibRowKind.Bgrx32;
        }
        else
        {
            _kind = _bits == 16 ? DibRowKind.Bitfields16 : DibRowKind.Bitfields32;
        }
    }

    /// <summary>Convert <paramref name="width"/> pixels of <paramref name="source"/> into <paramref name="destination"/>.</summary>
    public void Decode(ReadOnlySpan<byte> source, Span<byte> destination, int width)
    {
        switch (_kind)
        {
            case DibRowKind.Indexed:
                Indexed(source, destination, width);
                break;
            case DibRowKind.Bgr24 when _outputBytes == 3:
                FastPaths.SwapRb3(source, destination, width);
                break;
            case DibRowKind.Bgr24:
                FastPaths.Rgb8ToRgba8(source, destination, width);
                FastPaths.SwapRb4(destination, destination, width);
                break;
            case DibRowKind.Bgrx32 when _outputBytes == 3:
                BgrxToRgb(source, destination, width);
                break;
            case DibRowKind.Bgrx32:
                FastPaths.SwapRb4(source, destination, width);
                SetOpaque(destination, width);
                break;
            case DibRowKind.Bgra32:
                FastPaths.SwapRb4(source, destination, width);
                break;
            default:
                Bitfields(source, destination, width);
                break;
        }
    }

    private void Indexed(ReadOnlySpan<byte> source, Span<byte> destination, int width)
    {
        ref var p = ref MemoryMarshal.GetArrayDataReference(_palette!);
        ref var d = ref MemoryMarshal.GetReference(destination);
        if (_bits == 8)
        {
            if (_outputBytes == 4)
            {
                for (var x = 0; x < width; x++)
                {
                    Unsafe.WriteUnaligned(ref Unsafe.Add(ref d, x * 4), Unsafe.Add(ref p, source[x]));
                }
            }
            else
            {
                // Four-byte stores three bytes apart; the last pixel is written byte by byte.
                for (var x = 0; x < width - 1; x++)
                {
                    Unsafe.WriteUnaligned(ref Unsafe.Add(ref d, x * 3), Unsafe.Add(ref p, source[x]));
                }

                WriteLast3(destination, width, Unsafe.Add(ref p, source[width - 1]));
            }

            return;
        }

        var bits = _bits;
        var perByte = 8 / bits;
        var mask = (1 << bits) - 1;
        for (var x = 0; x < width; x++)
        {
            var shift = (perByte - 1 - (x % perByte)) * bits;
            var color = Unsafe.Add(ref p, (source[x / perByte] >> shift) & mask);
            if (_outputBytes == 4)
            {
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref d, x * 4), color);
            }
            else if (x < width - 1)
            {
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref d, x * 3), color);
            }
            else
            {
                WriteLast3(destination, width, color);
            }
        }
    }

    private static void WriteLast3(Span<byte> destination, int width, uint color)
    {
        var i = (width - 1) * 3;
        destination[i] = (byte)color;
        destination[i + 1] = (byte)(color >> 8);
        destination[i + 2] = (byte)(color >> 16);
    }

    private void Bitfields(ReadOnlySpan<byte> source, Span<byte> destination, int width)
    {
        var (r, g, b, a) = (_r!, _g!, _b!, _a!);
        var n = _outputBytes;
        var wide = _bits == 32;
        for (var x = 0; x < width; x++)
        {
            var v = wide ? BinaryPrimitives.ReadUInt32LittleEndian(source[(x * 4)..]) : BinaryPrimitives.ReadUInt16LittleEndian(source[(x * 2)..]);
            var o = x * n;
            destination[o] = r.Scale(v);
            destination[o + 1] = g.Scale(v);
            destination[o + 2] = b.Scale(v);
            if (n == 4)
            {
                destination[o + 3] = a.Scale(v);
            }
        }
    }

    private static readonly Vector128<byte> BgrxToRgbMask = Vector128.Create((byte)2, 1, 0, 6, 5, 4, 10, 9, 8, 14, 13, 12, 0x80, 0x80, 0x80, 0x80);

    /// <summary>B, G, R, unused → R, G, B.</summary>
    public static void BgrxToRgb(ReadOnlySpan<byte> source, Span<byte> destination, int count)
    {
        ref var s = ref MemoryMarshal.GetReference(source);
        ref var d = ref MemoryMarshal.GetReference(destination);
        var dstBytes = count * 3;
        int i = 0, j = 0, p = 0;

        if (Avx2.IsSupported)
        {
            // Two lanes of four pixels; each lane's 12 bytes are stored separately.
            var mask = Vector256.Create(BgrxToRgbMask, BgrxToRgbMask);
            for (; j + 28 <= dstBytes; i += 32, j += 24, p += 8)
            {
                var v = Avx2.Shuffle(Vector256.LoadUnsafe(ref s, (nuint)i), mask);
                v.GetLower().StoreUnsafe(ref d, (nuint)j);
                v.GetUpper().StoreUnsafe(ref d, (nuint)(j + 12));
            }
        }

        // Each step writes 16 bytes of which 12 are valid; the next step overwrites the rest.
        for (; j + 16 <= dstBytes; i += 16, j += 12, p += 4)
        {
            Vector128.Shuffle(Vector128.LoadUnsafe(ref s, (nuint)i), BgrxToRgbMask).StoreUnsafe(ref d, (nuint)j);
        }

        for (; p < count; p++, i += 4, j += 3)
        {
            Unsafe.Add(ref d, j) = Unsafe.Add(ref s, i + 2);
            Unsafe.Add(ref d, j + 1) = Unsafe.Add(ref s, i + 1);
            Unsafe.Add(ref d, j + 2) = Unsafe.Add(ref s, i);
        }
    }

    /// <summary>Set every fourth byte to 255.</summary>
    public static void SetOpaque(Span<byte> rgba, int count)
    {
        var words = MemoryMarshal.Cast<byte, uint>(rgba[..(count * 4)]);
        var i = 0;
        if (Vector256.IsHardwareAccelerated)
        {
            var alpha = Vector256.Create(0xFF000000u);
            for (; i + 8 <= words.Length; i += 8)
            {
                (Vector256.Create<uint>(words[i..]) | alpha).CopyTo(words[i..]);
            }
        }

        for (; i < words.Length; i++)
        {
            words[i] |= 0xFF000000u;
        }
    }
}
