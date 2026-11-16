using System.Numerics;

namespace Indiko.Imaging.Processing;

/// <summary>
/// A plane projective transform in double precision, acting on column vectors
/// <c>(x, y, 1)</c>: <c>x' = (M00 x + M01 y + M02) / w</c>, <c>y' = (M10 x + M11 y + M12) / w</c>,
/// <c>w = M20 x + M21 y + M22</c>. An affine transform has <c>M20 = M21 = 0</c>.
/// </summary>
internal readonly record struct Homography(
    double M00, double M01, double M02,
    double M10, double M11, double M12,
    double M20, double M21, double M22)
{
    public static Homography Identity { get; } = new(1, 0, 0, 0, 1, 0, 0, 0, 1);

    public bool IsAffine => M20 == 0 && M21 == 0;

    public static Homography Translation(double dx, double dy) => new(1, 0, dx, 0, 1, dy, 0, 0, 1);

    /// <summary>From the row-vector convention of <see cref="Matrix3x2"/>: <c>v' = v × M</c>.</summary>
    public static Homography From(Matrix3x2 m) => new(m.M11, m.M21, m.M31, m.M12, m.M22, m.M32, 0, 0, 1);

    /// <summary>
    /// From a <see cref="Matrix4x4"/> in the row-vector convention, acting on <c>(x, y, 0, 1)</c>
    /// and divided by the fourth component.
    /// </summary>
    public static Homography From(Matrix4x4 m) => new(m.M11, m.M21, m.M41, m.M12, m.M22, m.M42, m.M14, m.M24, m.M44);

    public Matrix3x2 ToMatrix3x2() => new((float)M00, (float)M10, (float)M01, (float)M11, (float)M02, (float)M12);

    public Matrix4x4 ToMatrix4x4() => new(
        (float)M00, (float)M10, 0, (float)M20,
        (float)M01, (float)M11, 0, (float)M21,
        0, 0, 1, 0,
        (float)M02, (float)M12, 0, (float)M22);

    /// <summary>This transform followed by <paramref name="next"/>.</summary>
    public Homography Then(Homography next) => new(
        next.M00 * M00 + next.M01 * M10 + next.M02 * M20,
        next.M00 * M01 + next.M01 * M11 + next.M02 * M21,
        next.M00 * M02 + next.M01 * M12 + next.M02 * M22,
        next.M10 * M00 + next.M11 * M10 + next.M12 * M20,
        next.M10 * M01 + next.M11 * M11 + next.M12 * M21,
        next.M10 * M02 + next.M11 * M12 + next.M12 * M22,
        next.M20 * M00 + next.M21 * M10 + next.M22 * M20,
        next.M20 * M01 + next.M21 * M11 + next.M22 * M21,
        next.M20 * M02 + next.M21 * M12 + next.M22 * M22);

    /// <summary>The inverse, by the adjugate; null when the transform collapses the plane.</summary>
    public Homography? Invert()
    {
        var c00 = M11 * M22 - M12 * M21;
        var c01 = M02 * M21 - M01 * M22;
        var c02 = M01 * M12 - M02 * M11;
        var c10 = M12 * M20 - M10 * M22;
        var c11 = M00 * M22 - M02 * M20;
        var c12 = M02 * M10 - M00 * M12;
        var c20 = M10 * M21 - M11 * M20;
        var c21 = M01 * M20 - M00 * M21;
        var c22 = M00 * M11 - M01 * M10;
        var det = M00 * c00 + M01 * c10 + M02 * c20;
        if (det == 0 || !double.IsFinite(det))
        {
            return null;
        }

        var k = 1 / det;
        return new Homography(c00 * k, c01 * k, c02 * k, c10 * k, c11 * k, c12 * k, c20 * k, c21 * k, c22 * k);
    }

    /// <summary>Map a point; <c>W</c> is the homogeneous divisor (positive in front of the viewer).</summary>
    public (double X, double Y, double W) Map(double x, double y)
    {
        var w = M20 * x + M21 * y + M22;
        return ((M00 * x + M01 * y + M02) / w, (M10 * x + M11 * y + M12) / w, w);
    }

    /// <summary>
    /// The transform taking the unit square's corners (0,0), (1,0), (1,1), (0,1) to the four given
    /// points, by the closed form in P. Heckbert, "Fundamentals of Texture Mapping and Image
    /// Warping" (1989), section 2.2.3.
    /// </summary>
    public static Homography SquareToQuad(
        double x0, double y0, double x1, double y1, double x2, double y2, double x3, double y3)
    {
        var sx = x0 - x1 + x2 - x3;
        var sy = y0 - y1 + y2 - y3;
        if (Math.Abs(sx) < 1e-12 && Math.Abs(sy) < 1e-12)
        {
            // A parallelogram: affine.
            return new Homography(x1 - x0, x3 - x0, x0, y1 - y0, y3 - y0, y0, 0, 0, 1);
        }

        var dx1 = x1 - x2;
        var dx2 = x3 - x2;
        var dy1 = y1 - y2;
        var dy2 = y3 - y2;
        var det = dx1 * dy2 - dx2 * dy1;
        var g = (sx * dy2 - dx2 * sy) / det;
        var h = (dx1 * sy - sx * dy1) / det;
        return new Homography(
            x1 - x0 + g * x1, x3 - x0 + h * x3, x0,
            y1 - y0 + g * y1, y3 - y0 + h * y3, y0,
            g, h, 1);
    }

    /// <summary>Exact sine and cosine at whole quarter turns, so that 90° maps grid to grid.</summary>
    public static (double Sin, double Cos) SinCos(double radians)
    {
        var quarters = radians / (Math.PI / 2);
        var rounded = Math.Round(quarters);
        if (Math.Abs(quarters - rounded) < 1e-12)
        {
            return (((long)rounded % 4 + 4) % 4) switch
            {
                0 => (0, 1),
                1 => (1, 0),
                2 => (0, -1),
                _ => (-1, 0),
            };
        }

        return Math.SinCos(radians);
    }

    /// <summary>
    /// Rotation clockwise on screen (y pointing down) by <paramref name="radians"/> about
    /// (<paramref name="cx"/>, <paramref name="cy"/>).
    /// </summary>
    public static Homography Rotation(double radians, double cx, double cy)
    {
        var (sin, cos) = SinCos(radians);
        return new Homography(
            cos, -sin, cx - cos * cx + sin * cy,
            sin, cos, cy - sin * cx - cos * cy,
            0, 0, 1);
    }

    /// <summary>
    /// Shear by angles from the axes about (<paramref name="cx"/>, <paramref name="cy"/>):
    /// <c>x' = x + tan(ax) y</c>, <c>y' = y + tan(ay) x</c>.
    /// </summary>
    public static Homography Skew(double radiansX, double radiansY, double cx, double cy)
    {
        var tx = Math.Tan(radiansX);
        var ty = Math.Tan(radiansY);
        return new Homography(1, tx, -tx * cy, ty, 1, -ty * cx, 0, 0, 1);
    }

    /// <summary>Scale about (<paramref name="cx"/>, <paramref name="cy"/>).</summary>
    public static Homography Scale(double sx, double sy, double cx, double cy) =>
        new(sx, 0, cx - sx * cx, 0, sy, cy - sy * cy, 0, 0, 1);
}
