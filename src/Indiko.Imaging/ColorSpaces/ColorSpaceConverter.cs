namespace Indiko.Imaging.ColorSpaces;

/// <summary>
/// Converts colours between any two of the colour types of this namespace, one at a time or in bulk.
/// </summary>
/// <remarks>
/// <para>
/// Values that carry their own reference — <see cref="Rgb"/> its working space, the L*a*b* family its
/// white — are read in it and adapted as needed. Output takes the converter's settings:
/// <see cref="Rgb"/> and the device spaces (<see cref="Hsl"/>, <see cref="Hsv"/>, <see cref="Cmyk"/>,
/// <see cref="YCbCr"/>, <see cref="Ycck"/>, <see cref="Luma"/>, 8-bit RGB) are in
/// <see cref="WorkingSpace"/>; the L*a*b* family is relative to <see cref="WhitePoint"/>; and
/// <see cref="CieXyz"/>, <see cref="CieXyy"/> and <see cref="Lms"/>, which carry no white, are relative
/// to <see cref="WhitePoint"/> both ways. Whites are changed by <see cref="Adaptation"/>.
/// </para>
/// <para>
/// Every conversion is one route: decode, expand, one 3×3 matrix (every linear step — RGB to XYZ,
/// adaptation, XYZ to the target — multiplied together in double precision), compress, encode. Bulk
/// conversions run the matrix and the transfer functions with SIMD over chunks; 8-bit RGB is read
/// through a table and written through exact decision thresholds. Device spaces in the same working
/// space convert directly, without a round trip through XYZ.
/// </para>
/// <para>A converter is immutable and may be shared between threads.</para>
/// </remarks>
public sealed class ColorSpaceConverter
{
    private readonly CieXyz _whitePoint = Illuminants.D65;
    private readonly RgbWorkingSpace _workingSpace = RgbWorkingSpace.Srgb;
    private readonly ChromaticAdaptation _adaptation = ChromaticAdaptation.Bradford;
    private readonly YCbCrMatrix _yCbCrMatrix = YCbCrMatrix.Bt601;

    /// <summary>The route of the last conversion, reused by the next one between the same hubs. Immutable entries; a race only rebuilds.</summary>
    internal object? LastRoute { get; set; }

    /// <summary>A converter with the default settings: D65, sRGB, Bradford, BT.601 full range.</summary>
    public static ColorSpaceConverter Default { get; } = new();

    /// <summary>
    /// The reference white of L*a*b*-family output and of XYZ, xyY and LMS in both directions.
    /// <see cref="Illuminants.D65"/> by default.
    /// </summary>
    public CieXyz WhitePoint
    {
        get => _whitePoint;
        init => _whitePoint = value.Y > 0 && value.X > 0 && value.Z > 0
            ? value
            : throw new ArgumentOutOfRangeException(nameof(value), "A white point needs positive X, Y and Z.");
    }

    /// <summary>The working space of RGB output and of the device spaces. sRGB by default.</summary>
    public RgbWorkingSpace WorkingSpace
    {
        get => _workingSpace;
        init => _workingSpace = value ?? throw new ArgumentNullException(nameof(value));
    }

    /// <summary>How colours are adapted between whites, and the cone matrix of <see cref="Lms"/>. Bradford by default.</summary>
    public ChromaticAdaptation Adaptation
    {
        get => _adaptation;
        init => _adaptation = value ?? throw new ArgumentNullException(nameof(value));
    }

    /// <summary>The luma coefficients of <see cref="YCbCr"/>, <see cref="Ycck"/> and <see cref="Luma"/>. BT.601 by default.</summary>
    public YCbCrMatrix YCbCrMatrix
    {
        get => _yCbCrMatrix;
        init => _yCbCrMatrix = value ?? throw new ArgumentNullException(nameof(value));
    }

    /// <summary>The quantisation range of <see cref="YCbCr"/> and <see cref="Ycck"/>. Full by default.</summary>
    public YCbCrRange YCbCrRange { get; init; }

    /// <summary>Convert one colour.</summary>
    /// <typeparam name="TFrom">The source colour type.</typeparam>
    /// <typeparam name="TTo">The target colour type.</typeparam>
    public TTo Convert<TFrom, TTo>(in TFrom value)
        where TFrom : struct, IColorValue
        where TTo : struct, IColorValue
    {
        TTo result = default;
        ConversionEngine.Run(this, new ReadOnlySpan<TFrom>(in value), new Span<TTo>(ref result));
        return result;
    }

    /// <summary>Convert many colours.</summary>
    /// <typeparam name="TFrom">The source colour type.</typeparam>
    /// <typeparam name="TTo">The target colour type.</typeparam>
    /// <exception cref="ArgumentException"><paramref name="destination"/> is shorter than <paramref name="source"/>.</exception>
    public void Convert<TFrom, TTo>(ReadOnlySpan<TFrom> source, Span<TTo> destination)
        where TFrom : struct, IColorValue
        where TTo : struct, IColorValue =>
        ConversionEngine.Run(this, source, destination);

    /// <summary>Convert 8-bit RGB in <see cref="WorkingSpace"/>, read through a table.</summary>
    /// <typeparam name="TTo">The target colour type.</typeparam>
    public void Convert<TTo>(ReadOnlySpan<Rgb8> source, Span<TTo> destination)
        where TTo : struct, IColorValue =>
        ConversionEngine.Run(this, source, destination);

    /// <summary>Convert 8-bit RGBA in <see cref="WorkingSpace"/>; alpha is ignored.</summary>
    /// <typeparam name="TTo">The target colour type.</typeparam>
    public void Convert<TTo>(ReadOnlySpan<Rgba8> source, Span<TTo> destination)
        where TTo : struct, IColorValue =>
        ConversionEngine.Run(this, source, destination);

    /// <summary>Convert to 8-bit RGB in <see cref="WorkingSpace"/>, clamped and rounded to the nearest code.</summary>
    /// <typeparam name="TFrom">The source colour type.</typeparam>
    public void Convert<TFrom>(ReadOnlySpan<TFrom> source, Span<Rgb8> destination)
        where TFrom : struct, IColorValue =>
        ConversionEngine.Run(this, source, destination);

    /// <summary>Convert to opaque 8-bit RGBA in <see cref="WorkingSpace"/>, clamped and rounded to the nearest code.</summary>
    /// <typeparam name="TFrom">The source colour type.</typeparam>
    public void Convert<TFrom>(ReadOnlySpan<TFrom> source, Span<Rgba8> destination)
        where TFrom : struct, IColorValue =>
        ConversionEngine.Run(this, source, destination);

    /// <summary>Convert one 8-bit RGB colour in <see cref="WorkingSpace"/>.</summary>
    /// <typeparam name="TTo">The target colour type.</typeparam>
    public TTo Convert<TTo>(Rgb8 value)
        where TTo : struct, IColorValue
    {
        TTo result = default;
        ConversionEngine.Run(this, new ReadOnlySpan<Rgb8>(in value), new Span<TTo>(ref result));
        return result;
    }

    /// <summary>Convert one colour to 8-bit RGB in <see cref="WorkingSpace"/>.</summary>
    /// <typeparam name="TFrom">The source colour type.</typeparam>
    public Rgb8 ToRgb8<TFrom>(in TFrom value)
        where TFrom : struct, IColorValue
    {
        Rgb8 result = default;
        ConversionEngine.Run(this, new ReadOnlySpan<TFrom>(in value), new Span<Rgb8>(ref result));
        return result;
    }

    /// <summary>Convert to <see cref="CieLab"/>.</summary>
    public CieLab ToCieLab<TFrom>(in TFrom value)
        where TFrom : struct, IColorValue => Convert<TFrom, CieLab>(value);

    /// <summary>Convert to <see cref="CieXyz"/>.</summary>
    public CieXyz ToCieXyz<TFrom>(in TFrom value)
        where TFrom : struct, IColorValue => Convert<TFrom, CieXyz>(value);

    /// <summary>Convert to <see cref="Rgb"/> in <see cref="WorkingSpace"/>.</summary>
    public Rgb ToRgb<TFrom>(in TFrom value)
        where TFrom : struct, IColorValue => Convert<TFrom, Rgb>(value);
}
