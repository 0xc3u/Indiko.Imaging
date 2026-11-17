using System.Runtime.CompilerServices;

namespace Indiko.Imaging.Processing.Compositing;

/// <summary>
/// How the colours of a source and a backdrop combine where both are present, as W3C Compositing
/// and Blending Level 1 defines the blend function B(Cb, Cs) on straight colour values 0..1.
/// </summary>
public enum BlendMode
{
    /// <summary>B = Cs.</summary>
    Normal,

    /// <summary>B = Cb · Cs.</summary>
    Multiply,

    /// <summary>B = Cb + Cs − Cb · Cs.</summary>
    Screen,

    /// <summary>B = HardLight(Cs, Cb): hard light with the layers swapped.</summary>
    Overlay,

    /// <summary>B = min(Cb, Cs).</summary>
    Darken,

    /// <summary>B = max(Cb, Cs).</summary>
    Lighten,

    /// <summary>B = 0 if Cb = 0; 1 if Cs = 1; otherwise min(1, Cb / (1 − Cs)).</summary>
    ColorDodge,

    /// <summary>B = 1 if Cb = 1; 0 if Cs = 0; otherwise 1 − min(1, (1 − Cb) / Cs).</summary>
    ColorBurn,

    /// <summary>B = Multiply(Cb, 2Cs) if Cs ≤ ½, otherwise Screen(Cb, 2Cs − 1).</summary>
    HardLight,

    /// <summary>
    /// B = Cb − (1 − 2Cs) · Cb · (1 − Cb) if Cs ≤ ½, otherwise Cb + (2Cs − 1) · (D(Cb) − Cb), where
    /// D(Cb) = ((16Cb − 12) · Cb + 4) · Cb for Cb ≤ ¼ and √Cb above.
    /// </summary>
    SoftLight,

    /// <summary>B = |Cb − Cs|.</summary>
    Difference,

    /// <summary>B = Cb + Cs − 2 · Cb · Cs.</summary>
    Exclusion,

    /// <summary>B = min(1, Cb + Cs): the clamped sum. Not part of the W3C set.</summary>
    Add,

    /// <summary>B = max(0, Cb − Cs): the backdrop less the source, clamped. Not part of the W3C set.</summary>
    Subtract,

    /// <summary>The hue of the source with the saturation and luminosity of the backdrop.</summary>
    Hue,

    /// <summary>The saturation of the source with the hue and luminosity of the backdrop.</summary>
    Saturation,

    /// <summary>The hue and saturation of the source with the luminosity of the backdrop.</summary>
    Color,

    /// <summary>The luminosity of the source with the hue and saturation of the backdrop.</summary>
    Luminosity,
}

/// <summary>
/// Porter–Duff alpha composition ("Compositing Digital Images", 1984) as W3C Compositing and
/// Blending Level 1 names it: the fractions Fa of the source and Fb of the backdrop that survive.
/// </summary>
public enum AlphaComposition
{
    /// <summary>Fa = 0, Fb = 0: nothing remains.</summary>
    Clear,

    /// <summary>Fa = 1, Fb = 0: the source replaces the backdrop (the specification's "copy").</summary>
    Source,

    /// <summary>Fa = 0, Fb = 1: the backdrop stays.</summary>
    Destination,

    /// <summary>Fa = 1, Fb = 1 − αs: the source over the backdrop.</summary>
    SourceOver,

    /// <summary>Fa = 1 − αb, Fb = 1: the backdrop over the source.</summary>
    DestinationOver,

    /// <summary>Fa = αb, Fb = 0: the source where the backdrop is.</summary>
    SourceIn,

    /// <summary>Fa = 0, Fb = αs: the backdrop where the source is.</summary>
    DestinationIn,

    /// <summary>Fa = 1 − αb, Fb = 0: the source where the backdrop is not.</summary>
    SourceOut,

    /// <summary>Fa = 0, Fb = 1 − αs: the backdrop where the source is not.</summary>
    DestinationOut,

    /// <summary>Fa = αb, Fb = 1 − αs: the source over the backdrop, only where the backdrop is.</summary>
    SourceAtop,

    /// <summary>Fa = 1 − αb, Fb = αs: the backdrop over the source, only where the source is.</summary>
    DestinationAtop,

    /// <summary>Fa = 1 − αb, Fb = 1 − αs: each where the other is not.</summary>
    Xor,

    /// <summary>Fa = 1, Fb = 1, the result clamped to 1 (the specification's "lighter").</summary>
    Plus,
}

/// <summary>The W3C formulas on straight float RGBA.</summary>
internal static class Blending
{
    /// <summary>
    /// Composite the source (straight, opacity already applied to its alpha) onto the backdrop
    /// (straight), per the general formula: Cs′ = (1 − αb) · Cs + αb · B(Cb, Cs);
    /// co = αs · Fa · Cs′ + αb · Fb · Cb; αo = αs · Fa + αb · Fb; the result is co / αo.
    /// </summary>
    public static void Composite(Span<float> backdrop, ReadOnlySpan<float> source, BlendMode mode, AlphaComposition composition)
    {
        float cbr = backdrop[0], cbg = backdrop[1], cbb = backdrop[2], ab = backdrop[3];
        float csr = source[0], csg = source[1], csb = source[2], aS = source[3];

        float br, bg, bb;
        if (mode == BlendMode.Normal)
        {
            (br, bg, bb) = (csr, csg, csb);
        }
        else if (mode >= BlendMode.Hue)
        {
            (br, bg, bb) = NonSeparable(mode, cbr, cbg, cbb, csr, csg, csb);
        }
        else
        {
            br = Separable(mode, cbr, csr);
            bg = Separable(mode, cbg, csg);
            bb = Separable(mode, cbb, csb);
        }

        // The source colour as blended with the backdrop where the backdrop is present.
        var keep = 1 - ab;
        csr = keep * csr + ab * br;
        csg = keep * csg + ab * bg;
        csb = keep * csb + ab * bb;

        var (fa, fb) = Fractions(composition, aS, ab);
        var ws = aS * fa;
        var wb = ab * fb;
        var ao = ws + wb;
        float r = ws * csr + wb * cbr, g = ws * csg + wb * cbg, b = ws * csb + wb * cbb;
        if (composition == AlphaComposition.Plus)
        {
            ao = Math.Min(ao, 1);
            r = Math.Min(r, 1);
            g = Math.Min(g, 1);
            b = Math.Min(b, 1);
        }

        if (ao <= 0)
        {
            backdrop[0] = backdrop[1] = backdrop[2] = backdrop[3] = 0;
            return;
        }

        // No clamp: floating-point images keep values above 1, and integer storage clamps when
        // the row is written.
        var inverse = 1 / ao;
        backdrop[0] = r * inverse;
        backdrop[1] = g * inverse;
        backdrop[2] = b * inverse;
        backdrop[3] = ao;
    }

    /// <summary>Fa and Fb of an operator.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static (float Fa, float Fb) Fractions(AlphaComposition composition, float aS, float ab) => composition switch
    {
        AlphaComposition.Clear => (0, 0),
        AlphaComposition.Source => (1, 0),
        AlphaComposition.Destination => (0, 1),
        AlphaComposition.SourceOver => (1, 1 - aS),
        AlphaComposition.DestinationOver => (1 - ab, 1),
        AlphaComposition.SourceIn => (ab, 0),
        AlphaComposition.DestinationIn => (0, aS),
        AlphaComposition.SourceOut => (1 - ab, 0),
        AlphaComposition.DestinationOut => (0, 1 - aS),
        AlphaComposition.SourceAtop => (ab, 1 - aS),
        AlphaComposition.DestinationAtop => (1 - ab, aS),
        AlphaComposition.Xor => (1 - ab, 1 - aS),
        AlphaComposition.Plus => (1, 1),
        _ => throw new ArgumentOutOfRangeException(nameof(composition)),
    };

    /// <summary>A separable blend function on one channel.</summary>
    public static float Separable(BlendMode mode, float cb, float cs) => mode switch
    {
        BlendMode.Normal => cs,
        BlendMode.Multiply => cb * cs,
        BlendMode.Screen => cb + cs - cb * cs,
        BlendMode.Overlay => HardLight(cs, cb),
        BlendMode.Darken => Math.Min(cb, cs),
        BlendMode.Lighten => Math.Max(cb, cs),
        BlendMode.ColorDodge => cb == 0 ? 0 : cs >= 1 ? 1 : Math.Min(1, cb / (1 - cs)),
        BlendMode.ColorBurn => cb >= 1 ? 1 : cs == 0 ? 0 : 1 - Math.Min(1, (1 - cb) / cs),
        BlendMode.HardLight => HardLight(cb, cs),
        BlendMode.SoftLight => SoftLight(cb, cs),
        BlendMode.Difference => Math.Abs(cb - cs),
        BlendMode.Exclusion => cb + cs - 2 * cb * cs,
        BlendMode.Add => Math.Min(1, cb + cs),
        BlendMode.Subtract => Math.Max(0, cb - cs),
        _ => throw new ArgumentOutOfRangeException(nameof(mode)),
    };

    private static float HardLight(float cb, float cs) =>
        cs <= 0.5f ? cb * (2 * cs) : Screen(cb, 2 * cs - 1);

    private static float Screen(float cb, float cs) => cb + cs - cb * cs;

    private static float SoftLight(float cb, float cs)
    {
        if (cs <= 0.5f)
        {
            return cb - (1 - 2 * cs) * cb * (1 - cb);
        }

        var d = cb <= 0.25f ? ((16 * cb - 12) * cb + 4) * cb : MathF.Sqrt(cb);
        return cb + (2 * cs - 1) * (d - cb);
    }

    /// <summary>The non-separable blend functions, from Lum, Sat, ClipColor, SetLum and SetSat.</summary>
    public static (float R, float G, float B) NonSeparable(BlendMode mode, float cbr, float cbg, float cbb, float csr, float csg, float csb) => mode switch
    {
        BlendMode.Hue => SetLum(SetSat((csr, csg, csb), Sat(cbr, cbg, cbb)), Lum(cbr, cbg, cbb)),
        BlendMode.Saturation => SetLum(SetSat((cbr, cbg, cbb), Sat(csr, csg, csb)), Lum(cbr, cbg, cbb)),
        BlendMode.Color => SetLum((csr, csg, csb), Lum(cbr, cbg, cbb)),
        BlendMode.Luminosity => SetLum((cbr, cbg, cbb), Lum(csr, csg, csb)),
        _ => throw new ArgumentOutOfRangeException(nameof(mode)),
    };

    /// <summary>Lum(C) = 0.3 R + 0.59 G + 0.11 B.</summary>
    public static float Lum(float r, float g, float b) => 0.3f * r + 0.59f * g + 0.11f * b;

    /// <summary>Sat(C) = max(C) − min(C).</summary>
    public static float Sat(float r, float g, float b) => Math.Max(r, Math.Max(g, b)) - Math.Min(r, Math.Min(g, b));

    /// <summary>Shift C to luminosity l, then bring it back into range keeping that luminosity.</summary>
    public static (float R, float G, float B) SetLum((float R, float G, float B) c, float l)
    {
        var d = l - Lum(c.R, c.G, c.B);
        return ClipColor(c.R + d, c.G + d, c.B + d);
    }

    /// <summary>ClipColor: scale towards the luminosity until every channel lies in 0..1.</summary>
    public static (float R, float G, float B) ClipColor(float r, float g, float b)
    {
        var l = Lum(r, g, b);
        var n = Math.Min(r, Math.Min(g, b));
        var x = Math.Max(r, Math.Max(g, b));
        if (n < 0)
        {
            var k = l / (l - n);
            r = l + (r - l) * k;
            g = l + (g - l) * k;
            b = l + (b - l) * k;
        }

        if (x > 1)
        {
            var k = (1 - l) / (x - l);
            r = l + (r - l) * k;
            g = l + (g - l) * k;
            b = l + (b - l) * k;
        }

        return (r, g, b);
    }

    /// <summary>
    /// SetSat: the largest channel becomes s, the smallest 0, and the middle one keeps its relative
    /// position; a grey stays black.
    /// </summary>
    public static (float R, float G, float B) SetSat((float R, float G, float B) c, float s)
    {
        Span<float> v = [c.R, c.G, c.B];

        // Indices of the largest, middle and smallest channel. Ties keep channel order.
        int max = 0, min = 0;
        for (var i = 1; i < 3; i++)
        {
            if (v[i] > v[max])
            {
                max = i;
            }

            if (v[i] < v[min])
            {
                min = i;
            }
        }

        if (max == min)
        {
            return (0, 0, 0);
        }

        var mid = 3 - max - min;
        Span<float> result = stackalloc float[3];
        var range = v[max] - v[min];
        if (range > 0)
        {
            result[mid] = (v[mid] - v[min]) * s / range;
            result[max] = s;
        }

        result[min] = 0;
        return (result[0], result[1], result[2]);
    }
}
