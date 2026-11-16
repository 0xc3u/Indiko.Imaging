namespace Indiko.Imaging.Processing;

/// <summary>Luma weights for greyscale conversion.</summary>
public enum LumaWeights
{
    /// <summary>ITU-R BT.709: 0.2126, 0.7152, 0.0722.</summary>
    Bt709,

    /// <summary>ITU-R BT.601: 0.299, 0.587, 0.114.</summary>
    Bt601,
}

/// <summary>
/// Records processing steps. Nothing runs while steps are added; the image runs the whole
/// description at once, fusing what can be fused.
/// </summary>
/// <remarks>
/// The colour adjustments follow the definitions of the W3C Filter Effects specification and
/// work on encoded values, as that specification does.
/// </remarks>
public sealed partial class ProcessingBuilder
{
    private readonly List<ProcessingStep> _steps = [];

    internal ProcessingBuilder()
    {
    }

    /// <summary>The steps recorded so far.</summary>
    public IReadOnlyList<ProcessingStep> Steps => _steps;

    /// <summary>Add a step.</summary>
    public ProcessingBuilder Add(ProcessingStep step)
    {
        ArgumentNullException.ThrowIfNull(step);
        _steps.Add(step);
        return this;
    }

    /// <summary>Convert to another storage.</summary>
    public ProcessingBuilder ConvertTo(PixelFormat format) => Add(new ConvertStep(format));

    /// <summary>Resize to exactly <paramref name="width"/> × <paramref name="height"/> (one may be 0 to keep the aspect ratio).</summary>
    public ProcessingBuilder Resize(int width, int height, Resampler? filter = null) =>
        Resize(new ResizeOptions { Size = new Size(width, height), Filter = filter ?? Resampler.Bicubic });

    /// <summary>Resize as <paramref name="options"/> describe.</summary>
    public ProcessingBuilder Resize(ResizeOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return Add(new ResizeStep(options));
    }

    /// <summary>A custom per-channel curve on encoded colour values 0..1.</summary>
    public ProcessingBuilder Curve(string name, Func<float, float> function) => Add(new CurveStep(name, function));

    /// <summary>
    /// A custom function on rows of straight float RGBA, told where each row lies. Fuses with the
    /// point steps around it.
    /// </summary>
    public ProcessingBuilder ProcessRows(PixelRowFunction function, string name = "ProcessRows")
    {
        ArgumentNullException.ThrowIfNull(function);
        return Add(new RowFunctionStep(name, function));
    }

    /// <summary>A custom colour matrix.</summary>
    public ProcessingBuilder ColorMatrix(ColorMatrix matrix) => Add(new MatrixStep("ColorMatrix", matrix));

    /// <summary>Invert colour. <paramref name="amount"/> 1 inverts fully, 0 leaves the image unchanged.</summary>
    public ProcessingBuilder Invert(float amount = 1)
    {
        var a = Clamp01(amount);
        return Curve($"Invert({a})", v => a * (1 - v) + (1 - a) * v);
    }

    /// <summary>Multiply colour by <paramref name="amount"/>: 1 unchanged, 0 black, above 1 brighter.</summary>
    public ProcessingBuilder Brightness(float amount)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(amount);
        return Curve($"Brightness({amount})", v => v * amount);
    }

    /// <summary>Scale colour about mid-grey by <paramref name="amount"/>: 1 unchanged, 0 flat grey.</summary>
    public ProcessingBuilder Contrast(float amount)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(amount);
        return Curve($"Contrast({amount})", v => (v - 0.5f) * amount + 0.5f);
    }

    /// <summary>Desaturate to grey by the given luma weights. <paramref name="amount"/> 1 is fully grey.</summary>
    public ProcessingBuilder Grayscale(LumaWeights weights = LumaWeights.Bt709, float amount = 1)
    {
        var (r, g, b) = weights == LumaWeights.Bt709 ? (0.2126f, 0.7152f, 0.0722f) : (0.299f, 0.587f, 0.114f);
        var k = 1 - Clamp01(amount);
        return Add(new MatrixStep($"Grayscale({weights}, {amount})", new ColorMatrix(
            r + (1 - r) * k, g - g * k, b - b * k, 0,
            r - r * k, g + (1 - g) * k, b - b * k, 0,
            r - r * k, g - g * k, b + (1 - b) * k, 0,
            0, 0, 0, 1,
            0, 0, 0, 0)));
    }

    private static float Clamp01(float v) => v < 0 ? 0 : v > 1 ? 1 : v;
}
