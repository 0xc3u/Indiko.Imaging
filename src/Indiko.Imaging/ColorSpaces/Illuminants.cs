namespace Indiko.Imaging.ColorSpaces;

/// <summary>
/// White points of the CIE standard illuminants for the CIE 1931 2° standard observer, as XYZ with
/// Y = 1.
/// </summary>
/// <remarks>
/// A, B, C, D50, D55, D65, D75 and E are the tristimulus values tabulated in ASTM E308 (the values
/// most colorimetric tables are computed with). The fluorescent illuminants F1–F12 are derived from
/// the chromaticities published in CIE 15:2004, Table T.8.
/// </remarks>
public static class Illuminants
{
    /// <summary>A: incandescent / tungsten, 2856 K.</summary>
    public static CieXyz A { get; } = new(1.09850f, 1, 0.35585f);

    /// <summary>B: direct sunlight at noon, 4874 K (obsolete).</summary>
    public static CieXyz B { get; } = new(0.99072f, 1, 0.85223f);

    /// <summary>C: average daylight, 6774 K (obsolete).</summary>
    public static CieXyz C { get; } = new(0.98074f, 1, 1.18232f);

    /// <summary>D50: horizon light, 5003 K; the ICC profile connection space white.</summary>
    public static CieXyz D50 { get; } = new(0.96422f, 1, 0.82521f);

    /// <summary>D55: mid-morning / mid-afternoon daylight, 5503 K.</summary>
    public static CieXyz D55 { get; } = new(0.95682f, 1, 0.92149f);

    /// <summary>D65: noon daylight, 6504 K.</summary>
    public static CieXyz D65 { get; } = new(0.95047f, 1, 1.08883f);

    /// <summary>D75: north sky daylight, 7504 K.</summary>
    public static CieXyz D75 { get; } = new(0.94972f, 1, 1.22638f);

    /// <summary>E: the equal-energy radiator.</summary>
    public static CieXyz E { get; } = new(1, 1, 1);

    /// <summary>F1: daylight fluorescent, 6430 K.</summary>
    public static CieXyz F1 { get; } = new Chromaticity(0.31310, 0.33727).ToXyz();

    /// <summary>F2: cool white fluorescent, 4230 K.</summary>
    public static CieXyz F2 { get; } = new Chromaticity(0.37208, 0.37529).ToXyz();

    /// <summary>F3: white fluorescent, 3450 K.</summary>
    public static CieXyz F3 { get; } = new Chromaticity(0.40910, 0.39430).ToXyz();

    /// <summary>F4: warm white fluorescent, 2940 K.</summary>
    public static CieXyz F4 { get; } = new Chromaticity(0.44018, 0.40329).ToXyz();

    /// <summary>F5: daylight fluorescent, 6350 K.</summary>
    public static CieXyz F5 { get; } = new Chromaticity(0.31379, 0.34531).ToXyz();

    /// <summary>F6: lite white fluorescent, 4150 K.</summary>
    public static CieXyz F6 { get; } = new Chromaticity(0.37790, 0.38835).ToXyz();

    /// <summary>F7: broad-band daylight fluorescent, 6500 K.</summary>
    public static CieXyz F7 { get; } = new Chromaticity(0.31292, 0.32933).ToXyz();

    /// <summary>F8: broad-band fluorescent, 5000 K.</summary>
    public static CieXyz F8 { get; } = new Chromaticity(0.34588, 0.35875).ToXyz();

    /// <summary>F9: cool white deluxe fluorescent, 4150 K.</summary>
    public static CieXyz F9 { get; } = new Chromaticity(0.37417, 0.37281).ToXyz();

    /// <summary>F10: narrow tri-band fluorescent, 5000 K.</summary>
    public static CieXyz F10 { get; } = new Chromaticity(0.34609, 0.35986).ToXyz();

    /// <summary>F11: narrow tri-band fluorescent, 4000 K.</summary>
    public static CieXyz F11 { get; } = new Chromaticity(0.38052, 0.37713).ToXyz();

    /// <summary>F12: narrow tri-band fluorescent, 3000 K.</summary>
    public static CieXyz F12 { get; } = new Chromaticity(0.43695, 0.40441).ToXyz();
}
