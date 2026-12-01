using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Indiko.Imaging.Formats.Jpeg;

/// <summary>
/// Turns component planes into output rows: chroma upsampling, then colour conversion.
/// </summary>
/// <remarks>
/// <para>
/// Chroma subsampled by two horizontally, vertically, or in both directions, is upsampled by the
/// "fancy" triangle filter: each output sample weighs its nearest input sample 3/4 and the next
/// nearest 1/4 per direction, with the edge samples replicated. Other factors replicate samples.
/// </para>
/// <para>
/// YCbCr to RGB follows JFIF (T.871) in 16-bit fixed point:
/// R = Y + 1.402 (Cr - 128), G = Y - 0.344136 (Cb - 128) - 0.714136 (Cr - 128), B = Y + 1.772 (Cb - 128).
/// </para>
/// </remarks>
internal sealed class JpegColorConverter
{
    private const int ScaleBits = 16;
    private const int Half = 1 << (ScaleBits - 1);

    private static readonly int[] CrToR = Table(1.40200, Half);
    private static readonly int[] CbToB = Table(1.77200, Half);
    private static readonly int[] CrToG = Table(-0.71414, 0, shift: false);
    private static readonly int[] CbToG = Table(-0.34414, Half, shift: false);

    private static int[] Table(double factor, int round, bool shift = true)
    {
        var fix = (int)Math.Round(Math.Abs(factor) * (1 << ScaleBits)) * Math.Sign(factor);
        var table = new int[256];
        for (var i = 0; i < 256; i++)
        {
            var x = i - 128;
            table[i] = shift ? (fix * x + round) >> ScaleBits : fix * x + round;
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

    private sealed record Plane(byte[] Data, int Stride, int Width, int Height, int H, int V, int HMax, int VMax, Upsampling Mode);

    public JpegColorConverter(JpegComponent[] components, byte[][] planes, int scale, int outWidth, int hMax, int vMax, JpegColor color, bool invertedCmyk = true)
    {
        _width = outWidth;
        _color = color;
        _invertedCmyk = invertedCmyk;
        var k = 8 / scale;
        _planes = new Plane[components.Length];
        for (var i = 0; i < components.Length; i++)
        {
            var c = components[i];

            // Samples this component really has at the decoded scale.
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

    public byte[][] CreateScratch() => CmykTransform is null
        ? _planes.Select(_ => new byte[_width + 32]).ToArray()
        : [.. _planes.Select(_ => new byte[_width + 32]), new byte[_width * 4]];

    /// <summary>Produce output row <paramref name="y"/>.</summary>
    public void Row(int y, int height, Span<byte> output, byte[][] scratch)
    {
        _ = height;
        var r0 = Upsample(_planes[0], y, scratch[0]);
        if (_color == JpegColor.Gray)
        {
            r0[.._width].CopyTo(output);
            return;
        }

        var r1 = Upsample(_planes[1], y, scratch[1]);
        var r2 = Upsample(_planes[2], y, scratch[2]);
        switch (_color)
        {
            case JpegColor.YCbCr:
                YCbCrToRgb(r0, r1, r2, output, _width);
                break;
            case JpegColor.Rgb:
                for (var x = 0; x < _width; x++)
                {
                    output[x * 3] = r0[x];
                    output[x * 3 + 1] = r1[x];
                    output[x * 3 + 2] = r2[x];
                }

                break;
            case JpegColor.Cmyk:
                if (CmykTransform is { } cmyk)
                {
                    CmykThroughProfile(r0, r1, r2, Upsample(_planes[3], y, scratch[3]), output, scratch[^1], cmyk, ycck: false);
                }
                else
                {
                    CmykToRgb(r0, r1, r2, Upsample(_planes[3], y, scratch[3]), output);
                }

                break;
            default:
                if (CmykTransform is { } ycck)
                {
                    CmykThroughProfile(r0, r1, r2, Upsample(_planes[3], y, scratch[3]), output, scratch[^1], ycck, ycck: true);
                }
                else
                {
                    YcckToRgb(r0, r1, r2, Upsample(_planes[3], y, scratch[3]), output);
                }

                break;
        }
    }

    private ReadOnlySpan<byte> Upsample(Plane p, int y, byte[] scratch)
    {
        switch (p.Mode)
        {
            case Upsampling.None:
                return p.Data.AsSpan(Math.Min(y, p.Height - 1) * p.Stride, _width);

            case Upsampling.H2V1:
                FancyH2V1(p.Data.AsSpan(Math.Min(y, p.Height - 1) * p.Stride, p.Width), scratch, p.Width);
                return scratch;

            case Upsampling.H1V2:
            {
                var cy = Math.Min(y >> 1, p.Height - 1);
                var neighbour = (y & 1) == 0 ? Math.Max(cy - 1, 0) : Math.Min(cy + 1, p.Height - 1);
                FancyH1V2(p.Data.AsSpan(cy * p.Stride, _width), p.Data.AsSpan(neighbour * p.Stride, _width), scratch, _width, (y & 1) == 0 ? 1 : 2);
                return scratch;
            }

            case Upsampling.H2V2:
            {
                var cy = Math.Min(y >> 1, p.Height - 1);
                var neighbour = (y & 1) == 0 ? Math.Max(cy - 1, 0) : Math.Min(cy + 1, p.Height - 1);
                FancyH2V2(p.Data.AsSpan(cy * p.Stride, p.Width), p.Data.AsSpan(neighbour * p.Stride, p.Width), scratch, p.Width);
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

    private static void FancyH2V1(ReadOnlySpan<byte> input, Span<byte> output, int width)
    {
        if (width == 1)
        {
            output[0] = output[1] = input[0];
            return;
        }

        int v = input[0];
        output[0] = (byte)v;
        output[1] = (byte)((v * 3 + input[1] + 2) >> 2);
        var o = 2;
        for (var i = 1; i < width - 1; i++)
        {
            v = input[i] * 3;
            output[o++] = (byte)((v + input[i - 1] + 1) >> 2);
            output[o++] = (byte)((v + input[i + 1] + 2) >> 2);
        }

        v = input[width - 1];
        output[o++] = (byte)((v * 3 + input[width - 2] + 1) >> 2);
        output[o] = (byte)v;
    }

    /// <summary>One row between two of the plane: the nearer weighed 3/4, the other 1/4.</summary>
    private static void FancyH1V2(ReadOnlySpan<byte> nearest, ReadOnlySpan<byte> other, Span<byte> output, int width, int bias)
    {
        for (var x = 0; x < width; x++)
        {
            output[x] = (byte)((nearest[x] * 3 + other[x] + bias) >> 2);
        }
    }

    private static void FancyH2V2(ReadOnlySpan<byte> nearest, ReadOnlySpan<byte> other, Span<byte> output, int width)
    {
        ref var n = ref MemoryMarshal.GetReference(nearest);
        ref var f = ref MemoryMarshal.GetReference(other);
        ref var o = ref MemoryMarshal.GetReference(output);
        var thisSum = n * 3 + f;
        if (width == 1)
        {
            o = (byte)((thisSum * 4 + 8) >> 4);
            Unsafe.Add(ref o, 1) = (byte)((thisSum * 4 + 7) >> 4);
            return;
        }

        var nextSum = Unsafe.Add(ref n, 1) * 3 + Unsafe.Add(ref f, 1);
        o = (byte)((thisSum * 4 + 8) >> 4);
        Unsafe.Add(ref o, 1) = (byte)((thisSum * 3 + nextSum + 7) >> 4);
        var lastSum = thisSum;
        thisSum = nextSum;
        var p = 2;
        for (var i = 2; i < width; i++)
        {
            nextSum = Unsafe.Add(ref n, i) * 3 + Unsafe.Add(ref f, i);
            Unsafe.Add(ref o, p++) = (byte)((thisSum * 3 + lastSum + 8) >> 4);
            Unsafe.Add(ref o, p++) = (byte)((thisSum * 3 + nextSum + 7) >> 4);
            lastSum = thisSum;
            thisSum = nextSum;
        }

        Unsafe.Add(ref o, p++) = (byte)((thisSum * 3 + lastSum + 8) >> 4);
        Unsafe.Add(ref o, p) = (byte)((thisSum * 4 + 7) >> 4);
    }

    private static void YCbCrToRgb(ReadOnlySpan<byte> yRow, ReadOnlySpan<byte> cbRow, ReadOnlySpan<byte> crRow, Span<byte> output, int width)
    {
        ref var yr = ref MemoryMarshal.GetReference(yRow);
        ref var cb = ref MemoryMarshal.GetReference(cbRow);
        ref var cr = ref MemoryMarshal.GetReference(crRow);
        ref var o = ref MemoryMarshal.GetReference(output);
        ref var crR = ref MemoryMarshal.GetArrayDataReference(CrToR);
        ref var cbB = ref MemoryMarshal.GetArrayDataReference(CbToB);
        ref var crG = ref MemoryMarshal.GetArrayDataReference(CrToG);
        ref var cbG = ref MemoryMarshal.GetArrayDataReference(CbToG);
        for (var x = 0; x < width; x++)
        {
            int luma = Unsafe.Add(ref yr, x);
            int b = Unsafe.Add(ref cb, x);
            int r = Unsafe.Add(ref cr, x);
            Unsafe.Add(ref o, x * 3) = Clamp(luma + Unsafe.Add(ref crR, r));
            Unsafe.Add(ref o, x * 3 + 1) = Clamp(luma + ((Unsafe.Add(ref cbG, b) + Unsafe.Add(ref crG, r)) >> ScaleBits));
            Unsafe.Add(ref o, x * 3 + 2) = Clamp(luma + Unsafe.Add(ref cbB, b));
        }
    }

    private void CmykToRgb(ReadOnlySpan<byte> c, ReadOnlySpan<byte> m, ReadOnlySpan<byte> yel, ReadOnlySpan<byte> k, Span<byte> output)
    {
        for (var x = 0; x < _width; x++)
        {
            // Inverted (Adobe) samples hold 255 - ink; plain ones hold ink.
            int cc = _invertedCmyk ? c[x] : 255 - c[x];
            int mm = _invertedCmyk ? m[x] : 255 - m[x];
            int yy = _invertedCmyk ? yel[x] : 255 - yel[x];
            int kk = _invertedCmyk ? k[x] : 255 - k[x];
            output[x * 3] = (byte)((cc * kk + 127) / 255);
            output[x * 3 + 1] = (byte)((mm * kk + 127) / 255);
            output[x * 3 + 2] = (byte)((yy * kk + 127) / 255);
        }
    }

    private void YcckToRgb(ReadOnlySpan<byte> yRow, ReadOnlySpan<byte> cbRow, ReadOnlySpan<byte> crRow, ReadOnlySpan<byte> k, Span<byte> output)
    {
        // YCC to "RGB" yields the stored CMY inverted twice over: the stored (Adobe, inverted)
        // cyan is 255 minus that value, so the remaining light is (255 - value) times stored K.
        Span<byte> rgb = stackalloc byte[3];
        for (var x = 0; x < _width; x++)
        {
            YCbCrToRgb(yRow.Slice(x, 1), cbRow.Slice(x, 1), crRow.Slice(x, 1), rgb, 1);
            int kk = k[x];
            output[x * 3] = (byte)(((255 - rgb[0]) * kk + 127) / 255);
            output[x * 3 + 1] = (byte)(((255 - rgb[1]) * kk + 127) / 255);
            output[x * 3 + 2] = (byte)(((255 - rgb[2]) * kk + 127) / 255);
        }
    }

    /// <summary>Samples to ink (0 none, 255 full), then through the profile to sRGB.</summary>
    private void CmykThroughProfile(ReadOnlySpan<byte> c0, ReadOnlySpan<byte> c1, ReadOnlySpan<byte> c2, ReadOnlySpan<byte> k, Span<byte> output, byte[] ink, Icc.IccTransform transform, bool ycck)
    {
        Span<byte> rgb = stackalloc byte[3];
        for (var x = 0; x < _width; x++)
        {
            if (ycck)
            {
                // YCC to "RGB" of Adobe-inverted CMY yields the ink itself; K stays inverted.
                YCbCrToRgb(c0.Slice(x, 1), c1.Slice(x, 1), c2.Slice(x, 1), rgb, 1);
                ink[x * 4] = rgb[0];
                ink[x * 4 + 1] = rgb[1];
                ink[x * 4 + 2] = rgb[2];
                ink[x * 4 + 3] = (byte)(255 - k[x]);
            }
            else if (_invertedCmyk)
            {
                ink[x * 4] = (byte)(255 - c0[x]);
                ink[x * 4 + 1] = (byte)(255 - c1[x]);
                ink[x * 4 + 2] = (byte)(255 - c2[x]);
                ink[x * 4 + 3] = (byte)(255 - k[x]);
            }
            else
            {
                ink[x * 4] = c0[x];
                ink[x * 4 + 1] = c1[x];
                ink[x * 4 + 2] = c2[x];
                ink[x * 4 + 3] = k[x];
            }
        }

        transform.Transform(ink, 4, output, 3, _width);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte Clamp(int v) => (byte)(v < 0 ? 0 : v > 255 ? 255 : v);
}
