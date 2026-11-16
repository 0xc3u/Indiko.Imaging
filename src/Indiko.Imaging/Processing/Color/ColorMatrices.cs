namespace Indiko.Imaging.Processing;

/// <summary>A form of colour-vision deficiency to simulate.</summary>
public enum ColorBlindness
{
    /// <summary>No long-wavelength (red) cones. Severity 1.</summary>
    Protanopia,

    /// <summary>Shifted long-wavelength (red) cones. Severity 0.6.</summary>
    Protanomaly,

    /// <summary>No medium-wavelength (green) cones. Severity 1.</summary>
    Deuteranopia,

    /// <summary>Shifted medium-wavelength (green) cones. Severity 0.6.</summary>
    Deuteranomaly,

    /// <summary>No short-wavelength (blue) cones. Severity 1.</summary>
    Tritanopia,

    /// <summary>Shifted short-wavelength (blue) cones. Severity 0.6.</summary>
    Tritanomaly,

    /// <summary>No colour vision: BT.709 luma only.</summary>
    Achromatopsia,

    /// <summary>Weak colour vision: 60 % of the way from the original towards BT.709 luma.</summary>
    Achromatomaly,
}

/// <summary>
/// Colour matrices: the W3C Filter Effects definitions, a few looks, and colour-vision-deficiency
/// simulation. Every matrix here works on straight (non-premultiplied) encoded values and leaves
/// alpha alone, except <see cref="Opacity"/>.
/// </summary>
public static class ColorMatrices
{
    // BT.709 luma, the weights the W3C Filter Effects matrices are built on (rounded there to 0.213, 0.715, 0.072).
    internal const float LumaR = 0.2126f;
    internal const float LumaG = 0.7152f;
    internal const float LumaB = 0.0722f;

    /// <summary>
    /// The W3C Filter Effects <c>saturate</c> matrix: 1 unchanged, 0 grey, above 1 more saturated.
    /// </summary>
    public static ColorMatrix Saturate(float amount)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(amount);
        var s = amount;
        return Rgb(
            0.213f + 0.787f * s, 0.715f - 0.715f * s, 0.072f - 0.072f * s,
            0.213f - 0.213f * s, 0.715f + 0.285f * s, 0.072f - 0.072f * s,
            0.213f - 0.213f * s, 0.715f - 0.715f * s, 0.072f + 0.928f * s);
    }

    /// <summary>The W3C Filter Effects <c>hueRotate</c> matrix, by <paramref name="degrees"/>.</summary>
    public static ColorMatrix HueRotate(float degrees)
    {
        var radians = degrees * (Math.PI / 180);
        var c = (float)Math.Cos(radians);
        var s = (float)Math.Sin(radians);
        return Rgb(
            0.213f + c * 0.787f - s * 0.213f, 0.715f - c * 0.715f - s * 0.715f, 0.072f - c * 0.072f + s * 0.928f,
            0.213f - c * 0.213f + s * 0.143f, 0.715f + c * 0.285f + s * 0.140f, 0.072f - c * 0.072f - s * 0.283f,
            0.213f - c * 0.213f - s * 0.787f, 0.715f - c * 0.715f + s * 0.715f, 0.072f + c * 0.928f + s * 0.072f);
    }

    /// <summary>
    /// The W3C Filter Effects <c>sepia</c> matrix: <paramref name="amount"/> 1 is full sepia, 0 unchanged.
    /// Amounts outside 0..1 are clamped.
    /// </summary>
    public static ColorMatrix Sepia(float amount = 1)
    {
        var k = 1 - Clamp01(amount);
        return Rgb(
            0.393f + 0.607f * k, 0.769f - 0.769f * k, 0.189f - 0.189f * k,
            0.349f - 0.349f * k, 0.686f + 0.314f * k, 0.168f - 0.168f * k,
            0.272f - 0.272f * k, 0.534f - 0.534f * k, 0.131f + 0.869f * k);
    }

    /// <summary>
    /// The W3C Filter Effects <c>opacity</c>: alpha multiplied by <paramref name="amount"/> (clamped to 0..1).
    /// </summary>
    public static ColorMatrix Opacity(float amount) =>
        ColorMatrix.Identity with { M44 = Clamp01(amount) };

    /// <summary>
    /// Black and white: BT.709 luma with contrast 1.4 about mid-grey, for a crisper print than plain
    /// greyscale. Grey stays grey; black and white clip.
    /// </summary>
    public static ColorMatrix BlackWhite { get; } = ColorMatrix.Then(
        Rgb(LumaR, LumaG, LumaB, LumaR, LumaG, LumaB, LumaR, LumaG, LumaB),
        Contrast(1.4f));

    /// <summary>
    /// A Kodachrome-like look, our own approximation: saturation 1.25, contrast 1.1 and a warm
    /// balance (red gain 1.06, blue gain 0.9, a slight lift in red and green).
    /// </summary>
    public static ColorMatrix Kodachrome { get; } = Chain(
        Saturate(1.25f),
        Contrast(1.1f),
        Balance(1.06f, 1.0f, 0.9f, 0.01f, 0.005f, 0f));

    /// <summary>
    /// A lomograph-like look, our own approximation: saturation 1.4, contrast 1.3, and a
    /// yellow-green cast from lifted green and lowered blue.
    /// </summary>
    public static ColorMatrix Lomograph { get; } = Chain(
        Saturate(1.4f),
        Contrast(1.3f),
        Balance(1.0f, 1.04f, 0.86f, 0f, 0.02f, 0f));

    /// <summary>
    /// A Polaroid-like look, our own approximation of a faded instant print: saturation 0.85,
    /// contrast 0.85 (lifted blacks, softened whites), warm highlights and a cool lift in the shadows.
    /// </summary>
    public static ColorMatrix Polaroid { get; } = Chain(
        Saturate(0.85f),
        Contrast(0.85f),
        Balance(1.06f, 1.0f, 0.9f, 0.01f, 0.02f, 0.06f));

    /// <summary>
    /// A colour-vision-deficiency simulation.
    /// </summary>
    /// <remarks>
    /// The dichromacies and anomalous trichromacies use the matrices published by G. M. Machado,
    /// M. M. Oliveira and L. A. F. Fernandes, "A Physiologically-based Model for Simulation of Color
    /// Vision Deficiency", IEEE Transactions on Visualization and Computer Graphics 15(6), 2009:
    /// severity 1.0 for the -opias and severity 0.6 for the -omalies. Achromatopsia is BT.709 luma;
    /// achromatomaly is 60 % of the way to it. The model is defined on linear RGB; like the other
    /// matrices here the simulation is applied to encoded values, which is the usual practice for
    /// previews and keeps grey exactly grey (every row sums to 1).
    /// </remarks>
    public static ColorMatrix ColorVisionDeficiency(ColorBlindness mode) => mode switch
    {
        ColorBlindness.Protanopia => Rgb(
            0.152286f, 1.052583f, -0.204868f,
            0.114503f, 0.786281f, 0.099216f,
            -0.003882f, -0.048116f, 1.051998f),
        ColorBlindness.Protanomaly => Rgb(
            0.385450f, 0.769005f, -0.154455f,
            0.100526f, 0.829802f, 0.069673f,
            -0.007442f, -0.022190f, 1.029632f),
        ColorBlindness.Deuteranopia => Rgb(
            0.367322f, 0.860646f, -0.227968f,
            0.280085f, 0.672501f, 0.047413f,
            -0.011820f, 0.042940f, 0.968881f),
        ColorBlindness.Deuteranomaly => Rgb(
            0.547494f, 0.607765f, -0.155259f,
            0.181692f, 0.781742f, 0.036566f,
            -0.010410f, 0.027275f, 0.983136f),
        ColorBlindness.Tritanopia => Rgb(
            1.255528f, -0.076749f, -0.178779f,
            -0.078411f, 0.930809f, 0.147602f,
            0.004733f, 0.691367f, 0.303900f),
        ColorBlindness.Tritanomaly => Rgb(
            1.104996f, -0.046633f, -0.058363f,
            -0.032137f, 0.971635f, 0.060503f,
            0.001336f, 0.317922f, 0.680742f),
        ColorBlindness.Achromatopsia => Luma(1),
        ColorBlindness.Achromatomaly => Luma(0.6f),
        _ => throw new ArgumentOutOfRangeException(nameof(mode)),
    };

    /// <summary>Contrast about mid-grey as a matrix: <c>(v - 0.5) × c + 0.5</c>, without clamping.</summary>
    internal static ColorMatrix Contrast(float c)
    {
        var o = 0.5f * (1 - c);
        return new ColorMatrix(
            c, 0, 0, 0,
            0, c, 0, 0,
            0, 0, c, 0,
            0, 0, 0, 1,
            o, o, o, 0);
    }

    /// <summary>Per-channel gain then offset.</summary>
    internal static ColorMatrix Balance(float gainR, float gainG, float gainB, float offsetR, float offsetG, float offsetB) => new(
        gainR, 0, 0, 0,
        0, gainG, 0, 0,
        0, 0, gainB, 0,
        0, 0, 0, 1,
        offsetR, offsetG, offsetB, 0);

    /// <summary>The steps in order, multiplied into one matrix.</summary>
    internal static ColorMatrix Chain(params ReadOnlySpan<ColorMatrix> steps)
    {
        var m = ColorMatrix.Identity;
        foreach (var step in steps)
        {
            m = ColorMatrix.Then(m, step);
        }

        return m;
    }

    /// <summary>A 3×3 colour matrix; alpha passes through.</summary>
    internal static ColorMatrix Rgb(
        float m11, float m12, float m13,
        float m21, float m22, float m23,
        float m31, float m32, float m33) => new(
        m11, m12, m13, 0,
        m21, m22, m23, 0,
        m31, m32, m33, 0,
        0, 0, 0, 1,
        0, 0, 0, 0);

    /// <summary>BT.709 greyscale with an amount, as the W3C <c>grayscale</c> function defines it.</summary>
    internal static ColorMatrix Luma(float amount)
    {
        var k = 1 - Clamp01(amount);
        return Rgb(
            LumaR + (1 - LumaR) * k, LumaG - LumaG * k, LumaB - LumaB * k,
            LumaR - LumaR * k, LumaG + (1 - LumaG) * k, LumaB - LumaB * k,
            LumaR - LumaR * k, LumaG - LumaG * k, LumaB + (1 - LumaB) * k);
    }

    internal static float Clamp01(float v) => v < 0 ? 0 : v > 1 ? 1 : v;
}
