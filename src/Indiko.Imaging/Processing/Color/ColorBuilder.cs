namespace Indiko.Imaging.Processing;

/// <summary>Colour, effects, tone, thresholds and channels.</summary>
/// <remarks>
/// Every operation here takes an optional <c>area</c>: given one, only pixels inside it change.
/// Point operations without an area fuse with the point steps around them; with an area they
/// become row functions, which still fuse but are not multiplied into a neighbouring matrix.
/// Colour operations work on straight (non-premultiplied) encoded values and leave alpha alone,
/// except where they say otherwise.
/// </remarks>
public sealed partial class ProcessingBuilder
{
    // ---------------- W3C Filter Effects ----------------

    /// <summary>
    /// Saturate as the W3C Filter Effects <c>saturate()</c> function defines it: 1 unchanged, 0 grey,
    /// above 1 more saturated. See <see cref="ColorMatrices.Saturate"/>.
    /// </summary>
    public ProcessingBuilder Saturate(float amount, Rectangle? area = null) =>
        Point(new MatrixStep($"Saturate({amount})", ColorMatrices.Saturate(amount)), area);

    /// <summary>
    /// Rotate hue by <paramref name="degrees"/> as the W3C Filter Effects <c>hue-rotate()</c> function
    /// defines it. See <see cref="ColorMatrices.HueRotate"/>.
    /// </summary>
    public ProcessingBuilder HueRotate(float degrees, Rectangle? area = null) =>
        Point(new MatrixStep($"HueRotate({degrees})", ColorMatrices.HueRotate(degrees)), area);

    /// <summary>
    /// Sepia as the W3C Filter Effects <c>sepia()</c> function defines it: 1 full, 0 unchanged.
    /// See <see cref="ColorMatrices.Sepia"/>.
    /// </summary>
    public ProcessingBuilder Sepia(float amount = 1, Rectangle? area = null) =>
        Point(new MatrixStep($"Sepia({amount})", ColorMatrices.Sepia(amount)), area);

    /// <summary>
    /// Add <paramref name="amount"/> to every colour channel of the encoded value and clamp to 0..1:
    /// 0 unchanged, 1 white, -1 black. Unlike <see cref="Brightness"/>, which multiplies, this
    /// shifts dark and bright tones alike.
    /// </summary>
    public ProcessingBuilder Lightness(float amount, Rectangle? area = null)
    {
        if (!float.IsFinite(amount))
        {
            throw new ArgumentOutOfRangeException(nameof(amount));
        }

        return Point(new CurveStep($"Lightness({amount})", v => v + amount), area);
    }

    /// <summary>
    /// Multiply alpha by <paramref name="amount"/> (clamped to 0..1), as the W3C Filter Effects
    /// <c>opacity()</c> function defines it. Colour is untouched.
    /// </summary>
    public ProcessingBuilder Opacity(float amount, Rectangle? area = null) =>
        Point(new MatrixStep($"Opacity({amount})", ColorMatrices.Opacity(amount)), area);

    /// <summary>A custom colour matrix applied only inside <paramref name="area"/>.</summary>
    public ProcessingBuilder ColorMatrix(ColorMatrix matrix, Rectangle area) =>
        Point(new MatrixStep("ColorMatrix", matrix), area);

    // ---------------- looks ----------------

    /// <summary>The black-and-white look, <see cref="ColorMatrices.BlackWhite"/>.</summary>
    public ProcessingBuilder BlackWhite(Rectangle? area = null) =>
        Point(new MatrixStep("BlackWhite", ColorMatrices.BlackWhite), area);

    /// <summary>The Kodachrome-like look, <see cref="ColorMatrices.Kodachrome"/>.</summary>
    public ProcessingBuilder Kodachrome(Rectangle? area = null) =>
        Point(new MatrixStep("Kodachrome", ColorMatrices.Kodachrome), area);

    /// <summary>The colours of the lomograph-like look only, <see cref="ColorMatrices.Lomograph"/>.</summary>
    public ProcessingBuilder LomographMatrix(Rectangle? area = null) =>
        Point(new MatrixStep("LomographMatrix", ColorMatrices.Lomograph), area);

    /// <summary>The colours of the Polaroid-like look only, <see cref="ColorMatrices.Polaroid"/>.</summary>
    public ProcessingBuilder PolaroidMatrix(Rectangle? area = null) =>
        Point(new MatrixStep("PolaroidMatrix", ColorMatrices.Polaroid), area);

    /// <summary>
    /// The full lomograph-like look: <see cref="ColorMatrices.Lomograph"/> colours and a black
    /// vignette a little tighter than the default (radii 0.85 of the half-diagonal ellipse).
    /// </summary>
    public ProcessingBuilder Lomograph(Rectangle? area = null) =>
        LomographMatrix(area).Add(RadialBlend.Vignette("Lomograph vignette", new RgbaF(0, 0, 0, 1), 0, 0, area, defaultScale: 0.85f));

    /// <summary>
    /// The full Polaroid-like look: <see cref="ColorMatrices.Polaroid"/> colours, a warm glow
    /// (orange at 30 %) in the middle and a dark brown vignette at the edges.
    /// </summary>
    public ProcessingBuilder Polaroid(Rectangle? area = null) =>
        PolaroidMatrix(area)
            .Add(RadialBlend.Glow("Polaroid glow", new RgbaF(1, 0.6f, 0.3f, 0.3f), 0, area))
            .Add(RadialBlend.Vignette("Polaroid vignette", new RgbaF(0.13f, 0.07f, 0.02f, 1), 0, 0, area));

    /// <summary>
    /// Simulate how someone with the given colour-vision deficiency sees the image.
    /// See <see cref="ColorMatrices.ColorVisionDeficiency"/> for the model and its source.
    /// </summary>
    public ProcessingBuilder SimulateColorBlindness(ColorBlindness mode, Rectangle? area = null) =>
        Point(new MatrixStep($"SimulateColorBlindness({mode})", ColorMatrices.ColorVisionDeficiency(mode)), area);

    // ---------------- alpha ----------------

    /// <summary>
    /// Flatten the image onto <paramref name="color"/>: the image is composited over the colour
    /// (Porter–Duff source-over on straight values),
    /// <c>αo = α + αb(1 - α)</c>, <c>Co = (Cα + Cb αb (1 - α)) / αo</c>. With an opaque colour the
    /// result is opaque.
    /// </summary>
    public ProcessingBuilder BackgroundColor(RgbaF color, Rectangle? area = null)
    {
        var (br, bg, bb) = (color.R, color.G, color.B);
        var ba = ColorKernels.Clamp01(color.A);
        return Point(new RowFunctionStep($"BackgroundColor({color})", (pixels, _) =>
        {
            foreach (ref var p in pixels)
            {
                var a = ColorKernels.Clamp01(p.A);
                var below = ba * (1 - a);
                var outA = a + below;
                if (outA <= 0)
                {
                    p = default;
                    continue;
                }

                var inverse = 1 / outA;
                p.R = (p.R * a + br * below) * inverse;
                p.G = (p.G * a + bg * below) * inverse;
                p.B = (p.B * a + bb * below) * inverse;
                p.A = outA;
            }
        }), area);
    }

    // ---------------- effects ----------------

    /// <summary>
    /// Darken the edges towards <paramref name="color"/> (default opaque black) with an elliptical
    /// fall-off centred on the image (or the area). Nothing changes inside half the radii; the full
    /// colour, scaled by its alpha, is reached on the ellipse with radii
    /// <paramref name="radiusX"/> × <paramref name="radiusY"/> and beyond, with a smooth (cubic)
    /// step in between. A radius of 0 or less means the default: the ellipse through the corners,
    /// i.e. width ÷ √2 and height ÷ √2.
    /// </summary>
    public ProcessingBuilder Vignette(RgbaF? color, float radiusX, float radiusY, Rectangle? area = null) =>
        AddInArea(RadialBlend.Vignette($"Vignette({radiusX}, {radiusY})", color ?? new RgbaF(0, 0, 0, 1), radiusX, radiusY, area), area);

    /// <summary>A vignette with the default radii. See <see cref="Vignette(RgbaF?, float, float, Rectangle?)"/>.</summary>
    public ProcessingBuilder Vignette(RgbaF? color = null, Rectangle? area = null) => Vignette(color, 0, 0, area);

    /// <summary>
    /// Light the middle with <paramref name="color"/> (default white at 50 %): the colour, scaled by
    /// its alpha, at the centre of the image (or the area), falling off smoothly (cubic) to nothing at
    /// <paramref name="radius"/>. A radius of 0 or less means the default: half the shorter side.
    /// </summary>
    public ProcessingBuilder Glow(RgbaF? color, float radius, Rectangle? area = null) =>
        AddInArea(RadialBlend.Glow($"Glow({radius})", color ?? new RgbaF(1, 1, 1, 0.5f), radius, area), area);

    /// <summary>A glow with the default radius. See <see cref="Glow(RgbaF?, float, Rectangle?)"/>.</summary>
    public ProcessingBuilder Glow(RgbaF? color = null, Rectangle? area = null) => Glow(color, 0, area);

    // ---------------- tone ----------------

    /// <summary>
    /// Equalise the histogram of BT.709 luma, keeping chroma: the change of luma is added to R, G
    /// and B alike, which keeps Cb and Cr of Y'CbCr. See <see cref="HistogramOptions"/> for the methods.
    /// Histograms are computed in parallel; with an area, only the area is measured and changed.
    /// </summary>
    public ProcessingBuilder HistogramEqualization(HistogramOptions? options = null, Rectangle? area = null)
    {
        options ??= new HistogramOptions();
        ArgumentOutOfRangeException.ThrowIfLessThan(options.LuminanceLevels, 2, nameof(options));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(options.LuminanceLevels, 65536, nameof(options));
        ArgumentOutOfRangeException.ThrowIfLessThan(options.Tiles, 1, nameof(options));
        if (!(options.ClipLimit > 0))
        {
            throw new ArgumentOutOfRangeException(nameof(options), "The clip limit must be positive.");
        }

        if (area is { } a)
        {
            ColorKernels.ValidateArea(a);
        }

        return Add(new HistogramEqualizationStep(options, area));
    }

    // ---------------- thresholds ----------------

    /// <summary>
    /// Split pixels at <paramref name="level"/>: those whose measure is at least the level take
    /// <paramref name="upper"/> (default white), the others <paramref name="lower"/> (default black).
    /// The threshold colour replaces colour; alpha is multiplied by the colour's alpha.
    /// </summary>
    public ProcessingBuilder BinaryThreshold(float level, RgbaF? upper = null, RgbaF? lower = null, ThresholdMode mode = ThresholdMode.Luminance, Rectangle? area = null) =>
        AddInArea(BinaryThresholdFunction.Step($"BinaryThreshold({level}, {mode})", level, upper ?? new RgbaF(1, 1, 1, 1), lower ?? new RgbaF(0, 0, 0, 1), mode, area), area);

    /// <summary>
    /// Threshold each pixel against the mean BT.709 luma of the square window around it (Bradley and
    /// Roth, 2007): a pixel whose luma is at most <c>(1 - threshold)</c> × the mean takes
    /// <paramref name="lower"/> (default black), every other pixel <paramref name="upper"/> (default
    /// white). The window is <paramref name="windowSize"/> pixels across, by default an eighth of the
    /// width; near the edges it is cut off by the image (or the area).
    /// </summary>
    public ProcessingBuilder AdaptiveThreshold(int? windowSize = null, float threshold = 0.15f, RgbaF? upper = null, RgbaF? lower = null, Rectangle? area = null)
    {
        if (windowSize is { } size)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(size, 1, nameof(windowSize));
        }

        if (!(threshold >= 0 && threshold <= 1))
        {
            throw new ArgumentOutOfRangeException(nameof(threshold));
        }

        if (area is { } a)
        {
            ColorKernels.ValidateArea(a);
        }

        return Add(new AdaptiveThresholdStep(windowSize ?? 0, threshold, upper ?? new RgbaF(1, 1, 1, 1), lower ?? new RgbaF(0, 0, 0, 1), area));
    }

    // ---------------- channels ----------------

    /// <summary>
    /// Rearrange channels: each output channel takes the value of the named input channel, or a
    /// constant. For example <c>SwizzleChannels(Blue, Green, Red, Alpha)</c> swaps red and blue, and
    /// <c>SwizzleChannels(Green, Green, Green, One)</c> shows the green channel as opaque grey.
    /// Works on straight values; this is the one colour operation that may move values into or out of alpha.
    /// </summary>
    public ProcessingBuilder SwizzleChannels(ColorChannel red, ColorChannel green, ColorChannel blue, ColorChannel alpha, Rectangle? area = null) =>
        Point(new MatrixStep($"SwizzleChannels({red}, {green}, {blue}, {alpha})", Swizzle.Matrix(red, green, blue, alpha)), area);

    /// <summary>
    /// Move pixels: the output, of size <paramref name="destination"/>, takes at each position the
    /// source pixel <paramref name="mapping"/> names, copied exactly with no filtering. Positions that
    /// map outside the source take <paramref name="fill"/> (default transparent black).
    /// </summary>
    public ProcessingBuilder Remap(PixelMapping mapping, Size destination, RgbaF? fill = null)
    {
        ArgumentNullException.ThrowIfNull(mapping);
        ArgumentOutOfRangeException.ThrowIfLessThan(destination.Width, 1, nameof(destination));
        ArgumentOutOfRangeException.ThrowIfLessThan(destination.Height, 1, nameof(destination));
        return Add(new RemapStep(mapping, destination, fill ?? default));
    }

    private ProcessingBuilder Point(PointStep step, Rectangle? area) => Add(ColorKernels.Restrict(step, area));

    /// <summary>Add a step that restricts itself to <paramref name="area"/>, after checking the area.</summary>
    private ProcessingBuilder AddInArea(ProcessingStep step, Rectangle? area)
    {
        if (area is { } a)
        {
            ColorKernels.ValidateArea(a);
        }

        return Add(step);
    }
}
