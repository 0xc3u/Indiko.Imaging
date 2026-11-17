namespace Indiko.Imaging.ColorSpaces;

/// <summary>
/// The sRGB transfer function (IEC 61966-2-1), scalar: the one definition the companding, the
/// ICC engine, resizing in linear light and the TIFF colour decoders share. Below zero both
/// directions continue the linear segment, so the pair stays an exact inverse.
/// </summary>
internal static class SrgbTransfer
{
    /// <summary>Encoded to linear.</summary>
    public static double ToLinear(double v) => v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);

    /// <summary>Linear to encoded.</summary>
    public static double FromLinear(double v) => v <= 0.0031308 ? v * 12.92 : 1.055 * Math.Pow(v, 1 / 2.4) - 0.055;

    /// <summary>Linear to encoded, in single precision.</summary>
    public static float FromLinear(float v) => v <= 0.0031308f ? 12.92f * v : 1.055f * MathF.Pow(v, 1 / 2.4f) - 0.055f;
}
