// Portions of this file are derived from the reference decoder in RFC 6386 ("VP8 Data Format and
// Decoding Guide", section 12 and predict.c in section 20.14), Revised BSD licence (IETF Trust).
// See NOTICE.

using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace Indiko.Imaging.Formats.Webp.Lossy;

internal sealed partial class Vp8Decoder
{
    /// <summary>
    /// Intra prediction and residue summation (sections 12 and 14), one macroblock at a time in a
    /// small work area with a border of the neighbouring pixels. It keeps its own copy of the
    /// unfiltered row above and column to the left, since prediction uses the pixels before the
    /// loop filter (section 15.1), which may already be running on the planes.
    /// </summary>
    internal sealed unsafe class Reconstructor
    {
        /// <summary>Stride of the work area.</summary>
        private const int Bps = 32;

        /// <summary>Luma: one border row above, one border column at x = 7, the block at x = 8..23, the above-right pixels at x = 24..27.</summary>
        private const int YOff = Bps + 8;

        /// <summary>U below the luma, with its own border row; V beside it.</summary>
        private const int UOff = YOff + 17 * Bps;

        private const int VOff = UOff + 16;

        private const int WorkSize = Bps * 26;

        private readonly int _mbCols;
        private readonly Planes _planes;
        private readonly byte[] _work = GC.AllocateArray<byte>(WorkSize, pinned: true);
        private readonly byte[] _topY;
        private readonly byte[] _topU;
        private readonly byte[] _topV;

        public Reconstructor(int mbCols, Planes planes)
        {
            _mbCols = mbCols;
            _planes = planes;
            _topY = new byte[mbCols * 16];
            _topU = new byte[mbCols * 8];
            _topV = new byte[mbCols * 8];
        }

        public void ReconstructRow(int row, byte[] yModes, byte[] uvModes, byte[] subModes, short[] coefficients, uint[] nonZeroMasks, uint[] acMasks)
        {
            var planes = _planes;
            fixed (byte* work = _work, topY = _topY, topU = _topU, topV = _topV, yPlane = planes.Y, uPlane = planes.U, vPlane = planes.V)
            fixed (short* coefficientBase = coefficients)
            {
                var ys = work + YOff;
                var us = work + UOff;
                var vs = work + VOff;
                var yStride = planes.YStride;
                var uvStride = planes.UvStride;
                byte cornerY = 0, cornerU = 0, cornerV = 0;

                // Left of the frame: 129 (section 12.2).
                for (var y = 0; y < 16; y++)
                {
                    ys[y * Bps - 1] = 129;
                }

                for (var y = 0; y < 8; y++)
                {
                    us[y * Bps - 1] = 129;
                    vs[y * Bps - 1] = 129;
                }

                for (var col = 0; col < _mbCols; col++)
                {
                    // The row above: 127 above the frame, the corner 127 there too and 129 left of the frame.
                    if (row == 0)
                    {
                        new Span<byte>(ys - Bps - 1, 21).Fill(127);
                        new Span<byte>(us - Bps - 1, 9).Fill(127);
                        new Span<byte>(vs - Bps - 1, 9).Fill(127);
                    }
                    else
                    {
                        ys[-Bps - 1] = col == 0 ? (byte)129 : cornerY;
                        us[-Bps - 1] = col == 0 ? (byte)129 : cornerU;
                        vs[-Bps - 1] = col == 0 ? (byte)129 : cornerV;
                        Copy16(topY + col * 16, ys - Bps);
                        if (col < _mbCols - 1)
                        {
                            *(uint*)(ys - Bps + 16) = *(uint*)(topY + col * 16 + 16);
                        }
                        else
                        {
                            *(uint*)(ys - Bps + 16) = 0x01010101u * topY[col * 16 + 15];
                        }

                        *(ulong*)(us - Bps) = *(ulong*)(topU + col * 8);
                        *(ulong*)(vs - Bps) = *(ulong*)(topV + col * 8);
                    }

                    var coefficientsMb = coefficientBase + col * CoefficientsPerMb;
                    var nonZero = nonZeroMasks[col];
                    var ac = acMasks[col];
                    var yMode = yModes[col];
                    if (yMode == Vp8DecTables.BPred)
                    {
                        PredictSubblocks(ys, subModes, col * 16, coefficientsMb, nonZero, ac);
                    }
                    else
                    {
                        PredictLuma(ys, yMode, row > 0, col > 0);
                        AddResidue(ys, coefficientsMb, nonZero, ac, 0, 16);
                    }

                    var uvMode = uvModes[col];
                    PredictChroma(us, uvMode, row > 0, col > 0);
                    PredictChroma(vs, uvMode, row > 0, col > 0);
                    AddResidue(us, coefficientsMb + 16 * 16, nonZero >> 16, ac >> 16, 0, 4);
                    AddResidue(vs, coefficientsMb + 20 * 16, nonZero >> 20, ac >> 20, 0, 4);

                    // Out to the planes.
                    var yDst = yPlane + (row * 16) * yStride + col * 16;
                    for (var y = 0; y < 16; y++)
                    {
                        Copy16(ys + y * Bps, yDst + y * yStride);
                    }

                    var uDst = uPlane + (row * 8) * uvStride + col * 8;
                    var vDst = vPlane + (row * 8) * uvStride + col * 8;
                    for (var y = 0; y < 8; y++)
                    {
                        *(ulong*)(uDst + y * uvStride) = *(ulong*)(us + y * Bps);
                        *(ulong*)(vDst + y * uvStride) = *(ulong*)(vs + y * Bps);
                    }

                    // Context for the next macroblock and the next row, unfiltered.
                    cornerY = topY[col * 16 + 15];
                    cornerU = topU[col * 8 + 7];
                    cornerV = topV[col * 8 + 7];
                    Copy16(ys + 15 * Bps, topY + col * 16);
                    *(ulong*)(topU + col * 8) = *(ulong*)(us + 7 * Bps);
                    *(ulong*)(topV + col * 8) = *(ulong*)(vs + 7 * Bps);
                    for (var y = 0; y < 16; y++)
                    {
                        ys[y * Bps - 1] = ys[y * Bps + 15];
                    }

                    for (var y = 0; y < 8; y++)
                    {
                        us[y * Bps - 1] = us[y * Bps + 7];
                        vs[y * Bps - 1] = vs[y * Bps + 7];
                    }
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void Copy16(byte* source, byte* destination) =>
            Unsafe.WriteUnaligned(destination, Unsafe.ReadUnaligned<Vector128<byte>>(source));

        /// <summary>Add the residue of <paramref name="count"/> 4×4 blocks laid out in rows of <paramref name="count"/> == 16 ? 4 : 2.</summary>
        private static void AddResidue(byte* dst, short* coefficients, uint nonZero, uint ac, int first, int count)
        {
            var perRow = count == 16 ? 4 : 2;
            for (var b = first; b < count; b++)
            {
                if ((nonZero & (1u << b)) == 0)
                {
                    continue;
                }

                var p = dst + (b / perRow) * 4 * Bps + (b % perRow) * 4;
                if ((ac & (1u << b)) != 0)
                {
                    Vp8DecTransforms.Add(p, Bps, coefficients + b * 16);
                }
                else
                {
                    Vp8DecTransforms.AddDc(p, Bps, coefficients + b * 16);
                }
            }
        }

        private static void PredictLuma(byte* p, int mode, bool hasTop, bool hasLeft)
        {
            var above = p - Bps;
            switch (mode)
            {
                case Vp8DecTables.DcPred:
                {
                    int dc;
                    if (hasTop && hasLeft)
                    {
                        var sum = 0;
                        for (var i = 0; i < 16; i++)
                        {
                            sum += above[i] + p[i * Bps - 1];
                        }

                        dc = (sum + 16) >> 5;
                    }
                    else if (hasTop || hasLeft)
                    {
                        var sum = 0;
                        for (var i = 0; i < 16; i++)
                        {
                            sum += hasTop ? above[i] : p[i * Bps - 1];
                        }

                        dc = (sum + 8) >> 4;
                    }
                    else
                    {
                        dc = 128;
                    }

                    Fill(p, 16, (byte)dc);
                    break;
                }

                case Vp8DecTables.VPred:
                {
                    var top = Unsafe.ReadUnaligned<Vector128<byte>>(above);
                    for (var y = 0; y < 16; y++)
                    {
                        Unsafe.WriteUnaligned(p + y * Bps, top);
                    }

                    break;
                }

                case Vp8DecTables.HPred:
                    for (var y = 0; y < 16; y++)
                    {
                        Unsafe.WriteUnaligned(p + y * Bps, Vector128.Create(p[y * Bps - 1]));
                    }

                    break;

                default:
                    TrueMotion(p, 16);
                    break;
            }
        }

        private static void PredictChroma(byte* p, int mode, bool hasTop, bool hasLeft)
        {
            var above = p - Bps;
            switch (mode)
            {
                case Vp8DecTables.DcPred:
                {
                    int dc;
                    if (hasTop && hasLeft)
                    {
                        var sum = 0;
                        for (var i = 0; i < 8; i++)
                        {
                            sum += above[i] + p[i * Bps - 1];
                        }

                        dc = (sum + 8) >> 4;
                    }
                    else if (hasTop || hasLeft)
                    {
                        var sum = 0;
                        for (var i = 0; i < 8; i++)
                        {
                            sum += hasTop ? above[i] : p[i * Bps - 1];
                        }

                        dc = (sum + 4) >> 3;
                    }
                    else
                    {
                        dc = 128;
                    }

                    Fill(p, 8, (byte)dc);
                    break;
                }

                case Vp8DecTables.VPred:
                {
                    var top = *(ulong*)above;
                    for (var y = 0; y < 8; y++)
                    {
                        *(ulong*)(p + y * Bps) = top;
                    }

                    break;
                }

                case Vp8DecTables.HPred:
                    for (var y = 0; y < 8; y++)
                    {
                        *(ulong*)(p + y * Bps) = 0x0101010101010101ul * p[y * Bps - 1];
                    }

                    break;

                default:
                    TrueMotion(p, 8);
                    break;
            }
        }

        private static void Fill(byte* p, int n, byte value)
        {
            for (var y = 0; y < n; y++)
            {
                new Span<byte>(p + y * Bps, n).Fill(value);
            }
        }

        private static void TrueMotion(byte* p, int n)
        {
            var above = p - Bps;
            int corner = above[-1];
            for (var y = 0; y < n; y++)
            {
                var row = p + y * Bps;
                var left = row[-1] - corner;
                for (var x = 0; x < n; x++)
                {
                    row[x] = Vp8DecTransforms.Clamp(left + above[x]);
                }
            }
        }

        private static void PredictSubblocks(byte* ys, byte[] modes, int at, short* coefficients, uint nonZero, uint ac)
        {
            // The pixels above-right of subblock 3 serve subblocks 7, 11 and 15 as well.
            var aboveRight = *(uint*)(ys - Bps + 16);
            *(uint*)(ys + 3 * Bps + 16) = aboveRight;
            *(uint*)(ys + 7 * Bps + 16) = aboveRight;
            *(uint*)(ys + 11 * Bps + 16) = aboveRight;

            for (var b = 0; b < 16; b++)
            {
                var p = ys + (b >> 2) * 4 * Bps + (b & 3) * 4;
                PredictSubblock(p, modes[at + b]);
                if ((nonZero & (1u << b)) != 0)
                {
                    if ((ac & (1u << b)) != 0)
                    {
                        Vp8DecTransforms.Add(p, Bps, coefficients + b * 16);
                    }
                    else
                    {
                        Vp8DecTransforms.AddDc(p, Bps, coefficients + b * 16);
                    }
                }
            }
        }

        private static void PredictSubblock(byte* p, int mode)
        {
            var a = p - Bps; // a[-1] is the corner, a[4..7] the pixels above-right
            const int s = Bps;
            int l0 = p[-1], l1 = p[s - 1], l2 = p[2 * s - 1], l3 = p[3 * s - 1];
            int c = a[-1];
            switch (mode)
            {
                case Vp8DecTables.BDc:
                {
                    var dc = (a[0] + a[1] + a[2] + a[3] + l0 + l1 + l2 + l3 + 4) >> 3;
                    var v = 0x01010101u * (uint)dc;
                    *(uint*)p = v;
                    *(uint*)(p + s) = v;
                    *(uint*)(p + 2 * s) = v;
                    *(uint*)(p + 3 * s) = v;
                    break;
                }

                case Vp8DecTables.BTm:
                    for (var y = 0; y < 4; y++)
                    {
                        var left = p[y * s - 1] - c;
                        for (var x = 0; x < 4; x++)
                        {
                            p[y * s + x] = Vp8DecTransforms.Clamp(left + a[x]);
                        }
                    }

                    break;

                case Vp8DecTables.BVe:
                {
                    var v0 = (byte)((c + 2 * a[0] + a[1] + 2) >> 2);
                    var v1 = (byte)((a[0] + 2 * a[1] + a[2] + 2) >> 2);
                    var v2 = (byte)((a[1] + 2 * a[2] + a[3] + 2) >> 2);
                    var v3 = (byte)((a[2] + 2 * a[3] + a[4] + 2) >> 2);
                    var v = v0 | ((uint)v1 << 8) | ((uint)v2 << 16) | ((uint)v3 << 24);
                    *(uint*)p = v;
                    *(uint*)(p + s) = v;
                    *(uint*)(p + 2 * s) = v;
                    *(uint*)(p + 3 * s) = v;
                    break;
                }

                case Vp8DecTables.BHe:
                {
                    *(uint*)p = 0x01010101u * (uint)((c + 2 * l0 + l1 + 2) >> 2);
                    *(uint*)(p + s) = 0x01010101u * (uint)((l0 + 2 * l1 + l2 + 2) >> 2);
                    *(uint*)(p + 2 * s) = 0x01010101u * (uint)((l1 + 2 * l2 + l3 + 2) >> 2);
                    *(uint*)(p + 3 * s) = 0x01010101u * (uint)((l2 + 2 * l3 + l3 + 2) >> 2);
                    break;
                }

                case Vp8DecTables.BLd:
                {
                    var p0 = (byte)((a[0] + 2 * a[1] + a[2] + 2) >> 2);
                    var p1 = (byte)((a[1] + 2 * a[2] + a[3] + 2) >> 2);
                    var p2 = (byte)((a[2] + 2 * a[3] + a[4] + 2) >> 2);
                    var p3 = (byte)((a[3] + 2 * a[4] + a[5] + 2) >> 2);
                    var p4 = (byte)((a[4] + 2 * a[5] + a[6] + 2) >> 2);
                    var p5 = (byte)((a[5] + 2 * a[6] + a[7] + 2) >> 2);
                    var p6 = (byte)((a[6] + 2 * a[7] + a[7] + 2) >> 2);
                    Set(p, 0, p0, p1, p2, p3);
                    Set(p, 1, p1, p2, p3, p4);
                    Set(p, 2, p2, p3, p4, p5);
                    Set(p, 3, p3, p4, p5, p6);
                    break;
                }

                case Vp8DecTables.BRd:
                {
                    var p0 = (byte)((l0 + 2 * c + a[0] + 2) >> 2);
                    var p1 = (byte)((c + 2 * a[0] + a[1] + 2) >> 2);
                    var p2 = (byte)((a[0] + 2 * a[1] + a[2] + 2) >> 2);
                    var p3 = (byte)((a[1] + 2 * a[2] + a[3] + 2) >> 2);
                    var p4 = (byte)((l1 + 2 * l0 + c + 2) >> 2);
                    var p5 = (byte)((l2 + 2 * l1 + l0 + 2) >> 2);
                    var p6 = (byte)((l3 + 2 * l2 + l1 + 2) >> 2);
                    Set(p, 0, p0, p1, p2, p3);
                    Set(p, 1, p4, p0, p1, p2);
                    Set(p, 2, p5, p4, p0, p1);
                    Set(p, 3, p6, p5, p4, p0);
                    break;
                }

                case Vp8DecTables.BVr:
                {
                    var p0 = (byte)((c + a[0] + 1) >> 1);
                    var p1 = (byte)((a[0] + a[1] + 1) >> 1);
                    var p2 = (byte)((a[1] + a[2] + 1) >> 1);
                    var p3 = (byte)((a[2] + a[3] + 1) >> 1);
                    var p4 = (byte)((l0 + 2 * c + a[0] + 2) >> 2);
                    var p5 = (byte)((c + 2 * a[0] + a[1] + 2) >> 2);
                    var p6 = (byte)((a[0] + 2 * a[1] + a[2] + 2) >> 2);
                    var p7 = (byte)((a[1] + 2 * a[2] + a[3] + 2) >> 2);
                    var p8 = (byte)((l1 + 2 * l0 + c + 2) >> 2);
                    var p9 = (byte)((l2 + 2 * l1 + l0 + 2) >> 2);
                    Set(p, 0, p0, p1, p2, p3);
                    Set(p, 1, p4, p5, p6, p7);
                    Set(p, 2, p8, p0, p1, p2);
                    Set(p, 3, p9, p4, p5, p6);
                    break;
                }

                case Vp8DecTables.BVl:
                {
                    var p0 = (byte)((a[0] + a[1] + 1) >> 1);
                    var p1 = (byte)((a[1] + a[2] + 1) >> 1);
                    var p2 = (byte)((a[2] + a[3] + 1) >> 1);
                    var p3 = (byte)((a[3] + a[4] + 1) >> 1);
                    var p4 = (byte)((a[0] + 2 * a[1] + a[2] + 2) >> 2);
                    var p5 = (byte)((a[1] + 2 * a[2] + a[3] + 2) >> 2);
                    var p6 = (byte)((a[2] + 2 * a[3] + a[4] + 2) >> 2);
                    var p7 = (byte)((a[3] + 2 * a[4] + a[5] + 2) >> 2);
                    var p8 = (byte)((a[4] + 2 * a[5] + a[6] + 2) >> 2);
                    var p9 = (byte)((a[5] + 2 * a[6] + a[7] + 2) >> 2);
                    Set(p, 0, p0, p1, p2, p3);
                    Set(p, 1, p4, p5, p6, p7);
                    Set(p, 2, p1, p2, p3, p8);
                    Set(p, 3, p5, p6, p7, p9);
                    break;
                }

                case Vp8DecTables.BHd:
                {
                    var p0 = (byte)((l0 + c + 1) >> 1);
                    var p1 = (byte)((l0 + 2 * c + a[0] + 2) >> 2);
                    var p2 = (byte)((c + 2 * a[0] + a[1] + 2) >> 2);
                    var p3 = (byte)((a[0] + 2 * a[1] + a[2] + 2) >> 2);
                    var p4 = (byte)((l1 + l0 + 1) >> 1);
                    var p5 = (byte)((l1 + 2 * l0 + c + 2) >> 2);
                    var p6 = (byte)((l2 + l1 + 1) >> 1);
                    var p7 = (byte)((l2 + 2 * l1 + l0 + 2) >> 2);
                    var p8 = (byte)((l3 + l2 + 1) >> 1);
                    var p9 = (byte)((l3 + 2 * l2 + l1 + 2) >> 2);
                    Set(p, 0, p0, p1, p2, p3);
                    Set(p, 1, p4, p5, p0, p1);
                    Set(p, 2, p6, p7, p4, p5);
                    Set(p, 3, p8, p9, p6, p7);
                    break;
                }

                default: // B_HU_PRED
                {
                    var p0 = (byte)((l0 + l1 + 1) >> 1);
                    var p1 = (byte)((l0 + 2 * l1 + l2 + 2) >> 2);
                    var p2 = (byte)((l1 + l2 + 1) >> 1);
                    var p3 = (byte)((l1 + 2 * l2 + l3 + 2) >> 2);
                    var p4 = (byte)((l2 + l3 + 1) >> 1);
                    var p5 = (byte)((l2 + 2 * l3 + l3 + 2) >> 2);
                    var p6 = (byte)l3;
                    Set(p, 0, p0, p1, p2, p3);
                    Set(p, 1, p2, p3, p4, p5);
                    Set(p, 2, p4, p5, p6, p6);
                    Set(p, 3, p6, p6, p6, p6);
                    break;
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void Set(byte* p, int y, byte v0, byte v1, byte v2, byte v3) =>
            *(uint*)(p + y * Bps) = v0 | ((uint)v1 << 8) | ((uint)v2 << 16) | ((uint)v3 << 24);
    }
}
