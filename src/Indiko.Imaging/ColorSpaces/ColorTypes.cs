namespace Indiko.Imaging.ColorSpaces;

/// <summary>
/// A colour value that <see cref="ColorSpaceConverter"/> can convert from and to. Implemented by the
/// colour types of this namespace only.
/// </summary>
public interface IColorValue
{
}

/// <summary>
/// RGB in a working space: companded (encoded) values, nominally 0..1. Values outside that range are
/// kept, so a colour outside the gamut of one space survives a trip through another.
/// </summary>
/// <param name="R">Red, encoded.</param>
/// <param name="G">Green, encoded.</param>
/// <param name="B">Blue, encoded.</param>
/// <param name="WorkingSpace">The working space.</param>
public readonly record struct Rgb(float R, float G, float B, RgbWorkingSpace WorkingSpace) : IColorValue
{
    /// <summary>An sRGB colour.</summary>
    public Rgb(float r, float g, float b)
        : this(r, g, b, RgbWorkingSpace.Srgb)
    {
    }

    /// <summary>The working space; sRGB for a default value.</summary>
    public RgbWorkingSpace WorkingSpace { get => field ?? RgbWorkingSpace.Srgb; init => field = value; } = WorkingSpace;
}

/// <summary>CIE 1931 XYZ tristimulus values, scaled so that the reference white has Y = 1.</summary>
/// <param name="X">X.</param>
/// <param name="Y">Y, the luminance.</param>
/// <param name="Z">Z.</param>
public readonly record struct CieXyz(float X, float Y, float Z) : IColorValue;

/// <summary>CIE xyY: chromaticity coordinates and luminance (CIE 15:2004, 7.3).</summary>
/// <param name="ChromaticityX">The chromaticity coordinate x = X / (X + Y + Z).</param>
/// <param name="ChromaticityY">The chromaticity coordinate y = Y / (X + Y + Z).</param>
/// <param name="Luminance">The luminance Y.</param>
public readonly record struct CieXyy(float ChromaticityX, float ChromaticityY, float Luminance) : IColorValue;

/// <summary>CIE 1976 L*a*b* (CIE 15:2004, 8.2.1), relative to a reference white.</summary>
/// <param name="L">Lightness L*, 0..100.</param>
/// <param name="A">a*, green (negative) to red (positive).</param>
/// <param name="B">b*, blue (negative) to yellow (positive).</param>
/// <param name="WhitePoint">The reference white; a zero white means <see cref="Illuminants.D65"/>.</param>
public readonly record struct CieLab(float L, float A, float B, CieXyz WhitePoint) : IColorValue
{
    /// <summary>A Lab colour relative to <see cref="Illuminants.D65"/>.</summary>
    public CieLab(float l, float a, float b)
        : this(l, a, b, Illuminants.D65)
    {
    }
}

/// <summary>CIE 1976 LCh(ab): L*a*b* in polar form (CIE 15:2004, 8.2.1).</summary>
/// <param name="L">Lightness L*, 0..100.</param>
/// <param name="C">Chroma C*ab.</param>
/// <param name="H">Hue angle h_ab in degrees, 0..360.</param>
/// <param name="WhitePoint">The reference white; a zero white means <see cref="Illuminants.D65"/>.</param>
public readonly record struct CieLch(float L, float C, float H, CieXyz WhitePoint) : IColorValue
{
    /// <summary>An LCh colour relative to <see cref="Illuminants.D65"/>.</summary>
    public CieLch(float l, float c, float h)
        : this(l, c, h, Illuminants.D65)
    {
    }
}

/// <summary>CIE 1976 L*u*v* (CIE 15:2004, 8.2.2), relative to a reference white.</summary>
/// <param name="L">Lightness L*, 0..100.</param>
/// <param name="U">u*.</param>
/// <param name="V">v*.</param>
/// <param name="WhitePoint">The reference white; a zero white means <see cref="Illuminants.D65"/>.</param>
public readonly record struct CieLuv(float L, float U, float V, CieXyz WhitePoint) : IColorValue
{
    /// <summary>A Luv colour relative to <see cref="Illuminants.D65"/>.</summary>
    public CieLuv(float l, float u, float v)
        : this(l, u, v, Illuminants.D65)
    {
    }
}

/// <summary>CIE 1976 LCh(uv): L*u*v* in polar form (CIE 15:2004, 8.2.2).</summary>
/// <param name="L">Lightness L*, 0..100.</param>
/// <param name="C">Chroma C*uv.</param>
/// <param name="H">Hue angle h_uv in degrees, 0..360.</param>
/// <param name="WhitePoint">The reference white; a zero white means <see cref="Illuminants.D65"/>.</param>
public readonly record struct CieLchuv(float L, float C, float H, CieXyz WhitePoint) : IColorValue
{
    /// <summary>An LCh(uv) colour relative to <see cref="Illuminants.D65"/>.</summary>
    public CieLchuv(float l, float c, float h)
        : this(l, c, h, Illuminants.D65)
    {
    }
}

/// <summary>
/// Hunter L, a, b (Hunter 1958), relative to a reference white:
/// <c>L = 100 √(Y/Yn)</c>, <c>a = Ka (X/Xn − Y/Yn) / √(Y/Yn)</c>, <c>b = Kb (Y/Yn − Z/Zn) / √(Y/Yn)</c>
/// with <c>Ka = 175/198.04 (Xn + Yn)</c> and <c>Kb = 70/218.11 (Yn + Zn)</c> on the 0..100 scale.
/// </summary>
/// <param name="L">Lightness, 0..100.</param>
/// <param name="A">a.</param>
/// <param name="B">b.</param>
/// <param name="WhitePoint">The reference white; a zero white means <see cref="Illuminants.D65"/>.</param>
public readonly record struct HunterLab(float L, float A, float B, CieXyz WhitePoint) : IColorValue
{
    /// <summary>A Hunter Lab colour relative to <see cref="Illuminants.D65"/>.</summary>
    public HunterLab(float l, float a, float b)
        : this(l, a, b, Illuminants.D65)
    {
    }
}

/// <summary>
/// Cone responses: XYZ through the cone matrix of the converter's
/// <see cref="ColorSpaceConverter.Adaptation"/> (Bradford by default).
/// </summary>
/// <param name="L">Long-wavelength response.</param>
/// <param name="M">Medium-wavelength response.</param>
/// <param name="S">Short-wavelength response.</param>
public readonly record struct Lms(float L, float M, float S) : IColorValue;

/// <summary>Hue, saturation, lightness of the encoded RGB of the converter's working space.</summary>
/// <param name="H">Hue in degrees, 0..360.</param>
/// <param name="S">Saturation, 0..1.</param>
/// <param name="L">Lightness, 0..1.</param>
public readonly record struct Hsl(float H, float S, float L) : IColorValue;

/// <summary>Hue, saturation, value of the encoded RGB of the converter's working space.</summary>
/// <param name="H">Hue in degrees, 0..360.</param>
/// <param name="S">Saturation, 0..1.</param>
/// <param name="V">Value, 0..1.</param>
public readonly record struct Hsv(float H, float S, float V) : IColorValue;

/// <summary>
/// Device CMYK, 0..1, by the naive (profile-free) relation to the encoded RGB of the converter's
/// working space: <c>R = (1 − C)(1 − K)</c>, and on the way back <c>K = 1 − max(R, G, B)</c>.
/// </summary>
/// <param name="C">Cyan.</param>
/// <param name="M">Magenta.</param>
/// <param name="Y">Yellow.</param>
/// <param name="K">Black.</param>
public readonly record struct Cmyk(float C, float M, float Y, float K) : IColorValue;

/// <summary>
/// Y′CbCr on the 8-bit scale (Y′ 0..255, chroma centred on 128) of the encoded RGB of the converter's
/// working space, by the converter's <see cref="ColorSpaceConverter.YCbCrMatrix"/> and
/// <see cref="ColorSpaceConverter.YCbCrRange"/>.
/// </summary>
/// <param name="Y">Luma.</param>
/// <param name="Cb">Blue-difference chroma.</param>
/// <param name="Cr">Red-difference chroma.</param>
public readonly record struct YCbCr(float Y, float Cb, float Cr) : IColorValue;

/// <summary>
/// Y′CbCr-K, as stored by four-component JPEG: <see cref="Y"/>, <see cref="Cb"/> and <see cref="Cr"/>
/// are the Y′CbCr (8-bit scale, converter matrix and range) of the colour <c>(1 − C, 1 − M, 1 − Y)</c>
/// of the naive <see cref="Cmyk"/>, and <see cref="K"/> is the black ink on the 8-bit scale, 0..255.
/// </summary>
/// <param name="Y">Luma.</param>
/// <param name="Cb">Blue-difference chroma.</param>
/// <param name="Cr">Red-difference chroma.</param>
/// <param name="K">Black, 0..255.</param>
public readonly record struct Ycck(float Y, float Cb, float Cr, float K) : IColorValue;

/// <summary>
/// Luma Y′: the weighted sum of the encoded RGB of the converter's working space by the luma
/// coefficients of its <see cref="ColorSpaceConverter.YCbCrMatrix"/>, 0..1. Converting from luma gives
/// a neutral grey.
/// </summary>
/// <param name="Y">Luma, 0..1.</param>
public readonly record struct Luma(float Y) : IColorValue;

/// <summary>A pair of CIE 1931 chromaticity coordinates x, y.</summary>
/// <param name="X">x.</param>
/// <param name="Y">y.</param>
public readonly record struct Chromaticity(double X, double Y)
{
    /// <summary>The XYZ of this chromaticity at luminance 1.</summary>
    public CieXyz ToXyz() => new((float)(X / Y), 1, (float)((1 - X - Y) / Y));

    /// <summary>The chromaticity of an XYZ value; the chromaticity of zero is (0, 0).</summary>
    public static Chromaticity FromXyz(CieXyz xyz)
    {
        double sum = (double)xyz.X + xyz.Y + xyz.Z;
        return sum == 0 ? default : new Chromaticity(xyz.X / sum, xyz.Y / sum);
    }
}

/// <summary>The chromaticities of the three primaries of an RGB space.</summary>
/// <param name="Red">The red primary.</param>
/// <param name="Green">The green primary.</param>
/// <param name="Blue">The blue primary.</param>
public readonly record struct RgbPrimaries(Chromaticity Red, Chromaticity Green, Chromaticity Blue);

/// <summary>
/// The chromaticities of a set of RGB primaries and their white point, as image files state them
/// (PNG cHRM, OpenEXR chromaticities).
/// </summary>
/// <param name="Primaries">The red, green and blue primaries.</param>
/// <param name="White">The white point.</param>
public readonly record struct Chromaticities(RgbPrimaries Primaries, Chromaticity White)
{
    /// <summary>The chromaticities from eight coordinates in the order red, green, blue, white.</summary>
    public static Chromaticities FromXy(double redX, double redY, double greenX, double greenY, double blueX, double blueY, double whiteX, double whiteY) =>
        new(new RgbPrimaries(new(redX, redY), new(greenX, greenY), new(blueX, blueY)), new(whiteX, whiteY));
}
