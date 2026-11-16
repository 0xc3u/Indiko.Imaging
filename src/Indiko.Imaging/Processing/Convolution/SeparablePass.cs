using System.Buffers;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using Indiko.Imaging.Memory;

namespace Indiko.Imaging.Processing.Convolution;

/// <summary>What a <see cref="SeparablePass"/> does around its filter.</summary>
internal enum SeparableFinish
{
    /// <summary>The filtered value, for kernels known to sum to 1.</summary>
    Plain,

    /// <summary>
    /// The filtered value of an arbitrary kernel: alpha is divided by the kernel's sum, or kept when
    /// the kernel sums to zero, so that no kernel makes an opaque image transparent.
    /// </summary>
    Arbitrary,

    /// <summary>Unsharp mask with amount 1: <c>2 × input − filtered</c>, clamped to the valid range.</summary>
    Sharpen,

    /// <summary>Colour raised to a gamma before filtering and lowered after it.</summary>
    Gamma,
}

/// <summary>
/// A sum of separable filters, <c>Σₘ Hₘ(Vₘ(image))</c>, in premultiplied float RGBA.
/// </summary>
/// <remarks>
/// Each tile keeps a ring of the source rows its window covers, already converted and padded by
/// the border. Every output row is filtered vertically from the ring (once per vertical kernel)
/// and then horizontally, so nothing larger than a few hundred kilobytes is touched per tile and
/// the source is read once plus the window overlap. A Gaussian is one term; a bokeh blur is the
/// real and imaginary part of each complex component.
/// </remarks>
internal sealed class SeparablePass : NeighbourhoodPass
{
    private const int StripWidth = 512;

    private readonly float[][] _vertical;
    private readonly float[][] _horizontal;
    private readonly BorderMode _border;
    private readonly SeparableFinish _finish;
    private readonly float _gamma;
    private readonly int _rv;
    private readonly int _rh;
    private readonly float? _sum;

    public SeparablePass(float[][] vertical, float[][] horizontal, BorderMode border, Rectangle? area, SeparableFinish finish = SeparableFinish.Plain, float gamma = 1)
        : base(area)
    {
        _vertical = vertical;
        _horizontal = horizontal;
        _border = border;
        _finish = finish;
        _gamma = gamma;
        _rv = vertical[0].Length / 2;
        _rh = horizontal[0].Length / 2;
        if (finish == SeparableFinish.Arbitrary)
        {
            var v = PremultipliedRows.KernelSum(vertical[0]);
            var h = PremultipliedRows.KernelSum(horizontal[0]);
            _sum = v is { } sv && h is { } sh ? sv * sh : null;
        }
    }

    protected override void Process(PassContext context, PixelBuffer source, PixelBuffer destination, Rectangle area)
    {
        long work = 0;
        foreach (var v in _vertical)
        {
            work += v.Length;
        }

        foreach (var h in _horizontal)
        {
            work += h.Length;
        }

        Tiles.Run(context, area, StripWidth, Math.Max(32, 4 * _rv), work * 4, tile => RunTile(source, destination, tile));
    }

    private void RunTile(PixelBuffer source, PixelBuffer destination, Rectangle tile)
    {
        var rv = _rv;
        var rh = _rh;
        var padded = tile.Width + 2 * rh;
        var rowFloats = padded * 4;
        var stride = (rowFloats + 7) & ~7;
        var ringRows = 2 * rv + 1;
        var terms = _vertical.Length;

        var pool = ArrayPool<float>.Shared;
        var ring = pool.Rent(ringRows * stride);
        var columns = pool.Rent(terms * stride);
        var output = pool.Rent(tile.Width * 4);
        try
        {
            // Taps of each vertical kernel, by ring position (rebased per row), and of each horizontal kernel.
            var vTaps = new (int[] Offsets, float[] Weights)[terms];
            var hTaps = new (int[] Offsets, float[] Weights)[terms];
            for (var m = 0; m < terms; m++)
            {
                vTaps[m] = Taps.Compact(_vertical[m], 1);
                hTaps[m] = Taps.Compact(_horizontal[m], 4);
            }

            var rowOffsets = new int[ringRows];
            var first = tile.Y - rv;
            for (var j = 0; j < 2 * rv; j++)
            {
                LoadRow(source, first + j, tile.X - rh, padded, ring.AsSpan((j % ringRows) * stride, rowFloats));
            }

            for (var y = tile.Y; y < tile.Bottom; y++)
            {
                var newest = y - first + rv;
                LoadRow(source, first + newest, tile.X - rh, padded, ring.AsSpan((newest % ringRows) * stride, rowFloats));

                var outputSpan = output.AsSpan(0, tile.Width * 4);
                for (var m = 0; m < terms; m++)
                {
                    var (taps, weights) = vTaps[m];
                    var offsets = rowOffsets.AsSpan(0, taps.Length);
                    for (var t = 0; t < taps.Length; t++)
                    {
                        offsets[t] = ((y - first - rv + taps[t]) % ringRows) * stride;
                    }

                    var column = columns.AsSpan(m * stride, rowFloats);
                    Taps.Apply(ring, offsets, weights, column, rowFloats, accumulate: false);
                    Taps.Apply(column, hTaps[m].Offsets, hTaps[m].Weights, outputSpan, tile.Width * 4, accumulate: m > 0);
                }

                switch (_finish)
                {
                    case SeparableFinish.Sharpen:
                        var centre = ring.AsSpan(((y - first) % ringRows) * stride + rh * 4, tile.Width * 4);
                        Sharpen(centre, outputSpan);
                        PremultipliedRows.Write(destination, y, tile.X, tile.Width, outputSpan);
                        break;
                    case SeparableFinish.Arbitrary:
                        PremultipliedRows.NormalizeAlpha(outputSpan, ring.AsSpan(((y - first) % ringRows) * stride + rh * 4, tile.Width * 4), _sum);
                        PremultipliedRows.Write(destination, y, tile.X, tile.Width, outputSpan);
                        break;
                    case SeparableFinish.Gamma:
                        FromGamma(outputSpan);
                        PremultipliedRows.WriteStraight(destination, y, tile.X, tile.Width, outputSpan);
                        break;
                    default:
                        PremultipliedRows.Write(destination, y, tile.X, tile.Width, outputSpan);
                        break;
                }
            }
        }
        finally
        {
            pool.Return(ring);
            pool.Return(columns);
            pool.Return(output);
        }
    }

    private void LoadRow(PixelBuffer source, int virtualRow, int x0, int count, Span<float> row)
    {
        var y = Border.Map(virtualRow, source.Height, _border);
        if (_finish != SeparableFinish.Gamma)
        {
            PremultipliedRows.ReadPadded(source, y, x0, count, _border, row);
            return;
        }

        // Gamma works on straight colour: undo the premultiplication, raise, premultiply again.
        PremultipliedRows.ReadPadded(source, y, x0, count, _border, row);
        PremultipliedRows.Unpremultiply(row);
        ToGamma(row);
        PremultipliedRows.Premultiply(row);
    }

    private void ToGamma(Span<float> rgba)
    {
        var gamma = _gamma;
        var integer = (int)gamma;
        if (integer == gamma && integer is >= 1 and <= 4)
        {
            for (var i = 0; i < rgba.Length; i += 4)
            {
                for (var c = 0; c < 3; c++)
                {
                    var v = MathF.Max(rgba[i + c], 0);
                    var p = v;
                    for (var k = 1; k < integer; k++)
                    {
                        p *= v;
                    }

                    rgba[i + c] = p;
                }
            }

            return;
        }

        for (var i = 0; i < rgba.Length; i += 4)
        {
            rgba[i] = MathF.Pow(MathF.Max(rgba[i], 0), gamma);
            rgba[i + 1] = MathF.Pow(MathF.Max(rgba[i + 1], 0), gamma);
            rgba[i + 2] = MathF.Pow(MathF.Max(rgba[i + 2], 0), gamma);
        }
    }

    /// <summary>Premultiplied, gamma-raised values to straight encoded ones.</summary>
    private void FromGamma(Span<float> rgba)
    {
        for (var i = 3; i < rgba.Length; i += 4)
        {
            rgba[i] = Math.Clamp(rgba[i], 0, 1);
        }

        PremultipliedRows.Unpremultiply(rgba);
        var inverse = 1 / _gamma;
        var cube = _gamma == 3;
        for (var i = 0; i < rgba.Length; i += 4)
        {
            for (var c = 0; c < 3; c++)
            {
                var v = MathF.Max(rgba[i + c], 0);
                rgba[i + c] = cube ? MathF.Cbrt(v) : _gamma == 1 ? v : MathF.Pow(v, inverse);
            }
        }
    }

    /// <summary><c>2 × input − blurred</c>, with alpha clamped to 0..1 and colour to 0..alpha.</summary>
    private static void Sharpen(ReadOnlySpan<float> input, Span<float> blurred)
    {
        ref var s = ref MemoryMarshal.GetReference(input);
        ref var d = ref MemoryMarshal.GetReference(blurred);
        var n = blurred.Length;
        var i = 0;
        var broadcast = Vector256.Create(3, 3, 3, 3, 7, 7, 7, 7);
        var two = Vector256.Create(2f);
        for (; i + 8 <= n; i += 8)
        {
            var v = Vector256.FusedMultiplyAdd(Vector256.LoadUnsafe(ref s, (nuint)i), two, -Vector256.LoadUnsafe(ref d, (nuint)i));
            var a = Vector256.Min(Vector256.Max(Vector256.Shuffle(v, broadcast), Vector256<float>.Zero), Vector256<float>.One);
            Vector256.Min(Vector256.Max(v, Vector256<float>.Zero), a).StoreUnsafe(ref d, (nuint)i);
        }

        for (; i < n; i += 4)
        {
            var a = Math.Clamp(2 * input[i + 3] - blurred[i + 3], 0, 1);
            blurred[i] = Math.Clamp(2 * input[i] - blurred[i], 0, a);
            blurred[i + 1] = Math.Clamp(2 * input[i + 1] - blurred[i + 1], 0, a);
            blurred[i + 2] = Math.Clamp(2 * input[i + 2] - blurred[i + 2], 0, a);
            blurred[i + 3] = a;
        }
    }
}
