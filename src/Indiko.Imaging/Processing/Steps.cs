namespace Indiko.Imaging.Processing;

/// <summary>One recorded processing step. Steps describe; the planner decides how they run.</summary>
public abstract class ProcessingStep
{
    private protected ProcessingStep()
    {
    }

    /// <summary>
    /// The pass that runs this step. Point steps return null: the planner fuses them. Every other
    /// step brings its own pass, so new operations need no change to the planner.
    /// </summary>
    internal virtual Pass? CreatePass() => null;
}

/// <summary>Where a row of pixels handed to a <see cref="PixelRowFunction"/> lies in its image.</summary>
/// <param name="X">Column of the first pixel.</param>
/// <param name="Y">Row.</param>
/// <param name="Width">Width of the image.</param>
/// <param name="Height">Height of the image.</param>
public readonly record struct RowPosition(int X, int Y, int Width, int Height);

/// <summary>
/// Changes a run of pixels in place: straight (non-premultiplied) float RGBA, nominally 0..1.
/// Called from several threads at once, for different rows.
/// </summary>
public delegate void PixelRowFunction(Span<RgbaF> pixels, RowPosition position);

/// <summary>
/// A point step given as a function on rows of float RGBA, optionally aware of where the row lies.
/// Fuses with the other point steps around it.
/// </summary>
public sealed class RowFunctionStep : PointStep
{
    /// <summary>A row-function step.</summary>
    public RowFunctionStep(string name, PixelRowFunction function)
    {
        Name = name;
        Function = function;
    }

    /// <summary>What the step is, for diagnostics.</summary>
    public string Name { get; }

    /// <summary>The function.</summary>
    public PixelRowFunction Function { get; }

    /// <summary>
    /// A pass with the same result as the function, used instead of a fused pass when this step
    /// stands alone with no point step next to it, typically because it can work on the stored
    /// bytes directly. Null when there is none.
    /// </summary>
    internal Func<Pass>? Standalone { get; init; }

    /// <inheritdoc/>
    public override string ToString() => Name;
}

/// <summary>
/// A step that is not a point step and runs as a pass of its own. Operations outside the core
/// derive from it and return their pass.
/// </summary>
public abstract class PassStep : ProcessingStep
{
    private protected PassStep()
    {
    }

    /// <summary>The pass that runs the step.</summary>
    internal abstract Pass Build();

    internal sealed override Pass CreatePass() => Build();
}

/// <summary>
/// A step where each output pixel depends only on the same input pixel. Consecutive point steps
/// are fused into one pass.
/// </summary>
public abstract class PointStep : ProcessingStep
{
    private protected PointStep()
    {
    }
}

/// <summary>
/// The same function applied to each colour channel independently, on encoded values 0..1, with
/// the result clamped to 0..1. Alpha is untouched. Consecutive curves compose exactly.
/// </summary>
public sealed class CurveStep : PointStep
{
    /// <summary>A curve.</summary>
    public CurveStep(string name, Func<float, float> function)
    {
        Name = name;
        Function = function;
    }

    /// <summary>What the step is, for diagnostics.</summary>
    public string Name { get; }

    /// <summary>The function on one channel value.</summary>
    public Func<float, float> Function { get; }

    /// <inheritdoc/>
    public override string ToString() => Name;
}

/// <summary>
/// An affine colour transform on RGBA: <c>out = M × in + offset</c>, applied to straight
/// (non-premultiplied) values 0..1. Consecutive matrices multiply into one, without clamping in
/// between.
/// </summary>
public sealed class MatrixStep : PointStep
{
    /// <summary>A matrix step.</summary>
    public MatrixStep(string name, ColorMatrix matrix)
    {
        Name = name;
        Matrix = matrix;
    }

    /// <summary>What the step is, for diagnostics.</summary>
    public string Name { get; }

    /// <summary>The transform.</summary>
    public ColorMatrix Matrix { get; }

    /// <inheritdoc/>
    public override string ToString() => Name;
}

/// <summary>A change of storage. Ends a fused pass.</summary>
public sealed class ConvertStep : ProcessingStep
{
    /// <summary>A conversion.</summary>
    public ConvertStep(PixelFormat format)
    {
        Format = format;
    }

    /// <summary>The storage to convert to.</summary>
    public PixelFormat Format { get; }

    /// <inheritdoc/>
    public override string ToString() => $"ConvertTo({Format})";
}

/// <summary>
/// A 4×4 colour matrix with an offset row, applied to RGBA column vectors:
/// <c>out[i] = Σ M[i, j] × in[j] + Offset[i]</c>.
/// </summary>
public readonly record struct ColorMatrix(
    float M11, float M12, float M13, float M14,
    float M21, float M22, float M23, float M24,
    float M31, float M32, float M33, float M34,
    float M41, float M42, float M43, float M44,
    float O1, float O2, float O3, float O4)
{
    /// <summary>The identity.</summary>
    public static ColorMatrix Identity { get; } = new(
        1, 0, 0, 0,
        0, 1, 0, 0,
        0, 0, 1, 0,
        0, 0, 0, 1,
        0, 0, 0, 0);

    /// <summary><paramref name="second"/> applied after <paramref name="first"/>.</summary>
    public static ColorMatrix Then(ColorMatrix first, ColorMatrix second)
    {
        var a = second.ToArray();
        var b = first.ToArray();
        var r = new float[20];
        for (var i = 0; i < 4; i++)
        {
            for (var j = 0; j < 4; j++)
            {
                float sum = 0;
                for (var k = 0; k < 4; k++)
                {
                    sum += a[i * 4 + k] * b[k * 4 + j];
                }

                r[i * 4 + j] = sum;
            }

            float offset = a[16 + i];
            for (var k = 0; k < 4; k++)
            {
                offset += a[i * 4 + k] * b[16 + k];
            }

            r[16 + i] = offset;
        }

        return FromArray(r);
    }

    /// <summary>Whether alpha passes through unchanged and colour does not depend on alpha.</summary>
    public bool PreservesAlpha =>
        M41 == 0 && M42 == 0 && M43 == 0 && M44 == 1 && O4 == 0 && M14 == 0 && M24 == 0 && M34 == 0;

    internal float[] ToArray() =>
        [M11, M12, M13, M14, M21, M22, M23, M24, M31, M32, M33, M34, M41, M42, M43, M44, O1, O2, O3, O4];

    internal static ColorMatrix FromArray(float[] v) =>
        new(v[0], v[1], v[2], v[3], v[4], v[5], v[6], v[7], v[8], v[9], v[10], v[11], v[12], v[13], v[14], v[15], v[16], v[17], v[18], v[19]);
}
