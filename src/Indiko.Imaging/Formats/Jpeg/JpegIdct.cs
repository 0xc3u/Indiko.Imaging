using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Indiko.Imaging.Formats.Jpeg;

/// <summary>
/// Inverse DCTs: the full 8×8 by the factorisation of Arai, Agui and Nakajima in float, and the
/// reduced 4×4, 2×2 and 1×1 that decode at 1/2, 1/4 and 1/8 size from the low frequencies.
/// Each writes 8-bit samples, or for 12-bit precision 12-bit samples into 16-bit values
/// (T.81 A.3.1: level shift 2048, range 0..4095).
/// </summary>
internal static class JpegIdct
{
    /// <summary>The AAN scale factors: 1 for frequency 0, cos(kπ/16)·√2 otherwise.</summary>
    private static readonly double[] AanScale =
        [1.0, 1.387039845, 1.306562965, 1.175875602, 1.0, 0.785694958, 0.541196100, 0.275899379];

    /// <summary>
    /// A quantisation table folded with the AAN scale factors and the final division by 8,
    /// ready to multiply natural-order coefficients by.
    /// </summary>
    public static float[] PrepareFull(ReadOnlySpan<ushort> quant)
    {
        var table = new float[64];
        for (var row = 0; row < 8; row++)
        {
            for (var col = 0; col < 8; col++)
            {
                table[row * 8 + col] = (float)(quant[row * 8 + col] * AanScale[row] * AanScale[col] / 8);
            }
        }

        return table;
    }

    /// <summary>8×8 IDCT of natural-order coefficients, with level shift and clamping, into 8 rows of bytes.</summary>
    public static void Full(ReadOnlySpan<short> coefficients, float[] table, Span<byte> output, int stride)
    {
        if (Avx2.IsSupported)
        {
            FullAvx(coefficients, table, output, stride);
        }
        else
        {
            FullScalar(coefficients, table, output, stride);
        }
    }

    /// <summary>8×8 IDCT of natural-order coefficients of 12-bit precision, with level shift and clamping, into 8 rows of 16-bit values.</summary>
    public static void Full12(ReadOnlySpan<short> coefficients, float[] table, Span<ushort> output, int stride)
    {
        if (Avx2.IsSupported)
        {
            Transform(coefficients, table, out var r0, out var r1, out var r2, out var r3, out var r4, out var r5, out var r6, out var r7);
            ref var o = ref MemoryMarshal.GetReference(output);
            Store12(r0, ref o);
            Store12(r1, ref Unsafe.Add(ref o, stride));
            Store12(r2, ref Unsafe.Add(ref o, stride * 2));
            Store12(r3, ref Unsafe.Add(ref o, stride * 3));
            Store12(r4, ref Unsafe.Add(ref o, stride * 4));
            Store12(r5, ref Unsafe.Add(ref o, stride * 5));
            Store12(r6, ref Unsafe.Add(ref o, stride * 6));
            Store12(r7, ref Unsafe.Add(ref o, stride * 7));
            return;
        }

        Span<float> w = stackalloc float[64];
        TransformScalar(coefficients, table, w);
        for (var row = 0; row < 8; row++)
        {
            for (var col = 0; col < 8; col++)
            {
                output[row * stride + col] = Sample12(w[row * 8 + col]);
            }
        }
    }

    private static void FullAvx(ReadOnlySpan<short> c, float[] table, Span<byte> output, int stride)
    {
        Transform(c, table, out var r0, out var r1, out var r2, out var r3, out var r4, out var r5, out var r6, out var r7);
        ref var o = ref MemoryMarshal.GetReference(output);
        Store(r0, ref o);
        Store(r1, ref Unsafe.Add(ref o, stride));
        Store(r2, ref Unsafe.Add(ref o, stride * 2));
        Store(r3, ref Unsafe.Add(ref o, stride * 3));
        Store(r4, ref Unsafe.Add(ref o, stride * 4));
        Store(r5, ref Unsafe.Add(ref o, stride * 5));
        Store(r6, ref Unsafe.Add(ref o, stride * 6));
        Store(r7, ref Unsafe.Add(ref o, stride * 7));
    }

    /// <summary>The 8×8 transform without level shift, one output row per vector.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Transform(
        ReadOnlySpan<short> c, float[] table,
        out Vector256<float> r0, out Vector256<float> r1, out Vector256<float> r2, out Vector256<float> r3,
        out Vector256<float> r4, out Vector256<float> r5, out Vector256<float> r6, out Vector256<float> r7)
    {
        ref var q = ref MemoryMarshal.GetArrayDataReference(table);
        ref var s = ref MemoryMarshal.GetReference(c);

        // Rows of the coefficient block, dequantised and pre-scaled.
        r0 = Load(ref s, 0) * Vector256.LoadUnsafe(ref q, 0);
        r1 = Load(ref s, 8) * Vector256.LoadUnsafe(ref q, 8);
        r2 = Load(ref s, 16) * Vector256.LoadUnsafe(ref q, 16);
        r3 = Load(ref s, 24) * Vector256.LoadUnsafe(ref q, 24);
        r4 = Load(ref s, 32) * Vector256.LoadUnsafe(ref q, 32);
        r5 = Load(ref s, 40) * Vector256.LoadUnsafe(ref q, 40);
        r6 = Load(ref s, 48) * Vector256.LoadUnsafe(ref q, 48);
        r7 = Load(ref s, 56) * Vector256.LoadUnsafe(ref q, 56);

        // Columns first: the eight rows are the eight inputs, every lane a column.
        Idct1D(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);
        Transpose(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);
        Idct1D(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);
        Transpose(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<float> Load(ref short source, int offset) =>
        Vector256.ConvertToSingle(Avx2.ConvertToVector256Int32(Vector128.LoadUnsafe(ref source, (nuint)offset)));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store(Vector256<float> row, ref byte destination)
    {
        // Level shift, round, clamp to 0..255.
        var shifted = row + Vector256.Create(128.5f);
        var clamped = Vector256.Min(Vector256.Max(shifted, Vector256<float>.Zero), Vector256.Create(255f));
        var ints = Vector256.ConvertToInt32(clamped);
        var shorts = Vector128.Narrow(ints.GetLower(), ints.GetUpper());
        var bytes = Vector128.Narrow(shorts.AsUInt16(), shorts.AsUInt16());
        Unsafe.WriteUnaligned(ref destination, bytes.AsUInt64().ToScalar());
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store12(Vector256<float> row, ref ushort destination)
    {
        // Level shift, round, clamp to 0..4095.
        var shifted = row + Vector256.Create(2048.5f);
        var clamped = Vector256.Min(Vector256.Max(shifted, Vector256<float>.Zero), Vector256.Create(4095f));
        var ints = Vector256.ConvertToInt32(clamped);
        Vector128.Narrow(ints.GetLower(), ints.GetUpper()).AsUInt16().StoreUnsafe(ref destination);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ushort Sample12(float value)
    {
        var v = value + 2048.5f;
        return (ushort)(v < 0 ? 0 : v > 4095 ? 4095 : v);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Idct1D(
        ref Vector256<float> i0, ref Vector256<float> i1, ref Vector256<float> i2, ref Vector256<float> i3,
        ref Vector256<float> i4, ref Vector256<float> i5, ref Vector256<float> i6, ref Vector256<float> i7)
    {
        var sqrt2 = Vector256.Create(1.414213562f);

        // Even part.
        var tmp10 = i0 + i4;
        var tmp11 = i0 - i4;
        var tmp13 = i2 + i6;
        var tmp12 = (i2 - i6) * sqrt2 - tmp13;
        var tmp0 = tmp10 + tmp13;
        var tmp3 = tmp10 - tmp13;
        var tmp1 = tmp11 + tmp12;
        var tmp2 = tmp11 - tmp12;

        // Odd part.
        var z13 = i5 + i3;
        var z10 = i5 - i3;
        var z11 = i1 + i7;
        var z12 = i1 - i7;
        var tmp7 = z11 + z13;
        var t11 = (z11 - z13) * sqrt2;
        var z5 = (z10 + z12) * Vector256.Create(1.847759065f);
        var t10 = Vector256.Create(1.082392200f) * z12 - z5;
        var t12 = Vector256.Create(-2.613125930f) * z10 + z5;
        var tmp6 = t12 - tmp7;
        var tmp5 = t11 - tmp6;
        var tmp4 = t10 + tmp5;

        i0 = tmp0 + tmp7;
        i7 = tmp0 - tmp7;
        i1 = tmp1 + tmp6;
        i6 = tmp1 - tmp6;
        i2 = tmp2 + tmp5;
        i5 = tmp2 - tmp5;
        i4 = tmp3 + tmp4;
        i3 = tmp3 - tmp4;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Transpose(
        ref Vector256<float> r0, ref Vector256<float> r1, ref Vector256<float> r2, ref Vector256<float> r3,
        ref Vector256<float> r4, ref Vector256<float> r5, ref Vector256<float> r6, ref Vector256<float> r7)
    {
        var t0 = Avx.UnpackLow(r0, r1);
        var t1 = Avx.UnpackHigh(r0, r1);
        var t2 = Avx.UnpackLow(r2, r3);
        var t3 = Avx.UnpackHigh(r2, r3);
        var t4 = Avx.UnpackLow(r4, r5);
        var t5 = Avx.UnpackHigh(r4, r5);
        var t6 = Avx.UnpackLow(r6, r7);
        var t7 = Avx.UnpackHigh(r6, r7);

        var u0 = Avx.Shuffle(t0, t2, 0x44);
        var u1 = Avx.Shuffle(t0, t2, 0xEE);
        var u2 = Avx.Shuffle(t1, t3, 0x44);
        var u3 = Avx.Shuffle(t1, t3, 0xEE);
        var u4 = Avx.Shuffle(t4, t6, 0x44);
        var u5 = Avx.Shuffle(t4, t6, 0xEE);
        var u6 = Avx.Shuffle(t5, t7, 0x44);
        var u7 = Avx.Shuffle(t5, t7, 0xEE);

        r0 = Avx.Permute2x128(u0, u4, 0x20);
        r1 = Avx.Permute2x128(u1, u5, 0x20);
        r2 = Avx.Permute2x128(u2, u6, 0x20);
        r3 = Avx.Permute2x128(u3, u7, 0x20);
        r4 = Avx.Permute2x128(u0, u4, 0x31);
        r5 = Avx.Permute2x128(u1, u5, 0x31);
        r6 = Avx.Permute2x128(u2, u6, 0x31);
        r7 = Avx.Permute2x128(u3, u7, 0x31);
    }

    private static void FullScalar(ReadOnlySpan<short> c, float[] table, Span<byte> output, int stride)
    {
        Span<float> w = stackalloc float[64];
        TransformScalar(c, table, w);
        for (var row = 0; row < 8; row++)
        {
            for (var col = 0; col < 8; col++)
            {
                var v = w[row * 8 + col] + 128.5f;
                output[row * stride + col] = (byte)(v < 0 ? 0 : v > 255 ? 255 : v);
            }
        }
    }

    /// <summary>The 8×8 transform without level shift, into <paramref name="w"/> in row order.</summary>
    private static void TransformScalar(ReadOnlySpan<short> c, float[] table, Span<float> w)
    {
        for (var i = 0; i < 64; i++)
        {
            w[i] = c[i] * table[i];
        }

        // Columns, then rows, as in the vector version.
        for (var col = 0; col < 8; col++)
        {
            Idct1DScalar(w, col, 8);
        }

        for (var row = 0; row < 8; row++)
        {
            Idct1DScalar(w, row * 8, 1);
        }
    }

    private static void Idct1DScalar(Span<float> w, int start, int step)
    {
        float i0 = w[start], i1 = w[start + step], i2 = w[start + 2 * step], i3 = w[start + 3 * step];
        float i4 = w[start + 4 * step], i5 = w[start + 5 * step], i6 = w[start + 6 * step], i7 = w[start + 7 * step];
        var tmp10 = i0 + i4;
        var tmp11 = i0 - i4;
        var tmp13 = i2 + i6;
        var tmp12 = (i2 - i6) * 1.414213562f - tmp13;
        var tmp0 = tmp10 + tmp13;
        var tmp3 = tmp10 - tmp13;
        var tmp1 = tmp11 + tmp12;
        var tmp2 = tmp11 - tmp12;
        var z13 = i5 + i3;
        var z10 = i5 - i3;
        var z11 = i1 + i7;
        var z12 = i1 - i7;
        var tmp7 = z11 + z13;
        var t11 = (z11 - z13) * 1.414213562f;
        var z5 = (z10 + z12) * 1.847759065f;
        var t10 = 1.082392200f * z12 - z5;
        var t12 = -2.613125930f * z10 + z5;
        var tmp6 = t12 - tmp7;
        var tmp5 = t11 - tmp6;
        var tmp4 = t10 + tmp5;
        w[start] = tmp0 + tmp7;
        w[start + 7 * step] = tmp0 - tmp7;
        w[start + step] = tmp1 + tmp6;
        w[start + 6 * step] = tmp1 - tmp6;
        w[start + 2 * step] = tmp2 + tmp5;
        w[start + 5 * step] = tmp2 - tmp5;
        w[start + 4 * step] = tmp3 + tmp4;
        w[start + 3 * step] = tmp3 - tmp4;
    }

    // ---------------- reduced sizes ----------------

    /// <summary>
    /// The k-point basis, scaled so the reduced output is the mean of the full block's pixels:
    /// the low k×k coefficients of an orthonormal 8-point DCT, times k/8, through a k-point
    /// orthonormal inverse. Split as √(k/8) per dimension.
    /// </summary>
    private static readonly float[][] ReducedBasis = [Basis(1), Basis(2), [], Basis(4)];

    private static float[] Basis(int k)
    {
        var m = new float[k * k];
        for (var x = 0; x < k; x++)
        {
            for (var u = 0; u < k; u++)
            {
                var alpha = u == 0 ? Math.Sqrt(1.0 / k) : Math.Sqrt(2.0 / k);
                m[x * k + u] = (float)(alpha * Math.Cos((2 * x + 1) * u * Math.PI / (2 * k)) * Math.Sqrt(k / 8.0));
            }
        }

        return m;
    }

    /// <summary>A quantisation table for the reduced transforms: plain values, natural order.</summary>
    public static float[] PreparePlain(ReadOnlySpan<ushort> quant)
    {
        var table = new float[64];
        for (var i = 0; i < 64; i++)
        {
            table[i] = quant[i];
        }

        return table;
    }

    /// <summary>A k×k output (k = 1, 2 or 4) from the low frequencies of one block.</summary>
    public static void Reduced(int k, ReadOnlySpan<short> c, float[] plain, Span<byte> output, int stride)
    {
        if (k == 1)
        {
            var v = c[0] * plain[0] / 8f + 128.5f;
            output[0] = (byte)(v < 0 ? 0 : v > 255 ? 255 : v);
            return;
        }

        Span<float> values = stackalloc float[16];
        ReducedTransform(k, c, plain, values);
        for (var y = 0; y < k; y++)
        {
            for (var x = 0; x < k; x++)
            {
                var value = values[y * k + x] + 128.5f;
                output[y * stride + x] = (byte)(value < 0 ? 0 : value > 255 ? 255 : value);
            }
        }
    }

    /// <summary>As <see cref="Reduced"/>, for 12-bit precision into 16-bit values.</summary>
    public static void Reduced12(int k, ReadOnlySpan<short> c, float[] plain, Span<ushort> output, int stride)
    {
        if (k == 1)
        {
            output[0] = Sample12(c[0] * plain[0] / 8f);
            return;
        }

        Span<float> values = stackalloc float[16];
        ReducedTransform(k, c, plain, values);
        for (var y = 0; y < k; y++)
        {
            for (var x = 0; x < k; x++)
            {
                output[y * stride + x] = Sample12(values[y * k + x]);
            }
        }
    }

    /// <summary>The k×k transform (k = 2 or 4) without level shift, into <paramref name="values"/> in row order.</summary>
    private static void ReducedTransform(int k, ReadOnlySpan<short> c, float[] plain, Span<float> values)
    {
        var basis = ReducedBasis[k - 1];
        Span<float> g = stackalloc float[16];
        Span<float> t = stackalloc float[16];
        for (var v = 0; v < k; v++)
        {
            for (var u = 0; u < k; u++)
            {
                g[v * k + u] = c[v * 8 + u] * plain[v * 8 + u];
            }
        }

        // t = B · G (rows), then out = t · Bᵀ (columns).
        for (var y = 0; y < k; y++)
        {
            for (var u = 0; u < k; u++)
            {
                float sum = 0;
                for (var v = 0; v < k; v++)
                {
                    sum += basis[y * k + v] * g[v * k + u];
                }

                t[y * k + u] = sum;
            }
        }

        for (var y = 0; y < k; y++)
        {
            for (var x = 0; x < k; x++)
            {
                float sum = 0;
                for (var u = 0; u < k; u++)
                {
                    sum += t[y * k + u] * basis[x * k + u];
                }

                values[y * k + x] = sum;
            }
        }
    }
}
