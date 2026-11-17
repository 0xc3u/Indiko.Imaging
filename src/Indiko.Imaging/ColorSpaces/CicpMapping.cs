namespace Indiko.Imaging.ColorSpaces;

/// <summary>
/// The code points of ITU-T H.273 (coding-independent code points) for colour primaries, transfer
/// characteristics and matrix coefficients, mapped to working spaces, transfer functions and
/// Y′CbCr matrices, and back.
/// </summary>
public static class CicpMapping
{
    private static readonly Chromaticity D65 = new(0.3127, 0.3290);

    /// <summary>
    /// The primaries and white of a ColourPrimaries code point: 1 (BT.709), 4 (BT.470 System M),
    /// 5 (BT.601 625), 6 and 7 (BT.601 525, SMPTE 240M), 9 (BT.2020), 10 (SMPTE ST 428-1, CIE XYZ),
    /// 11 (SMPTE RP 431-2, DCI-P3), 12 (SMPTE EG 432-1, P3-D65), 22 (EBU Tech 3213-E). Null for any
    /// other code.
    /// </summary>
    public static (RgbPrimaries Primaries, Chromaticity White)? GetPrimaries(byte code) => code switch
    {
        1 => (RgbWorkingSpace.Rec709Primaries, D65),
        4 => (P(0.67, 0.33, 0.21, 0.71, 0.14, 0.08), new Chromaticity(0.310, 0.316)),
        5 => (P(0.64, 0.33, 0.29, 0.60, 0.15, 0.06), D65),
        6 or 7 => (P(0.630, 0.340, 0.310, 0.595, 0.155, 0.070), D65),
        9 => (RgbWorkingSpace.Rec2020Primaries, D65),
        10 => (P(1, 0, 0, 1, 0, 0), new Chromaticity(1.0 / 3, 1.0 / 3)),
        11 => (RgbWorkingSpace.P3Primaries, new Chromaticity(0.314, 0.351)),
        12 => (RgbWorkingSpace.P3Primaries, D65),
        22 => (P(0.630, 0.340, 0.295, 0.605, 0.155, 0.077), D65),
        _ => null,
    };

    /// <summary>
    /// The transfer function of a TransferCharacteristics code point: 1, 6, 14 and 15 (BT.709 /
    /// BT.2020), 4 (gamma 2.2), 5 (gamma 2.8), 7 (SMPTE 240M), 8 (linear), 13 (sRGB),
    /// 16 (PQ, SMPTE ST 2084), 18 (HLG, ARIB STD-B67). Null for any other code.
    /// </summary>
    public static Companding? GetTransfer(byte code) => code switch
    {
        1 or 6 => Companding.Rec709,
        4 => Gamma22,
        5 => Gamma28,
        7 => Companding.Smpte240M,
        8 => Companding.Linear,
        13 => Companding.Srgb,
        14 or 15 => Companding.Rec2020,
        16 => Companding.PerceptualQuantizer,
        18 => Companding.HybridLogGamma,
        _ => null,
    };

    /// <summary>
    /// The Y′CbCr matrix of a MatrixCoefficients code point: 1 (BT.709), 4 (FCC), 5 and 6 (BT.601),
    /// 7 (SMPTE 240M), 9 (BT.2020 non-constant luminance). Null for any other code, including 0
    /// (identity, RGB stored as is) and the constant-luminance and ICtCp codes.
    /// </summary>
    public static YCbCrMatrix? GetYCbCrMatrix(byte code) => code switch
    {
        1 => YCbCrMatrix.Bt709,
        4 => YCbCrMatrix.Fcc,
        5 or 6 => YCbCrMatrix.Bt601,
        7 => YCbCrMatrix.Smpte240M,
        9 => YCbCrMatrix.Bt2020,
        _ => null,
    };

    /// <summary>
    /// The working space that a CICP tuple's primaries and transfer characteristics describe, or null
    /// when either code has no mapping. A predefined space is returned when one matches.
    /// </summary>
    public static RgbWorkingSpace? GetWorkingSpace(Cicp cicp)
    {
        var known = (cicp.ColorPrimaries, cicp.TransferCharacteristics) switch
        {
            (1, 13) => RgbWorkingSpace.Srgb,
            (1, 1) or (1, 6) => RgbWorkingSpace.Rec709,
            (9, 14) or (9, 15) => RgbWorkingSpace.Rec2020,
            (9, 16) => RgbWorkingSpace.Rec2100Pq,
            (9, 18) => RgbWorkingSpace.Rec2100Hlg,
            (12, 13) => RgbWorkingSpace.DisplayP3,
            (6, 6) or (6, 1) => RgbWorkingSpace.SmpteC,
            _ => null,
        };
        if (known is not null)
        {
            return known;
        }

        var primaries = GetPrimaries(cicp.ColorPrimaries);
        var transfer = GetTransfer(cicp.TransferCharacteristics);
        return primaries is { } p && transfer is not null
            ? new RgbWorkingSpace(
                FormattableString.Invariant($"CICP {cicp.ColorPrimaries}/{cicp.TransferCharacteristics}"),
                p.White,
                p.Primaries,
                transfer)
            : null;
    }

    /// <summary>The ColourPrimaries code point of a space's primaries and white, or null when none matches.</summary>
    public static byte? GetPrimariesCode(RgbWorkingSpace space)
    {
        ArgumentNullException.ThrowIfNull(space);
        var white = Chromaticity.FromXyz(space.WhitePoint);
        foreach (byte code in (byte[])[1, 9, 12, 11, 5, 6, 4, 22, 10])
        {
            var (primaries, w) = GetPrimaries(code)!.Value;
            if (Near(primaries.Red, space.Primaries.Red) && Near(primaries.Green, space.Primaries.Green)
                && Near(primaries.Blue, space.Primaries.Blue) && Near(w, white))
            {
                return code;
            }
        }

        return null;
    }

    /// <summary>The TransferCharacteristics code point of a transfer function, or null when none matches.</summary>
    public static byte? GetTransferCode(Companding companding)
    {
        ArgumentNullException.ThrowIfNull(companding);
        if (ReferenceEquals(companding, Companding.Rec709))
        {
            return 1;
        }

        if (ReferenceEquals(companding, Companding.Rec2020))
        {
            return 14;
        }

        if (ReferenceEquals(companding, Companding.Smpte240M))
        {
            return 7;
        }

        if (companding is GammaCompanding gamma)
        {
            return gamma.Exponent switch
            {
                1 => 8,
                2.2 => 4,
                2.8 => 5,
                _ => null,
            };
        }

        return companding.Kind switch
        {
            CompandingKind.Srgb => 13,
            CompandingKind.PerceptualQuantizer => 16,
            CompandingKind.HybridLogGamma => 18,
            _ => null,
        };
    }

    /// <summary>The MatrixCoefficients code point of a Y′CbCr matrix, or null when none matches.</summary>
    public static byte? GetMatrixCode(YCbCrMatrix matrix)
    {
        ArgumentNullException.ThrowIfNull(matrix);
        foreach (byte code in (byte[])[1, 5, 9, 4, 7])
        {
            if (GetYCbCrMatrix(code) == matrix)
            {
                return code;
            }
        }

        return null;
    }

    /// <summary>
    /// The CICP tuple of a working space, or null when its primaries or transfer function have no
    /// code point. <paramref name="matrix"/> null means RGB stored as is (matrix code 0).
    /// </summary>
    public static Cicp? ToCicp(RgbWorkingSpace space, YCbCrMatrix? matrix = null, bool fullRange = true)
    {
        ArgumentNullException.ThrowIfNull(space);
        var primaries = GetPrimariesCode(space);
        var transfer = GetTransferCode(space.Companding);
        byte matrixCode = 0;
        if (matrix is not null)
        {
            if (GetMatrixCode(matrix) is not { } code)
            {
                return null;
            }

            matrixCode = code;
        }

        return primaries is { } p && transfer is { } t ? new Cicp(p, t, matrixCode, fullRange) : null;
    }

    private static readonly Companding Gamma22 = Companding.Gamma(2.2);
    private static readonly Companding Gamma28 = Companding.Gamma(2.8);

    private static bool Near(Chromaticity a, Chromaticity b) => Math.Abs(a.X - b.X) < 5e-4 && Math.Abs(a.Y - b.Y) < 5e-4;

    private static RgbPrimaries P(double rx, double ry, double gx, double gy, double bx, double by) =>
        new(new Chromaticity(rx, ry), new Chromaticity(gx, gy), new Chromaticity(bx, by));
}
