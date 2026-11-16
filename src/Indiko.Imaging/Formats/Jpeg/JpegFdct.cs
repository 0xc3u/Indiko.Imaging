using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Indiko.Imaging.Formats.Jpeg;

/// <summary>
/// The forward DCT by the factorisation of Arai, Agui and Nakajima, in float, with quantisation
/// folded into one multiply per coefficient.
/// </summary>
internal static class JpegFdct
{
    private static readonly double[] AanScale =
        [1.0, 1.387039845, 1.306562965, 1.175875602, 1.0, 0.785694958, 0.541196100, 0.275899379];

    /// <summary>Reciprocal divisors: 1 / (q · s[row] · s[col] · 8), natural order.</summary>
    public static float[] PrepareDivisors(ReadOnlySpan<ushort> quant)
    {
        var divisors = new float[64];
        for (var row = 0; row < 8; row++)
        {
            for (var col = 0; col < 8; col++)
            {
                divisors[row * 8 + col] = (float)(1.0 / (quant[row * 8 + col] * AanScale[row] * AanScale[col] * 8.0));
            }
        }

        return divisors;
    }

    /// <summary>Transform and quantise one 8×8 block of samples (rows of <paramref name="stride"/> bytes).</summary>
    public static void Forward(ReadOnlySpan<byte> samples, int stride, float[] divisors, Span<short> output)
    {
        if (Avx2.IsSupported)
        {
            ForwardAvx(samples, stride, divisors, output);
        }
        else
        {
            ForwardScalar(samples, stride, divisors, output);
        }
    }

    private static void ForwardAvx(ReadOnlySpan<byte> samples, int stride, float[] divisors, Span<short> output)
    {
        ref var s = ref MemoryMarshal.GetReference(samples);
        var r0 = LoadRow(ref s);
        var r1 = LoadRow(ref Unsafe.Add(ref s, stride));
        var r2 = LoadRow(ref Unsafe.Add(ref s, stride * 2));
        var r3 = LoadRow(ref Unsafe.Add(ref s, stride * 3));
        var r4 = LoadRow(ref Unsafe.Add(ref s, stride * 4));
        var r5 = LoadRow(ref Unsafe.Add(ref s, stride * 5));
        var r6 = LoadRow(ref Unsafe.Add(ref s, stride * 6));
        var r7 = LoadRow(ref Unsafe.Add(ref s, stride * 7));

        Fdct1D(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);
        Transpose(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);
        Fdct1D(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);
        Transpose(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);

        ref var d = ref MemoryMarshal.GetArrayDataReference(divisors);
        ref var o = ref MemoryMarshal.GetReference(output);
        Quantize(r0, ref d, ref o, 0);
        Quantize(r1, ref d, ref o, 8);
        Quantize(r2, ref d, ref o, 16);
        Quantize(r3, ref d, ref o, 24);
        Quantize(r4, ref d, ref o, 32);
        Quantize(r5, ref d, ref o, 40);
        Quantize(r6, ref d, ref o, 48);
        Quantize(r7, ref d, ref o, 56);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<float> LoadRow(ref byte row)
    {
        var bytes = Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<ulong>(ref row)).AsByte();
        return Vector256.ConvertToSingle(Avx2.ConvertToVector256Int32(bytes)) - Vector256.Create(128f);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Quantize(Vector256<float> row, ref float divisors, ref short output, int offset)
    {
        // Round half away from zero, as an integer division with rounding would.
        var scaled = row * Vector256.LoadUnsafe(ref divisors, (nuint)offset);
        var rounded = Avx.RoundToZero(scaled + Vector256.ConditionalSelect(Vector256.LessThan(scaled, Vector256<float>.Zero), Vector256.Create(-0.5f), Vector256.Create(0.5f)));
        var ints = Vector256.ConvertToInt32(rounded);
        Vector128.Narrow(ints.GetLower(), ints.GetUpper()).StoreUnsafe(ref output, (nuint)offset);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Fdct1D(
        ref Vector256<float> d0, ref Vector256<float> d1, ref Vector256<float> d2, ref Vector256<float> d3,
        ref Vector256<float> d4, ref Vector256<float> d5, ref Vector256<float> d6, ref Vector256<float> d7)
    {
        var tmp0 = d0 + d7;
        var tmp7 = d0 - d7;
        var tmp1 = d1 + d6;
        var tmp6 = d1 - d6;
        var tmp2 = d2 + d5;
        var tmp5 = d2 - d5;
        var tmp3 = d3 + d4;
        var tmp4 = d3 - d4;

        var tmp10 = tmp0 + tmp3;
        var tmp13 = tmp0 - tmp3;
        var tmp11 = tmp1 + tmp2;
        var tmp12 = tmp1 - tmp2;
        d0 = tmp10 + tmp11;
        d4 = tmp10 - tmp11;
        var z1 = (tmp12 + tmp13) * Vector256.Create(0.707106781f);
        d2 = tmp13 + z1;
        d6 = tmp13 - z1;

        tmp10 = tmp4 + tmp5;
        tmp11 = tmp5 + tmp6;
        tmp12 = tmp6 + tmp7;
        var z5 = (tmp10 - tmp12) * Vector256.Create(0.382683433f);
        var z2 = Vector256.Create(0.541196100f) * tmp10 + z5;
        var z4 = Vector256.Create(1.306562965f) * tmp12 + z5;
        var z3 = tmp11 * Vector256.Create(0.707106781f);
        var z11 = tmp7 + z3;
        var z13 = tmp7 - z3;
        d5 = z13 + z2;
        d3 = z13 - z2;
        d1 = z11 + z4;
        d7 = z11 - z4;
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

    private static void ForwardScalar(ReadOnlySpan<byte> samples, int stride, float[] divisors, Span<short> output)
    {
        Span<float> w = stackalloc float[64];
        for (var row = 0; row < 8; row++)
        {
            for (var col = 0; col < 8; col++)
            {
                w[row * 8 + col] = samples[row * stride + col] - 128f;
            }
        }

        for (var col = 0; col < 8; col++)
        {
            Fdct1DScalar(w, col, 8);
        }

        for (var row = 0; row < 8; row++)
        {
            Fdct1DScalar(w, row * 8, 1);
        }

        for (var i = 0; i < 64; i++)
        {
            var v = w[i] * divisors[i];
            output[i] = (short)(v < 0 ? (int)(v - 0.5f) : (int)(v + 0.5f));
        }
    }

    private static void Fdct1DScalar(Span<float> w, int start, int step)
    {
        float d0 = w[start], d1 = w[start + step], d2 = w[start + 2 * step], d3 = w[start + 3 * step];
        float d4 = w[start + 4 * step], d5 = w[start + 5 * step], d6 = w[start + 6 * step], d7 = w[start + 7 * step];
        float tmp0 = d0 + d7, tmp7 = d0 - d7, tmp1 = d1 + d6, tmp6 = d1 - d6;
        float tmp2 = d2 + d5, tmp5 = d2 - d5, tmp3 = d3 + d4, tmp4 = d3 - d4;
        float tmp10 = tmp0 + tmp3, tmp13 = tmp0 - tmp3, tmp11 = tmp1 + tmp2, tmp12 = tmp1 - tmp2;
        w[start] = tmp10 + tmp11;
        w[start + 4 * step] = tmp10 - tmp11;
        var z1 = (tmp12 + tmp13) * 0.707106781f;
        w[start + 2 * step] = tmp13 + z1;
        w[start + 6 * step] = tmp13 - z1;
        tmp10 = tmp4 + tmp5;
        tmp11 = tmp5 + tmp6;
        tmp12 = tmp6 + tmp7;
        var z5 = (tmp10 - tmp12) * 0.382683433f;
        var z2 = 0.541196100f * tmp10 + z5;
        var z4 = 1.306562965f * tmp12 + z5;
        var z3 = tmp11 * 0.707106781f;
        var z11 = tmp7 + z3;
        var z13 = tmp7 - z3;
        w[start + 5 * step] = z13 + z2;
        w[start + 3 * step] = z13 - z2;
        w[start + step] = z11 + z4;
        w[start + 7 * step] = z11 - z4;
    }
}
