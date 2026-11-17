// Portions of this file are derived from the reference decoder in RFC 6386 ("VP8 Data Format and
// Decoding Guide", section 15 and dixie_loopfilter.c in section 20.6), Revised BSD licence (IETF
// Trust). See NOTICE.

using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Indiko.Imaging.Formats.Webp.Lossy;

/// <summary>
/// The loop filter of section 15 on 16 segments at once, bit-exact with the scalar version. Pixels
/// are moved to signed bytes (value - 128), where the clamps of the reference arithmetic are the
/// saturation of byte additions. Vertical edges are transposed in and out; chroma filters U and V
/// together, eight segments of each.
/// </summary>
internal static unsafe class Vp8DecLoopFilterSimd
{
    public static bool IsSupported => Sse2.IsSupported;

    // ---------------------------------------------------------------------------------------------
    // Edges

    /// <summary>A horizontal luma edge, 16 pixels wide, normal filter.</summary>
    public static void LumaHorizontal(byte* p, int stride, bool macroblock, int edge, int interior, int hev)
    {
        var p3 = Load(p - 4 * stride);
        var p2 = Load(p - 3 * stride);
        var p1 = Load(p - 2 * stride);
        var p0 = Load(p - stride);
        var q0 = Load(p);
        var q1 = Load(p + stride);
        var q2 = Load(p + 2 * stride);
        var q3 = Load(p + 3 * stride);
        Normal(macroblock, ref p2, ref p1, ref p0, ref q0, ref q1, ref q2, p3, q3, edge, interior, hev);
        if (macroblock)
        {
            Store(p - 3 * stride, p2);
            Store(p + 2 * stride, q2);
        }

        Store(p - 2 * stride, p1);
        Store(p - stride, p0);
        Store(p, q0);
        Store(p + stride, q1);
    }

    /// <summary>A horizontal chroma edge: eight pixels of U and eight of V.</summary>
    public static void ChromaHorizontal(byte* u, byte* v, int stride, bool macroblock, int edge, int interior, int hev)
    {
        var p3 = Load8x2(u - 4 * stride, v - 4 * stride);
        var p2 = Load8x2(u - 3 * stride, v - 3 * stride);
        var p1 = Load8x2(u - 2 * stride, v - 2 * stride);
        var p0 = Load8x2(u - stride, v - stride);
        var q0 = Load8x2(u, v);
        var q1 = Load8x2(u + stride, v + stride);
        var q2 = Load8x2(u + 2 * stride, v + 2 * stride);
        var q3 = Load8x2(u + 3 * stride, v + 3 * stride);
        Normal(macroblock, ref p2, ref p1, ref p0, ref q0, ref q1, ref q2, p3, q3, edge, interior, hev);
        if (macroblock)
        {
            Store8x2(u - 3 * stride, v - 3 * stride, p2);
            Store8x2(u + 2 * stride, v + 2 * stride, q2);
        }

        Store8x2(u - 2 * stride, v - 2 * stride, p1);
        Store8x2(u - stride, v - stride, p0);
        Store8x2(u, v, q0);
        Store8x2(u + stride, v + stride, q1);
    }

    /// <summary>A vertical luma edge, 16 pixels high, normal filter.</summary>
    public static void LumaVertical(byte* p, int stride, bool macroblock, int edge, int interior, int hev)
    {
        var s = p - 4;
        Load16x8(s, s + 8 * stride, stride, out var p3, out var p2, out var p1, out var p0, out var q0, out var q1, out var q2, out var q3);
        Normal(macroblock, ref p2, ref p1, ref p0, ref q0, ref q1, ref q2, p3, q3, edge, interior, hev);
        Store16x8(s, s + 8 * stride, stride, p3, p2, p1, p0, q0, q1, q2, q3);
    }

    /// <summary>A vertical chroma edge: eight rows of U and eight of V.</summary>
    public static void ChromaVertical(byte* u, byte* v, int stride, bool macroblock, int edge, int interior, int hev)
    {
        Load16x8(u - 4, v - 4, stride, out var p3, out var p2, out var p1, out var p0, out var q0, out var q1, out var q2, out var q3);
        Normal(macroblock, ref p2, ref p1, ref p0, ref q0, ref q1, ref q2, p3, q3, edge, interior, hev);
        Store16x8(u - 4, v - 4, stride, p3, p2, p1, p0, q0, q1, q2, q3);
    }

    /// <summary>A horizontal luma edge, simple filter.</summary>
    public static void SimpleHorizontal(byte* p, int stride, int limit)
    {
        var p1 = Load(p - 2 * stride);
        var p0 = Load(p - stride);
        var q0 = Load(p);
        var q1 = Load(p + stride);
        Simple(p1, ref p0, ref q0, q1, limit);
        Store(p - stride, p0);
        Store(p, q0);
    }

    /// <summary>A vertical luma edge, simple filter.</summary>
    public static void SimpleVertical(byte* p, int stride, int limit)
    {
        var s = p - 4;
        Load16x8(s, s + 8 * stride, stride, out var p3, out var p2, out var p1, out var p0, out var q0, out var q1, out var q2, out var q3);
        Simple(p1, ref p0, ref q0, q1, limit);
        Store16x8(s, s + 8 * stride, stride, p3, p2, p1, p0, q0, q1, q2, q3);
    }

    // ---------------------------------------------------------------------------------------------
    // Filters

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Simple(Vector128<byte> p1, ref Vector128<byte> p0, ref Vector128<byte> q0, Vector128<byte> q1, int limit)
    {
        var mask = EdgeMask(p1, p0, q0, q1, limit);
        var sign = Vector128.Create((byte)0x80);
        var ps1 = Sse2.Xor(p1, sign).AsSByte();
        var ps0 = Sse2.Xor(p0, sign).AsSByte();
        var qs0 = Sse2.Xor(q0, sign).AsSByte();
        var qs1 = Sse2.Xor(q1, sign).AsSByte();
        var a = Sse2.SubtractSaturate(ps1, qs1);
        var d = Sse2.SubtractSaturate(qs0, ps0);
        a = Sse2.AddSaturate(a, d);
        a = Sse2.AddSaturate(a, d);
        a = Sse2.AddSaturate(a, d);
        a = Sse2.And(a, mask.AsSByte());
        ApplyCommon(a, ref ps0, ref qs0);
        p0 = Sse2.Xor(ps0.AsByte(), sign);
        q0 = Sse2.Xor(qs0.AsByte(), sign);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Normal(bool macroblock, ref Vector128<byte> p2, ref Vector128<byte> p1, ref Vector128<byte> p0, ref Vector128<byte> q0, ref Vector128<byte> q1, ref Vector128<byte> q2, Vector128<byte> p3, Vector128<byte> q3, int edge, int interior, int hevThreshold)
    {
        // Which segments are filtered: the edge difference within the edge limit, the interior
        // differences within the interior limit.
        var mask = EdgeMask(p1, p0, q0, q1, edge);
        var m = Sse2.Max(Sse2.Max(Abs(p3, p2), Abs(p2, p1)), Sse2.Max(Abs(p1, p0), Abs(q1, q0)));
        m = Sse2.Max(m, Sse2.Max(Abs(q3, q2), Abs(q2, q1)));
        var zero = Vector128<byte>.Zero;
        mask = Sse2.And(mask, Sse2.CompareEqual(Sse2.SubtractSaturate(m, Vector128.Create((byte)interior)), zero));

        // High edge variance.
        var h = Sse2.Max(Abs(p1, p0), Abs(q1, q0));
        var hev = Sse2.Xor(Sse2.CompareEqual(Sse2.SubtractSaturate(h, Vector128.Create((byte)hevThreshold)), zero), Vector128<byte>.AllBitsSet);

        var sign = Vector128.Create((byte)0x80);
        var ps1 = Sse2.Xor(p1, sign).AsSByte();
        var ps0 = Sse2.Xor(p0, sign).AsSByte();
        var qs0 = Sse2.Xor(q0, sign).AsSByte();
        var qs1 = Sse2.Xor(q1, sign).AsSByte();
        var outer = Sse2.SubtractSaturate(ps1, qs1);
        var d = Sse2.SubtractSaturate(qs0, ps0);

        if (macroblock)
        {
            // w = clamp(clamp(p1 - q1) + 3 (q0 - p0)): the common filter where the variance is high,
            // the wide macroblock filter elsewhere.
            var w = Sse2.AddSaturate(Sse2.AddSaturate(Sse2.AddSaturate(outer, d), d), d);
            w = Sse2.And(w, mask.AsSByte());
            var wHev = Sse2.And(w, hev.AsSByte());
            ApplyCommon(wHev, ref ps0, ref qs0);

            var wWide = Sse2.AndNot(hev.AsSByte(), w);
            var lo = Widen(Sse2.UnpackLow(Vector128<sbyte>.Zero, wWide));
            var hi = Widen(Sse2.UnpackHigh(Vector128<sbyte>.Zero, wWide));
            var a0 = Taps(lo, hi, 27);
            var a1 = Taps(lo, hi, 18);
            var a2 = Taps(lo, hi, 9);
            ps0 = Sse2.AddSaturate(ps0, a0);
            qs0 = Sse2.SubtractSaturate(qs0, a0);
            ps1 = Sse2.AddSaturate(ps1, a1);
            qs1 = Sse2.SubtractSaturate(qs1, a1);
            var ps2 = Sse2.Xor(p2, sign).AsSByte();
            var qs2 = Sse2.Xor(q2, sign).AsSByte();
            ps2 = Sse2.AddSaturate(ps2, a2);
            qs2 = Sse2.SubtractSaturate(qs2, a2);
            p2 = Sse2.Xor(ps2.AsByte(), sign);
            q2 = Sse2.Xor(qs2.AsByte(), sign);
        }
        else
        {
            // The outer taps count only where the variance is high; elsewhere p1 and q1 move too.
            var a = Sse2.And(outer, hev.AsSByte());
            a = Sse2.AddSaturate(Sse2.AddSaturate(Sse2.AddSaturate(a, d), d), d);
            a = Sse2.And(a, mask.AsSByte());
            var f1 = ApplyCommon(a, ref ps0, ref qs0);

            // (f1 + 1) >> 1 where the variance is low.
            var f = Sse2.AddSaturate(f1, Vector128.Create((sbyte)1));
            var half = ShiftRight1(f);
            half = Sse2.AndNot(hev.AsSByte(), half);
            ps1 = Sse2.AddSaturate(ps1, half);
            qs1 = Sse2.SubtractSaturate(qs1, half);
        }

        p1 = Sse2.Xor(ps1.AsByte(), sign);
        p0 = Sse2.Xor(ps0.AsByte(), sign);
        q0 = Sse2.Xor(qs0.AsByte(), sign);
        q1 = Sse2.Xor(qs1.AsByte(), sign);
    }

    /// <summary>p0 += clamp(a + 3) >> 3, q0 -= clamp(a + 4) >> 3. Returns the second.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<sbyte> ApplyCommon(Vector128<sbyte> a, ref Vector128<sbyte> ps0, ref Vector128<sbyte> qs0)
    {
        var f1 = ShiftRight3(Sse2.AddSaturate(a, Vector128.Create((sbyte)4)));
        var f2 = ShiftRight3(Sse2.AddSaturate(a, Vector128.Create((sbyte)3)));
        ps0 = Sse2.AddSaturate(ps0, f2);
        qs0 = Sse2.SubtractSaturate(qs0, f1);
        return f1;
    }

    /// <summary>Arithmetic shift of signed bytes by 3, through 16-bit lanes holding each byte in their high half.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<sbyte> ShiftRight3(Vector128<sbyte> v)
    {
        var lo = Sse2.ShiftRightArithmetic(Sse2.UnpackLow(Vector128<sbyte>.Zero, v).AsInt16(), 11);
        var hi = Sse2.ShiftRightArithmetic(Sse2.UnpackHigh(Vector128<sbyte>.Zero, v).AsInt16(), 11);
        return Sse2.PackSignedSaturate(lo, hi);
    }

    /// <summary>Arithmetic shift of signed bytes by 1.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<sbyte> ShiftRight1(Vector128<sbyte> v)
    {
        var lo = Sse2.ShiftRightArithmetic(Sse2.UnpackLow(Vector128<sbyte>.Zero, v).AsInt16(), 9);
        var hi = Sse2.ShiftRightArithmetic(Sse2.UnpackHigh(Vector128<sbyte>.Zero, v).AsInt16(), 9);
        return Sse2.PackSignedSaturate(lo, hi);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Widen(Vector128<sbyte> highHalves) => Sse2.ShiftRightArithmetic(highHalves.AsInt16(), 8);

    /// <summary>(k w + 63) >> 7 for both halves, packed back to signed bytes.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<sbyte> Taps(Vector128<short> lo, Vector128<short> hi, short k)
    {
        var kv = Vector128.Create(k);
        var round = Vector128.Create((short)63);
        var a = Sse2.ShiftRightArithmetic(Sse2.Add(Sse2.MultiplyLow(lo, kv), round), 7);
        var b = Sse2.ShiftRightArithmetic(Sse2.Add(Sse2.MultiplyLow(hi, kv), round), 7);
        return Sse2.PackSignedSaturate(a, b);
    }

    /// <summary>|p0 - q0| * 2 + |p1 - q1| / 2 &lt;= limit, saturating at 255 (above every limit).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> EdgeMask(Vector128<byte> p1, Vector128<byte> p0, Vector128<byte> q0, Vector128<byte> q1, int limit)
    {
        var d0 = Abs(p0, q0);
        var d1 = Sse2.And(Sse2.ShiftRightLogical(Abs(p1, q1).AsUInt16(), 1).AsByte(), Vector128.Create((byte)0x7F));
        var sum = Sse2.AddSaturate(Sse2.AddSaturate(d0, d0), d1);
        return Sse2.CompareEqual(Sse2.SubtractSaturate(sum, Vector128.Create((byte)Math.Min(limit, 255))), Vector128<byte>.Zero);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Abs(Vector128<byte> a, Vector128<byte> b) => Sse2.Or(Sse2.SubtractSaturate(a, b), Sse2.SubtractSaturate(b, a));

    // ---------------------------------------------------------------------------------------------
    // Memory

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Load(byte* p) => Sse2.LoadVector128(p);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store(byte* p, Vector128<byte> v) => Sse2.Store(p, v);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Load8x2(byte* a, byte* b) =>
        Sse2.UnpackLow(Sse2.LoadScalarVector128((ulong*)a), Sse2.LoadScalarVector128((ulong*)b)).AsByte();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store8x2(byte* a, byte* b, Vector128<byte> v)
    {
        Sse2.StoreScalar((ulong*)a, v.AsUInt64());
        Sse2.StoreScalar((ulong*)b, Sse2.UnpackHigh(v.AsUInt64(), v.AsUInt64()));
    }

    /// <summary>Eight bytes from each of 16 rows (8 from <paramref name="top"/>, 8 from <paramref name="bottom"/>), as eight columns of 16.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Load16x8(byte* top, byte* bottom, int stride, out Vector128<byte> c0, out Vector128<byte> c1, out Vector128<byte> c2, out Vector128<byte> c3, out Vector128<byte> c4, out Vector128<byte> c5, out Vector128<byte> c6, out Vector128<byte> c7)
    {
        // Rows 0-7 and 8-15 side by side in each register: row r in the low half, row r + 8 in the high.
        var r0 = Load8x2(top, bottom);
        var r1 = Load8x2(top + stride, bottom + stride);
        var r2 = Load8x2(top + 2 * stride, bottom + 2 * stride);
        var r3 = Load8x2(top + 3 * stride, bottom + 3 * stride);
        var r4 = Load8x2(top + 4 * stride, bottom + 4 * stride);
        var r5 = Load8x2(top + 5 * stride, bottom + 5 * stride);
        var r6 = Load8x2(top + 6 * stride, bottom + 6 * stride);
        var r7 = Load8x2(top + 7 * stride, bottom + 7 * stride);

        // Bytes of row pairs interleaved: per register, rows (r, r+1) of the top block then of the bottom block.
        var a0 = Sse2.UnpackLow(r0, r1);   // top rows 0,1: c0..c7
        var a1 = Sse2.UnpackHigh(r0, r1);  // bottom rows 8,9
        var a2 = Sse2.UnpackLow(r2, r3);
        var a3 = Sse2.UnpackHigh(r2, r3);
        var a4 = Sse2.UnpackLow(r4, r5);
        var a5 = Sse2.UnpackHigh(r4, r5);
        var a6 = Sse2.UnpackLow(r6, r7);
        var a7 = Sse2.UnpackHigh(r6, r7);

        // Rows 0-3 of each column: 4 bytes per column.
        var b0 = Sse2.UnpackLow(a0.AsUInt16(), a2.AsUInt16());   // top rows 0-3, columns 0-3
        var b1 = Sse2.UnpackHigh(a0.AsUInt16(), a2.AsUInt16());  // top rows 0-3, columns 4-7
        var b2 = Sse2.UnpackLow(a4.AsUInt16(), a6.AsUInt16());   // top rows 4-7, columns 0-3
        var b3 = Sse2.UnpackHigh(a4.AsUInt16(), a6.AsUInt16());
        var b4 = Sse2.UnpackLow(a1.AsUInt16(), a3.AsUInt16());   // bottom rows 8-11, columns 0-3
        var b5 = Sse2.UnpackHigh(a1.AsUInt16(), a3.AsUInt16());
        var b6 = Sse2.UnpackLow(a5.AsUInt16(), a7.AsUInt16());   // bottom rows 12-15, columns 0-3
        var b7 = Sse2.UnpackHigh(a5.AsUInt16(), a7.AsUInt16());

        // Rows 0-7 of each column: 8 bytes per column.
        var d0 = Sse2.UnpackLow(b0.AsUInt32(), b2.AsUInt32());   // top: columns 0, 1
        var d1 = Sse2.UnpackHigh(b0.AsUInt32(), b2.AsUInt32());  // top: columns 2, 3
        var d2 = Sse2.UnpackLow(b1.AsUInt32(), b3.AsUInt32());   // top: columns 4, 5
        var d3 = Sse2.UnpackHigh(b1.AsUInt32(), b3.AsUInt32());  // top: columns 6, 7
        var e0 = Sse2.UnpackLow(b4.AsUInt32(), b6.AsUInt32());   // bottom: columns 0, 1
        var e1 = Sse2.UnpackHigh(b4.AsUInt32(), b6.AsUInt32());
        var e2 = Sse2.UnpackLow(b5.AsUInt32(), b7.AsUInt32());
        var e3 = Sse2.UnpackHigh(b5.AsUInt32(), b7.AsUInt32());

        c0 = Sse2.UnpackLow(d0.AsUInt64(), e0.AsUInt64()).AsByte();
        c1 = Sse2.UnpackHigh(d0.AsUInt64(), e0.AsUInt64()).AsByte();
        c2 = Sse2.UnpackLow(d1.AsUInt64(), e1.AsUInt64()).AsByte();
        c3 = Sse2.UnpackHigh(d1.AsUInt64(), e1.AsUInt64()).AsByte();
        c4 = Sse2.UnpackLow(d2.AsUInt64(), e2.AsUInt64()).AsByte();
        c5 = Sse2.UnpackHigh(d2.AsUInt64(), e2.AsUInt64()).AsByte();
        c6 = Sse2.UnpackLow(d3.AsUInt64(), e3.AsUInt64()).AsByte();
        c7 = Sse2.UnpackHigh(d3.AsUInt64(), e3.AsUInt64()).AsByte();
    }

    /// <summary>The inverse of <see cref="Load16x8"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store16x8(byte* top, byte* bottom, int stride, Vector128<byte> c0, Vector128<byte> c1, Vector128<byte> c2, Vector128<byte> c3, Vector128<byte> c4, Vector128<byte> c5, Vector128<byte> c6, Vector128<byte> c7)
    {
        // Column pairs interleaved: rows 0-7 in the low results, rows 8-15 in the high.
        var a0 = Sse2.UnpackLow(c0, c1);
        var a1 = Sse2.UnpackHigh(c0, c1);
        var a2 = Sse2.UnpackLow(c2, c3);
        var a3 = Sse2.UnpackHigh(c2, c3);
        var a4 = Sse2.UnpackLow(c4, c5);
        var a5 = Sse2.UnpackHigh(c4, c5);
        var a6 = Sse2.UnpackLow(c6, c7);
        var a7 = Sse2.UnpackHigh(c6, c7);

        // Four columns per row.
        var b0 = Sse2.UnpackLow(a0.AsUInt16(), a2.AsUInt16());   // rows 0-3, columns 0-3
        var b1 = Sse2.UnpackHigh(a0.AsUInt16(), a2.AsUInt16());  // rows 4-7, columns 0-3
        var b2 = Sse2.UnpackLow(a4.AsUInt16(), a6.AsUInt16());   // rows 0-3, columns 4-7
        var b3 = Sse2.UnpackHigh(a4.AsUInt16(), a6.AsUInt16());  // rows 4-7, columns 4-7
        var b4 = Sse2.UnpackLow(a1.AsUInt16(), a3.AsUInt16());   // rows 8-11, columns 0-3
        var b5 = Sse2.UnpackHigh(a1.AsUInt16(), a3.AsUInt16());
        var b6 = Sse2.UnpackLow(a5.AsUInt16(), a7.AsUInt16());
        var b7 = Sse2.UnpackHigh(a5.AsUInt16(), a7.AsUInt16());

        // Eight columns per row, two rows per register.
        StoreRows(top, stride, Sse2.UnpackLow(b0.AsUInt32(), b2.AsUInt32()), 0);
        StoreRows(top, stride, Sse2.UnpackHigh(b0.AsUInt32(), b2.AsUInt32()), 2);
        StoreRows(top, stride, Sse2.UnpackLow(b1.AsUInt32(), b3.AsUInt32()), 4);
        StoreRows(top, stride, Sse2.UnpackHigh(b1.AsUInt32(), b3.AsUInt32()), 6);
        StoreRows(bottom, stride, Sse2.UnpackLow(b4.AsUInt32(), b6.AsUInt32()), 0);
        StoreRows(bottom, stride, Sse2.UnpackHigh(b4.AsUInt32(), b6.AsUInt32()), 2);
        StoreRows(bottom, stride, Sse2.UnpackLow(b5.AsUInt32(), b7.AsUInt32()), 4);
        StoreRows(bottom, stride, Sse2.UnpackHigh(b5.AsUInt32(), b7.AsUInt32()), 6);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StoreRows(byte* p, int stride, Vector128<uint> twoRows, int row)
    {
        Sse2.StoreScalar((ulong*)(p + row * stride), twoRows.AsUInt64());
        Sse2.StoreScalar((ulong*)(p + (row + 1) * stride), Sse2.UnpackHigh(twoRows.AsUInt64(), twoRows.AsUInt64()));
    }
}
