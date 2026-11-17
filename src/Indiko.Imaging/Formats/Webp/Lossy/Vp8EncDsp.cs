// The inverse transforms (InverseTransformAdd, InverseWht) and the 4×4 subblock predictors are
// ported from the reference decoder in RFC 6386 "VP8 Data Format and Decoding Guide" (IETF, 2011),
// section 20: idct_add.c (vp8_dixie_idct_add, vp8_dixie_walsh) and predict.c (predict_*_4x4,
// predict_*_nxn). Copyright (c) 2010, 2011, Google Inc.; the code components of the RFC are under
// the Revised BSD licence (IETF Trust). See NOTICE. They must match a decoder bit for bit, because
// the encoder predicts from what the decoder will reconstruct. The forward transforms are this
// library's own: the specification defines only the inverse.

using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Indiko.Imaging.Formats.Webp.Lossy;

/// <summary>Transforms, predictors and error sums of the VP8 encoder.</summary>
[SkipLocalsInit]
internal static unsafe class Vp8EncDsp
{
    /// <summary>Row stride of the work and prediction buffers.</summary>
    public const int Bps = 32;

    // 16 × √2·cos(π/8) and 16 × √2·sin(π/8), in units of 1/4096 for the forward transform.
    private const int C1 = 5352;
    private const int S1 = 2217;

    /// <summary>
    /// Forward 4×4 DCT of <paramref name="src"/> − <paramref name="pred"/>: the transpose of the
    /// specification's inverse, scaled so that the inverse returns the residual. Output in raster
    /// order, index = vertical frequency × 4 + horizontal frequency.
    /// </summary>
    public static void ForwardTransform(byte* src, int srcStride, byte* pred, int predStride, short* output)
    {
        if (Sse41.IsSupported)
        {
            ForwardTransformSse41(src, srcStride, pred, predStride, output);
            return;
        }

        ForwardTransformScalar(src, srcStride, pred, predStride, output);
    }

    /// <summary>The portable form of <see cref="ForwardTransform"/>.</summary>
    internal static void ForwardTransformScalar(byte* src, int srcStride, byte* pred, int predStride, short* output)
    {
        var tmp = stackalloc int[16];
        for (var i = 0; i < 4; i++)
        {
            var d0 = src[0] - pred[0];
            var d1 = src[1] - pred[1];
            var d2 = src[2] - pred[2];
            var d3 = src[3] - pred[3];
            var a0 = d0 + d3;
            var a1 = d1 + d2;
            var a2 = d1 - d2;
            var a3 = d0 - d3;
            tmp[i * 4 + 0] = (a0 + a1) << 3;
            tmp[i * 4 + 2] = (a0 - a1) << 3;
            tmp[i * 4 + 1] = (a3 * C1 + a2 * S1 + 256) >> 9;
            tmp[i * 4 + 3] = (a3 * S1 - a2 * C1 + 256) >> 9;
            src += srcStride;
            pred += predStride;
        }

        for (var i = 0; i < 4; i++)
        {
            var a0 = tmp[i] + tmp[12 + i];
            var a1 = tmp[4 + i] + tmp[8 + i];
            var a2 = tmp[4 + i] - tmp[8 + i];
            var a3 = tmp[i] - tmp[12 + i];
            output[i] = (short)((a0 + a1 + 8) >> 4);
            output[8 + i] = (short)((a0 - a1 + 8) >> 4);
            output[4 + i] = (short)((a3 * C1 + a2 * S1 + 32768) >> 16);
            output[12 + i] = (short)((a3 * S1 - a2 * C1 + 32768) >> 16);
        }
    }

    /// <summary>
    /// Inverse 4×4 DCT of <paramref name="coeffs"/> added to <paramref name="pred"/>, clamped, into
    /// <paramref name="dst"/>. Bit-exact with RFC 6386, 14.4 (including the 16-bit intermediate).
    /// </summary>
    public static void InverseTransformAdd(short* coeffs, byte* pred, int predStride, byte* dst, int dstStride)
    {
        if (Sse41.IsSupported)
        {
            InverseTransformAddSse41(coeffs, pred, predStride, dst, dstStride);
            return;
        }

        InverseTransformAddScalar(coeffs, pred, predStride, dst, dstStride);
    }

    /// <summary>The portable form of <see cref="InverseTransformAdd"/>, with the reference decoder's 16-bit intermediate.</summary>
    internal static void InverseTransformAddScalar(short* coeffs, byte* pred, int predStride, byte* dst, int dstStride)
    {
        const int Cos = 20091; // cos(π/8)·√2 − 1, in 1/65536
        const int Sin = 35468; // sin(π/8)·√2, in 1/65536
        var tmp = stackalloc short[16];
        for (var i = 0; i < 4; i++)
        {
            int ip0 = coeffs[i], ip4 = coeffs[4 + i], ip8 = coeffs[8 + i], ip12 = coeffs[12 + i];
            var a1 = ip0 + ip8;
            var b1 = ip0 - ip8;
            var c1 = ((ip4 * Sin) >> 16) - (ip12 + ((ip12 * Cos) >> 16));
            var d1 = ip4 + ((ip4 * Cos) >> 16) + ((ip12 * Sin) >> 16);
            tmp[i] = (short)(a1 + d1);
            tmp[12 + i] = (short)(a1 - d1);
            tmp[4 + i] = (short)(b1 + c1);
            tmp[8 + i] = (short)(b1 - c1);
        }

        for (var i = 0; i < 4; i++)
        {
            int t0 = tmp[i * 4], t1 = tmp[i * 4 + 1], t2 = tmp[i * 4 + 2], t3 = tmp[i * 4 + 3];
            var a1 = t0 + t2;
            var b1 = t0 - t2;
            var c1 = ((t1 * Sin) >> 16) - (t3 + ((t3 * Cos) >> 16));
            var d1 = t1 + ((t1 * Cos) >> 16) + ((t3 * Sin) >> 16);
            dst[0] = Clamp255(pred[0] + ((a1 + d1 + 4) >> 3));
            dst[3] = Clamp255(pred[3] + ((a1 - d1 + 4) >> 3));
            dst[1] = Clamp255(pred[1] + ((b1 + c1 + 4) >> 3));
            dst[2] = Clamp255(pred[2] + ((b1 - c1 + 4) >> 3));
            pred += predStride;
            dst += dstStride;
        }
    }

    private static void ForwardTransformSse41(byte* src, int srcStride, byte* pred, int predStride, short* output)
    {
        var d0 = Sse2.Subtract(Load4(src), Load4(pred));
        var d1 = Sse2.Subtract(Load4(src + srcStride), Load4(pred + predStride));
        var d2 = Sse2.Subtract(Load4(src + 2 * srcStride), Load4(pred + 2 * predStride));
        var d3 = Sse2.Subtract(Load4(src + 3 * srcStride), Load4(pred + 3 * predStride));

        // Horizontal pass on columns (each vector: one pixel position of all four rows).
        Transpose(ref d0, ref d1, ref d2, ref d3);
        var a0 = Sse2.Add(d0, d3);
        var a1 = Sse2.Add(d1, d2);
        var a2 = Sse2.Subtract(d1, d2);
        var a3 = Sse2.Subtract(d0, d3);
        var c1 = Vector128.Create(C1);
        var s1 = Vector128.Create(S1);
        var r256 = Vector128.Create(256);
        var t0 = Sse2.ShiftLeftLogical(Sse2.Add(a0, a1), 3);
        var t2 = Sse2.ShiftLeftLogical(Sse2.Subtract(a0, a1), 3);
        var t1 = Sse2.ShiftRightArithmetic(Sse2.Add(Sse2.Add(Sse41.MultiplyLow(a3, c1), Sse41.MultiplyLow(a2, s1)), r256), 9);
        var t3 = Sse2.ShiftRightArithmetic(Sse2.Add(Sse2.Subtract(Sse41.MultiplyLow(a3, s1), Sse41.MultiplyLow(a2, c1)), r256), 9);

        // Vertical pass on rows.
        Transpose(ref t0, ref t1, ref t2, ref t3);
        a0 = Sse2.Add(t0, t3);
        a1 = Sse2.Add(t1, t2);
        a2 = Sse2.Subtract(t1, t2);
        a3 = Sse2.Subtract(t0, t3);
        var r8 = Vector128.Create(8);
        var r32k = Vector128.Create(32768);
        var o0 = Sse2.ShiftRightArithmetic(Sse2.Add(Sse2.Add(a0, a1), r8), 4);
        var o2 = Sse2.ShiftRightArithmetic(Sse2.Add(Sse2.Subtract(a0, a1), r8), 4);
        var o1 = Sse2.ShiftRightArithmetic(Sse2.Add(Sse2.Add(Sse41.MultiplyLow(a3, c1), Sse41.MultiplyLow(a2, s1)), r32k), 16);
        var o3 = Sse2.ShiftRightArithmetic(Sse2.Add(Sse2.Subtract(Sse41.MultiplyLow(a3, s1), Sse41.MultiplyLow(a2, c1)), r32k), 16);
        Sse2.PackSignedSaturate(o0, o1).Store(output);
        Sse2.PackSignedSaturate(o2, o3).Store(output + 8);
    }

    private static void InverseTransformAddSse41(short* coeffs, byte* pred, int predStride, byte* dst, int dstStride)
    {
        var lo = Vector128.Load(coeffs);
        var hi = Vector128.Load(coeffs + 8);
        var x0 = Sse41.ConvertToVector128Int32(lo);
        var x1 = Sse41.ConvertToVector128Int32(Sse2.ShiftRightLogical128BitLane(lo, 8));
        var x2 = Sse41.ConvertToVector128Int32(hi);
        var x3 = Sse41.ConvertToVector128Int32(Sse2.ShiftRightLogical128BitLane(hi, 8));
        var cos = Vector128.Create(20091);
        var sin = Vector128.Create(35468);

        // Vertical pass: the rows of coefficients are the vectors.
        var a1 = Sse2.Add(x0, x2);
        var b1 = Sse2.Subtract(x0, x2);
        var c1 = Sse2.Subtract(Mul16(x1, sin), Sse2.Add(x3, Mul16(x3, cos)));
        var d1 = Sse2.Add(Sse2.Add(x1, Mul16(x1, cos)), Mul16(x3, sin));
        var t0 = Sse2.Add(a1, d1);
        var t1 = Sse2.Add(b1, c1);
        var t2 = Sse2.Subtract(b1, c1);
        var t3 = Sse2.Subtract(a1, d1);

        // The reference keeps the intermediate in 16 bits, as the scalar form does.
        t0 = Truncate16(t0);
        t1 = Truncate16(t1);
        t2 = Truncate16(t2);
        t3 = Truncate16(t3);

        // Horizontal pass on the transposed rows.
        Transpose(ref t0, ref t1, ref t2, ref t3);
        a1 = Sse2.Add(t0, t2);
        b1 = Sse2.Subtract(t0, t2);
        c1 = Sse2.Subtract(Mul16(t1, sin), Sse2.Add(t3, Mul16(t3, cos)));
        d1 = Sse2.Add(Sse2.Add(t1, Mul16(t1, cos)), Mul16(t3, sin));
        var four = Vector128.Create(4);
        var o0 = Sse2.ShiftRightArithmetic(Sse2.Add(Sse2.Add(a1, d1), four), 3);
        var o1 = Sse2.ShiftRightArithmetic(Sse2.Add(Sse2.Add(b1, c1), four), 3);
        var o2 = Sse2.ShiftRightArithmetic(Sse2.Add(Sse2.Subtract(b1, c1), four), 3);
        var o3 = Sse2.ShiftRightArithmetic(Sse2.Add(Sse2.Subtract(a1, d1), four), 3);
        Transpose(ref o0, ref o1, ref o2, ref o3);

        var p01 = Sse2.PackSignedSaturate(Sse2.Add(o0, Load4(pred)), Sse2.Add(o1, Load4(pred + predStride)));
        var p23 = Sse2.PackSignedSaturate(Sse2.Add(o2, Load4(pred + 2 * predStride)), Sse2.Add(o3, Load4(pred + 3 * predStride)));
        var bytes = Sse2.PackUnsignedSaturate(p01, p23).AsUInt32();
        *(uint*)dst = bytes.GetElement(0);
        *(uint*)(dst + dstStride) = bytes.GetElement(1);
        *(uint*)(dst + 2 * dstStride) = bytes.GetElement(2);
        *(uint*)(dst + 3 * dstStride) = bytes.GetElement(3);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> Truncate16(Vector128<int> v) => Sse2.ShiftRightArithmetic(Sse2.ShiftLeftLogical(v, 16), 16);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> Load4(byte* p) => Sse41.ConvertToVector128Int32(Vector128.CreateScalar(*(uint*)p).AsByte());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> Mul16(Vector128<int> x, Vector128<int> k) => Sse2.ShiftRightArithmetic(Sse41.MultiplyLow(x, k), 16);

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

    /// <summary>Copies a 4×4 prediction unchanged (an all-zero residual).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Copy4x4(byte* src, int srcStride, byte* dst, int dstStride)
    {
        *(uint*)dst = *(uint*)src;
        *(uint*)(dst + dstStride) = *(uint*)(src + srcStride);
        *(uint*)(dst + 2 * dstStride) = *(uint*)(src + 2 * srcStride);
        *(uint*)(dst + 3 * dstStride) = *(uint*)(src + 3 * srcStride);
    }

    /// <summary>
    /// Forward Walsh–Hadamard transform of the 16 luma DC values (raster order of the subblocks):
    /// the transpose of the specification's inverse, scaled by one half so that the inverse
    /// returns the input exactly whenever the input sum is even.
    /// </summary>
    public static void ForwardWht(short* input, short* output)
    {
        var tmp = stackalloc int[16];
        for (var i = 0; i < 4; i++)
        {
            int i0 = input[i * 4], i1 = input[i * 4 + 1], i2 = input[i * 4 + 2], i3 = input[i * 4 + 3];
            var a1 = i0 + i3;
            var b1 = i1 + i2;
            var c1 = i1 - i2;
            var d1 = i0 - i3;
            tmp[i * 4 + 0] = a1 + b1;
            tmp[i * 4 + 1] = c1 + d1;
            tmp[i * 4 + 2] = a1 - b1;
            tmp[i * 4 + 3] = d1 - c1;
        }

        for (var i = 0; i < 4; i++)
        {
            int t0 = tmp[i], t4 = tmp[4 + i], t8 = tmp[8 + i], t12 = tmp[12 + i];
            var a1 = t0 + t12;
            var b1 = t4 + t8;
            var c1 = t4 - t8;
            var d1 = t0 - t12;
            output[i] = (short)((a1 + b1 + 1) >> 1);
            output[4 + i] = (short)((c1 + d1 + 1) >> 1);
            output[8 + i] = (short)((a1 - b1 + 1) >> 1);
            output[12 + i] = (short)((d1 - c1 + 1) >> 1);
        }
    }

    /// <summary>Inverse Walsh–Hadamard transform, bit-exact with RFC 6386, 14.3.</summary>
    public static void InverseWht(short* input, short* output)
    {
        var tmp = stackalloc int[16];
        for (var i = 0; i < 4; i++)
        {
            int ip0 = input[i], ip4 = input[4 + i], ip8 = input[8 + i], ip12 = input[12 + i];
            var a1 = ip0 + ip12;
            var b1 = ip4 + ip8;
            var c1 = ip4 - ip8;
            var d1 = ip0 - ip12;
            // The reference keeps the intermediate in 16 bits.
            tmp[i] = (short)(a1 + b1);
            tmp[4 + i] = (short)(c1 + d1);
            tmp[8 + i] = (short)(a1 - b1);
            tmp[12 + i] = (short)(d1 - c1);
        }

        for (var i = 0; i < 4; i++)
        {
            int t0 = tmp[i * 4], t1 = tmp[i * 4 + 1], t2 = tmp[i * 4 + 2], t3 = tmp[i * 4 + 3];
            var a1 = t0 + t3;
            var b1 = t1 + t2;
            var c1 = t1 - t2;
            var d1 = t0 - t3;
            output[i * 4 + 0] = (short)((a1 + b1 + 3) >> 3);
            output[i * 4 + 1] = (short)((c1 + d1 + 3) >> 3);
            output[i * 4 + 2] = (short)((a1 - b1 + 3) >> 3);
            output[i * 4 + 3] = (short)((d1 - c1 + 3) >> 3);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static byte Clamp255(int v) => (uint)v <= 255 ? (byte)v : v < 0 ? (byte)0 : (byte)255;

    // ---------------------------------------------------------------------------------------
    // Whole-block predictors (16×16 luma, 8×8 chroma). "top" points at the row above the block
    // (top[-1] is the corner pixel), "left" at the column to its left with stride Bps.

    /// <summary>Predicts a <paramref name="n"/>×<paramref name="n"/> block in all four modes (DC, V, H, TM), into dst + mode × n × Bps.</summary>
    public static void PredictBlock(byte* top, byte* left, int n, bool hasTop, bool hasLeft, byte* dst)
    {
        // DC (RFC 6386, 12.2): the average of the edges that exist, 128 when neither does.
        var shift = n == 16 ? 4 : 3;
        int dc;
        if (hasTop || hasLeft)
        {
            var sum = 0;
            if (hasTop)
            {
                for (var i = 0; i < n; i++)
                {
                    sum += top[i];
                }
            }

            if (hasLeft)
            {
                for (var i = 0; i < n; i++)
                {
                    sum += left[i * Bps];
                }
            }

            var s = hasTop && hasLeft ? shift + 1 : shift;
            dc = (sum + (1 << (s - 1))) >> s;
        }
        else
        {
            dc = 128;
        }

        var dcPred = dst;
        var vPred = dst + n * Bps;
        var hPred = dst + 2 * n * Bps;
        var tmPred = dst + 3 * n * Bps;
        var dcFill = Vector128.Create((byte)dc);
        var above = n == 16 ? Vector128.Load(top) : Vector128.CreateScalar(*(ulong*)top).AsByte();
        var corner = top[-1];
        for (var y = 0; y < n; y++)
        {
            var l = left[y * Bps];
            var row = y * Bps;
            dcFill.Store(dcPred + row);
            above.Store(vPred + row);
            Vector128.Create(l).Store(hPred + row);
            var delta = l - corner;
            for (var x = 0; x < n; x++)
            {
                tmPred[row + x] = Clamp255(top[x] + delta);
            }
        }
    }

    // ---------------------------------------------------------------------------------------
    // 4×4 subblock predictors (RFC 6386, 12.3 and predict.c). "b" points at the block's top-left
    // pixel inside a work buffer of stride Bps whose row above holds 8 pixels (4 above, 4 above
    // right) and whose column to the left holds 4; b[-Bps-1] is the corner.

    /// <summary>Predicts a 4×4 subblock in all ten modes, into dst + mode × 4 (rows of stride Bps, modes side by side in two rows of five).</summary>
    public static void PredictSubblock(byte* b, byte* dst)
    {
        var a = b - Bps;
        int p = a[-1];
        int a0 = a[0], a1 = a[1], a2 = a[2], a3 = a[3], a4 = a[4], a5 = a[5], a6 = a[6], a7 = a[7];
        int l0 = b[-1], l1 = b[Bps - 1], l2 = b[2 * Bps - 1], l3 = b[3 * Bps - 1];

        // B_DC_PRED
        var d = Mode(dst, 0);
        var dc = (byte)((a0 + a1 + a2 + a3 + l0 + l1 + l2 + l3 + 4) >> 3);
        Fill(d, dc, dc, dc, dc, 0);
        Fill(d, dc, dc, dc, dc, 1);
        Fill(d, dc, dc, dc, dc, 2);
        Fill(d, dc, dc, dc, dc, 3);

        // B_TM_PRED
        d = Mode(dst, 1);
        TmRow(d, a, l0 - p, 0);
        TmRow(d, a, l1 - p, 1);
        TmRow(d, a, l2 - p, 2);
        TmRow(d, a, l3 - p, 3);

        // B_VE_PRED
        d = Mode(dst, 2);
        byte v0 = Avg3(p, a0, a1), v1 = Avg3(a0, a1, a2), v2 = Avg3(a1, a2, a3), v3 = Avg3(a2, a3, a4);
        for (var r = 0; r < 4; r++)
        {
            Fill(d, v0, v1, v2, v3, r);
        }

        // B_HE_PRED
        d = Mode(dst, 3);
        var h0 = Avg3(p, l0, l1);
        var h1 = Avg3(l0, l1, l2);
        var h2 = Avg3(l1, l2, l3);
        var h3 = Avg3(l2, l3, l3);
        Fill(d, h0, h0, h0, h0, 0);
        Fill(d, h1, h1, h1, h1, 1);
        Fill(d, h2, h2, h2, h2, 2);
        Fill(d, h3, h3, h3, h3, 3);

        // B_LD_PRED
        d = Mode(dst, 4);
        byte ld0 = Avg3(a0, a1, a2), ld1 = Avg3(a1, a2, a3), ld2 = Avg3(a2, a3, a4), ld3 = Avg3(a3, a4, a5);
        byte ld4 = Avg3(a4, a5, a6), ld5 = Avg3(a5, a6, a7), ld6 = Avg3(a6, a7, a7);
        Fill(d, ld0, ld1, ld2, ld3, 0);
        Fill(d, ld1, ld2, ld3, ld4, 1);
        Fill(d, ld2, ld3, ld4, ld5, 2);
        Fill(d, ld3, ld4, ld5, ld6, 3);

        // B_RD_PRED
        d = Mode(dst, 5);
        byte rd0 = Avg3(l0, p, a0), rd1 = Avg3(p, a0, a1), rd2 = Avg3(a0, a1, a2), rd3 = Avg3(a1, a2, a3);
        byte rd4 = Avg3(l1, l0, p), rd5 = Avg3(l2, l1, l0), rd6 = Avg3(l3, l2, l1);
        Fill(d, rd0, rd1, rd2, rd3, 0);
        Fill(d, rd4, rd0, rd1, rd2, 1);
        Fill(d, rd5, rd4, rd0, rd1, 2);
        Fill(d, rd6, rd5, rd4, rd0, 3);

        // B_VR_PRED
        d = Mode(dst, 6);
        byte vr0 = Avg2(p, a0), vr1 = Avg2(a0, a1), vr2 = Avg2(a1, a2), vr3 = Avg2(a2, a3);
        byte vr4 = Avg3(l0, p, a0), vr5 = Avg3(p, a0, a1), vr6 = Avg3(a0, a1, a2), vr7 = Avg3(a1, a2, a3);
        byte vr8 = Avg3(l1, l0, p), vr9 = Avg3(l2, l1, l0);
        Fill(d, vr0, vr1, vr2, vr3, 0);
        Fill(d, vr4, vr5, vr6, vr7, 1);
        Fill(d, vr8, vr0, vr1, vr2, 2);
        Fill(d, vr9, vr4, vr5, vr6, 3);

        // B_VL_PRED
        d = Mode(dst, 7);
        byte vl0 = Avg2(a0, a1), vl1 = Avg2(a1, a2), vl2 = Avg2(a2, a3), vl3 = Avg2(a3, a4);
        byte vl4 = Avg3(a0, a1, a2), vl5 = Avg3(a1, a2, a3), vl6 = Avg3(a2, a3, a4), vl7 = Avg3(a3, a4, a5);
        byte vl8 = Avg3(a4, a5, a6), vl9 = Avg3(a5, a6, a7);
        Fill(d, vl0, vl1, vl2, vl3, 0);
        Fill(d, vl4, vl5, vl6, vl7, 1);
        Fill(d, vl1, vl2, vl3, vl8, 2);
        Fill(d, vl5, vl6, vl7, vl9, 3);

        // B_HD_PRED
        d = Mode(dst, 8);
        byte hd0 = Avg2(l0, p), hd1 = Avg3(l0, p, a0), hd2 = Avg3(p, a0, a1), hd3 = Avg3(a0, a1, a2);
        byte hd4 = Avg2(l1, l0), hd5 = Avg3(l1, l0, p), hd6 = Avg2(l2, l1), hd7 = Avg3(l2, l1, l0);
        byte hd8 = Avg2(l3, l2), hd9 = Avg3(l3, l2, l1);
        Fill(d, hd0, hd1, hd2, hd3, 0);
        Fill(d, hd4, hd5, hd0, hd1, 1);
        Fill(d, hd6, hd7, hd4, hd5, 2);
        Fill(d, hd8, hd9, hd6, hd7, 3);

        // B_HU_PRED
        d = Mode(dst, 9);
        byte hu0 = Avg2(l0, l1), hu1 = Avg3(l0, l1, l2), hu2 = Avg2(l1, l2), hu3 = Avg3(l1, l2, l3);
        byte hu4 = Avg2(l2, l3), hu5 = Avg3(l2, l3, l3), hu6 = (byte)l3;
        Fill(d, hu0, hu1, hu2, hu3, 0);
        Fill(d, hu2, hu3, hu4, hu5, 1);
        Fill(d, hu4, hu5, hu6, hu6, 2);
        Fill(d, hu6, hu6, hu6, hu6, 3);
    }

    /// <summary>Where <see cref="PredictSubblock"/> puts the prediction of <paramref name="mode"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static byte* Mode(byte* dst, int mode) => dst + (mode < 5 ? mode * 4 : 4 * Bps + (mode - 5) * 4);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Fill(byte* d, byte x0, byte x1, byte x2, byte x3, int row) =>
        *(uint*)(d + row * Bps) = x0 | ((uint)x1 << 8) | ((uint)x2 << 16) | ((uint)x3 << 24);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void TmRow(byte* d, byte* a, int delta, int row) =>
        Fill(d, Clamp255(a[0] + delta), Clamp255(a[1] + delta), Clamp255(a[2] + delta), Clamp255(a[3] + delta), row);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte Avg3(int x, int y, int z) => (byte)((x + 2 * y + z + 2) >> 2);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte Avg2(int x, int y) => (byte)((x + y + 1) >> 1);

    // ---------------------------------------------------------------------------------------
    // Error sums.

    /// <summary>Sum of squared differences of a 4×4 block.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Sse4x4(byte* a, int aStride, byte* b, int bStride)
    {
        if (Sse2.IsSupported)
        {
            var x = Vector128.Create(*(uint*)a, *(uint*)(a + aStride), *(uint*)(a + 2 * aStride), *(uint*)(a + 3 * aStride)).AsByte();
            var y = Vector128.Create(*(uint*)b, *(uint*)(b + bStride), *(uint*)(b + 2 * bStride), *(uint*)(b + 3 * bStride)).AsByte();
            return SumSquares(x, y);
        }

        var sum = 0;
        for (var r = 0; r < 4; r++)
        {
            for (var c = 0; c < 4; c++)
            {
                var d = a[r * aStride + c] - b[r * bStride + c];
                sum += d * d;
            }
        }

        return sum;
    }

    /// <summary>Sum of squared differences of a block <paramref name="width"/> (8 or 16) wide.</summary>
    public static int Sse(byte* a, int aStride, byte* b, int bStride, int width, int height)
    {
        if (Sse2.IsSupported)
        {
            var acc = Vector128<int>.Zero;
            for (var r = 0; r < height; r++)
            {
                Vector128<byte> x, y;
                if (width == 16)
                {
                    x = Vector128.Load(a + r * aStride);
                    y = Vector128.Load(b + r * bStride);
                }
                else
                {
                    x = Vector128.CreateScalar(*(ulong*)(a + r * aStride)).AsByte();
                    y = Vector128.CreateScalar(*(ulong*)(b + r * bStride)).AsByte();
                }

                acc = Sse2.Add(acc, SquareDiff(x, y));
            }

            return Vector128.Sum(acc);
        }

        var sum = 0;
        for (var r = 0; r < height; r++)
        {
            for (var c = 0; c < width; c++)
            {
                var d = a[r * aStride + c] - b[r * bStride + c];
                sum += d * d;
            }
        }

        return sum;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int SumSquares(Vector128<byte> x, Vector128<byte> y) => Vector128.Sum(SquareDiff(x, y));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> SquareDiff(Vector128<byte> x, Vector128<byte> y)
    {
        var lo = Sse2.Subtract(Sse2.UnpackLow(x, Vector128<byte>.Zero).AsInt16(), Sse2.UnpackLow(y, Vector128<byte>.Zero).AsInt16());
        var hi = Sse2.Subtract(Sse2.UnpackHigh(x, Vector128<byte>.Zero).AsInt16(), Sse2.UnpackHigh(y, Vector128<byte>.Zero).AsInt16());
        return Sse2.Add(Sse2.MultiplyAddAdjacent(lo, lo), Sse2.MultiplyAddAdjacent(hi, hi));
    }
}
