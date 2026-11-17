namespace Indiko.Imaging.ColorSpaces;

/// <summary>
/// A 3×3 matrix in double precision, applied to column vectors: <c>out[i] = Σ M[i, j] × in[j]</c>.
/// Used for the colorimetric transforms of this namespace.
/// </summary>
public readonly record struct Matrix3x3(
    double M11, double M12, double M13,
    double M21, double M22, double M23,
    double M31, double M32, double M33)
{
    /// <summary>The identity.</summary>
    public static Matrix3x3 Identity { get; } = new(1, 0, 0, 0, 1, 0, 0, 0, 1);

    /// <summary>A diagonal matrix.</summary>
    public static Matrix3x3 Diagonal(double d1, double d2, double d3) => new(d1, 0, 0, 0, d2, 0, 0, 0, d3);

    /// <summary>The determinant.</summary>
    public double Determinant =>
        M11 * (M22 * M33 - M23 * M32) - M12 * (M21 * M33 - M23 * M31) + M13 * (M21 * M32 - M22 * M31);

    /// <summary>The inverse.</summary>
    /// <exception cref="InvalidOperationException">The matrix is singular.</exception>
    public Matrix3x3 Invert() => TryInvert(0) ?? throw new InvalidOperationException("The matrix is singular.");

    /// <summary>The inverse, or null when the determinant's magnitude is not above <paramref name="minDeterminant"/>.</summary>
    internal Matrix3x3? TryInvert(double minDeterminant)
    {
        var det = Determinant;
        if (!(Math.Abs(det) > minDeterminant) || !double.IsFinite(det))
        {
            return null;
        }

        var k = 1 / det;
        return new(
            (M22 * M33 - M23 * M32) * k, (M13 * M32 - M12 * M33) * k, (M12 * M23 - M13 * M22) * k,
            (M23 * M31 - M21 * M33) * k, (M11 * M33 - M13 * M31) * k, (M13 * M21 - M11 * M23) * k,
            (M21 * M32 - M22 * M31) * k, (M12 * M31 - M11 * M32) * k, (M11 * M22 - M12 * M21) * k);
    }

    /// <summary>The product <paramref name="a"/> × <paramref name="b"/>: <paramref name="b"/> applied first.</summary>
    public static Matrix3x3 operator *(Matrix3x3 a, Matrix3x3 b) => new(
        a.M11 * b.M11 + a.M12 * b.M21 + a.M13 * b.M31,
        a.M11 * b.M12 + a.M12 * b.M22 + a.M13 * b.M32,
        a.M11 * b.M13 + a.M12 * b.M23 + a.M13 * b.M33,
        a.M21 * b.M11 + a.M22 * b.M21 + a.M23 * b.M31,
        a.M21 * b.M12 + a.M22 * b.M22 + a.M23 * b.M32,
        a.M21 * b.M13 + a.M22 * b.M23 + a.M23 * b.M33,
        a.M31 * b.M11 + a.M32 * b.M21 + a.M33 * b.M31,
        a.M31 * b.M12 + a.M32 * b.M22 + a.M33 * b.M32,
        a.M31 * b.M13 + a.M32 * b.M23 + a.M33 * b.M33);

    /// <summary>The product with a column vector.</summary>
    public (double X, double Y, double Z) Transform(double x, double y, double z) => (
        M11 * x + M12 * y + M13 * z,
        M21 * x + M22 * y + M23 * z,
        M31 * x + M32 * y + M33 * z);

    /// <summary>The product with an XYZ value as a column vector.</summary>
    public CieXyz Transform(CieXyz xyz)
    {
        var (x, y, z) = Transform(xyz.X, xyz.Y, xyz.Z);
        return new CieXyz((float)x, (float)y, (float)z);
    }

    /// <summary>The nine elements, row by row.</summary>
    internal double[] ToRowMajor() => [M11, M12, M13, M21, M22, M23, M31, M32, M33];

    /// <summary>Whether every element is within <paramref name="tolerance"/> of the identity's.</summary>
    public bool IsIdentity(double tolerance = 1e-12) =>
        Math.Abs(M11 - 1) <= tolerance && Math.Abs(M22 - 1) <= tolerance && Math.Abs(M33 - 1) <= tolerance
        && Math.Abs(M12) <= tolerance && Math.Abs(M13) <= tolerance && Math.Abs(M21) <= tolerance
        && Math.Abs(M23) <= tolerance && Math.Abs(M31) <= tolerance && Math.Abs(M32) <= tolerance;
}
