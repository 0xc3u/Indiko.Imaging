using System.Globalization;

namespace Indiko.Imaging.Metadata;

/// <summary>An unsigned fraction: the RATIONAL type of TIFF 6.0 and EXIF (two LONGs).</summary>
/// <param name="Numerator">The numerator.</param>
/// <param name="Denominator">The denominator; 0 makes the value undefined.</param>
public readonly record struct Rational(uint Numerator, uint Denominator)
{
    /// <summary>The value as a double; NaN when the denominator is 0.</summary>
    public double ToDouble() => Denominator == 0 ? double.NaN : (double)Numerator / Denominator;

    /// <summary>
    /// The closest fraction to <paramref name="value"/> whose terms fit 32 bits, found by continued
    /// fractions; exact for values that have such a fraction.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is negative, not finite, or larger than 2^32 - 1.</exception>
    public static Rational FromDouble(double value)
    {
        if (!double.IsFinite(value) || value < 0 || value > uint.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(value), value, "A rational holds a finite value from 0 to 2^32 - 1.");
        }

        var (n, d) = Approximate(value, uint.MaxValue);
        return new Rational((uint)n, (uint)d);
    }

    /// <summary>The fraction in lowest terms.</summary>
    public Rational Reduce()
    {
        var g = Gcd(Numerator, Denominator);
        return g <= 1 ? this : new Rational(Numerator / g, Denominator / g);
    }

    /// <inheritdoc/>
    public override string ToString() => Denominator == 1
        ? Numerator.ToString(CultureInfo.InvariantCulture)
        : string.Create(CultureInfo.InvariantCulture, $"{Numerator}/{Denominator}");

    internal static uint Gcd(uint a, uint b)
    {
        while (b != 0)
        {
            (a, b) = (b, a % b);
        }

        return a;
    }

    /// <summary>Best approximation of a non-negative value with both terms at most <paramref name="limit"/>.</summary>
    internal static (ulong Numerator, ulong Denominator) Approximate(double value, ulong limit)
    {
        if (value == Math.Floor(value) && value <= limit)
        {
            return ((ulong)value, 1);
        }

        // Convergents h/k of the continued fraction, stopping before a term overflows the limit.
        ulong h0 = 0, h1 = 1, k0 = 1, k1 = 0;
        var x = value;
        for (var i = 0; i < 64; i++)
        {
            var a = Math.Floor(x);
            if (a > limit)
            {
                break;
            }

            var ai = (ulong)a;
            var h2 = ai * h1 + h0;
            var k2 = ai * k1 + k0;
            if (h2 > limit || k2 > limit || (ai != 0 && (h2 - h0) / ai != h1))
            {
                break;
            }

            (h0, h1, k0, k1) = (h1, h2, k1, k2);
            var fraction = x - a;
            if (fraction < 1e-15 || Math.Abs(value - (double)h1 / k1) < value * 1e-16)
            {
                break;
            }

            x = 1 / fraction;
        }

        return k1 == 0 ? (Math.Min((ulong)Math.Round(value), limit), 1) : (h1, k1);
    }
}

/// <summary>A signed fraction: the SRATIONAL type of TIFF 6.0 and EXIF (two SLONGs).</summary>
/// <param name="Numerator">The numerator.</param>
/// <param name="Denominator">The denominator; 0 makes the value undefined.</param>
public readonly record struct SignedRational(int Numerator, int Denominator)
{
    /// <summary>The value as a double; NaN when the denominator is 0.</summary>
    public double ToDouble() => Denominator == 0 ? double.NaN : (double)Numerator / Denominator;

    /// <summary>The closest fraction to <paramref name="value"/> whose terms fit 32 signed bits.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not finite or its magnitude exceeds 2^31 - 1.</exception>
    public static SignedRational FromDouble(double value)
    {
        if (!double.IsFinite(value) || Math.Abs(value) > int.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(value), value, "A signed rational holds a finite value of magnitude at most 2^31 - 1.");
        }

        var (n, d) = Rational.Approximate(Math.Abs(value), int.MaxValue);
        return new SignedRational(value < 0 ? -(int)n : (int)n, (int)d);
    }

    /// <inheritdoc/>
    public override string ToString() => Denominator == 1
        ? Numerator.ToString(CultureInfo.InvariantCulture)
        : string.Create(CultureInfo.InvariantCulture, $"{Numerator}/{Denominator}");
}
