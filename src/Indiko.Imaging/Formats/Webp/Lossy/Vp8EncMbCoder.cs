using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Indiko.Imaging.Formats.Webp.Lossy;

/// <summary>
/// Mode decision, quantisation and reconstruction of macroblocks, one row at a time; one instance
/// per worker thread. Decisions minimise distortion (squared error) + λ · rate, with the rate
/// taken from the token probabilities in force.
/// </summary>
[SkipLocalsInit]
internal sealed unsafe class Vp8EncMbCoder
{
    private const int Bps = Vp8EncDsp.Bps;

    private readonly Vp8EncFrame _frame;
    private readonly bool _allowI4;
    private readonly int _method;
    private readonly bool _refine;
    private readonly bool _zeroBlocks;
    private readonly bool _raise;

    // Scratch, pinned for the coder's lifetime.
    private readonly byte[] _bytes;
    private readonly short[] _shorts;
    private readonly int[] _ints = GC.AllocateArray<int>(16 + 4 * 17 + 16, pinned: true);
    private readonly int[] _counts = GC.AllocateArray<int>(1056 * 2, pinned: true);
    private int _skips;

    // Work buffers: the macroblock with its edges (row above incl. 4 above-right, column left).
    private readonly byte* _yWork;   // (0,0) of luma; 16×16 with stride Bps
    private readonly byte* _uWork;   // (0,0) of U, 8×8
    private readonly byte* _vWork;   // (0,0) of V
    private readonly byte* _predY;   // 4 modes × 16 rows
    private readonly byte* _predU;   // 4 modes × 8 rows
    private readonly byte* _predV;
    private readonly byte* _pred4;   // 10 modes, 8 rows
    private readonly byte* _recY0;   // 16×16 candidates
    private readonly byte* _recY1;
    private readonly byte* _recUv0;  // chroma candidates: U in rows 0-7, V in rows 8-15
    private readonly byte* _recUv1;
    private readonly byte* _rec4a;   // 4×4 candidates
    private readonly byte* _rec4b;

    private readonly short* _coeffs; // 25 × 16 raster
    private readonly short* _dq;     // 25 × 16 raster
    private readonly short* _lev16a; // 25 × 16 zigzag (Y blocks 0-15, Y2 at 24)
    private readonly short* _lev16b;
    private readonly short* _levI4;  // 16 × 16
    private readonly short* _lev4a;  // 16
    private readonly short* _lev4b;
    private readonly short* _dq4a;   // 16
    private readonly short* _dq4b;
    private readonly short* _levUva; // 8 × 16
    private readonly short* _levUvb;
    private readonly short* _mbLevels; // 25 × 16 zigzag: the macroblock's final levels

    // Cost tables (the frame's, pinned) and position tables.
    private readonly int* _levelCost;   // per context × level, after a zero (no end-of-block branch)
    private readonly int* _levelCostNe; // the same with the not-end-of-block branch
    private readonly int* _eob;         // end-of-block branch per context
    private readonly int* _bandBase;    // [type][position 0-16]: (type × 8 + band) × 3
    private readonly int* _zigzag;
    private Vp8EncTokenBuffer? _tokens;
    private Vp8EncTokenBuffer? _modes;

    // Row state: left neighbour's right column (Y 16, U 8, V 8), non-zero flags and subblock modes.
    private readonly byte* _leftY;
    private readonly byte* _leftU;
    private readonly byte* _leftV;
    private readonly int* _leftNz;
    private readonly byte* _leftModes;

    public Vp8EncMbCoder(Vp8EncFrame frame, bool allowI4)
    {
        _frame = frame;
        _allowI4 = allowI4;
        _method = frame.Options.Method;
        _refine = _method >= 2;
        _zeroBlocks = _method >= 4;
        _raise = _method >= 5;

        _bytes = GC.AllocateArray<byte>(8192 + 20 * Bps * 4, pinned: true);
        var p = (byte*)Unsafe.AsPointer(ref _bytes[0]);
        byte* Take(int size)
        {
            var r = p;
            p += (size + 31) & ~31;
            return r;
        }

        _yWork = Take(18 * Bps) + Bps + 4;
        _uWork = Take(10 * Bps) + Bps + 4;
        _vWork = Take(10 * Bps) + Bps + 4;
        _predY = Take(64 * Bps);
        _predU = Take(32 * Bps);
        _predV = Take(32 * Bps);
        _pred4 = Take(8 * Bps);
        _recY0 = Take(16 * Bps);
        _recY1 = Take(16 * Bps);
        _recUv0 = Take(16 * Bps);
        _recUv1 = Take(16 * Bps);
        _rec4a = Take(4 * Bps);
        _rec4b = Take(4 * Bps);
        _leftY = Take(16);
        _leftU = Take(8);
        _leftV = Take(8);
        _leftModes = Take(4);
        _leftNz = (int*)Unsafe.AsPointer(ref _ints[0]);
        _levelCost = frame.LevelCostPtr;
        _levelCostNe = frame.LevelCostNePtr;
        _eob = frame.EobCostPtr;
        _bandBase = (int*)Unsafe.AsPointer(ref _ints[16]);
        _zigzag = _bandBase + 4 * 17;
        for (var type = 0; type < 4; type++)
        {
            for (var n = 0; n < 17; n++)
            {
                _bandBase[type * 17 + n] = (type * 8 + Vp8EncTables.Bands[Math.Min(n, 15)]) * 3;
            }
        }

        for (var n = 0; n < 16; n++)
        {
            _zigzag[n] = Vp8EncTables.Zigzag[n];
        }

        _shorts = GC.AllocateArray<short>(400 * 6 + 16 * 4 + 128 * 2 + 64, pinned: true);
        var s = (short*)Unsafe.AsPointer(ref _shorts[0]);
        short* TakeS(int size)
        {
            var r = s;
            s += size;
            return r;
        }

        _coeffs = TakeS(400);
        _dq = TakeS(400);
        _lev16a = TakeS(400);
        _lev16b = TakeS(400);
        _levI4 = TakeS(256);
        _lev4a = TakeS(16);
        _lev4b = TakeS(16);
        _dq4a = TakeS(16);
        _dq4b = TakeS(16);
        _levUva = TakeS(128);
        _levUvb = TakeS(128);
        _mbLevels = TakeS(400);
    }

    public void MergeStatistics(int[] counts, ref int skips)
    {
        for (var i = 0; i < counts.Length; i++)
        {
            counts[i] += _counts[i];
        }

        skips += _skips;
    }

    public void StartRow(int row)
    {
        _tokens = _frame.RowTokens[row];
        _tokens.Count = 0;
        _modes = _frame.RowModes[row];
        _modes.Count = 0;
        for (var i = 0; i < 9; i++)
        {
            _leftNz[i] = 0;
        }

        for (var i = 0; i < 4; i++)
        {
            _leftModes[i] = 0;
        }
    }

    public void Encode(int mbx, int mby, int segmentIndex)
    {
        var frame = _frame;
        var mb = mby * frame.MbW + mbx;
        ref var segment = ref frame.Segments[segmentIndex];
        LoadEdges(mbx, mby);

        var srcY = frame.Y + mby * 16 * frame.YStride + mbx * 16;
        var srcU = frame.U + mby * 8 * frame.UvStride + mbx * 8;
        var srcV = frame.V + mby * 8 * frame.UvStride + mbx * 8;

        // Contexts from the macroblock above (zero / B_DC on the top row).
        var topNz = stackalloc int[9];
        var topModes = stackalloc byte[4];
        if (mby > 0)
        {
            var above = frame.Info[mb - frame.MbW].NzBelow;
            for (var i = 0; i < 9; i++)
            {
                topNz[i] = (above >> i) & 1;
            }

            var modes = frame.BModes + (mb - frame.MbW) * 16 + 12;
            for (var i = 0; i < 4; i++)
            {
                topModes[i] = modes[i];
            }
        }
        else
        {
            for (var i = 0; i < 9; i++)
            {
                topNz[i] = 0;
            }

            *(uint*)topModes = 0;
        }

        var leftNz = _leftNz;
        var leftModes = _leftModes;

        // 16×16 luma.
        Vp8EncDsp.PredictBlock(_yWork - Bps, _yWork - 1, 16, mby > 0, mbx > 0, _predY);
        var bestMode16 = 0;
        var best16 = long.MaxValue;
        var rec16 = _recY0;
        var spare16 = _recY1;
        var lev16 = _lev16a;
        var spareLev = _lev16b;
        if (_method <= 1)
        {
            // Fastest: choose by prediction error alone, then code that mode.
            var bestSse = int.MaxValue;
            for (var mode = 0; mode < 4; mode++)
            {
                var sse = Vp8EncDsp.Sse(srcY, frame.YStride, _predY + mode * 16 * Bps, Bps, 16, 16);
                if (sse < bestSse)
                {
                    bestSse = sse;
                    bestMode16 = mode;
                }
            }

            best16 = TryI16(bestMode16, srcY, ref segment, topNz, leftNz, rec16, lev16);
        }
        else
        {
            for (var mode = 0; mode < 4; mode++)
            {
                var score = TryI16(mode, srcY, ref segment, topNz, leftNz, spare16, spareLev);
                if (score < best16)
                {
                    best16 = score;
                    bestMode16 = mode;
                    var t = rec16;
                    rec16 = spare16;
                    spare16 = t;
                    var u = lev16;
                    lev16 = spareLev;
                    spareLev = u;
                }
            }
        }

        var useI4 = false;
        var bModes = frame.BModes + mb * 16;
        if (_allowI4 && _method > 0)
        {
            var scoreI4 = TryI4(srcY, ref segment, topNz, leftNz, topModes, leftModes, bModes, best16);
            useI4 = scoreI4 < best16;
        }

        int yMode;
        if (useI4)
        {
            yMode = Vp8EncFrame.BPred;
        }
        else
        {
            yMode = bestMode16;
            for (var y = 0; y < 16; y++)
            {
                Unsafe.CopyBlock(_yWork + y * Bps, rec16 + y * Bps, 16);
            }

            new Span<byte>(bModes, 16).Fill(Vp8EncModes.ImpliedBMode[bestMode16]);
        }

        // Chroma.
        Vp8EncDsp.PredictBlock(_uWork - Bps, _uWork - 1, 8, mby > 0, mbx > 0, _predU);
        Vp8EncDsp.PredictBlock(_vWork - Bps, _vWork - 1, 8, mby > 0, mbx > 0, _predV);
        var bestUvMode = 0;
        var bestUv = long.MaxValue;
        var recUv = _recUv0;
        var spareUv = _recUv1;
        var levUv = _levUva;
        var spareLevUv = _levUvb;
        if (_method <= 1)
        {
            var bestSse = int.MaxValue;
            for (var mode = 0; mode < 4; mode++)
            {
                var sse = Vp8EncDsp.Sse(srcU, frame.UvStride, _predU + mode * 8 * Bps, Bps, 8, 8)
                    + Vp8EncDsp.Sse(srcV, frame.UvStride, _predV + mode * 8 * Bps, Bps, 8, 8);
                if (sse < bestSse)
                {
                    bestSse = sse;
                    bestUvMode = mode;
                }
            }

            TryUv(bestUvMode, srcU, srcV, ref segment, topNz, leftNz, recUv, levUv);
        }
        else
        {
            for (var mode = 0; mode < 4; mode++)
            {
                var score = TryUv(mode, srcU, srcV, ref segment, topNz, leftNz, spareUv, spareLevUv);
                if (score < bestUv)
                {
                    bestUv = score;
                    bestUvMode = mode;
                    var t = recUv;
                    recUv = spareUv;
                    spareUv = t;
                    var u = levUv;
                    levUv = spareLevUv;
                    spareLevUv = u;
                }
            }
        }

        for (var y = 0; y < 8; y++)
        {
            *(ulong*)(_uWork + y * Bps) = *(ulong*)(recUv + y * Bps);
            *(ulong*)(_vWork + y * Bps) = *(ulong*)(recUv + (8 + y) * Bps);
        }

        // Store the levels: Y 0-15, U 16-19, V 20-23, Y2 24.
        var levels = _mbLevels;
        if (useI4)
        {
            Unsafe.CopyBlock(levels, _levI4, 256 * sizeof(short));
            new Span<short>(levels + 384, 16).Clear();
        }
        else
        {
            Unsafe.CopyBlock(levels, lev16, 256 * sizeof(short));
            Unsafe.CopyBlock(levels + 384, lev16 + 384, 16 * sizeof(short));
        }

        Unsafe.CopyBlock(levels + 256, levUv, 128 * sizeof(short));

        // Skip flag, token statistics and the contexts left for the neighbours.
        var tnz = stackalloc int[9];
        var lnz = stackalloc int[9];
        for (var i = 0; i < 9; i++)
        {
            tnz[i] = topNz[i];
            lnz[i] = leftNz[i];
        }

        var nonZero = false;
        var firstY = useI4 ? 0 : 1;
        for (var b = 0; b < (useI4 ? 24 : 25) && !nonZero; b++)
        {
            var start = b < 16 ? firstY : 0;
            for (var n = start; n < 16; n++)
            {
                if (levels[b * 16 + n] != 0)
                {
                    nonZero = true;
                    break;
                }
            }
        }

        if (nonZero)
        {
            var sink = new Vp8EncRecordingSink((int*)Unsafe.AsPointer(ref _counts[0]), _tokens!);
            var typeY = 3;
            if (!useI4)
            {
                var nz = Vp8EncTokens.CodeBlock(ref sink, levels + 384, 0, 1, tnz[8] + lnz[8]);
                tnz[8] = lnz[8] = nz;
                typeY = 0;
            }

            for (var b = 0; b < 16; b++)
            {
                var x = b & 3;
                var y = b >> 2;
                var nz = Vp8EncTokens.CodeBlock(ref sink, levels + b * 16, firstY, typeY, tnz[x] + lnz[y]);
                tnz[x] = lnz[y] = nz;
            }

            for (var b = 0; b < 8; b++)
            {
                var plane = b >> 2;
                var x = 4 + plane * 2 + (b & 1);
                var y = 4 + plane * 2 + ((b >> 1) & 1);
                var nz = Vp8EncTokens.CodeBlock(ref sink, levels + 256 + b * 16, 0, 2, tnz[x] + lnz[y]);
                tnz[x] = lnz[y] = nz;
            }
        }
        else
        {
            _skips++;
            for (var i = 0; i < 8; i++)
            {
                tnz[i] = lnz[i] = 0;
            }

            if (!useI4)
            {
                tnz[8] = lnz[8] = 0;
            }
        }

        ref var info = ref frame.Info[mb];
        info.YMode = (byte)yMode;
        info.UvMode = (byte)bestUvMode;
        info.Segment = (byte)segmentIndex;
        info.Skip = nonZero ? (byte)0 : (byte)1;
        var below = 0;
        for (var i = 0; i < 9; i++)
        {
            below |= tnz[i] << i;
            leftNz[i] = lnz[i];
        }

        info.NzBelow = below;

        // The macroblock header (RFC 6386, 19.3), recorded for the first partition.
        var header = _modes!;
        if (frame.SegmentCount > 1)
        {
            header.Add(((segmentIndex >> 1) << 15) | Vp8EncModes.SegmentProbIndex);
            header.Add(((segmentIndex & 1) << 15) | (Vp8EncModes.SegmentProbIndex + 1 + (segmentIndex >> 1)));
        }

        header.Add((info.Skip << 15) | Vp8EncModes.SkipProbIndex);
        Vp8EncModes.RecordYMode(header, yMode);
        if (useI4)
        {
            for (var b = 0; b < 16; b++)
            {
                var above = b < 4 ? topModes[b] : bModes[b - 4];
                var left = (b & 3) == 0 ? leftModes[b >> 2] : bModes[b - 1];
                Vp8EncModes.RecordBMode(header, above, left, bModes[b]);
            }
        }

        Vp8EncModes.RecordUvMode(header, bestUvMode);

        leftModes[0] = bModes[3];
        leftModes[1] = bModes[7];
        leftModes[2] = bModes[11];
        leftModes[3] = bModes[15];

        // Edges for the neighbours: bottom rows into the line buffers, right columns kept for the next macroblock.
        Unsafe.CopyBlock(frame.YLines + mby * frame.YStride + mbx * 16, _yWork + 15 * Bps, 16);
        *(ulong*)(frame.ULines + mby * frame.UvStride + mbx * 8) = *(ulong*)(_uWork + 7 * Bps);
        *(ulong*)(frame.VLines + mby * frame.UvStride + mbx * 8) = *(ulong*)(_vWork + 7 * Bps);
        for (var y = 0; y < 16; y++)
        {
            _leftY[y] = _yWork[y * Bps + 15];
        }

        for (var y = 0; y < 8; y++)
        {
            _leftU[y] = _uWork[y * Bps + 7];
            _leftV[y] = _vWork[y * Bps + 7];
        }

        if (frame.Reconstruction is { } recon)
        {
            SaveReconstruction(recon, mbx, mby);
        }
    }

    private void SaveReconstruction(byte[] recon, int mbx, int mby)
    {
        var frame = _frame;
        for (var y = 0; y < 16; y++)
        {
            new ReadOnlySpan<byte>(_yWork + y * Bps, 16).CopyTo(recon.AsSpan((mby * 16 + y) * frame.YStride + mbx * 16, 16));
        }

        var uBase = frame.YStride * frame.MbH * 16;
        var vBase = uBase + frame.UvStride * frame.MbH * 8;
        for (var y = 0; y < 8; y++)
        {
            new ReadOnlySpan<byte>(_uWork + y * Bps, 8).CopyTo(recon.AsSpan(uBase + (mby * 8 + y) * frame.UvStride + mbx * 8, 8));
            new ReadOnlySpan<byte>(_vWork + y * Bps, 8).CopyTo(recon.AsSpan(vBase + (mby * 8 + y) * frame.UvStride + mbx * 8, 8));
        }
    }

    /// <summary>Fills the work buffers' edges as RFC 6386, section 12, defines them.</summary>
    private void LoadEdges(int mbx, int mby)
    {
        var frame = _frame;
        var top = _yWork - Bps;
        var topU = _uWork - Bps;
        var topV = _vWork - Bps;
        if (mby == 0)
        {
            new Span<byte>(top - 1, 21).Fill(127);
            new Span<byte>(topU - 1, 9).Fill(127);
            new Span<byte>(topV - 1, 9).Fill(127);
        }
        else
        {
            var line = frame.YLines + (mby - 1) * frame.YStride + mbx * 16;
            Unsafe.CopyBlock(top, line, 16);
            top[-1] = mbx > 0 ? line[-1] : (byte)129;
            if (mbx < frame.MbW - 1)
            {
                *(uint*)(top + 16) = *(uint*)(line + 16);
            }
            else
            {
                *(uint*)(top + 16) = 0x01010101u * line[15];
            }

            var lineU = frame.ULines + (mby - 1) * frame.UvStride + mbx * 8;
            var lineV = frame.VLines + (mby - 1) * frame.UvStride + mbx * 8;
            *(ulong*)topU = *(ulong*)lineU;
            *(ulong*)topV = *(ulong*)lineV;
            topU[-1] = mbx > 0 ? lineU[-1] : (byte)129;
            topV[-1] = mbx > 0 ? lineV[-1] : (byte)129;
        }

        // The right-column subblocks below the first row use the macroblock's above-right pixels.
        var aboveRight = *(uint*)(top + 16);
        *(uint*)(_yWork + 3 * Bps + 16) = aboveRight;
        *(uint*)(_yWork + 7 * Bps + 16) = aboveRight;
        *(uint*)(_yWork + 11 * Bps + 16) = aboveRight;

        if (mbx == 0)
        {
            for (var y = 0; y < 16; y++)
            {
                _yWork[y * Bps - 1] = 129;
            }

            for (var y = 0; y < 8; y++)
            {
                _uWork[y * Bps - 1] = 129;
                _vWork[y * Bps - 1] = 129;
            }
        }
        else
        {
            for (var y = 0; y < 16; y++)
            {
                _yWork[y * Bps - 1] = _leftY[y];
            }

            for (var y = 0; y < 8; y++)
            {
                _uWork[y * Bps - 1] = _leftU[y];
                _vWork[y * Bps - 1] = _leftV[y];
            }
        }
    }

    /// <summary>
    /// Quantises 16 coefficients (raster order) into levels (zigzag order) and dequantised
    /// coefficients (raster order); returns the last non-zero zigzag position (−1 if none) and the
    /// non-zero positions as a bit mask.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int Quantize(short* coeffs, short* levels, short* dq, Vp8EncMatrix* m, int first, out int mask)
    {
        if (Sse41.IsSupported)
        {
            var c0 = Vector128.Load(coeffs);
            var c1 = Vector128.Load(coeffs + 8);
            var l0 = Level(Sse41.ConvertToVector128Int32(c0), m->IQ, m->Bias);
            var l1 = Level(Sse41.ConvertToVector128Int32(Sse2.ShiftRightLogical128BitLane(c0, 8)), m->IQ + 4, m->Bias + 4);
            var l2 = Level(Sse41.ConvertToVector128Int32(c1), m->IQ + 8, m->Bias + 8);
            var l3 = Level(Sse41.ConvertToVector128Int32(Sse2.ShiftRightLogical128BitLane(c1, 8)), m->IQ + 12, m->Bias + 12);
            var r0 = Sse2.PackSignedSaturate(l0, l1);
            var r1 = Sse2.PackSignedSaturate(l2, l3);
            if (first == 1)
            {
                r0 = r0.WithElement(0, (short)0);
            }

            Sse2.MultiplyLow(r0, Vector128.Load(m->Q16)).Store(dq);
            Sse2.MultiplyLow(r1, Vector128.Load(m->Q16 + 8)).Store(dq + 8);

            // Raster to zigzag: 0 1 4 8 5 2 3 6 | 9 12 13 10 7 11 14 15.
            var z0 = Ssse3.Shuffle(r0.AsByte(), Vector128.Create((byte)0, 1, 2, 3, 8, 9, 0x80, 0x80, 10, 11, 4, 5, 6, 7, 12, 13))
                | Ssse3.Shuffle(r1.AsByte(), Vector128.Create((byte)0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0, 1, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80));
            var z1 = Ssse3.Shuffle(r1.AsByte(), Vector128.Create((byte)2, 3, 8, 9, 10, 11, 4, 5, 0x80, 0x80, 6, 7, 12, 13, 14, 15))
                | Ssse3.Shuffle(r0.AsByte(), Vector128.Create((byte)0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 14, 15, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80));
            z0.Store((byte*)levels);
            z1.Store((byte*)(levels + 8));
            var zero = Vector128<short>.Zero;
            var nz = Sse2.PackSignedSaturate(Sse2.CompareEqual(z0.AsInt16(), zero), Sse2.CompareEqual(z1.AsInt16(), zero));
            mask = ~Sse2.MoveMask(nz) & 0xFFFF;
            return mask == 0 ? -1 : 31 - System.Numerics.BitOperations.LeadingZeroCount((uint)mask);
        }

        return QuantizeScalar(coeffs, levels, dq, m, first, out mask);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> Level(Vector128<int> c, int* iq, int* bias)
    {
        var level = Sse2.ShiftRightArithmetic(Sse2.Add(Sse41.MultiplyLow(Ssse3.Abs(c).AsInt32(), Vector128.Load(iq)), Vector128.Load(bias)), 17);
        level = Sse41.Min(level, Vector128.Create(Vp8EncCosts.MaxLevel));
        return Ssse3.Sign(level, c);
    }

    /// <summary>The portable form of <see cref="Quantize"/>.</summary>
    internal static int QuantizeScalar(short* coeffs, short* levels, short* dq, Vp8EncMatrix* m, int first, out int mask)
    {
        var zigzag = Vp8EncTables.Zigzag;
        var last = -1;
        mask = 0;
        if (first == 1)
        {
            levels[0] = 0;
            dq[0] = 0;
        }

        for (var n = first; n < 16; n++)
        {
            int j = zigzag[n];
            int c = coeffs[j];
            var sign = c >> 31;
            var a = (c ^ sign) - sign;
            var level = (a * m->IQ[j] + m->Bias[j]) >> 17;
            if (level == 0)
            {
                levels[n] = 0;
                dq[j] = 0;
                continue;
            }

            if (level > Vp8EncCosts.MaxLevel)
            {
                level = Vp8EncCosts.MaxLevel;
            }

            var signed = (level ^ sign) - sign;
            levels[n] = (short)signed;
            dq[j] = (short)(signed * m->Q[j]);
            last = n;
            mask |= 1 << n;
        }

        return last;
    }

    /// <summary>
    /// Quantises a block and, when refinement is on, walks its levels from the last towards the
    /// first, moving each one step towards zero whenever that lowers distortion + λ · rate (exact
    /// token costs, in context). Fills the dequantised coefficients; returns the rate and the last
    /// non-zero position.
    /// </summary>
    private int QuantizeBlock(short* coeffs, short* levels, short* dq, Vp8EncMatrix* m, int first, int type, int ctx, int lambda, out int last, int distortionWeight = 1024)
    {
        last = Quantize(coeffs, levels, dq, m, first, out var mask);
        if (!_refine)
        {
            return BlockCost(levels, first, last, type, ctx, null);
        }

        var zigzag = _zigzag;
        var ctxIn = stackalloc int[16];
        var cost = BlockCost(levels, first, last, type, ctx, ctxIn);
        if (_raise)
        {
            // Coefficients the dead zone rounded to zero although they are past half a step.
            for (var n = first; n < 16; n++)
            {
                var j = zigzag[n];
                int c = coeffs[j];
                var q = m->Q[j];
                if (levels[n] != 0 || 2 * Math.Abs(c) < q)
                {
                    continue;
                }

                var level = c < 0 ? -1 : 1;
                var e = c - level * q;
                var deltaD = (long)e * e - (long)c * c;
                levels[n] = (short)level;
                var newLast = Math.Max(last, n);
                var newCost = BlockCost(levels, first, newLast, type, ctx, null);
                if (deltaD * distortionWeight + (long)lambda * (newCost - cost) < 0)
                {
                    cost = newCost;
                    last = newLast;
                    mask |= 1 << n;
                    dq[j] = (short)(level * q);
                }
                else
                {
                    levels[n] = 0;
                }
            }

            if (last >= first)
            {
                cost = BlockCost(levels, first, last, type, ctx, ctxIn);
            }
        }

        if (last < first)
        {
            return cost;
        }

        // The walk goes backwards, so the contexts entering the positions before the one examined
        // (ctxIn, from the costing pass) never change under it.
        var bandBase = _bandBase + type * 17;
        var levelCost = _levelCost;
        var levelCostNe = _levelCostNe;
        var eob = _eob;
        for (var bits = mask & ~((1 << first) - 1); bits != 0;)
        {
            var n = 31 - System.Numerics.BitOperations.LeadingZeroCount((uint)bits);
            bits &= ~(1 << n);
            int level = levels[n];
            var j = zigzag[n];
            var q = m->Q[j];
            int c = coeffs[j];
            var smaller = level > 0 ? level - 1 : level + 1;
            var eOld = c - level * q;
            var eNew = c - smaller * q;
            var deltaD = (long)eNew * eNew - (long)eOld * eOld;
            if (n != last && deltaD * distortionWeight >= (long)lambda * 8192)
            {
                // Outside the end of block, one step never saves 32 bits.
                continue;
            }

            var newLast = last;
            int deltaR;
            if (smaller == 0 && n == last)
            {
                // The end of block moves back past any zeros: cost the block afresh.
                levels[n] = 0;
                newLast = n - 1;
                while (newLast >= first && levels[newLast] == 0)
                {
                    newLast--;
                }

                deltaR = BlockCost(levels, first, newLast, type, ctx, null) - cost;
                levels[n] = (short)level;
            }
            else
            {
                var absOld = level < 0 ? -level : level;
                var absNew = absOld - 1;
                var idx = bandBase[n] + ctxIn[n];
                deltaR = Cost(levelCost, idx, absNew) - Cost(levelCost, idx, absOld);
                var oldCtx = absOld == 1 ? 1 : 2;
                var newCtx = absNew == 0 ? 0 : absNew == 1 ? 1 : 2;
                var band = bandBase[n + 1];
                if (n < last)
                {
                    var next = Math.Abs((int)levels[n + 1]);
                    deltaR += Cost(absNew == 0 ? levelCost : levelCostNe, band + newCtx, next) - Cost(levelCostNe, band + oldCtx, next);
                }
                else if (n < 15)
                {
                    deltaR += eob[band + newCtx] - eob[band + oldCtx];
                }
            }

            // Coefficients are twice the orthonormal ones: squared error / 4 in pixels, × 4096 in
            // score units. Y2 coefficients reach the pixels through the inverse WHT: / 16.
            if (deltaD * distortionWeight + (long)lambda * deltaR < 0)
            {
                levels[n] = (short)smaller;
                cost += deltaR;
                last = newLast;
                dq[j] = (short)(smaller * q);
            }
        }

        if (_zeroBlocks && last >= first)
        {
            // The whole block dropped: its error becomes the coefficients themselves.
            long deltaD = 0;
            for (var n = first; n <= last; n++)
            {
                if (levels[n] != 0)
                {
                    var j = zigzag[n];
                    int c = coeffs[j];
                    var e = c - dq[j];
                    deltaD += (long)c * c - (long)e * e;
                }
            }

            var zeroCost = eob[bandBase[first] + ctx];
            if (deltaD * distortionWeight + (long)lambda * (zeroCost - cost) < 0)
            {
                for (var n = first; n <= last; n++)
                {
                    levels[n] = 0;
                    dq[zigzag[n]] = 0;
                }

                last = -1;
                cost = zeroCost;
            }
        }

        return cost;
    }

    /// <summary>A level's cost from a level-cost table (with or without the end-of-block branch).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Cost(int* table, int idx, int level) =>
        level <= Vp8EncCosts.MaxTableLevel
            ? table[idx * (Vp8EncCosts.MaxTableLevel + 1) + level]
            : table[idx * (Vp8EncCosts.MaxTableLevel + 1) + Vp8EncCosts.MaxTableLevel] + Vp8EncCosts.ExtraAndSign[level] - Vp8EncCosts.ExtraAndSign[Vp8EncCosts.MaxTableLevel];

    /// <summary>
    /// Rate of one block's levels in 1/256 bit, the end-of-block included; optionally records the
    /// context entering each position.
    /// </summary>
    private int BlockCost(short* levels, int first, int last, int type, int ctx, int* ctxIn)
    {
        if (Avx2.IsSupported && last >= first)
        {
            return BlockCostAvx2(levels, first, last, type, ctx, ctxIn);
        }

        return BlockCostScalar(levels, first, last, type, ctx, ctxIn);
    }

    /// <summary>
    /// <see cref="BlockCost"/> in one gather: a position's context is the previous level's
    /// magnitude capped at 2, and whether it follows a zero picks the table without the
    /// end-of-block branch, so every position's table entry is known at once.
    /// </summary>
    private int BlockCostAvx2(short* levels, int first, int last, int type, int ctx, int* ctxIn)
    {
        var bandBase = _bandBase + type * 17;
        var raw = Vector256.Load(levels);
        var magnitude = Avx2.Abs(raw).AsInt16();
        var previous = Avx2.Abs(Vector256.Load(levels - 1)).AsInt16(); // levels[-1] only ever feeds a position that is overridden
        var a0 = Avx2.ConvertToVector256Int32(magnitude.GetLower());
        var a1 = Avx2.ConvertToVector256Int32(magnitude.GetUpper());
        var p0 = Avx2.ConvertToVector256Int32(previous.GetLower());
        var p1 = Avx2.ConvertToVector256Int32(previous.GetUpper());

        var two = Vector256.Create(2);
        var lane = Vector256.Create(0, 1, 2, 3, 4, 5, 6, 7);
        var firstV = Vector256.Create(first);
        var at0 = Avx2.CompareEqual(lane, firstV);
        var at1 = Avx2.CompareEqual(Avx2.Add(lane, Vector256.Create(8)), firstV);
        var given = Vector256.Create(ctx);
        var c0 = Avx2.BlendVariable(Avx2.Min(p0, two), given, at0);
        var c1 = Avx2.BlendVariable(Avx2.Min(p1, two), given, at1);
        if (ctxIn != null)
        {
            c0.Store(ctxIn);
            c1.Store(ctxIn + 8);
        }

        // After a zero (and not at the first position) the end-of-block branch is not coded.
        var ne = Vector256.Create(Vp8EncFrame.LevelTableSize);
        var zero = Vector256<int>.Zero;
        var t0 = Avx2.AndNot(Avx2.AndNot(at0, Avx2.CompareEqual(p0, zero)), ne);
        var t1 = Avx2.AndNot(Avx2.AndNot(at1, Avx2.CompareEqual(p1, zero)), ne);

        var row = Vector256.Create(Vp8EncCosts.MaxTableLevel + 1);
        var cap = Vector256.Create(Vp8EncCosts.MaxTableLevel);
        var i0 = Avx2.Add(Avx2.Add(Avx2.MultiplyLow(Avx2.Add(Vector256.Load(bandBase), c0), row), Avx2.Min(a0, cap)), t0);
        var i1 = Avx2.Add(Avx2.Add(Avx2.MultiplyLow(Avx2.Add(Vector256.Load(bandBase + 8), c1), row), Avx2.Min(a1, cap)), t1);

        var lastV = Vector256.Create(last);
        var m0 = Avx2.AndNot(Avx2.CompareGreaterThan(lane, lastV), Avx2.CompareGreaterThan(Avx2.Add(lane, Vector256.Create(1)), firstV));
        var lane8 = Avx2.Add(lane, Vector256.Create(8));
        var m1 = Avx2.AndNot(Avx2.CompareGreaterThan(lane8, lastV), Avx2.CompareGreaterThan(Avx2.Add(lane8, Vector256.Create(1)), firstV));
        var g0 = Avx2.GatherMaskVector256(zero, _levelCost, i0, m0, 4);
        var g1 = Avx2.GatherMaskVector256(zero, _levelCost, i1, m1, 4);
        var cost = Vector256.Sum(Avx2.Add(g0, g1));

        // Levels beyond the table: cat-6 extra bits on top of the entry for 67.
        if (Avx2.MoveMask(Avx2.CompareGreaterThan(magnitude, Vector256.Create((short)Vp8EncCosts.MaxTableLevel)).AsByte()) != 0)
        {
            for (var n = first; n <= last; n++)
            {
                var a = Math.Abs((int)levels[n]);
                if (a > Vp8EncCosts.MaxTableLevel)
                {
                    cost += Vp8EncCosts.ExtraAndSign[a] - Vp8EncCosts.ExtraAndSign[Vp8EncCosts.MaxTableLevel];
                }
            }
        }

        if (last < 15)
        {
            var a = Math.Abs((int)levels[last]);
            cost += _eob[bandBase[last + 1] + (a > 2 ? 2 : a)];
        }

        return cost;
    }

    private int BlockCostScalar(short* levels, int first, int last, int type, int ctx, int* ctxIn)
    {
        var bandBase = _bandBase + type * 17;
        if (last < first)
        {
            return _eob[bandBase[first] + ctx];
        }

        var levelCost = _levelCost;
        var levelCostNe = _levelCostNe;
        var cost = 0;
        var c = ctx;
        var table = levelCostNe;
        for (var n = first; n <= last; n++)
        {
            if (ctxIn != null)
            {
                ctxIn[n] = c;
            }

            int v = levels[n];
            var a = v < 0 ? -v : v;
            cost += Cost(table, bandBase[n] + c, a);
            c = a == 0 ? 0 : a == 1 ? 1 : 2;
            table = a == 0 ? levelCost : levelCostNe;
        }

        if (last < 15)
        {
            cost += _eob[bandBase[last + 1] + c];
        }

        return cost;
    }

    /// <summary>Codes the macroblock in one 16×16 mode into <paramref name="rec"/> and <paramref name="levels"/>; returns its score.</summary>
    private long TryI16(int mode, byte* src, ref Vp8EncSegment segment, int* topNz, int* leftNz, byte* rec, short* levels)
    {
        var stride = _frame.YStride;
        var pred = _predY + mode * 16 * Bps;
        var coeffs = _coeffs;
        var dq = _dq;
        var dc = stackalloc short[16];
        var y2 = stackalloc short[16];
        var y2dq = stackalloc short[16];
        var lasts = stackalloc int[16];

        for (var b = 0; b < 16; b++)
        {
            var off = (b >> 2) * 4;
            var col = (b & 3) * 4;
            Vp8EncDsp.ForwardTransform(src + off * stride + col, stride, pred + off * Bps + col, Bps, coeffs + b * 16);
            dc[b] = coeffs[b * 16];
        }

        Vp8EncDsp.ForwardWht(dc, y2);
        int lastY2;
        var rate = _frame.YModeCost[mode];
        fixed (Vp8EncMatrix* y2m = &segment.Y2)
        {
            rate += QuantizeBlock(y2, levels + 384, y2dq, y2m, 0, 1, topNz[8] + leftNz[8], segment.Lambda16, out lastY2, 256);
        }

        if (lastY2 >= 0)
        {
            Vp8EncDsp.InverseWht(y2dq, dc);
        }
        else
        {
            new Span<short>(dc, 16).Clear();
        }

        var tnz = stackalloc int[4];
        var lnz = stackalloc int[4];
        for (var i = 0; i < 4; i++)
        {
            tnz[i] = topNz[i];
            lnz[i] = leftNz[i];
        }

        fixed (Vp8EncMatrix* y1 = &segment.Y1)
        {
            for (var b = 0; b < 16; b++)
            {
                var x = b & 3;
                var y = b >> 2;
                rate += QuantizeBlock(coeffs + b * 16, levels + b * 16, dq + b * 16, y1, 1, 0, tnz[x] + lnz[y], segment.Lambda16, out lasts[b]);
                dq[b * 16] = dc[b];
                tnz[x] = lnz[y] = lasts[b] >= 0 ? 1 : 0;
            }
        }

        // Distortion.
        for (var b = 0; b < 16; b++)
        {
            var off = (b >> 2) * 4 * Bps + (b & 3) * 4;
            if (lasts[b] >= 0 || dq[b * 16] != 0)
            {
                Vp8EncDsp.InverseTransformAdd(dq + b * 16, pred + off, Bps, rec + off, Bps);
            }
            else
            {
                Vp8EncDsp.Copy4x4(pred + off, Bps, rec + off, Bps);
            }
        }

        var sse = Vp8EncDsp.Sse(src, stride, rec, Bps, 16, 16);
        return (long)sse * 4096 + (long)segment.Lambda16 * rate;
    }

    /// <summary>
    /// Codes the luma as 16 subblocks, each in its best mode, reconstructing into the work buffer;
    /// returns the score, or long.MaxValue as soon as it cannot beat <paramref name="limit"/>.
    /// </summary>
    private long TryI4(byte* src, ref Vp8EncSegment segment, int* topNz, int* leftNz, byte* topModes, byte* leftModes, byte* modes, long limit)
    {
        var frame = _frame;
        var stride = frame.YStride;
        var lambda = segment.LambdaI4;
        var total = (long)segment.Lambda16 * frame.YModeCost[Vp8EncFrame.BPred];
        var tnz = stackalloc int[4];
        var lnz = stackalloc int[4];
        for (var i = 0; i < 4; i++)
        {
            tnz[i] = topNz[i];
            lnz[i] = leftNz[i];
        }

        var coeffs = _coeffs;
        var candidates = stackalloc int[10];
        var candidateCount = 10;
        fixed (Vp8EncMatrix* y1 = &segment.Y1)
        {
            for (var b = 0; b < 16; b++)
            {
                var x = b & 3;
                var y = b >> 2;
                var block = _yWork + y * 4 * Bps + x * 4;
                var srcB = src + y * 4 * stride + x * 4;
                var above = y == 0 ? topModes[x] : modes[b - 4];
                var left = x == 0 ? leftModes[y] : modes[b - 1];
                var modeCosts = frame.BModeCost.AsSpan((above * 10 + left) * 10, 10);
                Vp8EncDsp.PredictSubblock(block, _pred4);

                if (_method <= 3)
                {
                    candidateCount = Preselect(srcB, stride, modeCosts, lambda, candidates, _method <= 1 ? 1 : _method == 2 ? 2 : 4);
                }
                else
                {
                    for (var m = 0; m < 10; m++)
                    {
                        candidates[m] = m;
                    }
                }

                var best = long.MaxValue;
                var bestMode = 0;
                var bestLast = -1;
                var bestRate = 0;
                var levBest = _lev4a;
                var levTry = _lev4b;
                var dqBest = _dq4a;
                var dqTry = _dq4b;
                var recBest = _rec4a;
                var recTry = _rec4b;
                var ctx = tnz[x] + lnz[y];
                for (var c = 0; c < candidateCount; c++)
                {
                    var m = candidates[c];
                    var pred = Vp8EncDsp.Mode(_pred4, m);
                    Vp8EncDsp.ForwardTransform(srcB, stride, pred, Bps, coeffs);
                    var rate = modeCosts[m] + QuantizeBlock(coeffs, levTry, dqTry, y1, 0, 3, ctx, lambda, out var last);
                    if (last >= 0)
                    {
                        Vp8EncDsp.InverseTransformAdd(dqTry, pred, Bps, recTry, Bps);
                    }
                    else
                    {
                        Vp8EncDsp.Copy4x4(pred, Bps, recTry, Bps);
                    }

                    var sse = Vp8EncDsp.Sse4x4(srcB, stride, recTry, Bps);
                    var score = (long)sse * 4096 + (long)lambda * rate;
                    if (score < best)
                    {
                        best = score;
                        bestMode = m;
                        bestLast = last;
                        bestRate = rate;
                        var t = levBest;
                        levBest = levTry;
                        levTry = t;
                        var u = dqBest;
                        dqBest = dqTry;
                        dqTry = u;
                        var r = recBest;
                        recBest = recTry;
                        recTry = r;
                    }
                }

                // The block's own choice used the subblock λ; the comparison with 16×16 uses the macroblock λ.
                total += lambda == segment.Lambda16
                    ? best
                    : (long)Vp8EncDsp.Sse4x4(srcB, stride, recBest, Bps) * 4096 + (long)segment.Lambda16 * bestRate;
                if (total >= limit)
                {
                    return long.MaxValue;
                }

                Vp8EncDsp.Copy4x4(recBest, Bps, block, Bps);
                Unsafe.CopyBlock(_levI4 + b * 16, levBest, 16 * sizeof(short));
                modes[b] = (byte)bestMode;
                tnz[x] = lnz[y] = bestLast >= 0 ? 1 : 0;
            }
        }

        return total;
    }

    /// <summary>The <paramref name="keep"/> modes with the lowest prediction error plus mode cost.</summary>
    private int Preselect(byte* src, int stride, ReadOnlySpan<int> modeCosts, int lambda, int* candidates, int keep)
    {
        var scores = stackalloc long[10];
        for (var m = 0; m < 10; m++)
        {
            scores[m] = (long)Vp8EncDsp.Sse4x4(src, stride, Vp8EncDsp.Mode(_pred4, m), Bps) * 4096 + (long)lambda * modeCosts[m];
        }

        for (var k = 0; k < keep; k++)
        {
            var best = -1;
            for (var m = 0; m < 10; m++)
            {
                if (scores[m] != long.MaxValue && (best < 0 || scores[m] < scores[best]))
                {
                    best = m;
                }
            }

            candidates[k] = best;
            scores[best] = long.MaxValue;
        }

        return keep;
    }

    /// <summary>Codes both chroma planes in one mode; reconstruction U in rows 0-7, V in rows 8-15.</summary>
    private long TryUv(int mode, byte* srcU, byte* srcV, ref Vp8EncSegment segment, int* topNz, int* leftNz, byte* rec, short* levels)
    {
        var stride = _frame.UvStride;
        var coeffs = _coeffs;
        var dq = _dq;
        var rate = _frame.UvModeCost[mode];
        var sse = 0;
        var tnz = stackalloc int[4];
        var lnz = stackalloc int[4];
        for (var i = 0; i < 4; i++)
        {
            tnz[i] = topNz[4 + i];
            lnz[i] = leftNz[4 + i];
        }

        fixed (Vp8EncMatrix* uv = &segment.Uv)
        {
            for (var b = 0; b < 8; b++)
            {
                var plane = b >> 2;
                var x = b & 1;
                var y = (b >> 1) & 1;
                var src = (plane == 0 ? srcU : srcV) + y * 4 * stride + x * 4;
                var pred = (plane == 0 ? _predU : _predV) + mode * 8 * Bps + y * 4 * Bps + x * 4;
                var dst = rec + (plane * 8 + y * 4) * Bps + x * 4;
                Vp8EncDsp.ForwardTransform(src, stride, pred, Bps, coeffs);
                var ti = plane * 2 + x;
                var li = plane * 2 + y;
                rate += QuantizeBlock(coeffs, levels + b * 16, dq, uv, 0, 2, tnz[ti] + lnz[li], segment.LambdaUv, out var last);
                tnz[ti] = lnz[li] = last >= 0 ? 1 : 0;
                if (last >= 0)
                {
                    Vp8EncDsp.InverseTransformAdd(dq, pred, Bps, dst, Bps);
                }
                else
                {
                    Vp8EncDsp.Copy4x4(pred, Bps, dst, Bps);
                }

                sse += Vp8EncDsp.Sse4x4(src, stride, dst, Bps);
            }
        }

        return (long)sse * 4096 + (long)segment.LambdaUv * rate;
    }
}
