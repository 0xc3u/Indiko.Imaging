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
    /// The per-row extension point: a custom function on rows of straight float RGBA, told where
    /// each row lies. Fuses with the point steps around it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The function receives a run of pixels of one row, changes them in place and returns. Values
    /// are straight (not premultiplied) and nominally 0..1, whatever the storage: 8- and 16-bit,
    /// half and float, grey and colour, straight and premultiplied storages are all converted to
    /// and from this form around the call. Grey storages keep only BT.709 luma of what is written.
    /// </para>
    /// <para>
    /// A row may arrive in several runs; <see cref="RowPosition.X"/> is the column of the first
    /// pixel of the run, <see cref="RowPosition.Y"/> its row, and <see cref="RowPosition.Width"/> and
    /// <see cref="RowPosition.Height"/> the size of the image, so position-aware effects (gradients,
    /// vignettes, masks) need no other state. Ignore the position for a plain per-pixel function.
    /// </para>
    /// <para>
    /// The function is called from several threads at once for different rows, so it must not
    /// keep mutable shared state, and it must change only the pixels it is handed.
    /// </para>
    /// </remarks>
    /// <example><code>image.Apply(p => p.ProcessRows((pixels, at) =>
    /// {
    ///     foreach (ref var px in pixels) { px.R = 1 - px.R; }
    /// }));</code></example>
    public ProcessingBuilder ProcessRows(PixelRowFunction function, string name = "ProcessRows")
    {
        ArgumentNullException.ThrowIfNull(function);
        return Add(new RowFunctionStep(name, function));
    }

    /// <summary>A custom colour matrix.</summary>
    public ProcessingBuilder ColorMatrix(ColorMatrix matrix) => Add(new MatrixStep("ColorMatrix", matrix));

    /// <summary>Invert colour. <paramref name="amount"/> 1 inverts fully, 0 leaves the image unchanged.</summary>
    /// <param name="amount">1 inverts fully, 0 leaves the image unchanged.</param>
    /// <param name="area">Where to apply it; everywhere when null.</param>
    public ProcessingBuilder Invert(float amount = 1, Rectangle? area = null)
    {
        var a = Clamp01(amount);
        return Point(new CurveStep($"Invert({a})", v => a * (1 - v) + (1 - a) * v), area);
    }

    /// <summary>Multiply colour by <paramref name="amount"/>: 1 unchanged, 0 black, above 1 brighter.</summary>
    /// <param name="amount">The factor.</param>
    /// <param name="area">Where to apply it; everywhere when null.</param>
    public ProcessingBuilder Brightness(float amount, Rectangle? area = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(amount);
        return Point(new CurveStep($"Brightness({amount})", v => v * amount), area);
    }

    /// <summary>Scale colour about mid-grey by <paramref name="amount"/>: 1 unchanged, 0 flat grey.</summary>
    /// <param name="amount">The factor.</param>
    /// <param name="area">Where to apply it; everywhere when null.</param>
    public ProcessingBuilder Contrast(float amount, Rectangle? area = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(amount);
        return Point(new CurveStep($"Contrast({amount})", v => (v - 0.5f) * amount + 0.5f), area);
    }

    /// <summary>Desaturate to grey by the given luma weights. <paramref name="amount"/> 1 is fully grey.</summary>
    /// <param name="weights">The luma weights.</param>
    /// <param name="amount">1 is fully grey, 0 leaves the image unchanged.</param>
    /// <param name="area">Where to apply it; everywhere when null.</param>
    public ProcessingBuilder Grayscale(LumaWeights weights = LumaWeights.Bt709, float amount = 1, Rectangle? area = null)
    {
        var (r, g, b) = weights == LumaWeights.Bt709 ? (0.2126f, 0.7152f, 0.0722f) : (0.299f, 0.587f, 0.114f);
        var k = 1 - Clamp01(amount);
        return Point(new MatrixStep($"Grayscale({weights}, {amount})", new ColorMatrix(
            r + (1 - r) * k, g - g * k, b - b * k, 0,
            r - r * k, g + (1 - g) * k, b - b * k, 0,
            r - r * k, g - g * k, b + (1 - b) * k, 0,
            0, 0, 0, 1,
            0, 0, 0, 0)), area);
    }

    private static float Clamp01(float v) => v < 0 ? 0 : v > 1 ? 1 : v;
}
