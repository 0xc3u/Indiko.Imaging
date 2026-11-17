namespace Indiko.Imaging.ColorSpaces;

/// <summary>The quantisation range of Y′CbCr.</summary>
public enum YCbCrRange
{
    /// <summary>Full range: Y′ 0..255 and chroma 128 ± 127.5, as JFIF uses it.</summary>
    Full,

    /// <summary>Limited ("video") range: Y′ 16..235 and chroma 16..240.</summary>
    Limited,
}

/// <summary>
/// The luma coefficients of a Y′CbCr matrix: <c>Y′ = Kr R′ + (1 − Kr − Kb) G′ + Kb B′</c>,
/// <c>Cb = (B′ − Y′) / (2(1 − Kb))</c>, <c>Cr = (R′ − Y′) / (2(1 − Kr))</c> (ITU-T H.273, 8.3).
/// </summary>
/// <param name="Kr">The red coefficient.</param>
/// <param name="Kb">The blue coefficient.</param>
public sealed record YCbCrMatrix(double Kr, double Kb)
{
    /// <summary>ITU-R BT.601 (also JFIF): Kr = 0.299, Kb = 0.114.</summary>
    public static YCbCrMatrix Bt601 { get; } = new(0.299, 0.114);

    /// <summary>ITU-R BT.709: Kr = 0.2126, Kb = 0.0722.</summary>
    public static YCbCrMatrix Bt709 { get; } = new(0.2126, 0.0722);

    /// <summary>ITU-R BT.2020 non-constant luminance: Kr = 0.2627, Kb = 0.0593.</summary>
    public static YCbCrMatrix Bt2020 { get; } = new(0.2627, 0.0593);

    /// <summary>United States FCC Title 47: Kr = 0.30, Kb = 0.11.</summary>
    public static YCbCrMatrix Fcc { get; } = new(0.30, 0.11);

    /// <summary>SMPTE 240M: Kr = 0.212, Kb = 0.087.</summary>
    public static YCbCrMatrix Smpte240M { get; } = new(0.212, 0.087);

    /// <summary>The green coefficient, <c>1 − Kr − Kb</c>.</summary>
    public double Kg => 1 - Kr - Kb;
}
