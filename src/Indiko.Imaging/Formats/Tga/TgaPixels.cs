using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using Indiko.Imaging.Conversion;

namespace Indiko.Imaging.Formats.Tga;

/// <summary>Conversions between stored TGA pixels and storage, a run of pixels at a time.</summary>
internal static class TgaPixels
{
    /// <summary>A 5-bit component widened to 8 bits: round(v × 255 / 31).</summary>
    private static ReadOnlySpan<byte> Widen5 =>
    [
        0, 8, 16, 25, 33, 41, 49, 58, 66, 74, 82, 90, 99, 107, 115, 123,
        132, 140, 148, 156, 165, 173, 181, 189, 197, 206, 214, 222, 230, 239, 247, 255,
    ];

    private static readonly Vector128<byte> BgrxToRgbMask = Vector128.Create((byte)2, 1, 0, 6, 5, 4, 10, 9, 8, 14, 13, 12, 0x80, 0x80, 0x80, 0x80);

    /// <summary>Bytes of one stored pixel of <paramref name="kind"/>.</summary>
    public static int StoredBytes(TgaPixelKind kind, PixelFormat format) => kind switch
    {
        TgaPixelKind.Copy => format.BytesPerPixel,
        TgaPixelKind.Bgr24 => 3,
        TgaPixelKind.Bgra32 or TgaPixelKind.Bgrx32 => 4,
        TgaPixelKind.Index8 => 1,
        _ => 2,
    };

    /// <summary>
    /// Convert <paramref name="count"/> stored pixels to storage. <paramref name="palette"/> holds
    /// one entry of storage per possible index, for the two index kinds.
    /// </summary>
    public static void Convert(TgaPixelKind kind, ReadOnlySpan<byte> source, Span<byte> destination, int count, byte[]? palette, int outBytes)
    {
        switch (kind)
        {
            case TgaPixelKind.Copy:
                source[..(count * outBytes)].CopyTo(destination);
                break;
            case TgaPixelKind.GrayLow:
                for (var i = 0; i < count; i++)
                {
                    destination[i] = source[i * 2];
                }

                break;
            case TgaPixelKind.Bgr24:
                FastPaths.SwapRb3(source, destination, count);
                break;
            case TgaPixelKind.Bgra32:
                FastPaths.SwapRb4(source, destination, count);
                break;
            case TgaPixelKind.Bgrx32:
                BgrxToRgb(source, destination, count);
                break;
            case TgaPixelKind.Bgr15:
                Widen16(source, destination, count, alpha: false);
                break;
            case TgaPixelKind.Bgra16:
                Widen16(source, destination, count, alpha: true);
                break;
            case TgaPixelKind.Index8:
                Lookup8(source, destination, count, palette!, outBytes);
                break;
            case TgaPixelKind.Index16:
                Lookup16(source, destination, count, palette!, outBytes);
                break;
        }
    }

    /// <summary>Repeat the first pixel of <paramref name="row"/> over its first <paramref name="count"/> pixels.</summary>
    public static void Replicate(Span<byte> row, int count, int bytes)
    {
        switch (bytes)
        {
            case 1:
                row[1..count].Fill(row[0]);
                break;
            case 2:
            {
                var words = MemoryMarshal.Cast<byte, ushort>(row[..(count * 2)]);
                words[1..].Fill(words[0]);
                break;
            }

            case 4:
            {
                var words = MemoryMarshal.Cast<byte, uint>(row[..(count * 4)]);
                words[1..].Fill(words[0]);
                break;
            }

            default:
            {
                // Doubling copies: 3, 6, 12, 24 ... bytes, each copy from the already filled part.
                var total = count * 3;
                var filled = 3;
                while (filled < total)
                {
                    var n = Math.Min(filled, total - filled);
                    row[..n].CopyTo(row[filled..]);
                    filled += n;
                }

                break;
            }
        }
    }

    /// <summary>Reverse the order of the first <paramref name="count"/> pixels in place.</summary>
    public static void Mirror(Span<byte> row, int count, int bytes)
    {
        switch (bytes)
        {
            case 1:
                row[..count].Reverse();
                break;
            case 2:
                MemoryMarshal.Cast<byte, ushort>(row[..(count * 2)]).Reverse();
                break;
            case 4:
                MemoryMarshal.Cast<byte, uint>(row[..(count * 4)]).Reverse();
                break;
            default:
                for (int a = 0, b = (count - 1) * 3; a < b; a += 3, b -= 3)
                {
                    (row[a], row[b]) = (row[b], row[a]);
                    (row[a + 1], row[b + 1]) = (row[b + 1], row[a + 1]);
                    (row[a + 2], row[b + 2]) = (row[b + 2], row[a + 2]);
                }

                break;
        }
    }

    private static void BgrxToRgb(ReadOnlySpan<byte> source, Span<byte> destination, int count)
    {
        ref var s = ref MemoryMarshal.GetReference(source);
        ref var d = ref MemoryMarshal.GetReference(destination);
        var dstBytes = count * 3;
        int i = 0, j = 0, p = 0;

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

    private static void Widen16(ReadOnlySpan<byte> source, Span<byte> destination, int count, bool alpha)
    {
        var lut = Widen5;
        var stride = alpha ? 4 : 3;
        for (var i = 0; i < count; i++)
        {
            var w = source[i * 2] | (source[i * 2 + 1] << 8);
            var d = destination.Slice(i * stride, stride);
            d[0] = lut[(w >> 10) & 31];
            d[1] = lut[(w >> 5) & 31];
            d[2] = lut[w & 31];
            if (alpha)
            {
                d[3] = (w & 0x8000) != 0 ? (byte)255 : (byte)0;
            }
        }
    }

    private static void Lookup8(ReadOnlySpan<byte> source, Span<byte> destination, int count, byte[] palette, int outBytes)
    {
        if (outBytes == 4)
        {
            var table = MemoryMarshal.Cast<byte, uint>(palette.AsSpan());
            var d = MemoryMarshal.Cast<byte, uint>(destination[..(count * 4)]);
            for (var i = 0; i < d.Length; i++)
            {
                d[i] = table[source[i]];
            }

            return;
        }

        for (var i = 0; i < count; i++)
        {
            var e = source[i] * 3;
            destination[i * 3] = palette[e];
            destination[i * 3 + 1] = palette[e + 1];
            destination[i * 3 + 2] = palette[e + 2];
        }
    }

    private static void Lookup16(ReadOnlySpan<byte> source, Span<byte> destination, int count, byte[] palette, int outBytes)
    {
        for (var i = 0; i < count; i++)
        {
            var e = (source[i * 2] | (source[i * 2 + 1] << 8)) * outBytes;
            palette.AsSpan(e, outBytes).CopyTo(destination[(i * outBytes)..]);
        }
    }

    /// <summary>
    /// The palette for a colour-mapped image: one entry of storage per possible index, entries
    /// outside the file's map left zero.
    /// </summary>
    public static byte[] BuildPalette(TgaHeader header, ReadOnlySpan<byte> map)
    {
        var outBytes = header.Format.BytesPerPixel;
        var entries = header.PixelKind == TgaPixelKind.Index8 ? 256 : 65536;
        var palette = new byte[entries * outBytes];
        var usable = Math.Max(0, Math.Min(header.MapLength, entries - header.MapFirstEntry));
        if (usable > 0)
        {
            Convert(header.MapKind, map, palette.AsSpan(header.MapFirstEntry * outBytes), usable, null, outBytes);
        }

        return palette;
    }
}
