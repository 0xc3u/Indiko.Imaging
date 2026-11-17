using System.Runtime.CompilerServices;

namespace Indiko.Imaging.Formats.Webp.Lossless;

/// <summary>
/// Constants and pixel arithmetic of the WebP lossless bitstream (RFC 9649, section 3), shared by
/// the decoder and the encoder.
/// </summary>
internal static class Vp8LCommon
{
    public const byte Signature = 0x2F;
    public const int HeaderSize = 5;
    public const int MaxDimension = 1 << 14;

    public const int TransformPredictor = 0;
    public const int TransformCrossColor = 1;
    public const int TransformSubtractGreen = 2;
    public const int TransformColorIndexing = 3;

    public const int LiteralCount = 256;
    public const int LengthPrefixCount = 24;
    public const int DistancePrefixCount = 40;
    public const int CodeLengthCodes = 19;
    public const int MaxCodeLength = 15;
    public const int MaxCacheBits = 11;
    public const int MaxCopyLength = 4096;
    public const int DistanceMapSize = 120;

    /// <summary>The order in which the code-length code's lengths are transmitted.</summary>
    public static ReadOnlySpan<byte> CodeLengthOrder => [17, 18, 0, 1, 2, 3, 4, 5, 16, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15];

    /// <summary>
    /// The 120 short distance codes as (dx, dy) pairs, in code order: the mapped distance is
    /// dx + dy * width, where a positive dx points left.
    /// </summary>
    public static ReadOnlySpan<sbyte> DistanceMap =>
    [
        0, 1, 1, 0, 1, 1, -1, 1, 0, 2, 2, 0, 1, 2, -1, 2, 2, 1, -2, 1,
        2, 2, -2, 2, 0, 3, 3, 0, 1, 3, -1, 3, 3, 1, -3, 1, 2, 3, -2, 3,
        3, 2, -3, 2, 0, 4, 4, 0, 1, 4, -1, 4, 4, 1, -4, 1, 3, 3, -3, 3,
        2, 4, -2, 4, 4, 2, -4, 2, 0, 5, 3, 4, -3, 4, 4, 3, -4, 3, 5, 0,
        1, 5, -1, 5, 5, 1, -5, 1, 2, 5, -2, 5, 5, 2, -5, 2, 4, 4, -4, 4,
        3, 5, -3, 5, 5, 3, -5, 3, 0, 6, 6, 0, 1, 6, -1, 6, 6, 1, -6, 1,
        2, 6, -2, 6, 6, 2, -6, 2, 4, 5, -4, 5, 5, 4, -5, 4, 3, 6, -3, 6,
        6, 3, -6, 3, 0, 7, 7, 0, 1, 7, -1, 7, 5, 5, -5, 5, 7, 1, -7, 1,
        4, 6, -4, 6, 6, 4, -6, 4, 2, 7, -2, 7, 7, 2, -7, 2, 3, 7, -3, 7,
        7, 3, -7, 3, 5, 6, -5, 6, 6, 5, -6, 5, 8, 0, 4, 7, -4, 7, 7, 4,
        -7, 4, 8, 1, 8, 2, 6, 6, -6, 6, 8, 3, 5, 7, -5, 7, 7, 5, -7, 5,
        8, 4, 6, 7, -6, 7, 7, 6, -7, 6, 8, 5, 7, 7, -7, 7, 8, 6, 8, 7,
    ];

    /// <summary>Maps a distance code (1-based) to a distance in pixels, for an image of the given width.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int PlaneCodeToDistance(int width, int planeCode)
    {
        if (planeCode > DistanceMapSize)
        {
            return planeCode - DistanceMapSize;
        }

        var map = DistanceMap;
        var distance = map[2 * planeCode - 1] * width + map[2 * planeCode - 2];
        return distance >= 1 ? distance : 1;
    }

    /// <summary>The prefix symbol and the extra bits of a length or distance value (1-based).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int PrefixEncode(int value, out int extraBitCount, out int extraBits)
    {
        if (value <= 4)
        {
            extraBitCount = 0;
            extraBits = 0;
            return value - 1;
        }

        var d = value - 1;
        var highest = 31 - System.Numerics.BitOperations.LeadingZeroCount((uint)d);
        var second = (d >> (highest - 1)) & 1;
        extraBitCount = highest - 1;
        extraBits = d & ((1 << extraBitCount) - 1);
        return 2 * highest + second;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int DivRoundUp(int value, int bits) => (value + (1 << bits) - 1) >> bits;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint AddPixels(uint a, uint b) =>
        (((a & 0xFF00FF00u) + (b & 0xFF00FF00u)) & 0xFF00FF00u) | (((a & 0x00FF00FFu) + (b & 0x00FF00FFu)) & 0x00FF00FFu);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint SubPixels(uint a, uint b) =>
        (((a | 0x00FF00FFu) - (b & 0xFF00FF00u)) & 0xFF00FF00u) | (((a | 0xFF00FF00u) - (b & 0x00FF00FFu)) & 0x00FF00FFu);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint Average2(uint a, uint b) => (((a ^ b) & 0xFEFEFEFEu) >> 1) + (a & b);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint Select(uint left, uint top, uint topLeft)
    {
        // Distance of the gradient estimate L + T - TL to L is |T - TL|, to T is |L - TL|.
        var toLeft = Sad(top, topLeft);
        var toTop = Sad(left, topLeft);
        return toLeft < toTop ? left : top;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Sad(uint a, uint b) =>
        Math.Abs((int)(a >> 24) - (int)(b >> 24))
        + Math.Abs((int)((a >> 16) & 0xFF) - (int)((b >> 16) & 0xFF))
        + Math.Abs((int)((a >> 8) & 0xFF) - (int)((b >> 8) & 0xFF))
        + Math.Abs((int)(a & 0xFF) - (int)(b & 0xFF));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Clamp255(int v) => (uint)v <= 255 ? (uint)v : v < 0 ? 0u : 255u;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint ClampAddSubtractFull(uint a, uint b, uint c) =>
        (Clamp255((int)(a >> 24) + (int)(b >> 24) - (int)(c >> 24)) << 24)
        | (Clamp255((int)((a >> 16) & 0xFF) + (int)((b >> 16) & 0xFF) - (int)((c >> 16) & 0xFF)) << 16)
        | (Clamp255((int)((a >> 8) & 0xFF) + (int)((b >> 8) & 0xFF) - (int)((c >> 8) & 0xFF)) << 8)
        | Clamp255((int)(a & 0xFF) + (int)(b & 0xFF) - (int)(c & 0xFF));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint HalfChannel(int a, int b) => Clamp255(a + (a - b) / 2);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint ClampAddSubtractHalf(uint a, uint b) =>
        (HalfChannel((int)(a >> 24), (int)(b >> 24)) << 24)
        | (HalfChannel((int)((a >> 16) & 0xFF), (int)((b >> 16) & 0xFF)) << 16)
        | (HalfChannel((int)((a >> 8) & 0xFF), (int)((b >> 8) & 0xFF)) << 8)
        | HalfChannel((int)(a & 0xFF), (int)(b & 0xFF));

    /// <summary>The prediction of a predictor mode; modes 14 and 15 predict like mode 0.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint Predict(int mode, uint left, uint top, uint topRight, uint topLeft) => mode switch
    {
        1 => left,
        2 => top,
        3 => topRight,
        4 => topLeft,
        5 => Average2(Average2(left, topRight), top),
        6 => Average2(left, topLeft),
        7 => Average2(left, top),
        8 => Average2(topLeft, top),
        9 => Average2(top, topRight),
        10 => Average2(Average2(left, topLeft), Average2(top, topRight)),
        11 => Select(left, top, topLeft),
        12 => ClampAddSubtractFull(left, top, topLeft),
        13 => ClampAddSubtractHalf(Average2(left, top), topLeft),
        _ => 0xFF000000u,
    };

    /// <summary>The cross-colour delta: signed 3.5 fixed-point product of two signed bytes.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int ColorTransformDelta(sbyte t, sbyte c) => (t * c) >> 5;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int CacheHash(uint argb, int bits) => (int)((argb * 0x1E35A7BDu) >> (32 - bits));
}
