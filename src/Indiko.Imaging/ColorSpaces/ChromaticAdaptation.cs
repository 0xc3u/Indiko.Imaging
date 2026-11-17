namespace Indiko.Imaging.ColorSpaces;

/// <summary>
/// A von Kries chromatic adaptation transform: XYZ to cone responses by a cone matrix, each response
/// scaled by the ratio of the destination white's to the source white's, and back.
/// </summary>
public sealed class ChromaticAdaptation
{
    /// <summary>A transform with the given cone matrix.</summary>
    /// <param name="name">What the transform is, for diagnostics.</param>
    /// <param name="coneMatrix">XYZ to cone responses; must be invertible.</param>
    public ChromaticAdaptation(string name, Matrix3x3 coneMatrix)
    {
        ArgumentNullException.ThrowIfNull(name);
        Name = name;
        ConeMatrix = coneMatrix;
        InverseConeMatrix = coneMatrix.Invert();
    }

    /// <summary>The Bradford transform (Lam 1985), the one ICC.1 recommends.</summary>
    public static ChromaticAdaptation Bradford { get; } = new("Bradford", new Matrix3x3(
        0.8951, 0.2664, -0.1614,
        -0.7502, 1.7135, 0.0367,
        0.0389, -0.0685, 1.0296));

    /// <summary>The von Kries transform with the Hunt–Pointer–Estevez cone matrix.</summary>
    public static ChromaticAdaptation VonKries { get; } = new("VonKries", new Matrix3x3(
        0.40024, 0.70760, -0.08081,
        -0.22630, 1.16532, 0.04570,
        0, 0, 0.91822));

    /// <summary>XYZ scaling: the "cones" are X, Y and Z themselves.</summary>
    public static ChromaticAdaptation XyzScaling { get; } = new("XyzScaling", Matrix3x3.Identity);

    /// <summary>What the transform is.</summary>
    public string Name { get; }

    /// <summary>XYZ to cone responses.</summary>
    public Matrix3x3 ConeMatrix { get; }

    /// <summary>Cone responses to XYZ.</summary>
    public Matrix3x3 InverseConeMatrix { get; }

    /// <summary>The XYZ-to-XYZ matrix that adapts colours seen under <paramref name="from"/> to <paramref name="to"/>.</summary>
    public Matrix3x3 GetTransform(CieXyz from, CieXyz to)
    {
        if (from == to)
        {
            return Matrix3x3.Identity;
        }

        var (sl, sm, ss) = ConeMatrix.Transform(from.X, from.Y, from.Z);
        var (dl, dm, ds) = ConeMatrix.Transform(to.X, to.Y, to.Z);
        return InverseConeMatrix * Matrix3x3.Diagonal(dl / sl, dm / sm, ds / ss) * ConeMatrix;
    }

    /// <summary>Adapt one colour.</summary>
    public CieXyz Adapt(CieXyz color, CieXyz from, CieXyz to) => GetTransform(from, to).Transform(color);

    /// <summary>Adapt many colours.</summary>
    /// <exception cref="ArgumentException"><paramref name="destination"/> is shorter than <paramref name="source"/>.</exception>
    public void Adapt(ReadOnlySpan<CieXyz> source, Span<CieXyz> destination, CieXyz from, CieXyz to)
    {
        if (destination.Length < source.Length)
        {
            throw new ArgumentException("The destination is shorter than the source.", nameof(destination));
        }

        var m = GetTransform(from, to);
        float m11 = (float)m.M11, m12 = (float)m.M12, m13 = (float)m.M13;
        float m21 = (float)m.M21, m22 = (float)m.M22, m23 = (float)m.M23;
        float m31 = (float)m.M31, m32 = (float)m.M32, m33 = (float)m.M33;
        for (var i = 0; i < source.Length; i++)
        {
            var c = source[i];
            destination[i] = new CieXyz(
                m11 * c.X + m12 * c.Y + m13 * c.Z,
                m21 * c.X + m22 * c.Y + m23 * c.Z,
                m31 * c.X + m32 * c.Y + m33 * c.Z);
        }
    }

    /// <inheritdoc/>
    public override string ToString() => Name;
}
