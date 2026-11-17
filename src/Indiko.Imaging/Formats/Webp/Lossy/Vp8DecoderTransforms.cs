// Portions of this file are derived from the reference decoder in RFC 6386 ("VP8 Data Format and
// Decoding Guide", section 14 and idct_add.c in section 20.8), Revised BSD licence (IETF Trust).
// See NOTICE.

using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Indiko.Imaging.Formats.Webp.Lossy;

/// <summary>The inverse transforms of RFC 6386 section 14, bit-exact with the reference decoder.</summary>
internal static unsafe class Vp8DecTransforms
{
    private const int C1 = 20091; // cos(pi/8) * sqrt(2) - 1, in 16-bit fixed point
    private const int S1 = 35468; // sin(pi/8) * sqrt(2)

    /// <summary>
    /// The inverse Walsh–Hadamard transform of the Y2 block (section 14.3): its 16 outputs become
    /// the DC coefficients of the 16 luma blocks, written to <c>mb[16 * i]</c>.
    /// </summary>
    public static void InverseWalsh(ReadOnlySpan<short> input, Span<short> mb)
    {
        Span<int> t = stackalloc int[16];
        for (var i = 0; i < 4; i++)
        {
            var a1 = input[i] + input[12 + i];
            var b1 = input[4 + i] + input[8 + i];
            var c1 = input[4 + i] - input[8 + i];
            var d1 = input[i] - input[12 + i];
            t[i] = (short)(a1 + b1);
            t[4 + i] = (short)(c1 + d1);
            t[8 + i] = (short)(a1 - b1);
            t[12 + i] = (short)(d1 - c1);
        }

        for (var i = 0; i < 4; i++)
        {
            var a1 = t[4 * i] + t[4 * i + 3];
            var b1 = t[4 * i + 1] + t[4 * i + 2];
            var c1 = t[4 * i + 1] - t[4 * i + 2];
            var d1 = t[4 * i] - t[4 * i + 3];
            mb[16 * (4 * i)] = (short)((a1 + b1 + 3) >> 3);
            mb[16 * (4 * i + 1)] = (short)((c1 + d1 + 3) >> 3);
            mb[16 * (4 * i + 2)] = (short)((a1 - b1 + 3) >> 3);
            mb[16 * (4 * i + 3)] = (short)((d1 - c1 + 3) >> 3);
        }
    }

    /// <summary>Add a block that has only a DC coefficient: every pixel moves by the same amount.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void AddDc(byte* dst, int stride, short* coefficients)
    {
        var dc = (coefficients[0] + 4) >> 3;
        coefficients[0] = 0;
        for (var y = 0; y < 4; y++)
        {
            var row = dst + y * stride;
            row[0] = Clamp(row[0] + dc);
            row[1] = Clamp(row[1] + dc);
            row[2] = Clamp(row[2] + dc);
            row[3] = Clamp(row[3] + dc);
        }
    }

    /// <summary>
    /// The inverse DCT of section 14.4 added to the prediction in place; the coefficients are
    /// cleared for reuse.
    /// </summary>
    public static void Add(byte* dst, int stride, short* coefficients)
    {
        if (Sse41.IsSupported)
        {
            AddSse41(dst, stride, coefficients);
            return;
        }

        short* tmp = stackalloc short[16];
        for (var i = 0; i < 4; i++)
        {
            int i0 = coefficients[i], i4 = coefficients[4 + i], i8 = coefficients[8 + i], i12 = coefficients[12 + i];
            var a1 = i0 + i8;
            var b1 = i0 - i8;
            var c1 = ((i4 * S1) >> 16) - (i12 + ((i12 * C1) >> 16));
            var d1 = i4 + ((i4 * C1) >> 16) + ((i12 * S1) >> 16);
            tmp[i] = (short)(a1 + d1);
            tmp[12 + i] = (short)(a1 - d1);
            tmp[4 + i] = (short)(b1 + c1);
            tmp[8 + i] = (short)(b1 - c1);
        }

        for (var i = 0; i < 4; i++)
        {
            var c = tmp + 4 * i;
            int i0 = c[0], i1 = c[1], i2 = c[2], i3 = c[3];
            var a1 = i0 + i2;
            var b1 = i0 - i2;
            var c1 = ((i1 * S1) >> 16) - (i3 + ((i3 * C1) >> 16));
            var d1 = i1 + ((i1 * C1) >> 16) + ((i3 * S1) >> 16);
            var row = dst + i * stride;
            row[0] = Clamp(row[0] + ((a1 + d1 + 4) >> 3));
            row[3] = Clamp(row[3] + ((a1 - d1 + 4) >> 3));
            row[1] = Clamp(row[1] + ((b1 + c1 + 4) >> 3));
            row[2] = Clamp(row[2] + ((b1 - c1 + 4) >> 3));
        }

        new Span<short>(coefficients, 16).Clear();
    }

    private static void AddSse41(byte* dst, int stride, short* coefficients)
    {
        // Rows of four 32-bit lanes; the column pass works on whole rows at once.
        var r0 = Sse41.ConvertToVector128Int32(coefficients);
        var r1 = Sse41.ConvertToVector128Int32(coefficients + 4);
        var r2 = Sse41.ConvertToVector128Int32(coefficients + 8);
        var r3 = Sse41.ConvertToVector128Int32(coefficients + 12);
        Pass(ref r0, ref r1, ref r2, ref r3);

        // The reference keeps the intermediate in 16 bits.
        r0 = Truncate16(r0);
        r1 = Truncate16(r1);
        r2 = Truncate16(r2);
        r3 = Truncate16(r3);
        Transpose(ref r0, ref r1, ref r2, ref r3);
        Pass(ref r0, ref r1, ref r2, ref r3);
        Transpose(ref r0, ref r1, ref r2, ref r3);

        var four = Vector128.Create(4);
        r0 = Sse2.ShiftRightArithmetic(Sse2.Add(r0, four), 3);
        r1 = Sse2.ShiftRightArithmetic(Sse2.Add(r1, four), 3);
        r2 = Sse2.ShiftRightArithmetic(Sse2.Add(r2, four), 3);
        r3 = Sse2.ShiftRightArithmetic(Sse2.Add(r3, four), 3);

        var residual01 = Sse2.PackSignedSaturate(r0, r1);
        var residual23 = Sse2.PackSignedSaturate(r2, r3);
        var p0 = Vector128.CreateScalarUnsafe(*(int*)dst);
        var p1 = Vector128.CreateScalarUnsafe(*(int*)(dst + stride));
        var p2 = Vector128.CreateScalarUnsafe(*(int*)(dst + 2 * stride));
        var p3 = Vector128.CreateScalarUnsafe(*(int*)(dst + 3 * stride));
        var zero = Vector128<byte>.Zero;
        var pred01 = Sse2.UnpackLow(Sse2.UnpackLow(p0, p1).AsByte(), zero).AsInt16();
        var pred23 = Sse2.UnpackLow(Sse2.UnpackLow(p2, p3).AsByte(), zero).AsInt16();
        var out01 = Sse2.Add(pred01, residual01);
        var out23 = Sse2.Add(pred23, residual23);
        var packed = Sse2.PackUnsignedSaturate(out01, out23).AsInt32();
        *(int*)dst = packed.ToScalar();
        *(int*)(dst + stride) = Sse41.Extract(packed, 1);
        *(int*)(dst + 2 * stride) = Sse41.Extract(packed, 2);
        *(int*)(dst + 3 * stride) = Sse41.Extract(packed, 3);

        Unsafe.WriteUnaligned(coefficients, Vector128<short>.Zero);
        Unsafe.WriteUnaligned(coefficients + 8, Vector128<short>.Zero);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Pass(ref Vector128<int> r0, ref Vector128<int> r1, ref Vector128<int> r2, ref Vector128<int> r3)
    {
        var s1 = Vector128.Create(S1);
        var c1k = Vector128.Create(C1);
        var a1 = Sse2.Add(r0, r2);
        var b1 = Sse2.Subtract(r0, r2);
        var t1 = Sse2.ShiftRightArithmetic(Sse41.MultiplyLow(r1, s1), 16);
        var t2 = Sse2.Add(r3, Sse2.ShiftRightArithmetic(Sse41.MultiplyLow(r3, c1k), 16));
        var c1 = Sse2.Subtract(t1, t2);
        t1 = Sse2.Add(r1, Sse2.ShiftRightArithmetic(Sse41.MultiplyLow(r1, c1k), 16));
        t2 = Sse2.ShiftRightArithmetic(Sse41.MultiplyLow(r3, s1), 16);
        var d1 = Sse2.Add(t1, t2);
        r0 = Sse2.Add(a1, d1);
        r3 = Sse2.Subtract(a1, d1);
        r1 = Sse2.Add(b1, c1);
        r2 = Sse2.Subtract(b1, c1);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> Truncate16(Vector128<int> v) => Sse2.ShiftRightArithmetic(Sse2.ShiftLeftLogical(v, 16), 16);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Transpose(ref Vector128<int> r0, ref Vector128<int> r1, ref Vector128<int> r2, ref Vector128<int> r3)
    {
        var t0 = Sse2.UnpackLow(r0, r1);
        var t1 = Sse2.UnpackLow(r2, r3);
        var t2 = Sse2.UnpackHigh(r0, r1);
        var t3 = Sse2.UnpackHigh(r2, r3);
        r0 = Sse2.UnpackLow(t0.AsInt64(), t1.AsInt64()).AsInt32();
        r1 = Sse2.UnpackHigh(t0.AsInt64(), t1.AsInt64()).AsInt32();
        r2 = Sse2.UnpackLow(t2.AsInt64(), t3.AsInt64()).AsInt32();
        r3 = Sse2.UnpackHigh(t2.AsInt64(), t3.AsInt64()).AsInt32();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static byte Clamp(int v) => (uint)v <= 255 ? (byte)v : v < 0 ? (byte)0 : (byte)255;
}
