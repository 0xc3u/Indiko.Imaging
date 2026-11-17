namespace Indiko.Imaging.Icc;

/// <content>The built-in sRGB profiles and the sRGB equivalence test.</content>
public sealed partial class IccProfile
{
    private static readonly Lazy<byte[]> CompactSrgb = new(() => BuildSrgb(v4: true).ToBytes());

    /// <summary>An instance of the compact profile for internal use; never changed.</summary>
    internal static IccProfile SrgbInstance => SharedSrgb.Value;

    private static readonly Lazy<IccProfile> SharedSrgb = new(() => Parse(CompactSrgb.Value));

    /// <summary>The encoded compact sRGB profile (shared; do not change).</summary>
    internal static byte[] CompactSrgbBytes => CompactSrgb.Value;

    /// <summary>
    /// A compact version 4 sRGB display profile (about 470 bytes): D50-adapted colorants
    /// (Bradford from D65), one shared parametric curve of type 3 for the IEC 61966-2-1 transfer
    /// function, the chromatic adaptation matrix, and short descriptions.
    /// </summary>
    public static IccProfile CreateSrgb() => Parse(CompactSrgb.Value);

    /// <summary>
    /// A version 2 sRGB display profile for readers that do not understand version 4: the same
    /// colorants, with the transfer function as a shared 1024-entry curve (about 2.6 KB).
    /// </summary>
    public static IccProfile CreateSrgbV2() => Parse(BuildSrgb(v4: false).ToBytes());

    private static IccProfile BuildSrgb(bool v4)
    {
        var p = new IccProfile(IccColorSpaces.DisplayClass, IccColorSpaces.Rgb, IccColorSpaces.Xyz, v4 ? IccVersion.V4 : new IccVersion(2, 1, 0))
        {
            Created = new IccDateTime(2026, 1, 1, 0, 0, 0),
        };

        var d65 = IccMath.FromChromaticity(0.3127, 0.3290);
        var m = IccMath.RgbToD50(0.64, 0.33, 0.30, 0.60, 0.15, 0.06, d65);
        if (v4)
        {
            p.SetTag(IccTags.ProfileDescription, new IccMultiLocalizedUnicodeTag("sRGB"));
            p.SetTag(IccTags.Copyright, new IccMultiLocalizedUnicodeTag("CC0"));
        }
        else
        {
            p.SetTag(IccTags.ProfileDescription, new IccTextDescriptionTag("sRGB"));
            p.SetTag(IccTags.Copyright, new IccTextTag("CC0"));
        }

        p.SetTag(IccTags.MediaWhitePoint, new IccXyzTag(IccXyz.D50));
        p.SetTag(IccTags.RedColorant, new IccXyzTag(new IccXyz(m[0], m[3], m[6])));
        p.SetTag(IccTags.GreenColorant, new IccXyzTag(new IccXyz(m[1], m[4], m[7])));
        p.SetTag(IccTags.BlueColorant, new IccXyzTag(new IccXyz(m[2], m[5], m[8])));
        IccCurveData trc = v4 ? IccParametricCurveTag.Srgb : IccCurveTag.Sample(SrgbToLinear, 1024);
        p.SetTag(IccTags.RedTrc, trc);
        p.SetTag(IccTags.GreenTrc, trc);
        p.SetTag(IccTags.BlueTrc, trc);
        if (v4)
        {
            p.SetTag(IccTags.ChromaticAdaptation, new IccS15Fixed16ArrayTag(IccMath.BradfordAdaptation(d65, IccXyz.D50)));
        }

        return p;
    }

    internal static double SrgbToLinear(double v) => v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);

    /// <summary>
    /// Whether converting from this profile to sRGB would change no 8-bit value by more than
    /// <paramref name="tolerance"/>: an RGB profile whose transform (for its own rendering
    /// intent) matches sRGB on a 9×9×9 grid of inputs. Profiles that cannot be evaluated are not
    /// equivalent.
    /// </summary>
    /// <param name="tolerance">Largest difference allowed, in 0..1 units; one 8-bit step by default.</param>
    public bool IsSrgbEquivalent(double tolerance = 1.0 / 255)
    {
        if (ColorSpace != IccColorSpaces.Rgb || Class == IccColorSpaces.DeviceLinkClass || Class == IccColorSpaces.AbstractClass || Class == IccColorSpaces.NamedColorClass)
        {
            return false;
        }

        IccTransform transform;
        try
        {
            var intent = RenderingIntent == IccRenderingIntent.AbsoluteColorimetric ? IccRenderingIntent.RelativeColorimetric : RenderingIntent;
            transform = new IccTransform(this, SrgbInstance, intent, new IccTransformOptions { Exact = true });
        }
        catch (InvalidImageContentException)
        {
            return false;
        }

        const int N = 9;
        var input = new float[N * N * N * 3];
        for (var i = 0; i < N * N * N; i++)
        {
            input[i * 3] = i / (N * N) / (float)(N - 1);
            input[i * 3 + 1] = i / N % N / (float)(N - 1);
            input[i * 3 + 2] = i % N / (float)(N - 1);
        }

        var output = new float[input.Length];
        transform.TransformExact(input, output, N * N * N);
        for (var i = 0; i < input.Length; i++)
        {
            if (!(Math.Abs(output[i] - input[i]) <= tolerance))
            {
                return false;
            }
        }

        return true;
    }
}
