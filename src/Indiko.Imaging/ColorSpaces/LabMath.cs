using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Indiko.Imaging.ColorSpaces;

/// <summary>The CIE 1976 lightness function and its inverse (CIE 15:2004, 8.2.1), scalar and SIMD.</summary>
internal static class LabMath
{
    /// <summary>ε = (6/29)³ = 216/24389.</summary>
    public const float Epsilon = 216f / 24389f;

    /// <summary>κ = (29/3)³ = 24389/27.</summary>
    public const float Kappa = 24389f / 27f;

    /// <summary><see cref="Epsilon"/> in double precision.</summary>
    public const double EpsilonExact = 216.0 / 24389.0;

    /// <summary><see cref="Kappa"/> in double precision.</summary>
    public const double KappaExact = 24389.0 / 27.0;

    private const float FootSlope = Kappa / 116f;
    private const float FootOffset = 16f / 116f;
    private const float InverseKnee = 6f / 29f;

    /// <summary><c>f(t)</c>: the cube root above ε, the linear foot below.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float F(float t) => t > Epsilon ? MathF.Cbrt(t) : FootSlope * t + FootOffset;

    /// <summary>The inverse of <see cref="F(float)"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float FInverse(float f) => f > InverseKnee ? f * f * f : (116f * f - 16f) / Kappa;

    /// <summary><see cref="F(float)"/> in double precision.</summary>
    public static double F(double t) => t > EpsilonExact ? Math.Cbrt(t) : (KappaExact * t + 16) / 116;

    /// <summary><see cref="FInverse(float)"/> in double precision.</summary>
    public static double FInverse(double f) => f > 6.0 / 29.0 ? f * f * f : (116 * f - 16) / KappaExact;

    /// <summary><see cref="F(float)"/> in place.</summary>
    public static void F(Span<float> values)
    {
        ref var p = ref MemoryMarshal.GetReference(values);
        var n = values.Length;
        var i = 0;
        if (Vector.IsHardwareAccelerated)
        {
            var eps = new Vector<float>(Epsilon);
            var slope = new Vector<float>(FootSlope);
            var offset = new Vector<float>(FootOffset);
            for (; i + Vector<float>.Count <= n; i += Vector<float>.Count)
            {
                var t = Vector.LoadUnsafe(ref p, (nuint)i);
                var above = Vector.GreaterThan(t, eps);
                var cbrt = Cbrt(Vector.Max(t, eps));
                Vector.ConditionalSelect(above, cbrt, slope * t + offset).StoreUnsafe(ref p, (nuint)i);
            }

            if (i < n && Vector<float>.Count <= 16)
            {
                // The tail through the same SIMD code, so a single value converts exactly as in bulk.
                Span<float> tail = stackalloc float[Vector<float>.Count];
                tail.Fill(1);
                values[i..].CopyTo(tail);
                F(tail);
                tail[..(n - i)].CopyTo(values[i..]);
                return;
            }
        }

        for (; i < n; i++)
        {
            Unsafe.Add(ref p, i) = F(Unsafe.Add(ref p, i));
        }
    }

    /// <summary><see cref="FInverse(float)"/> in place.</summary>
    public static void FInverse(Span<float> values)
    {
        ref var p = ref MemoryMarshal.GetReference(values);
        var n = values.Length;
        var i = 0;
        if (Vector.IsHardwareAccelerated)
        {
            var knee = new Vector<float>(InverseKnee);
            var k116 = new Vector<float>(116f / Kappa);
            var k16 = new Vector<float>(16f / Kappa);
            for (; i + Vector<float>.Count <= n; i += Vector<float>.Count)
            {
                var f = Vector.LoadUnsafe(ref p, (nuint)i);
                Vector.ConditionalSelect(Vector.GreaterThan(f, knee), f * f * f, f * k116 - k16).StoreUnsafe(ref p, (nuint)i);
            }
        }

        for (; i < n; i++)
        {
            Unsafe.Add(ref p, i) = FInverse(Unsafe.Add(ref p, i));
        }
    }

    /// <summary>
    /// The cube root of positive values: an exponent-thirding first guess refined by three Newton
    /// steps, which reaches float precision from the guess's few per cent.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector<float> Cbrt(Vector<float> t)
    {
        var bits = Vector.AsVectorInt32(t);
        var guessBits = Vector.ConvertToInt32(Vector.ConvertToSingle(bits) * (1f / 3f)) + new Vector<int>(0x2a514067);
        var y = Vector.AsVectorSingle(guessBits);
        var third = new Vector<float>(1f / 3f);
        y = (y + y + t / (y * y)) * third;
        y = (y + y + t / (y * y)) * third;
        y = (y + y + t / (y * y)) * third;
        return y;
    }
}
