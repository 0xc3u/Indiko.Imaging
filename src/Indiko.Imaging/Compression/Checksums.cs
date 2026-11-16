using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace Indiko.Imaging.Compression;

/// <summary>CRC-32 as used by PNG and zlib's gzip (ISO 3309, polynomial 0xEDB88320), slice-by-8.</summary>
internal static class Crc32
{
    private static readonly uint[] Table = BuildTable();

    private static uint[] BuildTable()
    {
        var table = new uint[8 * 256];
        for (uint n = 0; n < 256; n++)
        {
            var c = n;
            for (var k = 0; k < 8; k++)
            {
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            }

            table[n] = c;
        }

        for (var n = 0; n < 256; n++)
        {
            for (var t = 1; t < 8; t++)
            {
                var previous = table[(t - 1) * 256 + n];
                table[t * 256 + n] = (previous >> 8) ^ table[previous & 0xFF];
            }
        }

        return table;
    }

    /// <summary>Continue a CRC. Start with 0.</summary>
    public static uint Update(uint crc, ReadOnlySpan<byte> data)
    {
        ref var t = ref MemoryMarshal.GetArrayDataReference(Table);
        crc = ~crc;
        var i = 0;
        for (; i + 8 <= data.Length; i += 8)
        {
            var one = MemoryMarshal.Read<uint>(data[i..]) ^ crc;
            var two = MemoryMarshal.Read<uint>(data[(i + 4)..]);
            crc = Unsafe.Add(ref t, 7 * 256 + (int)(one & 0xFF))
                ^ Unsafe.Add(ref t, 6 * 256 + (int)((one >> 8) & 0xFF))
                ^ Unsafe.Add(ref t, 5 * 256 + (int)((one >> 16) & 0xFF))
                ^ Unsafe.Add(ref t, 4 * 256 + (int)(one >> 24))
                ^ Unsafe.Add(ref t, 3 * 256 + (int)(two & 0xFF))
                ^ Unsafe.Add(ref t, 2 * 256 + (int)((two >> 8) & 0xFF))
                ^ Unsafe.Add(ref t, 1 * 256 + (int)((two >> 16) & 0xFF))
                ^ Unsafe.Add(ref t, (int)(two >> 24));
        }

        for (; i < data.Length; i++)
        {
            crc = Unsafe.Add(ref t, (int)((crc ^ data[i]) & 0xFF)) ^ (crc >> 8);
        }

        return ~crc;
    }
}

/// <summary>Adler-32 (RFC 1950), vectorised.</summary>
internal static class Adler32
{
    private const uint Mod = 65521;

    // Blocks between reductions; with 64-bit sums any size works, this keeps the vector lanes from overflowing.
    private const int Nmax = 5552;

    /// <summary>Continue a checksum. Start with 1.</summary>
    public static uint Update(uint adler, ReadOnlySpan<byte> data)
    {
        ulong a = adler & 0xFFFF, b = adler >> 16; // 64 bits: no overflow analysis needed
        while (data.Length > 0)
        {
            var n = Math.Min(data.Length, Nmax & ~31);
            var block = data[..n];
            data = data[n..];
            var i = 0;
            if (Vector128.IsHardwareAccelerated && n >= 32)
            {
                // Over 16 bytes: a gains the byte sum; b gains 16 × a plus the position-weighted sum.
                var weights = Vector128.Create((ushort)16, 15, 14, 13, 12, 11, 10, 9);
                var weightsHigh = Vector128.Create((ushort)8, 7, 6, 5, 4, 3, 2, 1);
                var vs1 = Vector128<uint>.Zero;
                var vs2 = Vector128<uint>.Zero;
                var vs1Sum = Vector128<uint>.Zero;
                for (; i + 16 <= n; i += 16)
                {
                    var bytes = Vector128.LoadUnsafe(ref MemoryMarshal.GetReference(block), (nuint)i);
                    var (lo, hi) = Vector128.Widen(bytes);
                    vs1Sum += vs1;
                    var (l0, l1) = Vector128.Widen(lo);
                    var (h0, h1) = Vector128.Widen(hi);
                    vs1 += l0 + l1 + h0 + h1;
                    var (wl0, wl1) = Vector128.Widen(lo * weights);
                    var (wh0, wh1) = Vector128.Widen(hi * weightsHigh);
                    vs2 += wl0 + wl1 + wh0 + wh1;
                }

                b += a * (ulong)i;
                b += 16 * Vector128.Sum(vs1Sum) + Vector128.Sum(vs2);
                a += Vector128.Sum(vs1);
            }

            for (; i < n; i++)
            {
                a += block[i];
                b += a;
            }

            a %= Mod;
            b %= Mod;
        }

        return (uint)((b << 16) | a);
    }
}
