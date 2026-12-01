namespace Indiko.Imaging.Formats.Jpeg;

/// <summary>
/// Turns component planes of 12-bit precision into 16-bit output rows: chroma upsampling, colour
/// conversion, then 0..4095 widened to 0..65535.
/// </summary>
/// <remarks>
/// The same filters and equations as <see cref="JpegColorConverter"/>, centred on 2048 instead
/// of 128. It is a class of its own so that the 8-bit converter, which nearly every JPEG goes
/// through, stays specialised for bytes; 12-bit files are rare and take this plain scalar path.
/// </remarks>
internal sealed class JpegColorConverter12
{
    private const int MaxSample = 4095;
    private const int Center = 2048;
    private const int ScaleBits = 16;
    private const int Half = 1 << (ScaleBits - 1);

    private static readonly int CrToR = Fix(1.40200);
    private static readonly int CbToB = Fix(1.77200);
    private static readonly int CrToG = Fix(0.71414);
    private static readonly int CbToG = Fix(0.34414);

    /// <summary>12-bit sample to 16-bit value, rounded: v · 65535 / 4095.</summary>
    private static readonly ushort[] Widen = CreateWiden();

    private static int Fix(double factor) => (int)Math.Round(factor * (1 << ScaleBits));

    private static ushort[] CreateWiden()
    {
        var table = new ushort[MaxSample + 1];
        for (var v = 0; v <= MaxSample; v++)
        {
            table[v] = (ushort)((v * 65535 + MaxSample / 2) / MaxSample);
        }

        return table;
    }

    private readonly Plane[] _planes;
    private readonly int _width;
    private readonly JpegColor _color;
    private readonly bool _invertedCmyk;

    private enum Upsampling
    {
        None,
        H2V1,
        H1V2,
        H2V2,
        Replicate,
    }

    private sealed record Plane(ushort[] Data, int Stride, int Width, int Height, int H, int V, int HMax, int VMax, Upsampling Mode);

    public JpegColorConverter12(JpegComponent[] components, ushort[][] planes, int scale, int outWidth, int hMax, int vMax, JpegColor color, bool invertedCmyk)
    {
        _width = outWidth;
        _color = color;
        _invertedCmyk = invertedCmyk;
        var k = 8 / scale;
        _planes = new Plane[components.Length];
        for (var i = 0; i < components.Length; i++)
        {
            var c = components[i];
            var width = (int)Math.Max(1, (c.Width * (long)k + 7) / 8);
            var height = (int)Math.Max(1, (c.Height * (long)k + 7) / 8);
            var hf = hMax / c.H;
            var vf = vMax / c.V;
            var exact = hMax % c.H == 0 && vMax % c.V == 0;
            var mode = !exact ? Upsampling.Replicate
                : (hf, vf) switch
                {
                    (1, 1) => Upsampling.None,
                    (2, 1) => Upsampling.H2V1,
                    (1, 2) => Upsampling.H1V2,
                    (2, 2) => Upsampling.H2V2,
                    _ => Upsampling.Replicate,
                };
            _planes[i] = new Plane(planes[i], c.PlaneStride, width, height, c.H, c.V, hMax, vMax, mode);
        }
    }

    /// <summary>
    /// When set, CMYK and YCCK samples go through this ICC transform (ink in, sRGB out) instead of
    /// the simple complement.
    /// </summary>
    public Icc.IccTransform? CmykTransform { get; init; }

    public ushort[][] CreateScratch() => CmykTransform is null
        ? _planes.Select(_ => new ushort[_width + 32]).ToArray()
        : [.. _planes.Select(_ => new ushort[_width + 32]), new ushort[_width * 4]];

    /// <summary>Produce output row <paramref name="y"/>: grey or RGB, 16 bits a value.</summary>
    public void Row(int y, Span<ushort> output, ushort[][] scratch)
    {
        var r0 = Upsample(_planes[0], y, scratch[0]);
        if (_color == JpegColor.Gray)
        {
            for (var x = 0; x < _width; x++)
            {
                output[x] = Widen[r0[x]];
            }

            return;
        }

        var r1 = Upsample(_planes[1], y, scratch[1]);
        var r2 = Upsample(_planes[2], y, scratch[2]);
        switch (_color)
        {
            case JpegColor.YCbCr:
                for (var x = 0; x < _width; x++)
                {
                    YCbCrToRgb(r0[x], r1[x], r2[x], out var r, out var g, out var b);
                    output[x * 3] = Widen[r];
                    output[x * 3 + 1] = Widen[g];
                    output[x * 3 + 2] = Widen[b];
                }

                break;
            case JpegColor.Rgb:
                for (var x = 0; x < _width; x++)
                {
                    output[x * 3] = Widen[r0[x]];
                    output[x * 3 + 1] = Widen[r1[x]];
                    output[x * 3 + 2] = Widen[r2[x]];
                }

                break;
            default:
                Ink(r0, r1, r2, Upsample(_planes[3], y, scratch[3]), output, scratch);
                break;
        }
    }

    private ReadOnlySpan<ushort> Upsample(Plane p, int y, ushort[] scratch)
    {
        switch (p.Mode)
        {
            case Upsampling.None:
                return p.Data.AsSpan(Math.Min(y, p.Height - 1) * p.Stride, _width);

            case Upsampling.H2V1:
            {
                var input = p.Data.AsSpan(Math.Min(y, p.Height - 1) * p.Stride, p.Width);
                for (var i = 0; i < p.Width; i++)
                {
                    // Nearest sample 3/4, next nearest 1/4, edges replicated.
                    var v = input[i] * 3;
                    scratch[2 * i] = (ushort)((v + input[Math.Max(i - 1, 0)] + 1) >> 2);
                    scratch[2 * i + 1] = (ushort)((v + input[Math.Min(i + 1, p.Width - 1)] + 2) >> 2);
                }

                return scratch;
            }

            case Upsampling.H1V2:
            {
                var cy = Math.Min(y >> 1, p.Height - 1);
                var neighbour = (y & 1) == 0 ? Math.Max(cy - 1, 0) : Math.Min(cy + 1, p.Height - 1);
                var nearest = p.Data.AsSpan(cy * p.Stride, _width);
                var other = p.Data.AsSpan(neighbour * p.Stride, _width);
                var bias = (y & 1) == 0 ? 1 : 2;
                for (var x = 0; x < _width; x++)
                {
                    scratch[x] = (ushort)((nearest[x] * 3 + other[x] + bias) >> 2);
                }

                return scratch;
            }

            case Upsampling.H2V2:
            {
                var cy = Math.Min(y >> 1, p.Height - 1);
                var neighbour = (y & 1) == 0 ? Math.Max(cy - 1, 0) : Math.Min(cy + 1, p.Height - 1);
                var nearest = p.Data.AsSpan(cy * p.Stride, p.Width);
                var other = p.Data.AsSpan(neighbour * p.Stride, p.Width);
                for (var i = 0; i < p.Width; i++)
                {
                    // Vertically 3/4 and 1/4 first, then the same horizontally.
                    var sum = nearest[i] * 3 + other[i];
                    var left = nearest[Math.Max(i - 1, 0)] * 3 + other[Math.Max(i - 1, 0)];
                    var right = nearest[Math.Min(i + 1, p.Width - 1)] * 3 + other[Math.Min(i + 1, p.Width - 1)];
                    scratch[2 * i] = (ushort)((sum * 3 + left + 8) >> 4);
                    scratch[2 * i + 1] = (ushort)((sum * 3 + right + 7) >> 4);
                }

                return scratch;
            }

            default:
            {
                var cy = Math.Min((int)((long)y * p.V / p.VMax), p.Height - 1);
                var row = p.Data.AsSpan(cy * p.Stride);
                for (var x = 0; x < _width; x++)
                {
                    scratch[x] = row[Math.Min((int)((long)x * p.H / p.HMax), p.Width - 1)];
                }

                return scratch;
            }
        }
    }

    /// <summary>JFIF YCbCr to RGB (T.871), at 12 bits.</summary>
    private static void YCbCrToRgb(int luma, int cb, int cr, out int r, out int g, out int b)
    {
        cb -= Center;
        cr -= Center;
        r = Clamp(luma + ((CrToR * cr + Half) >> ScaleBits));
        g = Clamp(luma + ((Half - CbToG * cb - CrToG * cr) >> ScaleBits));
        b = Clamp(luma + ((CbToB * cb + Half) >> ScaleBits));
    }

    /// <summary>CMYK or YCCK to RGB: by the profile when there is one, else by the complement.</summary>
    private void Ink(ReadOnlySpan<ushort> c0, ReadOnlySpan<ushort> c1, ReadOnlySpan<ushort> c2, ReadOnlySpan<ushort> k, Span<ushort> output, ushort[][] scratch)
    {
        var ink = CmykTransform is null ? default : scratch[^1].AsSpan();
        for (var x = 0; x < _width; x++)
        {
            // Light left by each ink, 0 (full ink) to 4095 (none), and K the same way.
            int cc, mm, yy, kk;
            if (_color == JpegColor.Ycck)
            {
                // YCC to "RGB" of Adobe-inverted CMY yields the ink itself; K stays inverted.
                YCbCrToRgb(c0[x], c1[x], c2[x], out var r, out var g, out var b);
                (cc, mm, yy, kk) = (MaxSample - r, MaxSample - g, MaxSample - b, k[x]);
            }
            else if (_invertedCmyk)
            {
                (cc, mm, yy, kk) = (c0[x], c1[x], c2[x], k[x]);
            }
            else
            {
                (cc, mm, yy, kk) = (MaxSample - c0[x], MaxSample - c1[x], MaxSample - c2[x], MaxSample - k[x]);
            }

            if (CmykTransform is null)
            {
                output[x * 3] = Widen[(cc * kk + MaxSample / 2) / MaxSample];
                output[x * 3 + 1] = Widen[(mm * kk + MaxSample / 2) / MaxSample];
                output[x * 3 + 2] = Widen[(yy * kk + MaxSample / 2) / MaxSample];
            }
            else
            {
                ink[x * 4] = Widen[MaxSample - cc];
                ink[x * 4 + 1] = Widen[MaxSample - mm];
                ink[x * 4 + 2] = Widen[MaxSample - yy];
                ink[x * 4 + 3] = Widen[MaxSample - kk];
            }
        }

        CmykTransform?.Transform(ink, 4, output, 3, _width);
    }

    private static int Clamp(int v) => v < 0 ? 0 : v > MaxSample ? MaxSample : v;
}
