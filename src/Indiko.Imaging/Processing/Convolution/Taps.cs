using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace Indiko.Imaging.Processing.Convolution;

/// <summary>
/// The inner loop of every linear filter here: <c>output[i] (+)= Σₜ weight[t] × data[offset[t] + i]</c>
/// over a run of floats. A vertical pass gives each tap the start of a row; a horizontal pass gives
/// each tap a pixel offset; a two-dimensional kernel gives both. Four vectors of accumulators stay
/// in registers across all taps, so each tap costs one load and one multiply-add.
/// </summary>
internal static class Taps
{
    /// <param name="data">The rows the taps read.</param>
    /// <param name="offsets">Where each tap starts reading in <paramref name="data"/>.</param>
    /// <param name="weights">The weight of each tap.</param>
    /// <param name="output">Receives <paramref name="length"/> results.</param>
    /// <param name="length">How many floats to produce.</param>
    /// <param name="accumulate">Add to <paramref name="output"/> rather than overwrite it.</param>
    public static void Apply(ReadOnlySpan<float> data, ReadOnlySpan<int> offsets, ReadOnlySpan<float> weights, Span<float> output, int length, bool accumulate)
    {
        var taps = offsets.Length;
        if (taps == 0)
        {
            if (!accumulate)
            {
                output[..length].Clear();
            }

            return;
        }

        ref var d = ref MemoryMarshal.GetReference(data);
        ref var o = ref MemoryMarshal.GetReference(output);
        ref var off = ref MemoryMarshal.GetReference(offsets);
        ref var w = ref MemoryMarshal.GetReference(weights);
        var i = 0;
        if (Vector256.IsHardwareAccelerated)
        {
            for (; i + 32 <= length; i += 32)
            {
                Vector256<float> a0, a1, a2, a3;
                if (accumulate)
                {
                    a0 = Vector256.LoadUnsafe(ref o, (nuint)i);
                    a1 = Vector256.LoadUnsafe(ref o, (nuint)(i + 8));
                    a2 = Vector256.LoadUnsafe(ref o, (nuint)(i + 16));
                    a3 = Vector256.LoadUnsafe(ref o, (nuint)(i + 24));
                }
                else
                {
                    a0 = a1 = a2 = a3 = Vector256<float>.Zero;
                }

                for (var t = 0; t < taps; t++)
                {
                    var wt = Vector256.Create(Unsafe.Add(ref w, t));
                    ref var row = ref Unsafe.Add(ref d, Unsafe.Add(ref off, t) + i);
                    a0 = Vector256.FusedMultiplyAdd(Vector256.LoadUnsafe(ref row), wt, a0);
                    a1 = Vector256.FusedMultiplyAdd(Vector256.LoadUnsafe(ref row, 8), wt, a1);
                    a2 = Vector256.FusedMultiplyAdd(Vector256.LoadUnsafe(ref row, 16), wt, a2);
                    a3 = Vector256.FusedMultiplyAdd(Vector256.LoadUnsafe(ref row, 24), wt, a3);
                }

                a0.StoreUnsafe(ref o, (nuint)i);
                a1.StoreUnsafe(ref o, (nuint)(i + 8));
                a2.StoreUnsafe(ref o, (nuint)(i + 16));
                a3.StoreUnsafe(ref o, (nuint)(i + 24));
            }

            for (; i + 8 <= length; i += 8)
            {
                var a0 = accumulate ? Vector256.LoadUnsafe(ref o, (nuint)i) : Vector256<float>.Zero;
                for (var t = 0; t < taps; t++)
                {
                    a0 = Vector256.FusedMultiplyAdd(
                        Vector256.LoadUnsafe(ref Unsafe.Add(ref d, Unsafe.Add(ref off, t) + i)),
                        Vector256.Create(Unsafe.Add(ref w, t)),
                        a0);
                }

                a0.StoreUnsafe(ref o, (nuint)i);
            }
        }

        for (; i < length; i++)
        {
            var sum = accumulate ? Unsafe.Add(ref o, i) : 0f;
            for (var t = 0; t < taps; t++)
            {
                sum = MathF.FusedMultiplyAdd(Unsafe.Add(ref d, Unsafe.Add(ref off, t) + i), Unsafe.Add(ref w, t), sum);
            }

            Unsafe.Add(ref o, i) = sum;
        }
    }

    /// <summary>
    /// The taps of a weight list with zero weights dropped: tap <c>k</c> reads at
    /// <c>k × <paramref name="stride"/></c> plus <paramref name="baseOffset"/>.
    /// </summary>
    public static (int[] Offsets, float[] Weights) Compact(ReadOnlySpan<float> weights, int stride, int baseOffset = 0)
    {
        var offsets = new List<int>(weights.Length);
        var values = new List<float>(weights.Length);
        for (var k = 0; k < weights.Length; k++)
        {
            if (weights[k] != 0)
            {
                offsets.Add(baseOffset + k * stride);
                values.Add(weights[k]);
            }
        }

        return ([.. offsets], [.. values]);
    }
}
