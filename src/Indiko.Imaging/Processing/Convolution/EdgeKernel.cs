namespace Indiko.Imaging.Processing.Convolution;

/// <summary>How the responses of an <see cref="EdgeKernel"/>'s kernels combine into one value.</summary>
public enum EdgeKernelKind
{
    /// <summary>One kernel; the edge strength is the absolute value of its response.</summary>
    OneKernel,

    /// <summary>
    /// A horizontal-gradient and a vertical-gradient kernel; the edge strength is the gradient
    /// magnitude <c>√(gx² + gy²)</c>.
    /// </summary>
    TwoDirection,

    /// <summary>
    /// Eight kernels, one per compass direction in steps of 45°; the edge strength is the largest
    /// response, never below zero.
    /// </summary>
    Compass,
}

/// <summary>
/// A family of edge-detection kernels and the rule that combines their responses. The common
/// families are provided; others can be built with <see cref="FromKernel"/>, <see cref="TwoDirection"/>
/// and <see cref="Compass"/>.
/// </summary>
/// <remarks>
/// Responses are not rescaled: a step of height <c>h</c> gives the kernel's own gain times
/// <c>h</c> (4h for Sobel), and the result is clamped to the storage range.
/// </remarks>
public sealed class EdgeKernel
{
    private readonly Kernel[] _kernels;

    private EdgeKernel(string name, EdgeKernelKind kind, Kernel[] kernels)
    {
        Name = name;
        Kind = kind;
        _kernels = kernels;
    }

    /// <summary>What the family is called, for diagnostics.</summary>
    public string Name { get; }

    /// <summary>How the responses combine.</summary>
    public EdgeKernelKind Kind { get; }

    /// <summary>
    /// The kernels: one for <see cref="EdgeKernelKind.OneKernel"/>; the horizontal-gradient (x) then
    /// the vertical-gradient (y) kernel for <see cref="EdgeKernelKind.TwoDirection"/>; eight for
    /// <see cref="EdgeKernelKind.Compass"/>, starting with north and turning anticlockwise in 45° steps.
    /// </summary>
    public IReadOnlyList<Kernel> Kernels => _kernels;

    /// <summary>A single-kernel family.</summary>
    public static EdgeKernel FromKernel(string name, Kernel kernel)
    {
        ArgumentNullException.ThrowIfNull(kernel);
        return new EdgeKernel(name, EdgeKernelKind.OneKernel, [kernel]);
    }

    /// <summary>A two-direction family from its x-gradient and y-gradient kernels.</summary>
    public static EdgeKernel TwoDirection(string name, Kernel x, Kernel y)
    {
        ArgumentNullException.ThrowIfNull(x);
        ArgumentNullException.ThrowIfNull(y);
        return new EdgeKernel(name, EdgeKernelKind.TwoDirection, [x, y]);
    }

    /// <summary>
    /// A compass family from its north kernel, a 3 × 3 kernel whose outer ring is turned in 45°
    /// steps to give the other seven.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="north"/> is not 3 × 3.</exception>
    public static EdgeKernel Compass(string name, Kernel north)
    {
        ArgumentNullException.ThrowIfNull(north);
        if (north.Width != 3 || north.Height != 3)
        {
            throw new ArgumentException("A compass family turns a 3 × 3 kernel.", nameof(north));
        }

        // The outer ring, clockwise from the top-left corner.
        ReadOnlySpan<int> ring = [0, 1, 2, 5, 8, 7, 6, 3];
        var kernels = new Kernel[8];
        var source = north.Weights;
        for (var turn = 0; turn < 8; turn++)
        {
            var w = new float[9];
            w[4] = source[4];
            for (var i = 0; i < 8; i++)
            {
                // Anticlockwise by one position per 45°: each weight moves one step back along the ring.
                w[ring[(i + 8 - turn) % 8]] = source[ring[i]];
            }

            kernels[turn] = new Kernel(3, 3, w);
        }

        return new EdgeKernel(name, EdgeKernelKind.Compass, kernels);
    }

    /// <summary>Kayyali: a diagonal operator, <c>[6 0 −6; 0 0 0; −6 0 6]</c> and its mirror image.</summary>
    public static EdgeKernel Kayyali { get; } = TwoDirection(
        nameof(Kayyali),
        new Kernel(3, 3, [6, 0, -6, 0, 0, 0, -6, 0, 6]),
        new Kernel(3, 3, [-6, 0, 6, 0, 0, 0, 6, 0, -6]));

    /// <summary>Kirsch compass: north kernel <c>[5 5 5; −3 0 −3; −3 −3 −3]</c> in eight directions.</summary>
    public static EdgeKernel Kirsch { get; } = Compass(nameof(Kirsch), new Kernel(3, 3, [5, 5, 5, -3, 0, -3, -3, -3, -3]));

    /// <summary>Laplacian over the eight neighbours: <c>[−1 −1 −1; −1 8 −1; −1 −1 −1]</c>.</summary>
    public static EdgeKernel Laplacian3x3 { get; } = FromKernel(nameof(Laplacian3x3), new Kernel(3, 3, [-1, -1, -1, -1, 8, -1, -1, -1, -1]));

    /// <summary>Laplacian over a 5 × 5 window: −1 everywhere and 24 in the centre.</summary>
    public static EdgeKernel Laplacian5x5 { get; } = FromKernel(nameof(Laplacian5x5), Laplacian5());

    /// <summary>Laplacian of Gaussian, the common 5 × 5 integer approximation with centre 16.</summary>
    public static EdgeKernel LaplacianOfGaussian { get; } = FromKernel(nameof(LaplacianOfGaussian), new Kernel(5, 5,
    [
        0, 0, -1, 0, 0,
        0, -1, -2, -1, 0,
        -1, -2, 16, -2, -1,
        0, -1, -2, -1, 0,
        0, 0, -1, 0, 0,
    ]));

    /// <summary>Prewitt: <c>[−1 0 1]</c> differences averaged over three rows, and the transpose.</summary>
    public static EdgeKernel Prewitt { get; } = TwoDirection(
        nameof(Prewitt),
        new Kernel(3, 3, [-1, 0, 1, -1, 0, 1, -1, 0, 1]),
        new Kernel(3, 3, [-1, -1, -1, 0, 0, 0, 1, 1, 1]));

    /// <summary>
    /// Roberts cross: the two diagonal differences <c>[1 0; 0 −1]</c> and <c>[0 1; −1 0]</c>,
    /// placed in 3 × 3 kernels with the 2 × 2 block at the centre and bottom-right.
    /// </summary>
    public static EdgeKernel RobertsCross { get; } = TwoDirection(
        nameof(RobertsCross),
        new Kernel(3, 3, [0, 0, 0, 0, 1, 0, 0, 0, -1]),
        new Kernel(3, 3, [0, 0, 0, 0, 0, 1, 0, -1, 0]));

    /// <summary>Robinson compass: north kernel <c>[1 2 1; 0 0 0; −1 −2 −1]</c> in eight directions.</summary>
    public static EdgeKernel Robinson { get; } = Compass(nameof(Robinson), new Kernel(3, 3, [1, 2, 1, 0, 0, 0, -1, -2, -1]));

    /// <summary>Scharr: <c>[−3 0 3; −10 0 10; −3 0 3]</c> and the transpose.</summary>
    public static EdgeKernel Scharr { get; } = TwoDirection(
        nameof(Scharr),
        new Kernel(3, 3, [-3, 0, 3, -10, 0, 10, -3, 0, 3]),
        new Kernel(3, 3, [-3, -10, -3, 0, 0, 0, 3, 10, 3]));

    /// <summary>Sobel: <c>[−1 0 1; −2 0 2; −1 0 1]</c> and the transpose.</summary>
    public static EdgeKernel Sobel { get; } = TwoDirection(
        nameof(Sobel),
        new Kernel(3, 3, [-1, 0, 1, -2, 0, 2, -1, 0, 1]),
        new Kernel(3, 3, [-1, -2, -1, 0, 0, 0, 1, 2, 1]));

    /// <inheritdoc/>
    public override string ToString() => Name;

    private static Kernel Laplacian5()
    {
        var w = new float[25];
        Array.Fill(w, -1f);
        w[12] = 24;
        return new Kernel(5, 5, w);
    }
}
