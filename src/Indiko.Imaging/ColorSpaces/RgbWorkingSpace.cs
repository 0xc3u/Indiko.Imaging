namespace Indiko.Imaging.ColorSpaces;

/// <summary>
/// An RGB working space: three primaries, a reference white and a transfer function. The matrices
/// between linear RGB and XYZ are derived from the primaries and the white in double precision when
/// the space is made.
/// </summary>
/// <remarks>
/// Spaces whose specification states the white as a chromaticity (sRGB, Rec. 709, Rec. 2020,
/// Adobe RGB, SMPTE-C, PAL/SECAM, NTSC, the P3 spaces) use that chromaticity, so their matrices
/// reproduce the specification. ProPhoto (ROMM) and ECI RGB v2 use the ICC D50 white
/// (0.9642, 1, 0.8249) their specifications are written against. The others use the white of
/// <see cref="Illuminants"/> with the primaries commonly published for them.
/// </remarks>
public sealed class RgbWorkingSpace
{
    private static readonly Chromaticity SpecD65 = new(0.3127, 0.3290);
    private static readonly CieXyz IccD50 = new(0.9642f, 1, 0.8249f);

    private readonly (double X, double Y, double Z) _white;

    /// <summary>A working space.</summary>
    /// <param name="name">What the space is called.</param>
    /// <param name="whitePoint">The reference white, as XYZ with Y = 1.</param>
    /// <param name="primaries">The chromaticities of the primaries.</param>
    /// <param name="companding">The transfer function.</param>
    /// <exception cref="ArgumentException">The primaries do not span a space with that white.</exception>
    public RgbWorkingSpace(string name, CieXyz whitePoint, RgbPrimaries primaries, Companding companding)
        : this(name, whitePoint.X, whitePoint.Y, whitePoint.Z, primaries, companding)
    {
    }

    /// <summary>A working space whose white is given as a chromaticity.</summary>
    /// <param name="name">What the space is called.</param>
    /// <param name="white">The chromaticity of the reference white.</param>
    /// <param name="primaries">The chromaticities of the primaries.</param>
    /// <param name="companding">The transfer function.</param>
    public RgbWorkingSpace(string name, Chromaticity white, RgbPrimaries primaries, Companding companding)
        : this(name, white.X / white.Y, 1, (1 - white.X - white.Y) / white.Y, primaries, companding)
    {
    }

    private RgbWorkingSpace(string name, double wx, double wy, double wz, RgbPrimaries primaries, Companding companding)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(companding);
        Name = name;
        Primaries = primaries;
        Companding = companding;
        _white = (wx, wy, wz);
        WhitePoint = new CieXyz((float)wx, (float)wy, (float)wz);

        // Columns are the primaries' (x, y, z); scale each so that RGB (1, 1, 1) is the white. This
        // form also serves primaries on the line y = 0, such as those of CIE XYZ itself.
        var (r, g, b) = (primaries.Red, primaries.Green, primaries.Blue);
        var p = new Matrix3x3(
            r.X, g.X, b.X,
            r.Y, g.Y, b.Y,
            1 - r.X - r.Y, 1 - g.X - g.Y, 1 - b.X - b.Y);
        Matrix3x3 inverse;
        try
        {
            inverse = p.Invert();
        }
        catch (InvalidOperationException)
        {
            throw new ArgumentException("The primaries are collinear.", nameof(primaries));
        }

        var (sr, sg, sb) = inverse.Transform(wx, wy, wz);
        RgbToXyz = p * Matrix3x3.Diagonal(sr, sg, sb);
        XyzToRgb = RgbToXyz.Invert();
    }

    /// <summary>sRGB, IEC 61966-2-1: BT.709 primaries, D65, the sRGB transfer function.</summary>
    public static RgbWorkingSpace Srgb { get; } = new("sRGB", SpecD65, Rec709Primaries, Companding.Srgb);

    /// <summary>Adobe RGB (1998): D65, gamma 563/256.</summary>
    public static RgbWorkingSpace AdobeRgb { get; } = new("Adobe RGB (1998)", SpecD65,
        Primaries3(0.64, 0.33, 0.21, 0.71, 0.15, 0.06), Companding.Gamma(563.0 / 256));

    /// <summary>Apple RGB: D65, gamma 1.8.</summary>
    public static RgbWorkingSpace AppleRgb { get; } = new("Apple RGB", Illuminants.D65,
        Primaries3(0.625, 0.340, 0.280, 0.595, 0.155, 0.070), Companding.Gamma(1.8));

    /// <summary>Best RGB: D50, gamma 2.2.</summary>
    public static RgbWorkingSpace BestRgb { get; } = new("Best RGB", Illuminants.D50,
        Primaries3(0.7347, 0.2653, 0.2150, 0.7750, 0.1300, 0.0350), Companding.Gamma(2.2));

    /// <summary>Beta RGB: D50, gamma 2.2.</summary>
    public static RgbWorkingSpace BetaRgb { get; } = new("Beta RGB", Illuminants.D50,
        Primaries3(0.6888, 0.3112, 0.1986, 0.7551, 0.1265, 0.0352), Companding.Gamma(2.2));

    /// <summary>Bruce RGB: D65, gamma 2.2.</summary>
    public static RgbWorkingSpace BruceRgb { get; } = new("Bruce RGB", Illuminants.D65,
        Primaries3(0.64, 0.33, 0.28, 0.65, 0.15, 0.06), Companding.Gamma(2.2));

    /// <summary>CIE RGB (1931): illuminant E, gamma 2.2.</summary>
    public static RgbWorkingSpace CieRgb { get; } = new("CIE RGB", Illuminants.E,
        Primaries3(0.7350, 0.2650, 0.2740, 0.7170, 0.1670, 0.0090), Companding.Gamma(2.2));

    /// <summary>ColorMatch RGB: D50, gamma 1.8.</summary>
    public static RgbWorkingSpace ColorMatchRgb { get; } = new("ColorMatch RGB", Illuminants.D50,
        Primaries3(0.630, 0.340, 0.295, 0.605, 0.150, 0.075), Companding.Gamma(1.8));

    /// <summary>Don RGB 4: D50, gamma 2.2.</summary>
    public static RgbWorkingSpace DonRgb4 { get; } = new("Don RGB 4", Illuminants.D50,
        Primaries3(0.696, 0.300, 0.215, 0.765, 0.130, 0.035), Companding.Gamma(2.2));

    /// <summary>ECI RGB v2: the NTSC 1953 primaries, D50, L* companding.</summary>
    public static RgbWorkingSpace EciRgbV2 { get; } = new("ECI RGB v2", IccD50,
        Primaries3(0.67, 0.33, 0.21, 0.71, 0.14, 0.08), Companding.LStar);

    /// <summary>Ekta Space PS5: D50, gamma 2.2.</summary>
    public static RgbWorkingSpace EktaSpacePs5 { get; } = new("Ekta Space PS5", Illuminants.D50,
        Primaries3(0.695, 0.305, 0.260, 0.700, 0.110, 0.005), Companding.Gamma(2.2));

    /// <summary>NTSC RGB (1953, ITU-R BT.470 System M): illuminant C, gamma 2.2.</summary>
    public static RgbWorkingSpace NtscRgb { get; } = new("NTSC RGB", new Chromaticity(0.310, 0.316),
        Primaries3(0.67, 0.33, 0.21, 0.71, 0.14, 0.08), Companding.Gamma(2.2));

    /// <summary>PAL/SECAM RGB (EBU Tech 3213, ITU-R BT.470 System B, G): D65, gamma 2.2.</summary>
    public static RgbWorkingSpace PalSecamRgb { get; } = new("PAL/SECAM RGB", SpecD65,
        Primaries3(0.64, 0.33, 0.29, 0.60, 0.15, 0.06), Companding.Gamma(2.2));

    /// <summary>ProPhoto RGB (ROMM RGB, ISO 22028-2): D50, gamma 1.8.</summary>
    public static RgbWorkingSpace ProPhotoRgb { get; } = new("ProPhoto RGB", IccD50,
        Primaries3(0.7347, 0.2653, 0.1596, 0.8404, 0.0366, 0.0001), Companding.Gamma(1.8));

    /// <summary>SMPTE-C (SMPTE RP 145, SMPTE 170M): D65, the BT.709 transfer function.</summary>
    public static RgbWorkingSpace SmpteC { get; } = new("SMPTE-C", SpecD65,
        Primaries3(0.630, 0.340, 0.310, 0.595, 0.155, 0.070), Companding.Rec709);

    /// <summary>Wide Gamut RGB (Adobe): D50, gamma 2.2.</summary>
    public static RgbWorkingSpace WideGamutRgb { get; } = new("Wide Gamut RGB", Illuminants.D50,
        Primaries3(0.7350, 0.2650, 0.1150, 0.8260, 0.1570, 0.0180), Companding.Gamma(2.2));

    /// <summary>ITU-R BT.709: the sRGB primaries and white, the BT.709 transfer function.</summary>
    public static RgbWorkingSpace Rec709 { get; } = new("Rec. 709", SpecD65, Rec709Primaries, Companding.Rec709);

    /// <summary>ITU-R BT.2020: D65, the BT.2020 transfer function.</summary>
    public static RgbWorkingSpace Rec2020 { get; } = new("Rec. 2020", SpecD65, Rec2020Primaries, Companding.Rec2020);

    /// <summary>ITU-R BT.2100 with the perceptual quantizer: the BT.2020 primaries, D65, PQ.</summary>
    public static RgbWorkingSpace Rec2100Pq { get; } = new("Rec. 2100 PQ", SpecD65, Rec2020Primaries, Companding.PerceptualQuantizer);

    /// <summary>ITU-R BT.2100 with hybrid log-gamma: the BT.2020 primaries, D65, HLG.</summary>
    public static RgbWorkingSpace Rec2100Hlg { get; } = new("Rec. 2100 HLG", SpecD65, Rec2020Primaries, Companding.HybridLogGamma);

    /// <summary>Display P3: the SMPTE EG 432-1 (P3-D65) primaries and white, the sRGB transfer function.</summary>
    public static RgbWorkingSpace DisplayP3 { get; } = new("Display P3", SpecD65, P3Primaries, Companding.Srgb);

    /// <summary>DCI-P3 (SMPTE RP 431-2): the DCI white (0.314, 0.351), gamma 2.6.</summary>
    public static RgbWorkingSpace DciP3 { get; } = new("DCI-P3", new Chromaticity(0.314, 0.351), P3Primaries, Companding.Gamma(2.6));

    /// <summary>Every predefined space.</summary>
    public static IReadOnlyList<RgbWorkingSpace> All { get; } =
    [
        Srgb, AdobeRgb, AppleRgb, BestRgb, BetaRgb, BruceRgb, CieRgb, ColorMatchRgb, DonRgb4, EciRgbV2,
        EktaSpacePs5, NtscRgb, PalSecamRgb, ProPhotoRgb, SmpteC, WideGamutRgb, Rec709, Rec2020,
        Rec2100Pq, Rec2100Hlg, DisplayP3, DciP3,
    ];

    internal static RgbPrimaries Rec709Primaries => Primaries3(0.64, 0.33, 0.30, 0.60, 0.15, 0.06);

    internal static RgbPrimaries Rec2020Primaries => Primaries3(0.708, 0.292, 0.170, 0.797, 0.131, 0.046);

    internal static RgbPrimaries P3Primaries => Primaries3(0.680, 0.320, 0.265, 0.690, 0.150, 0.060);

    /// <summary>What the space is called.</summary>
    public string Name { get; }

    /// <summary>The reference white, as XYZ with Y = 1.</summary>
    public CieXyz WhitePoint { get; }

    /// <summary>The chromaticities of the primaries.</summary>
    public RgbPrimaries Primaries { get; }

    /// <summary>The transfer function between linear and stored values.</summary>
    public Companding Companding { get; }

    /// <summary>Linear RGB to XYZ relative to <see cref="WhitePoint"/>.</summary>
    public Matrix3x3 RgbToXyz { get; }

    /// <summary>XYZ relative to <see cref="WhitePoint"/> to linear RGB.</summary>
    public Matrix3x3 XyzToRgb { get; }

    /// <summary>The same primaries and white with another transfer function.</summary>
    /// <param name="companding">The transfer function.</param>
    /// <param name="name">The name of the new space; derived from this one when null.</param>
    public RgbWorkingSpace WithCompanding(Companding companding, string? name = null)
    {
        ArgumentNullException.ThrowIfNull(companding);
        return ReferenceEquals(companding, Companding)
            ? this
            : new RgbWorkingSpace(name ?? $"{Name} ({companding.Name})", _white.X, _white.Y, _white.Z, Primaries, companding);
    }

    /// <inheritdoc/>
    public override string ToString() => Name;

    private static RgbPrimaries Primaries3(double rx, double ry, double gx, double gy, double bx, double by) =>
        new(new Chromaticity(rx, ry), new Chromaticity(gx, gy), new Chromaticity(bx, by));
}
