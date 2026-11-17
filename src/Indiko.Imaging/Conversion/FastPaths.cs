using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Indiko.Imaging.Conversion;

/// <summary>A conversion of <c>count</c> pixels from one layout to another.</summary>
internal delegate void RowConversion(ReadOnlySpan<byte> source, Span<byte> destination, int count);

/// <summary>
/// Vectorised conversions for the pairs that dominate real use. Every one has a scalar tail, so
/// any count is valid. Results equal the general path's except where noted, and then by at most
/// one level: grey from colour uses 8-bit integer weights here, and un-premultiplying 8-bit values
/// is exact integer rounding here, where the general path's float form can land one level lower
/// on an exact half.
/// </summary>
internal static class FastPaths
{
    public static RowConversion? Find(ExchangeFormat from, ExchangeFormat to) => (from, to) switch
    {
        (ExchangeFormat.Rgba8, ExchangeFormat.Bgra8) or (ExchangeFormat.Bgra8, ExchangeFormat.Rgba8)
            or (ExchangeFormat.Rgba8Premultiplied, ExchangeFormat.Bgra8Premultiplied)
            or (ExchangeFormat.Bgra8Premultiplied, ExchangeFormat.Rgba8Premultiplied) => SwapRb4,
        (ExchangeFormat.Rgba8, ExchangeFormat.Argb8) or (ExchangeFormat.Rgba8Premultiplied, ExchangeFormat.Argb8Premultiplied) => RgbaToArgb,
        (ExchangeFormat.Argb8, ExchangeFormat.Rgba8) or (ExchangeFormat.Argb8Premultiplied, ExchangeFormat.Rgba8Premultiplied) => ArgbToRgba,
        (ExchangeFormat.Rgba8, ExchangeFormat.Abgr8) or (ExchangeFormat.Abgr8, ExchangeFormat.Rgba8)
            or (ExchangeFormat.Rgba8Premultiplied, ExchangeFormat.Abgr8Premultiplied)
            or (ExchangeFormat.Abgr8Premultiplied, ExchangeFormat.Rgba8Premultiplied) => Reverse4,
        (ExchangeFormat.Rgb8, ExchangeFormat.Bgr8) or (ExchangeFormat.Bgr8, ExchangeFormat.Rgb8) => SwapRb3,
        (ExchangeFormat.Rgb8, ExchangeFormat.Rgba8) or (ExchangeFormat.Bgr8, ExchangeFormat.Bgra8) => Rgb8ToRgba8,
        (ExchangeFormat.Rgba8, ExchangeFormat.Rgb8) or (ExchangeFormat.Bgra8, ExchangeFormat.Bgr8) => Rgba8ToRgb8,
        (ExchangeFormat.Rgba8, ExchangeFormat.RgbaF32) or (ExchangeFormat.Rgba8Premultiplied, ExchangeFormat.RgbaF32Premultiplied) => U8ToF32x4,
        (ExchangeFormat.RgbaF32, ExchangeFormat.Rgba8) or (ExchangeFormat.RgbaF32Premultiplied, ExchangeFormat.Rgba8Premultiplied) => F32ToU8x4,
        (ExchangeFormat.Rgba8, ExchangeFormat.Rgba8Premultiplied) or (ExchangeFormat.Bgra8, ExchangeFormat.Bgra8Premultiplied) => Premultiply8,
        (ExchangeFormat.Rgba8Premultiplied, ExchangeFormat.Rgba8) or (ExchangeFormat.Bgra8Premultiplied, ExchangeFormat.Bgra8) => Unpremultiply8,
        (ExchangeFormat.Gray8, ExchangeFormat.Rgba8) => Gray8ToRgba8,
        (ExchangeFormat.Gray8, ExchangeFormat.Rgb8) => Gray8ToRgb8,
        (ExchangeFormat.Rgba8, ExchangeFormat.Gray8) => (s, d, n) => ColorToGray8(s, d, n, 4),
        (ExchangeFormat.Rgb8, ExchangeFormat.Gray8) => (s, d, n) => ColorToGray8(s, d, n, 3),
        _ => null,
    };

    // ---------- 4-byte shuffles ----------

    private static readonly Vector128<byte> SwapRb4Mask = Vector128.Create((byte)2, 1, 0, 3, 6, 5, 4, 7, 10, 9, 8, 11, 14, 13, 12, 15);
    private static readonly Vector128<byte> RgbaToArgbMask = Vector128.Create((byte)3, 0, 1, 2, 7, 4, 5, 6, 11, 8, 9, 10, 15, 12, 13, 14);
    private static readonly Vector128<byte> ArgbToRgbaMask = Vector128.Create((byte)1, 2, 3, 0, 5, 6, 7, 4, 9, 10, 11, 8, 13, 14, 15, 12);
    private static readonly Vector128<byte> Reverse4Mask = Vector128.Create((byte)3, 2, 1, 0, 7, 6, 5, 4, 11, 10, 9, 8, 15, 14, 13, 12);

    public static void SwapRb4(ReadOnlySpan<byte> s, Span<byte> d, int n) => Shuffle4(s, d, n, SwapRb4Mask);

    public static void RgbaToArgb(ReadOnlySpan<byte> s, Span<byte> d, int n) => Shuffle4(s, d, n, RgbaToArgbMask);

    public static void ArgbToRgba(ReadOnlySpan<byte> s, Span<byte> d, int n) => Shuffle4(s, d, n, ArgbToRgbaMask);

    public static void Reverse4(ReadOnlySpan<byte> s, Span<byte> d, int n) => Shuffle4(s, d, n, Reverse4Mask);

    private static void Shuffle4(ReadOnlySpan<byte> source, Span<byte> destination, int count, Vector128<byte> mask)
    {
        var bytes = count * 4;
        ref var s = ref MemoryMarshal.GetReference(source);
        ref var d = ref MemoryMarshal.GetReference(destination);
        var i = 0;

        if (Avx2.IsSupported)
        {
            var mask256 = Vector256.Create(mask, mask);
            for (; i + 32 <= bytes; i += 32)
            {
                Avx2.Shuffle(Vector256.LoadUnsafe(ref s, (nuint)i), mask256).StoreUnsafe(ref d, (nuint)i);
            }
        }

        for (; i + 16 <= bytes; i += 16)
        {
            Vector128.Shuffle(Vector128.LoadUnsafe(ref s, (nuint)i), mask).StoreUnsafe(ref d, (nuint)i);
        }

        for (; i < bytes; i += 4)
        {
            // The mask's first four entries say where each byte of a pixel comes from.
            var p0 = Unsafe.Add(ref s, i + mask.GetElement(0));
            var p1 = Unsafe.Add(ref s, i + mask.GetElement(1));
            var p2 = Unsafe.Add(ref s, i + mask.GetElement(2));
            var p3 = Unsafe.Add(ref s, i + mask.GetElement(3));
            Unsafe.Add(ref d, i) = p0;
            Unsafe.Add(ref d, i + 1) = p1;
            Unsafe.Add(ref d, i + 2) = p2;
            Unsafe.Add(ref d, i + 3) = p3;
        }
    }

    // ---------- 3 <-> 4 bytes ----------

    private static readonly Vector128<byte> Rgb3To4Mask = Vector128.Create((byte)0, 1, 2, 0x80, 3, 4, 5, 0x80, 6, 7, 8, 0x80, 9, 10, 11, 0x80);
    private static readonly Vector128<byte> AlphaBytes = Vector128.Create(0xFF000000u).AsByte();
    private static readonly Vector128<byte> Rgba4To3Mask = Vector128.Create((byte)0, 1, 2, 4, 5, 6, 8, 9, 10, 12, 13, 14, 0x80, 0x80, 0x80, 0x80);
    private static readonly Vector128<byte> SwapRb3Mask = Vector128.Create((byte)2, 1, 0, 5, 4, 3, 8, 7, 6, 11, 10, 9, 0x80, 0x80, 0x80, 0x80);

    public static void Rgb8ToRgba8(ReadOnlySpan<byte> source, Span<byte> destination, int count)
    {
        ref var s = ref MemoryMarshal.GetReference(source);
        ref var d = ref MemoryMarshal.GetReference(destination);
        var srcBytes = count * 3;
        int i = 0, j = 0, p = 0;

        if (Avx2.IsSupported)
        {
            var mask = Vector256.Create(Rgb3To4Mask, Rgb3To4Mask);
            var alpha = Vector256.Create(AlphaBytes, AlphaBytes);
            for (; i + 28 <= srcBytes; i += 24, j += 32, p += 8)
            {
                var v = Vector256.Create(Vector128.LoadUnsafe(ref s, (nuint)i), Vector128.LoadUnsafe(ref s, (nuint)(i + 12)));
                (Avx2.Shuffle(v, mask) | alpha).StoreUnsafe(ref d, (nuint)j);
            }
        }

        for (; i + 16 <= srcBytes; i += 12, j += 16, p += 4)
        {
            (Vector128.Shuffle(Vector128.LoadUnsafe(ref s, (nuint)i), Rgb3To4Mask) | AlphaBytes).StoreUnsafe(ref d, (nuint)j);
        }

        for (; p < count; p++, i += 3, j += 4)
        {
            Unsafe.Add(ref d, j) = Unsafe.Add(ref s, i);
            Unsafe.Add(ref d, j + 1) = Unsafe.Add(ref s, i + 1);
            Unsafe.Add(ref d, j + 2) = Unsafe.Add(ref s, i + 2);
            Unsafe.Add(ref d, j + 3) = 255;
        }
    }

    public static void Rgba8ToRgb8(ReadOnlySpan<byte> source, Span<byte> destination, int count) =>
        Narrow4To3(source, destination, count, Rgba4To3Mask, swap: false);

    public static void SwapRb3(ReadOnlySpan<byte> source, Span<byte> destination, int count)
    {
        ref var s = ref MemoryMarshal.GetReference(source);
        ref var d = ref MemoryMarshal.GetReference(destination);
        var bytes = count * 3;
        var i = 0;
        for (; i + 16 <= bytes; i += 12)
        {
            Vector128.Shuffle(Vector128.LoadUnsafe(ref s, (nuint)i), SwapRb3Mask).StoreUnsafe(ref d, (nuint)i);
        }

        for (; i < bytes; i += 3)
        {
            var r = Unsafe.Add(ref s, i);
            Unsafe.Add(ref d, i + 1) = Unsafe.Add(ref s, i + 1);
            Unsafe.Add(ref d, i) = Unsafe.Add(ref s, i + 2);
            Unsafe.Add(ref d, i + 2) = r;
        }
    }

    private static void Narrow4To3(ReadOnlySpan<byte> source, Span<byte> destination, int count, Vector128<byte> mask, bool swap)
    {
        ref var s = ref MemoryMarshal.GetReference(source);
        ref var d = ref MemoryMarshal.GetReference(destination);
        var dstBytes = count * 3;
        int i = 0, j = 0, p = 0;

        // Each step writes 16 bytes of which 12 are valid; the next step overwrites the rest.
        for (; j + 16 <= dstBytes; i += 16, j += 12, p += 4)
        {
            Vector128.Shuffle(Vector128.LoadUnsafe(ref s, (nuint)i), mask).StoreUnsafe(ref d, (nuint)j);
        }

        for (; p < count; p++, i += 4, j += 3)
        {
            Unsafe.Add(ref d, j) = Unsafe.Add(ref s, swap ? i + 2 : i);
            Unsafe.Add(ref d, j + 1) = Unsafe.Add(ref s, i + 1);
            Unsafe.Add(ref d, j + 2) = Unsafe.Add(ref s, swap ? i : i + 2);
        }
    }

    // ---------- grey ----------

    private static readonly Vector128<byte>[] GrayExpand =
    [
        Vector128.Create((byte)0, 0, 0, 0x80, 1, 1, 1, 0x80, 2, 2, 2, 0x80, 3, 3, 3, 0x80),
        Vector128.Create((byte)4, 4, 4, 0x80, 5, 5, 5, 0x80, 6, 6, 6, 0x80, 7, 7, 7, 0x80),
        Vector128.Create((byte)8, 8, 8, 0x80, 9, 9, 9, 0x80, 10, 10, 10, 0x80, 11, 11, 11, 0x80),
        Vector128.Create((byte)12, 12, 12, 0x80, 13, 13, 13, 0x80, 14, 14, 14, 0x80, 15, 15, 15, 0x80),
    ];

    public static void Gray8ToRgba8(ReadOnlySpan<byte> source, Span<byte> destination, int count)
    {
        ref var s = ref MemoryMarshal.GetReference(source);
        ref var d = ref MemoryMarshal.GetReference(destination);
        var i = 0;
        for (; i + 16 <= count; i += 16)
        {
            var v = Vector128.LoadUnsafe(ref s, (nuint)i);
            var o = (nuint)(i * 4);
            (Vector128.Shuffle(v, GrayExpand[0]) | AlphaBytes).StoreUnsafe(ref d, o);
            (Vector128.Shuffle(v, GrayExpand[1]) | AlphaBytes).StoreUnsafe(ref d, o + 16);
            (Vector128.Shuffle(v, GrayExpand[2]) | AlphaBytes).StoreUnsafe(ref d, o + 32);
            (Vector128.Shuffle(v, GrayExpand[3]) | AlphaBytes).StoreUnsafe(ref d, o + 48);
        }

        for (; i < count; i++)
        {
            var g = Unsafe.Add(ref s, i);
            Unsafe.Add(ref d, i * 4) = g;
            Unsafe.Add(ref d, i * 4 + 1) = g;
            Unsafe.Add(ref d, i * 4 + 2) = g;
            Unsafe.Add(ref d, i * 4 + 3) = 255;
        }
    }

    public static void Gray8ToRgb8(ReadOnlySpan<byte> source, Span<byte> destination, int count)
    {
        for (var i = 0; i < count; i++)
        {
            var g = source[i];
            destination[i * 3] = g;
            destination[i * 3 + 1] = g;
            destination[i * 3 + 2] = g;
        }
    }

    /// <summary>BT.709 luma with weights 54, 183, 19 (sum 256).</summary>
    public static void ColorToGray8(ReadOnlySpan<byte> source, Span<byte> destination, int count, int stride)
    {
        for (var i = 0; i < count; i++)
        {
            var o = i * stride;
            destination[i] = (byte)((54 * source[o] + 183 * source[o + 1] + 19 * source[o + 2] + 128) >> 8);
        }
    }

    // ---------- 8-bit <-> float ----------

    public static void U8ToF32x4(ReadOnlySpan<byte> source, Span<byte> destination, int count)
    {
        var values = count * 4;
        ref var s = ref MemoryMarshal.GetReference(source);
        ref var d = ref Unsafe.As<byte, float>(ref MemoryMarshal.GetReference(destination));
        var scale = Vector128.Create(1f / 255f);
        var i = 0;
        for (; i + 16 <= values; i += 16)
        {
            var b = Vector128.LoadUnsafe(ref s, (nuint)i);
            var (lo, hi) = Vector128.Widen(b);
            var (a0, a1) = Vector128.Widen(lo);
            var (a2, a3) = Vector128.Widen(hi);
            (Vector128.ConvertToSingle(a0) * scale).StoreUnsafe(ref d, (nuint)i);
            (Vector128.ConvertToSingle(a1) * scale).StoreUnsafe(ref d, (nuint)(i + 4));
            (Vector128.ConvertToSingle(a2) * scale).StoreUnsafe(ref d, (nuint)(i + 8));
            (Vector128.ConvertToSingle(a3) * scale).StoreUnsafe(ref d, (nuint)(i + 12));
        }

        for (; i < values; i++)
        {
            Unsafe.Add(ref d, i) = Unsafe.Add(ref s, i) * (1f / 255f);
        }
    }

    public static void F32ToU8x4(ReadOnlySpan<byte> source, Span<byte> destination, int count)
    {
        var values = count * 4;
        ref var s = ref Unsafe.As<byte, float>(ref MemoryMarshal.GetReference(source));
        ref var d = ref MemoryMarshal.GetReference(destination);
        var i = 0;
        for (; i + 16 <= values; i += 16)
        {
            var a0 = ToInt255(Vector128.LoadUnsafe(ref s, (nuint)i));
            var a1 = ToInt255(Vector128.LoadUnsafe(ref s, (nuint)(i + 4)));
            var a2 = ToInt255(Vector128.LoadUnsafe(ref s, (nuint)(i + 8)));
            var a3 = ToInt255(Vector128.LoadUnsafe(ref s, (nuint)(i + 12)));
            var lo = Vector128.Narrow(a0, a1);
            var hi = Vector128.Narrow(a2, a3);
            Vector128.Narrow(lo, hi).StoreUnsafe(ref d, (nuint)i);
        }

        for (; i < values; i++)
        {
            var v = Unsafe.Add(ref s, i);
            Unsafe.Add(ref d, i) = (byte)((v < 0 ? 0 : v > 1 ? 1 : v) * 255f + 0.5f);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<uint> ToInt255(Vector128<float> v)
    {
        // Clamp first: NaN and out-of-range values must not wrap.
        var clamped = Vector128.Min(Vector128.Max(v, Vector128<float>.Zero), Vector128<float>.One);
        return Vector128.ConvertToInt32(clamped * 255f + Vector128.Create(0.5f)).AsUInt32();
    }

    // ---------- premultiplication ----------

    private static readonly Vector128<byte> AlphaBroadcast = Vector128.Create((byte)3, 3, 3, 3, 7, 7, 7, 7, 11, 11, 11, 11, 15, 15, 15, 15);

    /// <summary>Exact round(c × a / 255) for each colour channel; alpha unchanged.</summary>
    public static void Premultiply8(ReadOnlySpan<byte> source, Span<byte> destination, int count)
    {
        var bytes = count * 4;
        ref var s = ref MemoryMarshal.GetReference(source);
        ref var d = ref MemoryMarshal.GetReference(destination);
        var i = 0;
        var bias = Vector128.Create((ushort)128);
        for (; i + 16 <= bytes; i += 16)
        {
            var v = Vector128.LoadUnsafe(ref s, (nuint)i);

            // Alpha multiplies itself by 255, which the rounding division maps back to alpha.
            var a = Vector128.Shuffle(v, AlphaBroadcast) | AlphaBytes;
            var (vl, vh) = Vector128.Widen(v);
            var (al, ah) = Vector128.Widen(a);
            var pl = vl * al + bias;
            var ph = vh * ah + bias;
            pl = (pl + Vector128.ShiftRightLogical(pl, 8)) >>> 8;
            ph = (ph + Vector128.ShiftRightLogical(ph, 8)) >>> 8;
            Vector128.Narrow(pl, ph).StoreUnsafe(ref d, (nuint)i);
        }

        for (; i < bytes; i += 4)
        {
            int a = Unsafe.Add(ref s, i + 3);
            Unsafe.Add(ref d, i) = Mul255(Unsafe.Add(ref s, i), a);
            Unsafe.Add(ref d, i + 1) = Mul255(Unsafe.Add(ref s, i + 1), a);
            Unsafe.Add(ref d, i + 2) = Mul255(Unsafe.Add(ref s, i + 2), a);
            Unsafe.Add(ref d, i + 3) = (byte)a;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte Mul255(int c, int a)
    {
        var x = c * a + 128;
        return (byte)((x + (x >> 8)) >> 8);
    }

    /// <summary>round(c × 255 / a), clamped to 255; zero alpha gives zero colour.</summary>
    public static void Unpremultiply8(ReadOnlySpan<byte> source, Span<byte> destination, int count)
    {
        for (var p = 0; p < count; p++)
        {
            var o = p * 4;
            int a = source[o + 3];
            if (a == 0)
            {
                destination[o] = destination[o + 1] = destination[o + 2] = destination[o + 3] = 0;
                continue;
            }

            if (a == 255)
            {
                destination[o] = source[o];
                destination[o + 1] = source[o + 1];
                destination[o + 2] = source[o + 2];
                destination[o + 3] = 255;
                continue;
            }

            var half = a >> 1;
            destination[o] = (byte)Math.Min(255, (source[o] * 255 + half) / a);
            destination[o + 1] = (byte)Math.Min(255, (source[o + 1] * 255 + half) / a);
            destination[o + 2] = (byte)Math.Min(255, (source[o + 2] * 255 + half) / a);
            destination[o + 3] = (byte)a;
        }
    }
}
