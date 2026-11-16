namespace Indiko.Imaging.Processing;

/// <summary>
/// A reconstruction filter for resampling: a kernel and the radius beyond which it is zero, in
/// source pixels at a scale of 1.
/// </summary>
public sealed class Resampler
{
    private readonly Func<double, double> _kernel;

    private Resampler(string name, double radius, Func<double, double> kernel)
    {
        Name = name;
        Radius = radius;
        _kernel = kernel;
    }

    /// <summary>The filter's name.</summary>
    public string Name { get; }

    /// <summary>Support radius at a scale of 1.</summary>
    public double Radius { get; }

    /// <summary>The kernel at distance <paramref name="x"/>.</summary>
    public double Evaluate(double x) => _kernel(x);

    /// <summary>Whether this is nearest-neighbour sampling, which takes a separate, exact path.</summary>
    public bool IsNearest => ReferenceEquals(this, NearestNeighbor);

    /// <inheritdoc/>
    public override string ToString() => Name;

    /// <summary>The closest source pixel; no filtering.</summary>
    public static Resampler NearestNeighbor { get; } = new("NearestNeighbor", 0.5, x => Math.Abs(x) < 0.5 ? 1 : 0);

    /// <summary>Box: the mean of the covered pixels.</summary>
    public static Resampler Box { get; } = new("Box", 0.5, x => x is > -0.5 and <= 0.5 ? 1 : 0);

    /// <summary>Triangle (bilinear).</summary>
    public static Resampler Triangle { get; } = new("Triangle", 1, x => Math.Max(0, 1 - Math.Abs(x)));

    /// <summary>Hermite: a smooth cubic without overshoot.</summary>
    public static Resampler Hermite { get; } = Cubic("Hermite", 0, 0);

    /// <summary>Keys bicubic convolution with a = -0.5.</summary>
    public static Resampler Bicubic { get; } = new("Bicubic", 2, x => Keys(x, -0.5));

    /// <summary>Catmull-Rom: the interpolating member of the BC-spline family, B = 0, C = 0.5.</summary>
    public static Resampler CatmullRom { get; } = Cubic("CatmullRom", 0, 0.5);

    /// <summary>Mitchell-Netravali, B = C = 1/3.</summary>
    public static Resampler MitchellNetravali { get; } = Cubic("MitchellNetravali", 1.0 / 3, 1.0 / 3);

    /// <summary>Robidoux: a BC-spline tuned for downsampling.</summary>
    public static Resampler Robidoux { get; } = Cubic("Robidoux", 0.37821575509399867, 0.31089212245300067);

    /// <summary>Robidoux sharp: a sharper variant.</summary>
    public static Resampler RobidouxSharp { get; } = Cubic("RobidouxSharp", 0.2620145123990142, 0.3689927438004929);

    /// <summary>Cubic B-spline, B = 1, C = 0: smooth, blurs.</summary>
    public static Resampler Spline { get; } = Cubic("Spline", 1, 0);

    /// <summary>Lanczos with two lobes.</summary>
    public static Resampler Lanczos2 { get; } = Lanczos(2);

    /// <summary>Lanczos with three lobes; a good default for photographs.</summary>
    public static Resampler Lanczos3 { get; } = Lanczos(3);

    /// <summary>Lanczos with five lobes.</summary>
    public static Resampler Lanczos5 { get; } = Lanczos(5);

    /// <summary>Lanczos with eight lobes.</summary>
    public static Resampler Lanczos8 { get; } = Lanczos(8);

    /// <summary>Sinc with a Welch (parabolic) window, radius 3.</summary>
    public static Resampler Welch { get; } = new("Welch", 3, x =>
    {
        x = Math.Abs(x);
        return x < 3 ? Sinc(x) * (1 - x * x / 9) : 0;
    });

    /// <summary>Every built-in filter.</summary>
    public static IReadOnlyList<Resampler> All { get; } =
    [
        NearestNeighbor, Box, Triangle, Hermite, Bicubic, CatmullRom, MitchellNetravali, Robidoux,
        RobidouxSharp, Spline, Lanczos2, Lanczos3, Lanczos5, Lanczos8, Welch,
    ];

    private static Resampler Lanczos(int lobes) => new($"Lanczos{lobes}", lobes, x =>
    {
        x = Math.Abs(x);
        return x < lobes ? Sinc(x) * Sinc(x / lobes) : 0;
    });

    private static double Sinc(double x)
    {
        if (Math.Abs(x) < 1e-9)
        {
            return 1;
        }

        x *= Math.PI;
        return Math.Sin(x) / x;
    }

    private static double Keys(double x, double a)
    {
        x = Math.Abs(x);
        return x < 1 ? ((a + 2) * x - (a + 3)) * x * x + 1
            : x < 2 ? ((a * x - 5 * a) * x + 8 * a) * x - 4 * a
            : 0;
    }

    /// <summary>The Mitchell-Netravali family of cubics with parameters B and C.</summary>
    private static Resampler Cubic(string name, double b, double c) => new(name, b == 0 && c == 0 ? 1 : 2, x =>
    {
        x = Math.Abs(x);
        if (x < 1)
        {
            return ((12 - 9 * b - 6 * c) * x * x * x + (-18 + 12 * b + 6 * c) * x * x + (6 - 2 * b)) / 6;
        }

        if (x < 2)
        {
            return ((-b - 6 * c) * x * x * x + (6 * b + 30 * c) * x * x + (-12 * b - 48 * c) * x + (8 * b + 24 * c)) / 6;
        }

        return 0;
    });
}
