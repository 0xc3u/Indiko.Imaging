// Portions of this file are derived from the reference decoder in RFC 6386 ("VP8 Data Format and
// Decoding Guide", section 15 and dixie_loopfilter.c in section 20.6), Revised BSD licence (IETF
// Trust). See NOTICE.

using System.Runtime.CompilerServices;

namespace Indiko.Imaging.Formats.Webp.Lossy;

internal sealed partial class Vp8Decoder
{
    /// <summary>
    /// The loop filter of one macroblock row (section 15), in the order the format prescribes:
    /// per macroblock the left edge, the inner vertical edges, the top edge, the inner horizontal
    /// edges. It touches this row and the bottom three lines of the row above.
    /// </summary>
    private unsafe void FilterRow(Planes planes, int row)
    {
        fixed (byte* yPlane = planes.Y, uPlane = planes.U, vPlane = planes.V, info = _filterInfo)
        {
            var yStride = planes.YStride;
            var uvStride = planes.UvStride;
            for (var col = 0; col < _mbCols; col++)
            {
                var f = info + (row * _mbCols + col) * 4;
                int level = f[0];
                if (level == 0)
                {
                    continue;
                }

                int interior = f[1];
                int hev = f[2];
                var inner = f[3] != 0;
                var y = yPlane + row * 16 * yStride + col * 16;
                if (Vp8DecLoopFilterSimd.IsSupported)
                {
                    FilterMacroblockSimd(y, uPlane + row * 8 * uvStride + col * 8, vPlane + row * 8 * uvStride + col * 8, yStride, uvStride, row, col, level, interior, hev, inner);
                    continue;
                }

                if (_simpleFilter)
                {
                    var mbLimit = (level + 2) * 2 + interior;
                    var subLimit = level * 2 + interior;
                    if (col > 0)
                    {
                        Vp8DecLoopFilter.SimpleVertical(y, yStride, mbLimit);
                    }

                    if (inner)
                    {
                        Vp8DecLoopFilter.SimpleVertical(y + 4, yStride, subLimit);
                        Vp8DecLoopFilter.SimpleVertical(y + 8, yStride, subLimit);
                        Vp8DecLoopFilter.SimpleVertical(y + 12, yStride, subLimit);
                    }

                    if (row > 0)
                    {
                        Vp8DecLoopFilter.SimpleHorizontal(y, yStride, mbLimit);
                    }

                    if (inner)
                    {
                        Vp8DecLoopFilter.SimpleHorizontal(y + 4 * yStride, yStride, subLimit);
                        Vp8DecLoopFilter.SimpleHorizontal(y + 8 * yStride, yStride, subLimit);
                        Vp8DecLoopFilter.SimpleHorizontal(y + 12 * yStride, yStride, subLimit);
                    }

                    continue;
                }

                var u = uPlane + row * 8 * uvStride + col * 8;
                var v = vPlane + row * 8 * uvStride + col * 8;
                var mbEdge = 2 * (level + 2) + interior;
                var subEdge = 2 * level + interior;
                if (col > 0)
                {
                    Vp8DecLoopFilter.MacroblockEdge(y, 1, yStride, 16, mbEdge, interior, hev);
                    Vp8DecLoopFilter.MacroblockEdge(u, 1, uvStride, 8, mbEdge, interior, hev);
                    Vp8DecLoopFilter.MacroblockEdge(v, 1, uvStride, 8, mbEdge, interior, hev);
                }

                if (inner)
                {
                    Vp8DecLoopFilter.SubblockEdge(y + 4, 1, yStride, 16, subEdge, interior, hev);
                    Vp8DecLoopFilter.SubblockEdge(y + 8, 1, yStride, 16, subEdge, interior, hev);
                    Vp8DecLoopFilter.SubblockEdge(y + 12, 1, yStride, 16, subEdge, interior, hev);
                    Vp8DecLoopFilter.SubblockEdge(u + 4, 1, uvStride, 8, subEdge, interior, hev);
                    Vp8DecLoopFilter.SubblockEdge(v + 4, 1, uvStride, 8, subEdge, interior, hev);
                }

                if (row > 0)
                {
                    Vp8DecLoopFilter.MacroblockEdge(y, yStride, 1, 16, mbEdge, interior, hev);
                    Vp8DecLoopFilter.MacroblockEdge(u, uvStride, 1, 8, mbEdge, interior, hev);
                    Vp8DecLoopFilter.MacroblockEdge(v, uvStride, 1, 8, mbEdge, interior, hev);
                }

                if (inner)
                {
                    Vp8DecLoopFilter.SubblockEdge(y + 4 * yStride, yStride, 1, 16, subEdge, interior, hev);
                    Vp8DecLoopFilter.SubblockEdge(y + 8 * yStride, yStride, 1, 16, subEdge, interior, hev);
                    Vp8DecLoopFilter.SubblockEdge(y + 12 * yStride, yStride, 1, 16, subEdge, interior, hev);
                    Vp8DecLoopFilter.SubblockEdge(u + 4 * uvStride, uvStride, 1, 8, subEdge, interior, hev);
                    Vp8DecLoopFilter.SubblockEdge(v + 4 * uvStride, uvStride, 1, 8, subEdge, interior, hev);
                }
            }
        }
    }

    private unsafe void FilterMacroblockSimd(byte* y, byte* u, byte* v, int yStride, int uvStride, int row, int col, int level, int interior, int hev, bool inner)
    {
        if (_simpleFilter)
        {
            var mbLimit = (level + 2) * 2 + interior;
            var subLimit = level * 2 + interior;
            if (col > 0)
            {
                Vp8DecLoopFilterSimd.SimpleVertical(y, yStride, mbLimit);
            }

            if (inner)
            {
                Vp8DecLoopFilterSimd.SimpleVertical(y + 4, yStride, subLimit);
                Vp8DecLoopFilterSimd.SimpleVertical(y + 8, yStride, subLimit);
                Vp8DecLoopFilterSimd.SimpleVertical(y + 12, yStride, subLimit);
            }

            if (row > 0)
            {
                Vp8DecLoopFilterSimd.SimpleHorizontal(y, yStride, mbLimit);
            }

            if (inner)
            {
                Vp8DecLoopFilterSimd.SimpleHorizontal(y + 4 * yStride, yStride, subLimit);
                Vp8DecLoopFilterSimd.SimpleHorizontal(y + 8 * yStride, yStride, subLimit);
                Vp8DecLoopFilterSimd.SimpleHorizontal(y + 12 * yStride, yStride, subLimit);
            }

            return;
        }

        var mbEdge = 2 * (level + 2) + interior;
        var subEdge = 2 * level + interior;
        if (col > 0)
        {
            Vp8DecLoopFilterSimd.LumaVertical(y, yStride, true, mbEdge, interior, hev);
            Vp8DecLoopFilterSimd.ChromaVertical(u, v, uvStride, true, mbEdge, interior, hev);
        }

        if (inner)
        {
            Vp8DecLoopFilterSimd.LumaVertical(y + 4, yStride, false, subEdge, interior, hev);
            Vp8DecLoopFilterSimd.LumaVertical(y + 8, yStride, false, subEdge, interior, hev);
            Vp8DecLoopFilterSimd.LumaVertical(y + 12, yStride, false, subEdge, interior, hev);
            Vp8DecLoopFilterSimd.ChromaVertical(u + 4, v + 4, uvStride, false, subEdge, interior, hev);
        }

        if (row > 0)
        {
            Vp8DecLoopFilterSimd.LumaHorizontal(y, yStride, true, mbEdge, interior, hev);
            Vp8DecLoopFilterSimd.ChromaHorizontal(u, v, uvStride, true, mbEdge, interior, hev);
        }

        if (inner)
        {
            Vp8DecLoopFilterSimd.LumaHorizontal(y + 4 * yStride, yStride, false, subEdge, interior, hev);
            Vp8DecLoopFilterSimd.LumaHorizontal(y + 8 * yStride, yStride, false, subEdge, interior, hev);
            Vp8DecLoopFilterSimd.LumaHorizontal(y + 12 * yStride, yStride, false, subEdge, interior, hev);
            Vp8DecLoopFilterSimd.ChromaHorizontal(u + 4 * uvStride, v + 4 * uvStride, uvStride, false, subEdge, interior, hev);
        }
    }
}

/// <summary>The edge filters of RFC 6386 section 15, bit-exact with the reference decoder.</summary>
internal static unsafe class Vp8DecLoopFilter
{
    /// <summary>
    /// The normal filter across a macroblock edge. <paramref name="across"/> steps from one side
    /// of the edge to the other (1 for a vertical edge, the stride for a horizontal one),
    /// <paramref name="along"/> from one segment to the next.
    /// </summary>
    public static void MacroblockEdge(byte* p, int across, int along, int count, int edgeLimit, int interior, int hev)
    {
        for (var i = 0; i < count; i++, p += along)
        {
            if (!NormalThreshold(p, across, edgeLimit, interior))
            {
                continue;
            }

            if (HighVariance(p, across, hev))
            {
                Common(p, across, true);
            }
            else
            {
                MacroblockFilter(p, across);
            }
        }
    }

    /// <summary>The normal filter across an edge between subblocks.</summary>
    public static void SubblockEdge(byte* p, int across, int along, int count, int edgeLimit, int interior, int hev)
    {
        for (var i = 0; i < count; i++, p += along)
        {
            if (NormalThreshold(p, across, edgeLimit, interior))
            {
                Common(p, across, HighVariance(p, across, hev));
            }
        }
    }

    /// <summary>The simple filter across a vertical luma edge of 16 pixels.</summary>
    public static void SimpleVertical(byte* p, int stride, int limit)
    {
        for (var i = 0; i < 16; i++, p += stride)
        {
            if (SimpleThreshold(p, 1, limit))
            {
                Common(p, 1, true);
            }
        }
    }

    /// <summary>The simple filter across a horizontal luma edge of 16 pixels.</summary>
    public static void SimpleHorizontal(byte* p, int stride, int limit)
    {
        for (var i = 0; i < 16; i++, p++)
        {
            if (SimpleThreshold(p, stride, limit))
            {
                Common(p, stride, true);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int S8(int x) => x < -128 ? -128 : x > 127 ? 127 : x;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte U8(int x) => (uint)x <= 255 ? (byte)x : x < 0 ? (byte)0 : (byte)255;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool SimpleThreshold(byte* p, int s, int limit) =>
        Math.Abs(p[-s] - p[0]) * 2 + (Math.Abs(p[-2 * s] - p[s]) >> 1) <= limit;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool NormalThreshold(byte* p, int s, int edge, int i)
    {
        int p3 = p[-4 * s], p2 = p[-3 * s], p1 = p[-2 * s], p0 = p[-s];
        int q0 = p[0], q1 = p[s], q2 = p[2 * s], q3 = p[3 * s];
        return Math.Abs(p0 - q0) * 2 + (Math.Abs(p1 - q1) >> 1) <= edge
            && Math.Abs(p3 - p2) <= i && Math.Abs(p2 - p1) <= i && Math.Abs(p1 - p0) <= i
            && Math.Abs(q3 - q2) <= i && Math.Abs(q2 - q1) <= i && Math.Abs(q1 - q0) <= i;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool HighVariance(byte* p, int s, int threshold) =>
        Math.Abs(p[-2 * s] - p[-s]) > threshold || Math.Abs(p[s] - p[0]) > threshold;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Common(byte* p, int s, bool outerTaps)
    {
        int p1 = p[-2 * s], p0 = p[-s], q0 = p[0], q1 = p[s];
        var a = 3 * (q0 - p0);
        if (outerTaps)
        {
            a += S8(p1 - q1);
        }

        a = S8(a);
        var f1 = Math.Min(a + 4, 127) >> 3;
        var f2 = Math.Min(a + 3, 127) >> 3;
        p[-s] = U8(p0 + f2);
        p[0] = U8(q0 - f1);
        if (!outerTaps)
        {
            a = (f1 + 1) >> 1;
            p[-2 * s] = U8(p1 + a);
            p[s] = U8(q1 - a);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void MacroblockFilter(byte* p, int s)
    {
        int p2 = p[-3 * s], p1 = p[-2 * s], p0 = p[-s];
        int q0 = p[0], q1 = p[s], q2 = p[2 * s];
        var w = S8(S8(p1 - q1) + 3 * (q0 - p0));
        var a = (27 * w + 63) >> 7;
        p[-s] = U8(p0 + a);
        p[0] = U8(q0 - a);
        a = (18 * w + 63) >> 7;
        p[-2 * s] = U8(p1 + a);
        p[s] = U8(q1 - a);
        a = (9 * w + 63) >> 7;
        p[-3 * s] = U8(p2 + a);
        p[2 * s] = U8(q2 - a);
    }
}
