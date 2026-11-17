// The mode trees and their probabilities follow RFC 6386 "VP8 Data Format and Decoding Guide"
// (IETF, 2011), section 11, and modemv_data.h of its reference decoder (section 20). Copyright (c)
// 2010, 2011, Google Inc.; the code components of the RFC are under the Revised BSD licence (IETF
// Trust). See NOTICE.

namespace Indiko.Imaging.Formats.Webp.Lossy;

/// <summary>The prediction-mode trees of RFC 6386, section 11, for key frames: coding and costs.</summary>
internal static class Vp8EncModes
{
    /// <summary>The subblock mode a 16×16 mode implies for its neighbours' contexts (RFC 6386, 11.3): DC, V, H, TM → B_DC, B_VE, B_HE, B_TM.</summary>
    public static ReadOnlySpan<byte> ImpliedBMode => [0, 2, 3, 1];

    // Subblock mode tree (RFC 6386, 11.2): for each mode, its path as (probability index, bit) pairs.
    private static readonly (int Node, int Bit)[][] BModePaths =
    [
        [(0, 0)],                                                          // B_DC_PRED
        [(0, 1), (1, 0)],                                                  // B_TM_PRED
        [(0, 1), (1, 1), (2, 0)],                                          // B_VE_PRED
        [(0, 1), (1, 1), (2, 1), (3, 0), (4, 0)],                          // B_HE_PRED
        [(0, 1), (1, 1), (2, 1), (3, 1), (6, 0)],                          // B_LD_PRED
        [(0, 1), (1, 1), (2, 1), (3, 0), (4, 1), (5, 0)],                  // B_RD_PRED
        [(0, 1), (1, 1), (2, 1), (3, 0), (4, 1), (5, 1)],                  // B_VR_PRED
        [(0, 1), (1, 1), (2, 1), (3, 1), (6, 1), (7, 0)],                  // B_VL_PRED
        [(0, 1), (1, 1), (2, 1), (3, 1), (6, 1), (7, 1), (8, 0)],          // B_HD_PRED
        [(0, 1), (1, 1), (2, 1), (3, 1), (6, 1), (7, 1), (8, 1)],          // B_HU_PRED
    ];

    // Key-frame 16×16 luma tree: B_PRED = 0; DC = 100, V = 101, H = 110, TM = 111.
    private static readonly (int Node, int Bit)[][] YModePaths =
    [
        [(0, 1), (1, 0), (2, 0)],
        [(0, 1), (1, 0), (2, 1)],
        [(0, 1), (1, 1), (3, 0)],
        [(0, 1), (1, 1), (3, 1)],
        [(0, 0)],
    ];

    // Chroma tree: DC = 0, V = 10, H = 110, TM = 111.
    private static readonly (int Node, int Bit)[][] UvModePaths =
    [
        [(0, 0)],
        [(0, 1), (1, 0)],
        [(0, 1), (1, 1), (2, 0)],
        [(0, 1), (1, 1), (2, 1)],
    ];

    public static void InitCosts(Vp8EncFrame frame)
    {
        for (var m = 0; m < 5; m++)
        {
            frame.YModeCost[m] = PathCost(YModePaths[m], Vp8Tables.KeyFrameYModeProbabilities);
        }

        for (var m = 0; m < 4; m++)
        {
            frame.UvModeCost[m] = PathCost(UvModePaths[m], Vp8Tables.KeyFrameUvModeProbabilities);
        }

        for (var ctx = 0; ctx < 100; ctx++)
        {
            var probs = Vp8Tables.KeyFrameSubblockModeProbabilities.Slice(ctx * 9, 9);
            for (var m = 0; m < 10; m++)
            {
                frame.BModeCost[ctx * 10 + m] = PathCost(BModePaths[m], probs);
            }
        }
    }

    /// <summary>Late-bound probability indices in recorded mode bools: the skip flag, then the three segment-tree nodes.</summary>
    public const int SkipProbIndex = 1056;

    /// <inheritdoc cref="SkipProbIndex"/>
    public const int SegmentProbIndex = 1057;

    public static void RecordYMode(Vp8EncTokenBuffer buffer, int mode) => Record(buffer, YModePaths[mode], Vp8Tables.KeyFrameYModeProbabilities);

    public static void RecordUvMode(Vp8EncTokenBuffer buffer, int mode) => Record(buffer, UvModePaths[mode], Vp8Tables.KeyFrameUvModeProbabilities);

    public static void RecordBMode(Vp8EncTokenBuffer buffer, int above, int left, int mode) =>
        Record(buffer, BModePaths[mode], Vp8Tables.KeyFrameSubblockModeProbabilities.Slice((above * 10 + left) * 9, 9));

    private static int PathCost((int Node, int Bit)[] path, ReadOnlySpan<byte> probs)
    {
        var cost = 0;
        foreach (var (node, bit) in path)
        {
            cost += Vp8EncCosts.BitCost(bit, probs[node]);
        }

        return cost;
    }

    private static void Record(Vp8EncTokenBuffer buffer, (int Node, int Bit)[] path, ReadOnlySpan<byte> probs)
    {
        foreach (var (node, bit) in path)
        {
            buffer.Add((bit << 15) | 0x4000 | probs[node]);
        }
    }
}
