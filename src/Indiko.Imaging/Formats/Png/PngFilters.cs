using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace Indiko.Imaging.Formats.Png;

/// <summary>
/// The five PNG filter types (W3C PNG, section 7.3), in both directions. Rows carry
/// <see cref="Pad"/> spare bytes after their end so vector loads may read slightly past it.
/// </summary>
internal static class PngFilters
{
    /// <summary>Spare bytes a row buffer needs after its data.</summary>
    public const int Pad = 16;

    public const byte None = 0, Sub = 1, Up = 2, Average = 3, Paeth = 4;

    /// <summary>Undo <paramref name="filter"/> on <paramref name="row"/> in place, given the already reconstructed previous row.</summary>
    public static void Unfilter(byte filter, Span<byte> row, ReadOnlySpan<byte> previous, int bpp)
    {
        switch (filter)
        {
            case None:
                break;
            case Sub:
                UnfilterSub(row, bpp);
                break;
            case Up:
                UnfilterUp(row, previous);
                break;
            case Average:
                UnfilterAverage(row, previous, bpp);
                break;
            case Paeth:
                UnfilterPaeth(row, previous, bpp);
                break;
            default:
                throw new InvalidImageContentException($"Unknown PNG filter type {filter}.");
        }
    }

    private static void UnfilterSub(Span<byte> row, int bpp)
    {
        ref var r = ref MemoryMarshal.GetReference(row);
        for (var i = bpp; i < row.Length; i++)
        {
            Unsafe.Add(ref r, i) += Unsafe.Add(ref r, i - bpp);
        }
    }

    private static void UnfilterUp(Span<byte> row, ReadOnlySpan<byte> previous)
    {
        ref var r = ref MemoryMarshal.GetReference(row);
        ref var p = ref MemoryMarshal.GetReference(previous);
        var i = 0;
        for (; i + 32 <= row.Length; i += 32)
        {
            (Vector256.LoadUnsafe(ref r, (nuint)i) + Vector256.LoadUnsafe(ref p, (nuint)i)).StoreUnsafe(ref r, (nuint)i);
        }

        for (; i < row.Length; i++)
        {
            Unsafe.Add(ref r, i) += Unsafe.Add(ref p, i);
        }
    }

    private static void UnfilterAverage(Span<byte> row, ReadOnlySpan<byte> previous, int bpp)
    {
        ref var r = ref MemoryMarshal.GetReference(row);
        ref var p = ref MemoryMarshal.GetReference(previous);
        var i = 0;
        for (; i < bpp; i++)
        {
            Unsafe.Add(ref r, i) += (byte)(Unsafe.Add(ref p, i) >> 1);
        }

        for (; i < row.Length; i++)
        {
            Unsafe.Add(ref r, i) += (byte)((Unsafe.Add(ref r, i - bpp) + Unsafe.Add(ref p, i)) >> 1);
        }
    }

    private static void UnfilterPaeth(Span<byte> row, ReadOnlySpan<byte> previous, int bpp)
    {
        if (bpp is 3 or 4 && Vector128.IsHardwareAccelerated)
        {
            UnfilterPaethVector(row, previous, bpp);
            return;
        }

        if (bpp is 6 or 8 && Vector128.IsHardwareAccelerated)
        {
            UnfilterPaethVector8(row, previous, bpp);
            return;
        }

        ref var r = ref MemoryMarshal.GetReference(row);
        ref var p = ref MemoryMarshal.GetReference(previous);
        var i = 0;
        for (; i < bpp; i++)
        {
            Unsafe.Add(ref r, i) += Unsafe.Add(ref p, i);
        }

        for (; i < row.Length; i++)
        {
            Unsafe.Add(ref r, i) += Predict(Unsafe.Add(ref r, i - bpp), Unsafe.Add(ref p, i), Unsafe.Add(ref p, i - bpp));
        }
    }

    /// <summary>
    /// One pixel per step with its channels in vector lanes. The dependency on the pixel to the
    /// left cannot be avoided; the channels at least go in parallel.
    /// </summary>
    private static void UnfilterPaethVector(Span<byte> row, ReadOnlySpan<byte> previous, int bpp)
    {
        ref var r = ref MemoryMarshal.GetReference(row);
        ref var p = ref MemoryMarshal.GetReference(previous);
        var a = Vector128<short>.Zero;
        var c = Vector128<short>.Zero;
        var length = row.Length;
        for (var i = 0; i < length; i += bpp)
        {
            var b = Load4(ref Unsafe.Add(ref p, i));
            var x = Load4(ref Unsafe.Add(ref r, i));

            // pa = |b - c|, pb = |a - c|, pc = |a + b - 2c|; take a if pa is smallest, else b if pb is, else c.
            var pa = Vector128.Abs(b - c);
            var pb = Vector128.Abs(a - c);
            var pc = Vector128.Abs(a + b - c - c);
            var useA = Vector128.LessThanOrEqual(pa, pb) & Vector128.LessThanOrEqual(pa, pc);
            var useB = Vector128.LessThanOrEqual(pb, pc);
            var predictor = Vector128.ConditionalSelect(useA, a, Vector128.ConditionalSelect(useB, b, c));
            var value = (x + predictor) & Vector128.Create((short)0xFF);

            var packed = Vector128.Narrow(value.AsUInt16(), value.AsUInt16()).AsUInt32().ToScalar();
            if (bpp == 4)
            {
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref r, i), packed);
            }
            else
            {
                // Three bytes: the fourth belongs to the next pixel, still filtered.
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref r, i), (ushort)packed);
                Unsafe.Add(ref r, i + 2) = (byte)(packed >> 16);
            }

            a = value;
            c = b;
        }
    }

    /// <summary>As <see cref="UnfilterPaethVector"/> for six or eight bytes per pixel (16-bit RGB, RGBA).</summary>
    private static void UnfilterPaethVector8(Span<byte> row, ReadOnlySpan<byte> previous, int bpp)
    {
        ref var r = ref MemoryMarshal.GetReference(row);
        ref var p = ref MemoryMarshal.GetReference(previous);
        var a = Vector128<short>.Zero;
        var c = Vector128<short>.Zero;
        var length = row.Length;
        for (var i = 0; i < length; i += bpp)
        {
            var b = Load8(ref Unsafe.Add(ref p, i));
            var x = Load8(ref Unsafe.Add(ref r, i));
            var pa = Vector128.Abs(b - c);
            var pb = Vector128.Abs(a - c);
            var pc = Vector128.Abs(a + b - c - c);
            var useA = Vector128.LessThanOrEqual(pa, pb) & Vector128.LessThanOrEqual(pa, pc);
            var useB = Vector128.LessThanOrEqual(pb, pc);
            var predictor = Vector128.ConditionalSelect(useA, a, Vector128.ConditionalSelect(useB, b, c));
            var value = (x + predictor) & Vector128.Create((short)0xFF);

            var packed = Vector128.Narrow(value.AsUInt16(), value.AsUInt16()).AsUInt64().ToScalar();
            if (bpp == 8)
            {
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref r, i), packed);
            }
            else
            {
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref r, i), (uint)packed);
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref r, i + 4), (ushort)(packed >> 32));
            }

            a = value;
            c = b;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Load8(ref byte source) =>
        Vector128.WidenLower(Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<ulong>(ref source)).AsByte()).AsInt16();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Load4(ref byte source) =>
        Vector128.WidenLower(Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<uint>(ref source)).AsByte()).AsInt16();

    /// <summary>The Paeth predictor.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static byte Predict(byte a, byte b, byte c)
    {
        var pa = Math.Abs(b - c);
        var pb = Math.Abs(a - c);
        var pc = Math.Abs(a + b - c - c);
        return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
    }

    // ---------------- encoding ----------------

    /// <summary>Apply <paramref name="filter"/> to <paramref name="row"/>, writing to <paramref name="output"/>.</summary>
    public static void Filter(byte filter, ReadOnlySpan<byte> row, ReadOnlySpan<byte> previous, Span<byte> output, int bpp)
    {
        var n = row.Length;
        switch (filter)
        {
            case None:
                row.CopyTo(output);
                break;
            case Sub:
                for (var i = 0; i < n; i++)
                {
                    output[i] = (byte)(row[i] - (i >= bpp ? row[i - bpp] : 0));
                }

                break;
            case Up:
            {
                ref var r = ref MemoryMarshal.GetReference(row);
                ref var p = ref MemoryMarshal.GetReference(previous);
                ref var o = ref MemoryMarshal.GetReference(output);
                var i = 0;
                for (; i + 32 <= n; i += 32)
                {
                    (Vector256.LoadUnsafe(ref r, (nuint)i) - Vector256.LoadUnsafe(ref p, (nuint)i)).StoreUnsafe(ref o, (nuint)i);
                }

                for (; i < n; i++)
                {
                    output[i] = (byte)(row[i] - previous[i]);
                }

                break;
            }

            case Average:
                for (var i = 0; i < n; i++)
                {
                    output[i] = (byte)(row[i] - (((i >= bpp ? row[i - bpp] : 0) + previous[i]) >> 1));
                }

                break;
            default:
                for (var i = 0; i < n; i++)
                {
                    output[i] = (byte)(row[i] - (i >= bpp
                        ? Predict(row[i - bpp], previous[i], previous[i - bpp])
                        : previous[i]));
                }

                break;
        }
    }

    /// <summary>
    /// The heuristic of the PNG specification for choosing a filter: the smallest sum of the
    /// output bytes read as signed values.
    /// </summary>
    public static long Cost(ReadOnlySpan<byte> filtered)
    {
        ref var f = ref MemoryMarshal.GetReference(filtered);
        var sum = Vector256<ulong>.Zero;
        var i = 0;
        for (; i + 32 <= filtered.Length; i += 32)
        {
            // |signed byte| summed with a sum-of-absolute-differences against zero.
            var v = Vector256.Abs(Vector256.LoadUnsafe(ref f, (nuint)i).AsSByte()).AsByte();
            var (lo, hi) = Vector256.Widen(v);
            var (a0, a1) = Vector256.Widen(lo + hi);
            var (b0, b1) = Vector256.Widen(a0 + a1);
            sum += b0 + b1;
        }

        var total = (long)Vector256.Sum(sum);
        for (; i < filtered.Length; i++)
        {
            int v = (sbyte)Unsafe.Add(ref f, i);
            total += v < 0 ? -v : v; // Math.Abs((sbyte)-128) would throw
        }

        return total;
    }
}
