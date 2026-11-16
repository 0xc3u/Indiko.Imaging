using System.Globalization;
using Indiko.Imaging.Processing.Convolution;

namespace Indiko.Imaging.Processing;

/// <summary>Convolution, blurs, edge detection and the neighbourhood effects.</summary>
/// <remarks>
/// Every operation here reads a window around each pixel, so each one is a pass of its own and
/// writes a new buffer in the source's storage. Unless an operation says otherwise:
/// <list type="bullet">
/// <item>it filters premultiplied colour, so colour under transparent pixels does not bleed, and
/// alpha is filtered with it;</item>
/// <item>the window reads past the image edge by repeating the edge pixel
/// (<see cref="BorderMode.Clamp"/>);</item>
/// <item>an <c>area</c> restricts which pixels change: pixels outside it are copied unchanged,
/// while the window of a pixel inside it still reads the real pixels outside.</item>
/// </list>
/// </remarks>
public sealed partial class ProcessingBuilder
{
    /// <summary>
    /// Convolve with a kernel. A one-row or one-column kernel filters along that direction only;
    /// any other kernel is applied in two dimensions.
    /// </summary>
    /// <remarks>
    /// Colour is convolved premultiplied and is not clamped beyond what the storage holds. Alpha is
    /// convolved with the kernel divided by the sum of its weights, so that a kernel that does not
    /// sum to 1 (an emboss, a gradient) still leaves an opaque image opaque; a kernel whose weights
    /// sum to zero keeps each pixel's alpha. Alpha is clamped to 0..1.
    /// </remarks>
    /// <param name="kernel">The kernel, applied as written (see <see cref="Kernel"/>).</param>
    /// <param name="border">What the window reads past the image edge.</param>
    /// <param name="area">Where to apply; null for the whole image.</param>
    public ProcessingBuilder Convolve(Kernel kernel, BorderMode border = BorderMode.Clamp, Rectangle? area = null)
    {
        ArgumentNullException.ThrowIfNull(kernel);
        var name = Invariant($"Convolve({kernel.Width}×{kernel.Height}, {border})");
        if (kernel.IsRow)
        {
            var h = kernel.ToArray();
            return Add(new NeighbourhoodStep(name, () => new SeparablePass([[1f]], [h], border, area, SeparableFinish.Arbitrary)));
        }

        if (kernel.IsColumn)
        {
            var v = kernel.ToArray();
            return Add(new NeighbourhoodStep(name, () => new SeparablePass([v], [[1f]], border, area, SeparableFinish.Arbitrary)));
        }

        return Add(new NeighbourhoodStep(name, () => KernelPass.Convolve(kernel, border, area)));
    }

    /// <summary>
    /// Convolve with a separable kernel: <paramref name="horizontal"/> along rows and
    /// <paramref name="vertical"/> along columns. Equal to <see cref="Convolve(Kernel, BorderMode, Rectangle?)"/>
    /// with <see cref="Kernel.Outer"/> of the two, at a fraction of the cost. Alpha is treated as
    /// there.
    /// </summary>
    /// <param name="horizontal">The row kernel; its weights are used in order whatever its shape, so it must be one row or one column.</param>
    /// <param name="vertical">The column kernel; one row or one column.</param>
    /// <param name="border">What the window reads past the image edge.</param>
    /// <param name="area">Where to apply; null for the whole image.</param>
    public ProcessingBuilder Convolve(Kernel horizontal, Kernel vertical, BorderMode border = BorderMode.Clamp, Rectangle? area = null)
    {
        ArgumentNullException.ThrowIfNull(horizontal);
        ArgumentNullException.ThrowIfNull(vertical);
        if (!(horizontal.IsRow || horizontal.IsColumn) || !(vertical.IsRow || vertical.IsColumn))
        {
            throw new ArgumentException("A separable convolution takes two one-dimensional kernels.");
        }

        var h = horizontal.ToArray();
        var v = vertical.ToArray();
        return Add(new NeighbourhoodStep(
            Invariant($"Convolve({h.Length}, {v.Length}, {border})"),
            () => new SeparablePass([v], [h], border, area, SeparableFinish.Arbitrary)));
    }

    /// <summary>
    /// Gaussian blur with standard deviation <paramref name="sigma"/> pixels. The kernel reaches
    /// <c>⌈3σ⌉</c> pixels each way and is applied separably.
    /// </summary>
    public ProcessingBuilder GaussianBlur(float sigma, Rectangle? area = null) =>
        GaussianBlur(sigma, Kernel.GaussianRadius(ValidSigma(sigma)), area);

    /// <summary>Gaussian blur with standard deviation <paramref name="sigma"/> and a kernel reaching <paramref name="radius"/> pixels each way.</summary>
    public ProcessingBuilder GaussianBlur(float sigma, int radius, Rectangle? area = null)
    {
        var g = Kernel.Gaussian(ValidSigma(sigma), radius).ToArray();
        return Add(new NeighbourhoodStep(Invariant($"GaussianBlur({sigma}, {radius})"), () => new SeparablePass([g], [g], BorderMode.Clamp, area)));
    }

    /// <summary>
    /// Gaussian sharpen: an unsharp mask of amount 1, <c>2 × image − GaussianBlur(σ)</c>, clamped
    /// to the valid range (colour to 0..alpha, alpha to 0..1).
    /// </summary>
    public ProcessingBuilder GaussianSharpen(float sigma, Rectangle? area = null) =>
        GaussianSharpen(sigma, Kernel.GaussianRadius(ValidSigma(sigma)), area);

    /// <summary>Gaussian sharpen with a blur kernel reaching <paramref name="radius"/> pixels each way.</summary>
    public ProcessingBuilder GaussianSharpen(float sigma, int radius, Rectangle? area = null)
    {
        var g = Kernel.Gaussian(ValidSigma(sigma), radius).ToArray();
        return Add(new NeighbourhoodStep(
            Invariant($"GaussianSharpen({sigma}, {radius})"),
            () => new SeparablePass([g], [g], BorderMode.Clamp, area, SeparableFinish.Sharpen)));
    }

    /// <summary>
    /// Box blur: the plain mean of the (2 × <paramref name="radius"/> + 1)² window, by running
    /// sums, so the cost does not grow with the radius.
    /// </summary>
    public ProcessingBuilder BoxBlur(int radius, Rectangle? area = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(radius);
        return Add(new NeighbourhoodStep(Invariant($"BoxBlur({radius})"), () => new BoxBlurPass(radius, BorderMode.Clamp, area)));
    }

    /// <summary>
    /// Median filter: each channel becomes the median of its (2 × <paramref name="radius"/> + 1)²
    /// window. Removes speckle while keeping edges.
    /// </summary>
    /// <param name="radius">How far the window reaches each way.</param>
    /// <param name="preserveAlpha">Keep each pixel's own alpha rather than the median alpha.</param>
    /// <param name="area">Where to apply; null for the whole image.</param>
    /// <remarks>
    /// The median is taken of premultiplied colour, and colour is then divided by the output
    /// alpha. For opaque images that is the plain per-channel median.
    /// </remarks>
    public ProcessingBuilder MedianBlur(int radius, bool preserveAlpha = true, Rectangle? area = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(radius);
        return Add(new NeighbourhoodStep(Invariant($"MedianBlur({radius}, {preserveAlpha})"), () => new MedianPass(radius, preserveAlpha, BorderMode.Clamp, area)));
    }

    /// <summary>
    /// Bokeh (lens) blur: a disc of the given radius, approximated by a sum of separable
    /// complex Gaussian kernels.
    /// </summary>
    /// <param name="radius">Radius of the disc in pixels; positive.</param>
    /// <param name="components">Complex components, 1 to 4: more is closer to a sharp-edged disc and slower.</param>
    /// <param name="gamma">Colour is raised to this power before blurring and lowered after it, which
    /// makes bright highlights bloom into discs as they do through a lens. 1 blurs encoded values as they are.</param>
    /// <param name="area">Where to apply; null for the whole image.</param>
    /// <remarks>
    /// The method is that of K. Garcia, "Circular separable convolution depth of field", SIGGRAPH
    /// 2017 Talks: a disc is approximated by <c>Σ exp(−a r²)(A cos(b r²) + B sin(b r²))</c>, and
    /// each term is the real-weighted product of two one-dimensional complex kernels. The
    /// coefficients used here are this library's own least-squares fit to the unit disc; see
    /// <c>BokehKernels</c>. Alpha is blurred with the same kernel, without the gamma.
    /// </remarks>
    public ProcessingBuilder BokehBlur(int radius = 32, int components = 2, float gamma = 3, Rectangle? area = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(radius);
        ArgumentOutOfRangeException.ThrowIfLessThan(components, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(components, BokehKernels.MaxComponents);
        if (!(gamma > 0) || !float.IsFinite(gamma))
        {
            throw new ArgumentOutOfRangeException(nameof(gamma), gamma, "Gamma must be positive and finite.");
        }

        return Add(new NeighbourhoodStep(Invariant($"BokehBlur({radius}, {components}, {gamma})"), () =>
        {
            var (vertical, horizontal) = BokehKernels.Build(radius, components);
            return new SeparablePass(vertical, horizontal, BorderMode.Clamp, area, SeparableFinish.Gamma, gamma);
        }));
    }

    /// <summary>
    /// Edge detection: the edge strength of each pixel by an <see cref="EdgeKernel"/> family,
    /// written as colour over the pixel's own alpha.
    /// </summary>
    /// <param name="kernel">The family, for example <see cref="EdgeKernel.Sobel"/>.</param>
    /// <param name="grayscale">Detect on luma (BT.709 weights) and write grey; otherwise each colour channel separately.</param>
    /// <param name="area">Where to apply; null for the whole image.</param>
    /// <remarks>
    /// Detection reads premultiplied colour, so the outline of an opaque shape over transparency
    /// counts as an edge. Alpha is never changed. Strengths are clamped to 0..1, not rescaled.
    /// </remarks>
    public ProcessingBuilder DetectEdges(EdgeKernel kernel, bool grayscale = true, Rectangle? area = null)
    {
        ArgumentNullException.ThrowIfNull(kernel);
        return Add(new NeighbourhoodStep(Invariant($"DetectEdges({kernel.Name}, {grayscale})"), () => KernelPass.Edges(kernel, grayscale, BorderMode.Clamp, area)));
    }

    /// <summary>
    /// Pixelate: each <paramref name="size"/> × <paramref name="size"/> block becomes the mean of
    /// its pixels (averaged premultiplied). The block grid starts at the top-left corner of the
    /// area (or the image); blocks cut by its far edges average the pixels they contain.
    /// </summary>
    public ProcessingBuilder Pixelate(int size, Rectangle? area = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(size);
        return Add(new NeighbourhoodStep(Invariant($"Pixelate({size})"), () => new PixelatePass(size, area)));
    }

    /// <summary>
    /// Oil paint: each pixel takes the mean colour of the most common intensity level among the
    /// pixels within <paramref name="brushSize"/> of it.
    /// </summary>
    /// <param name="levels">How many intensity levels, 1 to 256. Fewer gives broader strokes.</param>
    /// <param name="brushSize">Radius of the brush: the window is (2 × brushSize + 1)² pixels.</param>
    /// <param name="area">Where to apply; null for the whole image.</param>
    /// <remarks>
    /// Intensity is the mean of the three colour channels (premultiplied), split into equal
    /// levels; a tie goes to the darker level.
    /// </remarks>
    public ProcessingBuilder OilPaint(int levels = 10, int brushSize = 15, Rectangle? area = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(levels, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(levels, 256);
        ArgumentOutOfRangeException.ThrowIfNegative(brushSize);
        return Add(new NeighbourhoodStep(Invariant($"OilPaint({levels}, {brushSize})"), () => new OilPaintPass(levels, brushSize, BorderMode.Clamp, area)));
    }

    private static float ValidSigma(float sigma) =>
        sigma > 0 && float.IsFinite(sigma) ? sigma : throw new ArgumentOutOfRangeException(nameof(sigma), sigma, "Sigma must be positive and finite.");

    private static string Invariant(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);
}
