namespace Indiko.Imaging.Processing.Convolution;

/// <summary>
/// The separable complex kernels of a bokeh blur.
/// </summary>
/// <remarks>
/// <para>
/// Method: K. Garcia, "Circular separable convolution depth of field", SIGGRAPH 2017 Talks. A
/// complex Gaussian <c>k(x) = exp(−a x²) · e^{i b x²}</c> has the property that
/// <c>k(x) k(y) = exp(−a r²) e^{i b r²}</c> with <c>r² = x² + y²</c>: it is radially symmetric yet
/// separable. A disc is approximated by a few such terms,
/// <c>D(r) ≈ Σ_c exp(−a_c r²)(A_c cos(b_c r²) + B_c sin(b_c r²))</c>, and each term is
/// <c>A_c Re(k_c(x) k_c(y)) + B_c Im(k_c(x) k_c(y))</c>.
/// </para>
/// <para>
/// With the vertical pass first, <c>V = k(y) ∗ image</c> is complex (two real passes), and the
/// horizontal pass gives <c>A Re(k(x) ∗ V) + B Im(k(x) ∗ V) = (A k_re + B k_im) ∗ V_re + (B k_re − A k_im) ∗ V_im</c>:
/// four real one-dimensional convolutions per component, summed.
/// </para>
/// <para>
/// Coefficients: this library's own fit, not taken from any table. For each component count the
/// model above, sampled at <c>x, y = k / 48</c> for <c>k = −48 … 48</c> (the square the kernel
/// covers, radius scaled to 1), was fitted to the unit disc (1 inside <c>r ≤ 1</c>, 0 outside) by
/// least squares: <c>A_c, B_c</c> exactly by linear least squares for given <c>a_c, b_c</c>, and
/// <c>a_c, b_c</c> by Nelder–Mead from 60 starts, with <c>a_c ≥ 0.5</c> so every component decays
/// inside the square. The fitted kernel is renormalised to unit sum at each radius, so only the
/// shape of <c>A, B</c> matters.
/// </para>
/// </remarks>
internal static class BokehKernels
{
    public const int MaxComponents = 4;

    // (a, b, A, B) per component, for 1 … 4 components. RMS error against the disc over the square in comments.
    private static readonly double[][] Fits =
    [
        // 1 component, RMS 0.2145
        [0.5858570157112143, 1.8122484609578782, 0.8106097366881069, 1.1933176355863933],

        // 2 components, RMS 0.1507
        [
            1.4934362627530702, 2.1159246032868535, 0.4679877492248042, 2.6001334930839457,
            0.5000000000000038, 7.3348476771591855, 0.3716160462149693, -0.10488222219051395,
        ],

        // 3 components, RMS 0.1219
        [
            1.8110314835474923, 2.2104138099351918, 0.13917795206002553, 3.338064928142277,
            0.8588220760962509, 7.774723229195432, 0.5755331049919538, 0.06147990123217021,
            0.5000000000000098, 13.272171713239658, 0.15596033820673738, -0.13378782345141343,
        ],

        // 4 components, RMS 0.1048
        [
            2.0439598827765812, 2.2617661283679817, -0.153558849816885, 3.972370971365678,
            1.109041864744397, 7.834938909145343, 0.7169078948094832, 0.14987446413115885,
            0.6034986760992815, 13.855553515581203, 0.25196033477710367, -0.061459218496337856,
            0.5000000000000353, 19.307339263252715, 0.07469190707742313, -0.11648528487195131,
        ],
    ];

    /// <summary>The vertical kernels (real, imaginary per component) and the horizontal kernels that follow each.</summary>
    public static (float[][] Vertical, float[][] Horizontal) Build(int radius, int components)
    {
        var fit = Fits[components - 1];
        var length = 2 * radius + 1;
        var vertical = new float[2 * components][];
        var horizontal = new float[2 * components][];
        var re = new double[components][];
        var im = new double[components][];

        // Unit sum: Σ_x Σ_y K = Σ_c A Re(s²) + B Im(s²), with s = Σ_x k_c(x).
        double total = 0;
        for (var c = 0; c < components; c++)
        {
            double a = fit[c * 4], b = fit[c * 4 + 1], ca = fit[c * 4 + 2], cb = fit[c * 4 + 3];
            re[c] = new double[length];
            im[c] = new double[length];
            double sRe = 0, sIm = 0;
            for (var i = 0; i < length; i++)
            {
                var x = (double)(i - radius) / radius;
                var x2 = x * x;
                var envelope = Math.Exp(-a * x2);
                re[c][i] = envelope * Math.Cos(b * x2);
                im[c][i] = envelope * Math.Sin(b * x2);
                sRe += re[c][i];
                sIm += im[c][i];
            }

            var s2Re = sRe * sRe - sIm * sIm;
            var s2Im = 2 * sRe * sIm;
            total += ca * s2Re + cb * s2Im;
        }

        for (var c = 0; c < components; c++)
        {
            double ca = fit[c * 4 + 2] / total, cb = fit[c * 4 + 3] / total;
            var vRe = new float[length];
            var vIm = new float[length];
            var hRe = new float[length];
            var hIm = new float[length];
            for (var i = 0; i < length; i++)
            {
                vRe[i] = (float)re[c][i];
                vIm[i] = (float)im[c][i];
                hRe[i] = (float)(ca * re[c][i] + cb * im[c][i]);
                hIm[i] = (float)(cb * re[c][i] - ca * im[c][i]);
            }

            vertical[2 * c] = vRe;
            vertical[2 * c + 1] = vIm;
            horizontal[2 * c] = hRe;
            horizontal[2 * c + 1] = hIm;
        }

        return (vertical, horizontal);
    }
}
