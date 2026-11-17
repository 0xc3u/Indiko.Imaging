using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Indiko.Imaging.Formats.Webp.Lossy;

/// <summary>Quantiser steps of one block kind, by raster coefficient position.</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct Vp8EncMatrix
{
    /// <summary>Step (the decoder's dequantisation factor).</summary>
    public fixed int Q[16];

    /// <summary>2^17 / step.</summary>
    public fixed int IQ[16];

    /// <summary>Rounding bias in 2^-17 units of a step.</summary>
    public fixed int Bias[16];

    /// <summary>The steps again, as 16-bit values for vector multiplication.</summary>
    public fixed short Q16[16];

    public void Set(int dc, int ac, int dcBias, int acBias)
    {
        for (var i = 0; i < 16; i++)
        {
            var q = i == 0 ? dc : ac;
            Q[i] = q;
            Q16[i] = (short)q;
            IQ[i] = ((1 << 17) + q / 2) / q;
            Bias[i] = i == 0 ? dcBias : acBias;
        }
    }
}

/// <summary>Quantisers, Lagrange multiplier and filter level of one segment.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct Vp8EncSegment
{
    public Vp8EncMatrix Y1;
    public Vp8EncMatrix Y2;
    public Vp8EncMatrix Uv;

    /// <summary>Quantiser index, 0 … 127.</summary>
    public int Quant;

    /// <summary>Loop-filter level, 0 … 63.</summary>
    public int FilterLevel;

    /// <summary>Lagrange multipliers (16 × bits-to-squared-error) for macroblock modes, subblock modes and chroma.</summary>
    public int Lambda16;
    public int LambdaI4;
    public int LambdaUv;
}

/// <summary>What the mode decision chose for one macroblock.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct Vp8EncMbInfo
{
    /// <summary>0 … 3 = DC, V, H, TM over 16×16; 4 = B_PRED.</summary>
    public byte YMode;
    public byte UvMode;
    public byte Segment;
    public byte Skip;

    /// <summary>Non-zero flags left for the macroblock below: 4 luma, 2 U, 2 V, then the Y2 context.</summary>
    public int NzBelow;
}

/// <summary>One VP8 key frame being encoded.</summary>
internal sealed unsafe class Vp8EncFrame
{
    public const int BPred = 4;

    public readonly int Width;
    public readonly int Height;
    public readonly int MbW;
    public readonly int MbH;
    public readonly int YStride;
    public readonly int UvStride;
    public readonly Vp8EncodeOptions Options;
    public readonly int Threads;

    // Source planes, padded to whole macroblocks.
    private readonly byte[] _yPlane;
    private readonly byte[] _uPlane;
    private readonly byte[] _vPlane;
    public readonly byte* Y;
    public readonly byte* U;
    public readonly byte* V;

    // The last reconstructed row of every macroblock row, for prediction of the row below.
    private readonly byte[] _yLines;
    private readonly byte[] _uLines;
    private readonly byte[] _vLines;
    public readonly byte* YLines;
    public readonly byte* ULines;
    public readonly byte* VLines;

    // Per-macroblock decisions, and the token bools of every macroblock row.
    public readonly Vp8EncMbInfo[] Info;
    private readonly byte[] _bModes;
    public readonly byte* BModes;
    public readonly Vp8EncTokenBuffer[] RowTokens;
    public readonly Vp8EncTokenBuffer[] RowModes;
    private readonly byte[] _segmentMap;

    public readonly Vp8EncSegment[] Segments = new Vp8EncSegment[4];
    public int SegmentCount;

    // Coefficient probabilities in force for the cost model, and the cost tables derived from them.
    public readonly byte[] Probs = new byte[1056];
    // One block: level costs after a zero, then the same with the not-end-of-block branch.
    public const int LevelTableSize = Vp8EncCosts.Contexts * (Vp8EncCosts.MaxTableLevel + 1);
    private readonly int[] _levelCosts = GC.AllocateArray<int>(2 * LevelTableSize, pinned: true);
    private readonly int[] _eobCost = GC.AllocateArray<int>(Vp8EncCosts.Contexts, pinned: true);
    public int* LevelCostPtr => (int*)Unsafe.AsPointer(ref _levelCosts[0]);
    public int* LevelCostNePtr => LevelCostPtr + LevelTableSize;
    public int* EobCostPtr => (int*)Unsafe.AsPointer(ref _eobCost[0]);

    // Mode costs: 16×16 luma (with the tree's root, index 4 = B_PRED), chroma, subblock [above][left][mode].
    public readonly int[] YModeCost = new int[5];
    public readonly int[] UvModeCost = new int[4];
    public readonly int[] BModeCost = new int[1000];

    // Statistics of the last pass.
    public readonly int[] TokenCounts = new int[1056 * 2];
    public int SkipCount;

    private int[] _progress = [];

    public Vp8EncFrame(int width, int height, in Vp8EncodeOptions options, ImagingConfiguration configuration)
    {
        Width = width;
        Height = height;
        Options = options;
        MbW = (width + 15) >> 4;
        MbH = (height + 15) >> 4;
        YStride = MbW * 16;
        UvStride = MbW * 8;
        Threads = Math.Max(1, Math.Min(configuration.MaxDegreeOfParallelism, MbH));

        _yPlane = GC.AllocateUninitializedArray<byte>(YStride * MbH * 16, pinned: true);
        _uPlane = GC.AllocateUninitializedArray<byte>(UvStride * MbH * 8, pinned: true);
        _vPlane = GC.AllocateUninitializedArray<byte>(UvStride * MbH * 8, pinned: true);
        Y = (byte*)Unsafe.AsPointer(ref _yPlane[0]);
        U = (byte*)Unsafe.AsPointer(ref _uPlane[0]);
        V = (byte*)Unsafe.AsPointer(ref _vPlane[0]);

        _yLines = GC.AllocateUninitializedArray<byte>(YStride * MbH, pinned: true);
        _uLines = GC.AllocateUninitializedArray<byte>(UvStride * MbH, pinned: true);
        _vLines = GC.AllocateUninitializedArray<byte>(UvStride * MbH, pinned: true);
        YLines = (byte*)Unsafe.AsPointer(ref _yLines[0]);
        ULines = (byte*)Unsafe.AsPointer(ref _uLines[0]);
        VLines = (byte*)Unsafe.AsPointer(ref _vLines[0]);

        var count = MbW * MbH;
        Info = new Vp8EncMbInfo[count];
        _bModes = GC.AllocateUninitializedArray<byte>(count * 16, pinned: true);
        BModes = (byte*)Unsafe.AsPointer(ref _bModes[0]);
        RowTokens = new Vp8EncTokenBuffer[MbH];
        RowModes = new Vp8EncTokenBuffer[MbH];
        for (var i = 0; i < MbH; i++)
        {
            RowTokens[i] = new Vp8EncTokenBuffer();
            RowModes[i] = new Vp8EncTokenBuffer();
        }
        _segmentMap = new byte[count];
    }

    /// <summary>Optional full reconstruction (tests): luma then chroma planes, padded like the source.</summary>
    public byte[]? Reconstruction { get; set; }

    public byte SegmentOf(int mb) => _segmentMap[mb];

    /// <summary>Converts RGBA rows to Y′CbCr 4:2:0 (BT.601, limited range), padding by edge replication.</summary>
    public void Import(ReadOnlySpan<byte> rgba, int stride, ImagingConfiguration configuration)
    {
        fixed (byte* src = rgba)
        {
            var source = src;
            var rowPairs = (Height + 1) >> 1;
            Parallel.For(0, rowPairs, new ParallelOptions { MaxDegreeOfParallelism = configuration.MaxDegreeOfParallelism }, pair =>
                Vp8EncYuv.ConvertRowPair(source, stride, Width, Height, pair, this));
        }

        // Pad: columns, then rows.
        var padW = MbW * 16;
        var padH = MbH * 16;
        for (var y = 0; y < Height; y++)
        {
            var row = Y + y * YStride;
            new Span<byte>(row + Width, padW - Width).Fill(row[Width - 1]);
        }

        for (var y = Height; y < padH; y++)
        {
            Buffer.MemoryCopy(Y + (Height - 1) * YStride, Y + y * YStride, YStride, YStride);
        }

        var cw = (Width + 1) >> 1;
        var ch = (Height + 1) >> 1;
        foreach (var plane in new[] { (IntPtr)U, (IntPtr)V })
        {
            var p = (byte*)plane;
            for (var y = 0; y < ch; y++)
            {
                var row = p + y * UvStride;
                new Span<byte>(row + cw, UvStride - cw).Fill(row[cw - 1]);
            }

            for (var y = ch; y < MbH * 8; y++)
            {
                Buffer.MemoryCopy(p + (ch - 1) * UvStride, p + y * UvStride, UvStride, UvStride);
            }
        }
    }

    /// <summary>Runs analysis, the mode-decision passes and writes the bitstream.</summary>
    public byte[] Encode()
    {
        Vp8EncAnalysis.Segment(this, _segmentMap);
        Vp8EncModes.InitCosts(this);

        Vp8Tables.DefaultCoefficientProbabilities.CopyTo(Probs);
        var passes = Options.EntropyPasses;
        var allowI4 = true;
        for (var attempt = 0; ; attempt++)
        {
            for (var pass = 0; pass < passes; pass++)
            {
                if (pass > 0)
                {
                    Vp8EncBitstream.ChooseProbabilities(TokenCounts, Probs);
                    // The cost model moves halfway from the defaults to the measured
                    // probabilities: taken whole, rare tokens look so expensive that the next
                    // pass avoids them further, which costs more distortion than it saves.
                    var defaults = Vp8Tables.DefaultCoefficientProbabilities;
                    for (var i = 0; i < Probs.Length; i++)
                    {
                        Probs[i] = (byte)((Probs[i] + defaults[i] + 1) >> 1);
                    }
                }

                Vp8EncCosts.BuildLevelCosts(Probs, _levelCosts.AsSpan(0, LevelTableSize), _levelCosts.AsSpan(LevelTableSize), _eobCost);
                RunPass(allowI4);
            }

            var bytes = Vp8EncBitstream.Write(this);
            if (bytes is not null)
            {
                return bytes;
            }

            if (!allowI4)
            {
                throw new InvalidOperationException("The image is too large for one VP8 frame: its mode partition exceeds 512 KiB.");
            }

            // The first partition is limited to 2^19 bytes; subblock modes are what fills it.
            allowI4 = false;
            passes = 1;
            Vp8Tables.DefaultCoefficientProbabilities.CopyTo(Probs);
        }
    }

    private void RunPass(bool allowI4)
    {
        Array.Clear(TokenCounts);
        SkipCount = 0;
        _progress = new int[MbH];
        var nextRow = -1;
        var workers = Threads;
        var coders = new Vp8EncMbCoder[workers];
        for (var i = 0; i < workers; i++)
        {
            coders[i] = new Vp8EncMbCoder(this, allowI4);
        }

        void Work(int w)
        {
            var coder = coders[w];
            int row;
            while ((row = Interlocked.Increment(ref nextRow)) < MbH)
            {
                coder.StartRow(row);
                for (var x = 0; x < MbW; x++)
                {
                    if (row > 0)
                    {
                        var need = Math.Min(x + 2, MbW);
                        if (Volatile.Read(ref _progress[row - 1]) < need)
                        {
                            var spin = new SpinWait();
                            while (Volatile.Read(ref _progress[row - 1]) < need)
                            {
                                spin.SpinOnce(-1);
                            }
                        }
                    }

                    coder.Encode(x, row, _segmentMap[row * MbW + x]);
                    Volatile.Write(ref _progress[row], x + 1);
                }
            }
        }

        if (workers == 1)
        {
            Work(0);
        }
        else
        {
            Parallel.For(0, workers, new ParallelOptions { MaxDegreeOfParallelism = workers }, Work);
        }

        foreach (var coder in coders)
        {
            coder.MergeStatistics(TokenCounts, ref SkipCount);
        }
    }
}
