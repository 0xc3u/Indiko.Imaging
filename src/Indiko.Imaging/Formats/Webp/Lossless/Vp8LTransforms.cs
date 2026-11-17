using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using static Indiko.Imaging.Formats.Webp.Lossless.Vp8LCommon;

namespace Indiko.Imaging.Formats.Webp.Lossless;

/// <summary>The four transforms of the lossless bitstream, applied row by row (RFC 9649, section 4).</summary>
internal static class Vp8LTransforms
{
    // ----------------------------------------------------------------------------------------
    // Subtract green

    /// <summary>Adds green to red and blue: the inverse of subtract-green. In place allowed.</summary>
    public static void AddGreen(ReadOnlySpan<uint> src, Span<uint> dst)
    {
        var n = src.Length;
        ref var s = ref MemoryMarshal.GetReference(src);
        ref var d = ref MemoryMarshal.GetReference(dst);
        var x = 0;
        if (Vector256.IsHardwareAccelerated)
        {
            var low = Vector256.Create(0x00FF00FFu);
            var high = Vector256.Create(0xFF00FF00u);
            for (; x <= n - 8; x += 8)
            {
                var v = Vector256.LoadUnsafe(ref s, (nuint)x);
                var g = (v >>> 8) & Vector256.Create(0xFFu);
                g |= g << 16;
                ((v & high) | (((v & low) + g) & low)).StoreUnsafe(ref d, (nuint)x);
            }
        }
        else if (Vector128.IsHardwareAccelerated)
        {
            var low = Vector128.Create(0x00FF00FFu);
            var high = Vector128.Create(0xFF00FF00u);
            for (; x <= n - 4; x += 4)
            {
                var v = Vector128.LoadUnsafe(ref s, (nuint)x);
                var g = (v >>> 8) & Vector128.Create(0xFFu);
                g |= g << 16;
                ((v & high) | (((v & low) + g) & low)).StoreUnsafe(ref d, (nuint)x);
            }
        }

        for (; x < n; x++)
        {
            var v = Unsafe.Add(ref s, x);
            var g = (v >> 8) & 0xFF;
            g |= g << 16;
            Unsafe.Add(ref d, x) = (v & 0xFF00FF00u) | (((v & 0x00FF00FFu) + g) & 0x00FF00FFu);
        }
    }

    /// <summary>Subtracts green from red and blue. In place allowed.</summary>
    public static void SubtractGreen(ReadOnlySpan<uint> src, Span<uint> dst)
    {
        var n = src.Length;
        ref var s = ref MemoryMarshal.GetReference(src);
        ref var d = ref MemoryMarshal.GetReference(dst);
        var x = 0;
        if (Vector256.IsHardwareAccelerated)
        {
            var low = Vector256.Create(0x00FF00FFu);
            var high = Vector256.Create(0xFF00FF00u);
            for (; x <= n - 8; x += 8)
            {
                var v = Vector256.LoadUnsafe(ref s, (nuint)x);
                var g = (v >>> 8) & Vector256.Create(0xFFu);
                g |= g << 16;
                ((v & high) | (((v | high) - g) & low)).StoreUnsafe(ref d, (nuint)x);
            }
        }

        for (; x < n; x++)
        {
            var v = Unsafe.Add(ref s, x);
            var g = (v >> 8) & 0xFF;
            g |= g << 16;
            Unsafe.Add(ref d, x) = (v & 0xFF00FF00u) | (((v | 0xFF00FF00u) - g) & 0x00FF00FFu);
        }
    }

    // ----------------------------------------------------------------------------------------
    // Cross colour

    /// <summary>
    /// Inverse cross-colour transform of one row. <paramref name="elements"/> is the row of the
    /// transform image: green_to_red in blue, green_to_blue in green, red_to_blue in red.
    /// </summary>
    public static void InverseCrossColor(ReadOnlySpan<uint> src, Span<uint> dst, ReadOnlySpan<uint> elements, int bits)
    {
        var width = src.Length;
        var tile = 1 << bits;
        ref var s = ref MemoryMarshal.GetReference(src);
        ref var d = ref MemoryMarshal.GetReference(dst);
        for (int x0 = 0, t = 0; x0 < width; x0 += tile, t++)
        {
            var e = elements[t];
            int g2r = (sbyte)(e & 0xFF);
            int g2b = (sbyte)((e >> 8) & 0xFF);
            int r2b = (sbyte)((e >> 16) & 0xFF);
            var x1 = Math.Min(width, x0 + tile);
            var x = x0;
            if (Vector256.IsHardwareAccelerated && x1 - x0 >= 8)
            {
                var vg2r = Vector256.Create(g2r);
                var vg2b = Vector256.Create(g2b);
                var vr2b = Vector256.Create(r2b);
                var keep = Vector256.Create(unchecked((int)0xFF00FF00));
                var b8 = Vector256.Create(0xFF);
                for (; x <= x1 - 8; x += 8)
                {
                    var v = Vector256.LoadUnsafe(ref s, (nuint)x).AsInt32();
                    var g = (v << 16) >> 24;
                    var r = ((v >>> 16) + ((g * vg2r) >> 5)) & b8;
                    var rs = (r << 24) >> 24;
                    var b = (v + ((g * vg2b) >> 5) + ((rs * vr2b) >> 5)) & b8;
                    ((v & keep) | (r << 16) | b).AsUInt32().StoreUnsafe(ref d, (nuint)x);
                }
            }
            else if (Vector128.IsHardwareAccelerated && x1 - x0 >= 4)
            {
                var vg2r = Vector128.Create(g2r);
                var vg2b = Vector128.Create(g2b);
                var vr2b = Vector128.Create(r2b);
                var keep = Vector128.Create(unchecked((int)0xFF00FF00));
                var b8 = Vector128.Create(0xFF);
                for (; x <= x1 - 4; x += 4)
                {
                    var v = Vector128.LoadUnsafe(ref s, (nuint)x).AsInt32();
                    var g = (v << 16) >> 24;
                    var r = ((v >>> 16) + ((g * vg2r) >> 5)) & b8;
                    var rs = (r << 24) >> 24;
                    var b = (v + ((g * vg2b) >> 5) + ((rs * vr2b) >> 5)) & b8;
                    ((v & keep) | (r << 16) | b).AsUInt32().StoreUnsafe(ref d, (nuint)x);
                }
            }

            for (; x < x1; x++)
            {
                var v = Unsafe.Add(ref s, x);
                var g = (int)(sbyte)(v >> 8);
                var r = (int)((v >> 16) + (uint)((g * g2r) >> 5)) & 0xFF;
                var b = (int)(v + (uint)((g * g2b) >> 5) + (uint)(((sbyte)r * r2b) >> 5)) & 0xFF;
                Unsafe.Add(ref d, x) = (v & 0xFF00FF00u) | ((uint)r << 16) | (uint)b;
            }
        }
    }

    /// <summary>Forward cross-colour transform of one pixel.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint ForwardCrossColor(uint v, int g2r, int g2b, int r2b)
    {
        var g = (int)(sbyte)(v >> 8);
        var red = (int)(sbyte)(v >> 16);
        var r = (int)((v >> 16) - (uint)((g * g2r) >> 5)) & 0xFF;
        var b = (int)(v - (uint)((g * g2b) >> 5) - (uint)((red * r2b) >> 5)) & 0xFF;
        return (v & 0xFF00FF00u) | ((uint)r << 16) | (uint)b;
    }

    // ----------------------------------------------------------------------------------------
    // Colour indexing

    /// <summary>
    /// Expands one row of packed indices through the palette (256 entries, zero-padded). Works in
    /// place: the output is written from the right.
    /// </summary>
    public static void ExpandColorIndex(ReadOnlySpan<uint> src, Span<uint> dst, int width, ReadOnlySpan<uint> palette, int widthBits)
    {
        ref var p = ref MemoryMarshal.GetReference(palette);
        if (widthBits == 0)
        {
            for (var x = width - 1; x >= 0; x--)
            {
                dst[x] = Unsafe.Add(ref p, (int)((src[x] >> 8) & 0xFF));
            }

            return;
        }

        var bitsPerPixel = 8 >> widthBits;
        var mask = (1 << bitsPerPixel) - 1;
        var perPixel = 1 << widthBits;
        for (var x = width - 1; x >= 0; x--)
        {
            var packed = (int)(src[x >> widthBits] >> 8);
            var shift = (x & (perPixel - 1)) * bitsPerPixel;
            dst[x] = Unsafe.Add(ref p, (packed >> shift) & mask);
        }
    }

    // ----------------------------------------------------------------------------------------
    // Predictor

    /// <summary>
    /// Inverse predictor of one row. <paramref name="above"/> is the row above at this stage
    /// (empty for the first row); the top-right pixel of the last column is this row's first.
    /// </summary>
    public static void InversePredictor(ReadOnlySpan<uint> src, Span<uint> dst, ReadOnlySpan<uint> above, ReadOnlySpan<uint> modes, int bits)
    {
        var width = src.Length;
        ref var r = ref MemoryMarshal.GetReference(src);
        ref var o = ref MemoryMarshal.GetReference(dst);
        if (above.IsEmpty)
        {
            var left = AddPixels(r, 0xFF000000u);
            o = left;
            for (var x = 1; x < width; x++)
            {
                left = AddPixels(Unsafe.Add(ref r, x), left);
                Unsafe.Add(ref o, x) = left;
            }

            return;
        }

        ref var t = ref MemoryMarshal.GetReference(above);
        o = AddPixels(r, t);
        var tiles = DivRoundUp(width, bits);
        for (var ti = 0; ti < tiles; ti++)
        {
            var x0 = Math.Max(1, ti << bits);
            var x1 = Math.Min(width, (ti + 1) << bits);
            if (x0 >= x1)
            {
                continue;
            }

            var mode = (int)((modes[ti] >> 8) & 0xF);

            // The last column's top-right is the first pixel of this row.
            var last = x1 == width && UsesTopRight(mode);
            var end = last ? x1 - 1 : x1;
            PredictSpan(mode, ref r, ref o, ref t, x0, end);
            if (last)
            {
                var x = width - 1;
                var p = Predict(mode, Unsafe.Add(ref o, x - 1), Unsafe.Add(ref t, x), o, Unsafe.Add(ref t, x - 1));
                Unsafe.Add(ref o, x) = AddPixels(Unsafe.Add(ref r, x), p);
            }
        }
    }

    private static bool UsesTopRight(int mode) => mode is 3 or 5 or 9 or 10;

    private static void PredictSpan(int mode, ref uint r, ref uint o, ref uint t, int x0, int x1)
    {
        switch (mode)
        {
            case 2:
                AddVector(ref r, ref o, ref t, 0, x0, x1);
                return;
            case 3:
                AddVector(ref r, ref o, ref t, 1, x0, x1);
                return;
            case 4:
                AddVector(ref r, ref o, ref t, -1, x0, x1);
                return;
            case 8:
                AverageVector(ref r, ref o, ref t, -1, 0, x0, x1);
                return;
            case 9:
                AverageVector(ref r, ref o, ref t, 0, 1, x0, x1);
                return;
            case 1:
            {
                var left = Unsafe.Add(ref o, x0 - 1);
                for (var x = x0; x < x1; x++)
                {
                    left = AddPixels(Unsafe.Add(ref r, x), left);
                    Unsafe.Add(ref o, x) = left;
                }

                return;
            }

            case 5:
            {
                var left = Unsafe.Add(ref o, x0 - 1);
                for (var x = x0; x < x1; x++)
                {
                    left = AddPixels(Unsafe.Add(ref r, x), Average2(Average2(left, Unsafe.Add(ref t, x + 1)), Unsafe.Add(ref t, x)));
                    Unsafe.Add(ref o, x) = left;
                }

                return;
            }

            case 6:
            {
                var left = Unsafe.Add(ref o, x0 - 1);
                for (var x = x0; x < x1; x++)
                {
                    left = AddPixels(Unsafe.Add(ref r, x), Average2(left, Unsafe.Add(ref t, x - 1)));
                    Unsafe.Add(ref o, x) = left;
                }

                return;
            }

            case 7:
            {
                var left = Unsafe.Add(ref o, x0 - 1);
                for (var x = x0; x < x1; x++)
                {
                    left = AddPixels(Unsafe.Add(ref r, x), Average2(left, Unsafe.Add(ref t, x)));
                    Unsafe.Add(ref o, x) = left;
                }

                return;
            }

            case 10:
            {
                var left = Unsafe.Add(ref o, x0 - 1);
                for (var x = x0; x < x1; x++)
                {
                    var p = Average2(Average2(left, Unsafe.Add(ref t, x - 1)), Average2(Unsafe.Add(ref t, x), Unsafe.Add(ref t, x + 1)));
                    left = AddPixels(Unsafe.Add(ref r, x), p);
                    Unsafe.Add(ref o, x) = left;
                }

                return;
            }

            case 11:
            {
                var left = Unsafe.Add(ref o, x0 - 1);
                for (var x = x0; x < x1; x++)
                {
                    left = AddPixels(Unsafe.Add(ref r, x), Select(left, Unsafe.Add(ref t, x), Unsafe.Add(ref t, x - 1)));
                    Unsafe.Add(ref o, x) = left;
                }

                return;
            }

            case 12:
            {
                var left = Unsafe.Add(ref o, x0 - 1);
                for (var x = x0; x < x1; x++)
                {
                    left = AddPixels(Unsafe.Add(ref r, x), ClampAddSubtractFull(left, Unsafe.Add(ref t, x), Unsafe.Add(ref t, x - 1)));
                    Unsafe.Add(ref o, x) = left;
                }

                return;
            }

            case 13:
            {
                var left = Unsafe.Add(ref o, x0 - 1);
                for (var x = x0; x < x1; x++)
                {
                    left = AddPixels(Unsafe.Add(ref r, x), ClampAddSubtractHalf(Average2(left, Unsafe.Add(ref t, x)), Unsafe.Add(ref t, x - 1)));
                    Unsafe.Add(ref o, x) = left;
                }

                return;
            }

            default:
                for (var x = x0; x < x1; x++)
                {
                    Unsafe.Add(ref o, x) = AddPixels(Unsafe.Add(ref r, x), 0xFF000000u);
                }

                return;
        }
    }

    /// <summary>out[x] = residual[x] + above[x + offset], bytewise.</summary>
    private static void AddVector(ref uint r, ref uint o, ref uint t, int offset, int x0, int x1)
    {
        var x = x0;
        if (Vector256.IsHardwareAccelerated)
        {
            for (; x <= x1 - 8; x += 8)
            {
                var v = Vector256.LoadUnsafe(ref r, (nuint)x).AsByte() + Vector256.LoadUnsafe(ref Unsafe.Add(ref t, offset), (nuint)x).AsByte();
                v.AsUInt32().StoreUnsafe(ref o, (nuint)x);
            }
        }

        if (Vector128.IsHardwareAccelerated)
        {
            for (; x <= x1 - 4; x += 4)
            {
                var v = Vector128.LoadUnsafe(ref r, (nuint)x).AsByte() + Vector128.LoadUnsafe(ref Unsafe.Add(ref t, offset), (nuint)x).AsByte();
                v.AsUInt32().StoreUnsafe(ref o, (nuint)x);
            }
        }

        for (; x < x1; x++)
        {
            Unsafe.Add(ref o, x) = AddPixels(Unsafe.Add(ref r, x), Unsafe.Add(ref t, x + offset));
        }
    }

    /// <summary>out[x] = residual[x] + Average2(above[x + a], above[x + b]), bytewise.</summary>
    private static void AverageVector(ref uint r, ref uint o, ref uint t, int a, int b, int x0, int x1)
    {
        var x = x0;
        if (Vector256.IsHardwareAccelerated)
        {
            var mask = Vector256.Create(0xFEFEFEFEu);
            for (; x <= x1 - 8; x += 8)
            {
                var va = Vector256.LoadUnsafe(ref Unsafe.Add(ref t, a), (nuint)x);
                var vb = Vector256.LoadUnsafe(ref Unsafe.Add(ref t, b), (nuint)x);
                var avg = (((va ^ vb) & mask) >>> 1) + (va & vb);
                (Vector256.LoadUnsafe(ref r, (nuint)x).AsByte() + avg.AsByte()).AsUInt32().StoreUnsafe(ref o, (nuint)x);
            }
        }

        for (; x < x1; x++)
        {
            Unsafe.Add(ref o, x) = AddPixels(Unsafe.Add(ref r, x), Average2(Unsafe.Add(ref t, x + a), Unsafe.Add(ref t, x + b)));
        }
    }
}
