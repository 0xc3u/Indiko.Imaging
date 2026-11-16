using System.Numerics;

namespace Indiko.Imaging.Processing;

/// <summary>
/// Composes an affine transform of the plane step by step: each appended step applies after the
/// ones before it. Coordinates are in pixels, x to the right and y down, with pixel (i, j)
/// covering the square from (i, j) to (i + 1, j + 1). Positive angles turn clockwise on screen.
/// </summary>
/// <remarks>
/// Steps without an explicit centre act about the centre of the source image as the steps
/// before them have moved it. The transform is resolved against the size of the image it is
/// applied to, so one builder serves images of any size.
/// </remarks>
public sealed class AffineTransformBuilder
{
    private readonly List<Func<Size, Homography, Homography>> _steps = [];

    /// <summary>Number of steps appended.</summary>
    public int Count => _steps.Count;

    /// <summary>Move by (<paramref name="dx"/>, <paramref name="dy"/>) pixels.</summary>
    public AffineTransformBuilder AppendTranslation(float dx, float dy) => Append((_, _) => Homography.Translation(dx, dy));

    /// <summary>Move by <paramref name="offset"/> pixels.</summary>
    public AffineTransformBuilder AppendTranslation(Vector2 offset) => AppendTranslation(offset.X, offset.Y);

    /// <summary>Scale both axes by <paramref name="scale"/> about the image centre.</summary>
    public AffineTransformBuilder AppendScale(float scale) => AppendScale(scale, scale);

    /// <summary>Scale each axis about the image centre.</summary>
    public AffineTransformBuilder AppendScale(float scaleX, float scaleY)
    {
        CheckScale(scaleX, scaleY);
        return Append((size, current) =>
        {
            var (cx, cy) = Centre(size, current);
            return Homography.Scale(scaleX, scaleY, cx, cy);
        });
    }

    /// <summary>Scale each axis about <paramref name="centre"/>.</summary>
    public AffineTransformBuilder AppendScale(float scaleX, float scaleY, Vector2 centre)
    {
        CheckScale(scaleX, scaleY);
        return Append((_, _) => Homography.Scale(scaleX, scaleY, centre.X, centre.Y));
    }

    /// <summary>Rotate clockwise by <paramref name="degrees"/> about the image centre.</summary>
    public AffineTransformBuilder AppendRotationDegrees(float degrees) => AppendRotationRadians(ToRadians(degrees));

    /// <summary>Rotate clockwise by <paramref name="degrees"/> about <paramref name="centre"/>.</summary>
    public AffineTransformBuilder AppendRotationDegrees(float degrees, Vector2 centre) => AppendRotationRadians(ToRadians(degrees), centre);

    /// <summary>Rotate clockwise by <paramref name="radians"/> about the image centre.</summary>
    public AffineTransformBuilder AppendRotationRadians(double radians) => Append((size, current) =>
    {
        var (cx, cy) = Centre(size, current);
        return Homography.Rotation(radians, cx, cy);
    });

    /// <summary>Rotate clockwise by <paramref name="radians"/> about <paramref name="centre"/>.</summary>
    public AffineTransformBuilder AppendRotationRadians(double radians, Vector2 centre) =>
        Append((_, _) => Homography.Rotation(radians, centre.X, centre.Y));

    /// <summary>
    /// Shear about the image centre: columns lean by <paramref name="degreesX"/> from the vertical
    /// (<c>x' = x + tan(degreesX) y</c>) and rows by <paramref name="degreesY"/> from the horizontal
    /// (<c>y' = y + tan(degreesY) x</c>).
    /// </summary>
    public AffineTransformBuilder AppendSkewDegrees(float degreesX, float degreesY) =>
        AppendSkewRadians(ToRadians(degreesX), ToRadians(degreesY));

    /// <summary>Shear about <paramref name="centre"/>; see <see cref="AppendSkewDegrees(float, float)"/>.</summary>
    public AffineTransformBuilder AppendSkewDegrees(float degreesX, float degreesY, Vector2 centre) =>
        AppendSkewRadians(ToRadians(degreesX), ToRadians(degreesY), centre);

    /// <summary>Shear about the image centre by angles in radians; see <see cref="AppendSkewDegrees(float, float)"/>.</summary>
    public AffineTransformBuilder AppendSkewRadians(double radiansX, double radiansY) => Append((size, current) =>
    {
        var (cx, cy) = Centre(size, current);
        return Homography.Skew(radiansX, radiansY, cx, cy);
    });

    /// <summary>Shear about <paramref name="centre"/> by angles in radians.</summary>
    public AffineTransformBuilder AppendSkewRadians(double radiansX, double radiansY, Vector2 centre) =>
        Append((_, _) => Homography.Skew(radiansX, radiansY, centre.X, centre.Y));

    /// <summary>Apply an arbitrary matrix, in the row-vector convention of <see cref="Matrix3x2"/> (<c>p' = p × M</c>).</summary>
    public AffineTransformBuilder AppendMatrix(Matrix3x2 matrix)
    {
        var step = Homography.From(matrix);
        return Append((_, _) => step);
    }

    /// <summary>The composed transform for an image of <paramref name="sourceSize"/>, mapping source to destination coordinates.</summary>
    public Matrix3x2 BuildMatrix(Size sourceSize) => Resolve(sourceSize).ToMatrix3x2();

    internal Homography Resolve(Size size)
    {
        var current = Homography.Identity;
        foreach (var step in _steps)
        {
            current = current.Then(step(size, current));
        }

        return current;
    }

    /// <summary>A copy of the steps so far, so that later changes to this builder do not reach a recorded step.</summary>
    internal Func<Size, Homography> Snapshot()
    {
        var copy = new AffineTransformBuilder();
        copy._steps.AddRange(_steps);
        return copy.Resolve;
    }

    internal static (double X, double Y) Centre(Size size, Homography current)
    {
        var (x, y, _) = current.Map(size.Width / 2.0, size.Height / 2.0);
        return (x, y);
    }

    internal static double ToRadians(float degrees) => degrees * (Math.PI / 180);

    private static void CheckScale(float scaleX, float scaleY)
    {
        if (!(float.IsFinite(scaleX) && float.IsFinite(scaleY)) || scaleX == 0 || scaleY == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(scaleX), "Scale factors must be finite and not zero.");
        }
    }

    private AffineTransformBuilder Append(Func<Size, Homography, Homography> step)
    {
        _steps.Add(step);
        return this;
    }
}

/// <summary>
/// Composes a projective transform (a homography) of the plane step by step: each appended step
/// applies after the ones before it. Coordinates as for <see cref="AffineTransformBuilder"/>.
/// </summary>
/// <remarks>
/// A <see cref="Matrix4x4"/> describes a plane homography acting on <c>(x, y, 0, 1)</c> in the
/// row-vector convention, followed by division by the fourth component: the entries that matter
/// are M11, M12, M14, M21, M22, M24, M41, M42 and M44.
/// </remarks>
public sealed class ProjectiveTransformBuilder
{
    private readonly List<Func<Size, Homography>> _steps = [];

    /// <summary>Number of steps appended.</summary>
    public int Count => _steps.Count;

    /// <summary>
    /// Shorten one side of the source image's rectangle by <paramref name="fraction"/> of its
    /// length, keeping the opposite side: the perspective of a plane turned away from the viewer
    /// about the opposite side. <paramref name="corner"/> says which ends of the side move.
    /// </summary>
    /// <param name="side">The side that becomes shorter.</param>
    /// <param name="corner">Which of its corners move.</param>
    /// <param name="fraction">How much shorter, 0 (unchanged) to below 1.</param>
    public ProjectiveTransformBuilder AppendTaper(TaperSide side, TaperCorner corner, float fraction)
    {
        if (!(fraction >= 0 && fraction < 1))
        {
            throw new ArgumentOutOfRangeException(nameof(fraction), fraction, "The fraction must be at least 0 and below 1.");
        }

        if (!Enum.IsDefined(side) || !Enum.IsDefined(corner))
        {
            throw new ArgumentOutOfRangeException(nameof(side));
        }

        return Append(size => Taper(size, side, corner, fraction));
    }

    /// <summary>Apply an arbitrary homography given as a <see cref="Matrix4x4"/> (see the remarks on this class).</summary>
    public ProjectiveTransformBuilder AppendMatrix(Matrix4x4 matrix)
    {
        var step = Homography.From(matrix);
        return Append(_ => step);
    }

    /// <summary>Apply an arbitrary affine matrix, in the row-vector convention of <see cref="Matrix3x2"/>.</summary>
    public ProjectiveTransformBuilder AppendMatrix(Matrix3x2 matrix)
    {
        var step = Homography.From(matrix);
        return Append(_ => step);
    }

    /// <summary>
    /// The composed transform for an image of <paramref name="sourceSize"/>, mapping source to
    /// destination coordinates (see the remarks on this class for the convention).
    /// </summary>
    public Matrix4x4 BuildMatrix(Size sourceSize) => Resolve(sourceSize).ToMatrix4x4();

    internal Homography Resolve(Size size)
    {
        var current = Homography.Identity;
        foreach (var step in _steps)
        {
            current = current.Then(step(size));
        }

        return current;
    }

    internal Func<Size, Homography> Snapshot()
    {
        var copy = new ProjectiveTransformBuilder();
        copy._steps.AddRange(_steps);
        return copy.Resolve;
    }

    private static Homography Taper(Size size, TaperSide side, TaperCorner corner, float fraction)
    {
        double w = size.Width;
        double h = size.Height;

        // How far each end of the side moves along it: the first (left or top) and the second end.
        var (first, second) = corner switch
        {
            TaperCorner.LeftOrTop => (fraction, 0.0),
            TaperCorner.RightOrBottom => (0.0, fraction),
            _ => (fraction / 2.0, fraction / 2.0),
        };

        // Corners: top-left, top-right, bottom-right, bottom-left.
        double x0 = 0, y0 = 0, x1 = w, y1 = 0, x2 = w, y2 = h, x3 = 0, y3 = h;
        switch (side)
        {
            case TaperSide.Left:
                y0 = first * h;
                y3 = h - second * h;
                break;
            case TaperSide.Right:
                y1 = first * h;
                y2 = h - second * h;
                break;
            case TaperSide.Top:
                x0 = first * w;
                x1 = w - second * w;
                break;
            default:
                x3 = first * w;
                x2 = w - second * w;
                break;
        }

        var toUnit = new Homography(1 / w, 0, 0, 0, 1 / h, 0, 0, 0, 1);
        return toUnit.Then(Homography.SquareToQuad(x0, y0, x1, y1, x2, y2, x3, y3));
    }

    private ProjectiveTransformBuilder Append(Func<Size, Homography> step)
    {
        _steps.Add(step);
        return this;
    }
}
