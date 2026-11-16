namespace Indiko.Imaging.Processing.Quantization;

/// <summary>
/// How quantisation error is hidden when a colour is replaced by a nearby palette colour: either
/// spread to neighbouring pixels (<see cref="ErrorDiffusion"/>) or traded against a fixed
/// threshold pattern (<see cref="OrderedDither"/>).
/// </summary>
/// <remarks>
/// Error diffusion carries error from pixel to pixel, so a frame is processed in one sequence.
/// Ordered dithering looks at each pixel alone and runs in parallel.
/// </remarks>
public abstract class Ditherer
{
    private protected Ditherer(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        Name = name;
    }

    /// <summary>What the ditherer is, for diagnostics.</summary>
    public string Name { get; }

    /// <inheritdoc/>
    public override string ToString() => Name;

    // ---------------- error diffusion ----------------
    // Each matrix lists the rows from the current one down; the current pixel sits at the given
    // column of the first row, and only pixels not yet visited receive error.

    /// <summary>
    /// Floyd and Steinberg, "An adaptive algorithm for spatial greyscale" (1976): 7 right;
    /// 3, 5, 1 below; over 16.
    /// </summary>
    public static ErrorDiffusion FloydSteinberg { get; } = new("FloydSteinberg", new[,]
    {
        { 0, 0, 7 },
        { 3, 5, 1 },
    }, 16, 1);

    /// <summary>
    /// Jarvis, Judice and Ninke, "A survey of techniques for the display of continuous tone
    /// pictures on bilevel displays" (1976): a 5×3 matrix over 48.
    /// </summary>
    public static ErrorDiffusion JarvisJudiceNinke { get; } = new("JarvisJudiceNinke", new[,]
    {
        { 0, 0, 0, 7, 5 },
        { 3, 5, 7, 5, 3 },
        { 1, 3, 5, 3, 1 },
    }, 48, 2);

    /// <summary>Stucki (1981): the Jarvis–Judice–Ninke footprint with weights over 42.</summary>
    public static ErrorDiffusion Stucki { get; } = new("Stucki", new[,]
    {
        { 0, 0, 0, 8, 4 },
        { 2, 4, 8, 4, 2 },
        { 1, 2, 4, 2, 1 },
    }, 42, 2);

    /// <summary>Burkes (1988): the first two rows of Stucki's footprint, over 32.</summary>
    public static ErrorDiffusion Burkes { get; } = new("Burkes", new[,]
    {
        { 0, 0, 0, 8, 4 },
        { 2, 4, 8, 4, 2 },
    }, 32, 2);

    /// <summary>Sierra's three-row filter (1989), over 32.</summary>
    public static ErrorDiffusion Sierra3 { get; } = new("Sierra3", new[,]
    {
        { 0, 0, 0, 5, 3 },
        { 2, 4, 5, 4, 2 },
        { 0, 2, 3, 2, 0 },
    }, 32, 2);

    /// <summary>Sierra's two-row filter (1990), over 16.</summary>
    public static ErrorDiffusion Sierra2 { get; } = new("Sierra2", new[,]
    {
        { 0, 0, 0, 4, 3 },
        { 1, 2, 3, 2, 1 },
    }, 16, 2);

    /// <summary>Sierra's "filter lite" (1990): 2 right; 1, 1 below; over 4.</summary>
    public static ErrorDiffusion SierraLite { get; } = new("SierraLite", new[,]
    {
        { 0, 0, 2 },
        { 1, 1, 0 },
    }, 4, 1);

    /// <summary>
    /// Atkinson's filter: six neighbours receive 1/8 each, so only three quarters of the error is
    /// spread. The lost quarter keeps highlights and shadows clean at the cost of tonal accuracy.
    /// </summary>
    public static ErrorDiffusion Atkinson { get; } = new("Atkinson", new[,]
    {
        { 0, 0, 1, 1 },
        { 1, 1, 1, 0 },
        { 0, 1, 0, 0 },
    }, 8, 1);

    /// <summary>
    /// Stevenson and Arce, "Binary display of hexagonally sampled continuous-tone images" (1985):
    /// a 7×4 matrix over 200, designed for hexagonal grids.
    /// </summary>
    public static ErrorDiffusion StevensonArce { get; } = new("StevensonArce", new[,]
    {
        { 0, 0, 0, 0, 0, 32, 0 },
        { 12, 0, 26, 0, 30, 0, 16 },
        { 0, 12, 0, 26, 0, 12, 0 },
        { 5, 0, 12, 0, 12, 0, 5 },
    }, 200, 3);

    // ---------------- ordered ----------------

    /// <summary>Bayer's 2×2 threshold matrix (Bayer, "An optimum method for two-level rendition", 1973).</summary>
    public static OrderedDither Bayer2x2 { get; } = OrderedDither.Bayer(2);

    /// <summary>Bayer's 4×4 threshold matrix.</summary>
    public static OrderedDither Bayer4x4 { get; } = OrderedDither.Bayer(4);

    /// <summary>Bayer's 8×8 threshold matrix.</summary>
    public static OrderedDither Bayer8x8 { get; } = OrderedDither.Bayer(8);

    /// <summary>Bayer's 16×16 threshold matrix.</summary>
    public static OrderedDither Bayer16x16 { get; } = OrderedDither.Bayer(16);

    /// <summary>A 3×3 dispersed-dot threshold matrix: 0 7 3 / 6 5 2 / 4 1 8.</summary>
    public static OrderedDither Ordered3x3 { get; } = new("Ordered3x3", new[,]
    {
        { 0, 7, 3 },
        { 6, 5, 2 },
        { 4, 1, 8 },
    });
}

/// <summary>
/// Error diffusion: the difference between a pixel and the palette colour chosen for it is spread
/// to pixels not yet visited, in fixed proportions.
/// </summary>
public sealed class ErrorDiffusion : Ditherer
{
    private readonly int[,] _weights;

    /// <summary>A diffusion matrix.</summary>
    /// <param name="name">What the matrix is, for diagnostics.</param>
    /// <param name="weights">
    /// Rows from the current row downwards. The current pixel sits at column
    /// <paramref name="origin"/> of the first row; that cell and the cells left of it must be 0.
    /// </param>
    /// <param name="divisor">The weights are divided by this. Usually their sum.</param>
    /// <param name="origin">The column of the current pixel.</param>
    /// <exception cref="ArgumentException">The matrix sends error to pixels already visited, or a weight is negative.</exception>
    public ErrorDiffusion(string name, int[,] weights, int divisor, int origin)
        : base(name)
    {
        ArgumentNullException.ThrowIfNull(weights);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(divisor);
        if (origin < 0 || origin >= weights.GetLength(1) || weights.GetLength(0) == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(origin), "The origin must be a column of the matrix.");
        }

        for (var x = 0; x <= origin; x++)
        {
            if (weights[0, x] != 0)
            {
                throw new ArgumentException("Error can only go to pixels not yet visited.", nameof(weights));
            }
        }

        var taps = new List<(int Dy, int Dx, int W)>();
        for (var y = 0; y < weights.GetLength(0); y++)
        {
            for (var x = 0; x < weights.GetLength(1); x++)
            {
                if (weights[y, x] < 0)
                {
                    throw new ArgumentException("Weights must not be negative.", nameof(weights));
                }

                if (weights[y, x] > 0)
                {
                    taps.Add((y, x - origin, weights[y, x]));
                }
            }
        }

        _weights = (int[,])weights.Clone();
        Divisor = divisor;
        Origin = origin;
        Taps = [.. taps];
    }

    private ErrorDiffusion(ErrorDiffusion other, bool serpentine)
        : base(other.Name)
    {
        _weights = other._weights;
        Divisor = other.Divisor;
        Origin = other.Origin;
        Taps = other.Taps;
        Serpentine = serpentine;
    }

    /// <summary>A copy of the weights, rows from the current row downwards.</summary>
    public int[,] Weights => (int[,])_weights.Clone();

    /// <summary>The weights are divided by this.</summary>
    public int Divisor { get; }

    /// <summary>The column of the current pixel in the first row of <see cref="Weights"/>.</summary>
    public int Origin { get; }

    /// <summary>
    /// Whether every other row is processed right to left, with the matrix mirrored. Breaks up the
    /// diagonal "worms" a fixed direction leaves in flat areas.
    /// </summary>
    public bool Serpentine { get; }

    /// <summary>The number of rows the matrix reaches, the current one included.</summary>
    public int Rows => _weights.GetLength(0);

    /// <summary>The non-zero weights as offsets from the current pixel.</summary>
    internal (int Dy, int Dx, int W)[] Taps { get; }

    /// <summary>This matrix, processed in serpentine order or not.</summary>
    public ErrorDiffusion WithSerpentine(bool serpentine = true) =>
        serpentine == Serpentine ? this : new ErrorDiffusion(this, serpentine);

    /// <inheritdoc/>
    public override string ToString() => Serpentine ? Name + " (serpentine)" : Name;
}

/// <summary>
/// Ordered dithering: each pixel is offset by a threshold taken from a matrix tiled over the
/// image, before its nearest palette colour is chosen. No pixel depends on another.
/// </summary>
public sealed class OrderedDither : Ditherer
{
    private readonly int[,] _matrix;

    /// <summary>A threshold matrix.</summary>
    /// <param name="name">What the matrix is, for diagnostics.</param>
    /// <param name="matrix">Ranks 0..n−1 for an n-cell matrix: the order in which cells turn on as the level rises.</param>
    /// <exception cref="ArgumentException">The matrix is empty or not a permutation of 0..n−1.</exception>
    public OrderedDither(string name, int[,] matrix)
        : base(name)
    {
        ArgumentNullException.ThrowIfNull(matrix);
        var rows = matrix.GetLength(0);
        var columns = matrix.GetLength(1);
        var count = rows * columns;
        if (count == 0)
        {
            throw new ArgumentException("The matrix is empty.", nameof(matrix));
        }

        var seen = new bool[count];
        foreach (var v in matrix)
        {
            if (v < 0 || v >= count || seen[v])
            {
                throw new ArgumentException("The matrix must hold each rank 0..n−1 exactly once.", nameof(matrix));
            }

            seen[v] = true;
        }

        _matrix = (int[,])matrix.Clone();
        Thresholds = new float[count];
        for (var y = 0; y < rows; y++)
        {
            for (var x = 0; x < columns; x++)
            {
                Thresholds[y * columns + x] = (matrix[y, x] + 0.5f) / count - 0.5f;
            }
        }
    }

    /// <summary>A copy of the matrix of ranks.</summary>
    public int[,] Matrix => (int[,])_matrix.Clone();

    /// <summary>Rows of the matrix.</summary>
    public int Height => _matrix.GetLength(0);

    /// <summary>Columns of the matrix.</summary>
    public int Width => _matrix.GetLength(1);

    /// <summary>Per cell, row by row: (rank + ½) / n − ½, an offset in −½..½.</summary>
    internal float[] Thresholds { get; }

    /// <summary>
    /// Bayer's matrix of side <paramref name="size"/>, a power of two, built by the recursion
    /// M(2n) = [4M(n), 4M(n)+2; 4M(n)+3, 4M(n)+1] from M(1) = [0].
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="size"/> is not a power of two from 1 to 256.</exception>
    public static OrderedDither Bayer(int size)
    {
        if (size < 1 || size > 256 || (size & (size - 1)) != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(size), "The side must be a power of two from 1 to 256.");
        }

        var m = new int[1, 1];
        for (var n = 1; n < size; n *= 2)
        {
            var next = new int[n * 2, n * 2];
            for (var y = 0; y < n; y++)
            {
                for (var x = 0; x < n; x++)
                {
                    var v = 4 * m[y, x];
                    next[y, x] = v;
                    next[y, x + n] = v + 2;
                    next[y + n, x] = v + 3;
                    next[y + n, x + n] = v + 1;
                }
            }

            m = next;
        }

        return new OrderedDither($"Bayer{size}x{size}", m);
    }
}
