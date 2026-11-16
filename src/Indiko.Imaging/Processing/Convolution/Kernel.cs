using System.Globalization;

namespace Indiko.Imaging.Processing.Convolution;

/// <summary>
/// A convolution kernel: a rectangle of float weights with odd width and height, centred on its
/// middle element. Immutable.
/// </summary>
/// <remarks>
/// A kernel is applied as written: the weight at column <c>i</c>, row <c>j</c> multiplies the
/// pixel at offset <c>(i − Width / 2, j − Height / 2)</c> from the output pixel. For symmetric
/// kernels this is the same as convolution with the mirrored kernel; for asymmetric ones (edge
/// kernels) it keeps the orientation the weights are written in.
/// </remarks>
public sealed class Kernel
{
    private readonly float[] _weights;

    /// <summary>A kernel of <paramref name="width"/> × <paramref name="height"/> weights, row by row.</summary>
    /// <param name="width">Columns; odd and positive.</param>
    /// <param name="height">Rows; odd and positive.</param>
    /// <param name="weights">The weights, row-major.</param>
    /// <param name="normalize">Divide every weight by their sum, so that a flat image stays flat.</param>
    /// <exception cref="ArgumentException">A size is even or not positive, the weight count does not
    /// match, a weight is not finite, or <paramref name="normalize"/> is set and the weights sum to zero.</exception>
    public Kernel(int width, int height, ReadOnlySpan<float> weights, bool normalize = false)
    {
        if (width <= 0 || height <= 0 || width % 2 == 0 || height % 2 == 0)
        {
            throw new ArgumentException($"A kernel needs odd, positive dimensions; {width}×{height} is not.");
        }

        if (weights.Length != width * height)
        {
            throw new ArgumentException($"A {width}×{height} kernel has {width * height} weights, not {weights.Length}.", nameof(weights));
        }

        foreach (var w in weights)
        {
            if (!float.IsFinite(w))
            {
                throw new ArgumentException("Kernel weights must be finite.", nameof(weights));
            }
        }

        Width = width;
        Height = height;
        _weights = weights.ToArray();
        if (normalize)
        {
            var sum = SumOf(_weights);
            if (sum == 0)
            {
                throw new ArgumentException("Weights that sum to zero cannot be normalised.", nameof(weights));
            }

            for (var i = 0; i < _weights.Length; i++)
            {
                _weights[i] = (float)(_weights[i] / sum);
            }
        }
    }

    /// <summary>A kernel from a two-dimensional array, indexed <c>[row, column]</c>.</summary>
    /// <param name="weights">The weights; both dimensions odd.</param>
    /// <param name="normalize">Divide every weight by their sum.</param>
    public Kernel(float[,] weights, bool normalize = false)
        : this(
            (weights ?? throw new ArgumentNullException(nameof(weights))).GetLength(1),
            weights.GetLength(0),
            Flatten(weights),
            normalize)
    {
    }

    /// <summary>Columns.</summary>
    public int Width { get; }

    /// <summary>Rows.</summary>
    public int Height { get; }

    /// <summary>Half the width, rounded down: how far the kernel reaches left and right.</summary>
    public int RadiusX => Width / 2;

    /// <summary>Half the height, rounded down: how far the kernel reaches up and down.</summary>
    public int RadiusY => Height / 2;

    /// <summary>The weights, row by row.</summary>
    public ReadOnlySpan<float> Weights => _weights;

    /// <summary>Whether the kernel is one row: a horizontal one-dimensional kernel.</summary>
    public bool IsRow => Height == 1;

    /// <summary>Whether the kernel is one column: a vertical one-dimensional kernel.</summary>
    public bool IsColumn => Width == 1;

    /// <summary>The sum of the weights.</summary>
    public float Sum => (float)SumOf(_weights);

    /// <summary>The weight at column <paramref name="x"/>, row <paramref name="y"/>.</summary>
    public float this[int x, int y]
    {
        get
        {
            if ((uint)x >= (uint)Width || (uint)y >= (uint)Height)
            {
                throw new ArgumentOutOfRangeException(nameof(x), $"({x}, {y}) lies outside a {Width}×{Height} kernel.");
            }

            return _weights[y * Width + x];
        }
    }

    /// <summary>The 1 × 1 identity kernel.</summary>
    public static Kernel Identity { get; } = new(1, 1, [1f]);

    /// <summary>A horizontal kernel: one row of <paramref name="weights"/> (an odd number of them).</summary>
    public static Kernel Row(params ReadOnlySpan<float> weights) => new(weights.Length, 1, weights);

    /// <summary>A vertical kernel: one column of <paramref name="weights"/> (an odd number of them).</summary>
    public static Kernel Column(params ReadOnlySpan<float> weights) => new(1, weights.Length, weights);

    /// <summary>
    /// A horizontal Gaussian: weights proportional to <c>exp(−x² / 2σ²)</c> for
    /// <c>x = −radius … radius</c>, normalised to sum to 1.
    /// </summary>
    /// <param name="sigma">Standard deviation in pixels; positive.</param>
    /// <param name="radius">How far the kernel reaches; by default <c>⌈3σ⌉</c>, which keeps 99.7 % of the weight.</param>
    public static Kernel Gaussian(float sigma, int? radius = null)
    {
        if (!(sigma > 0) || !float.IsFinite(sigma))
        {
            throw new ArgumentOutOfRangeException(nameof(sigma), sigma, "Sigma must be positive and finite.");
        }

        var r = radius ?? GaussianRadius(sigma);
        ArgumentOutOfRangeException.ThrowIfNegative(r, nameof(radius));
        var weights = new float[2 * r + 1];
        var twoSigmaSquared = 2.0 * sigma * sigma;
        double sum = 0;
        var values = new double[weights.Length];
        for (var i = -r; i <= r; i++)
        {
            values[i + r] = Math.Exp(-(i * (double)i) / twoSigmaSquared);
            sum += values[i + r];
        }

        for (var i = 0; i < weights.Length; i++)
        {
            weights[i] = (float)(values[i] / sum);
        }

        return Row(weights);
    }

    /// <summary>A horizontal box: <c>2 × radius + 1</c> equal weights summing to 1.</summary>
    public static Kernel Box(int radius)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(radius);
        var weights = new float[2 * radius + 1];
        Array.Fill(weights, 1f / weights.Length);
        return Row(weights);
    }

    /// <summary>The kernel with rows and columns exchanged.</summary>
    public Kernel Transpose()
    {
        var t = new float[_weights.Length];
        for (var y = 0; y < Height; y++)
        {
            for (var x = 0; x < Width; x++)
            {
                t[x * Height + y] = _weights[y * Width + x];
            }
        }

        return new Kernel(Height, Width, t);
    }

    /// <summary>The kernel with every weight divided by their sum.</summary>
    /// <exception cref="InvalidOperationException">The weights sum to zero.</exception>
    public Kernel Normalize()
    {
        if (SumOf(_weights) == 0)
        {
            throw new InvalidOperationException("Weights that sum to zero cannot be normalised.");
        }

        return new Kernel(Width, Height, _weights, normalize: true);
    }

    /// <summary>
    /// The two-dimensional kernel equal to applying <paramref name="horizontal"/> and then
    /// <paramref name="vertical"/>: the outer product of their weights.
    /// </summary>
    public static Kernel Outer(Kernel horizontal, Kernel vertical)
    {
        ArgumentNullException.ThrowIfNull(horizontal);
        ArgumentNullException.ThrowIfNull(vertical);
        var h = horizontal.Weights;
        var v = vertical.Weights;
        var weights = new float[h.Length * v.Length];
        for (var y = 0; y < v.Length; y++)
        {
            for (var x = 0; x < h.Length; x++)
            {
                weights[y * h.Length + x] = h[x] * v[y];
            }
        }

        return new Kernel(h.Length, v.Length, weights);
    }

    /// <inheritdoc/>
    public override string ToString() =>
        string.Create(CultureInfo.InvariantCulture, $"Kernel {Width}×{Height}");

    internal static int GaussianRadius(float sigma) => Math.Max(1, (int)Math.Ceiling(3 * sigma));

    internal float[] ToArray() => (float[])_weights.Clone();

    private static double SumOf(float[] weights)
    {
        double sum = 0;
        foreach (var w in weights)
        {
            sum += w;
        }

        return sum;
    }

    private static float[] Flatten(float[,] weights)
    {
        var rows = weights.GetLength(0);
        var columns = weights.GetLength(1);
        var flat = new float[rows * columns];
        for (var y = 0; y < rows; y++)
        {
            for (var x = 0; x < columns; x++)
            {
                flat[y * columns + x] = weights[y, x];
            }
        }

        return flat;
    }
}
