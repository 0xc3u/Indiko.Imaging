using System.Buffers;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using Indiko.Imaging.Memory;

namespace Indiko.Imaging.Processing.Convolution;

/// <summary>
/// One or more two-dimensional kernels over a ring of padded rows, with the responses either
/// written as they are (<see cref="Convolve"/>) or combined into an edge strength
/// (<see cref="Edges"/>).
/// </summary>
/// <remarks>
/// Rows hold four premultiplied floats per pixel, or one luma float per pixel when an edge
/// detector works on grey. The kernel loop is the same either way: each tap is a row of the ring
/// and a column offset of <c>kx × channels</c>.
/// </remarks>
internal sealed class KernelPass : NeighbourhoodPass
{
    private const int StripWidth = 512;

    private readonly Kernel[] _kernels;
    private readonly EdgeKernelKind? _edges;
    private readonly bool _grayscale;
    private readonly BorderMode _border;
    private readonly int _rx;
    private readonly int _ry;
    private readonly float? _sum;

    private KernelPass(Kernel[] kernels, EdgeKernelKind? edges, bool grayscale, BorderMode border, Rectangle? area)
        : base(area)
    {
        _kernels = kernels;
        _sum = PremultipliedRows.KernelSum(kernels[0].Weights);
        _edges = edges;
        _grayscale = grayscale;
        _border = border;
        foreach (var k in kernels)
        {
            _rx = Math.Max(_rx, k.RadiusX);
            _ry = Math.Max(_ry, k.RadiusY);
        }
    }

    /// <summary>
    /// Plain convolution of premultiplied colour; alpha is convolved with the kernel divided by its
    /// sum, or kept when the kernel sums to zero.
    /// </summary>
    public static KernelPass Convolve(Kernel kernel, BorderMode border, Rectangle? area) =>
        new([kernel], null, false, border, area);

    /// <summary>Edge strength from an edge family, on luma or on each colour channel; alpha is kept.</summary>
    public static KernelPass Edges(EdgeKernel family, bool grayscale, BorderMode border, Rectangle? area) =>
        new([.. family.Kernels], family.Kind, grayscale, border, area);

    protected override void Process(PassContext context, PixelBuffer source, PixelBuffer destination, Rectangle area)
    {
        long taps = 0;
        foreach (var k in _kernels)
        {
            taps += k.Width * k.Height;
        }

        Tiles.Run(context, area, StripWidth, Math.Max(32, 4 * _ry), taps * (_grayscale ? 1 : 4), tile => RunTile(source, destination, tile));
    }

    private void RunTile(PixelBuffer source, PixelBuffer destination, Rectangle tile)
    {
        var channels = _edges is not null && _grayscale ? 1 : 4;
        var padded = tile.Width + 2 * _rx;
        var rowFloats = padded * channels;
        var stride = (rowFloats + 7) & ~7;
        var ringRows = 2 * _ry + 1;
        var outFloats = tile.Width * channels;
        var count = _kernels.Length;

        var pool = ArrayPool<float>.Shared;
        var ring = pool.Rent(ringRows * stride);
        var responses = pool.Rent(count * outFloats);
        var rgba = pool.Rent(Math.Max(padded, tile.Width) * 4);
        try
        {
            // Each kernel's non-zero taps, as (ring row, column offset) pairs.
            var kernelRows = new int[count][];
            var kernelColumns = new int[count][];
            var kernelWeights = new float[count][];
            for (var q = 0; q < count; q++)
            {
                var k = _kernels[q];
                var rows = new List<int>();
                var cols = new List<int>();
                var weights = new List<float>();
                var w = k.Weights;
                for (var ky = 0; ky < k.Height; ky++)
                {
                    for (var kx = 0; kx < k.Width; kx++)
                    {
                        var value = w[ky * k.Width + kx];
                        if (value != 0)
                        {
                            rows.Add(ky - k.RadiusY + _ry);
                            cols.Add((kx - k.RadiusX + _rx) * channels);
                            weights.Add(value);
                        }
                    }
                }

                kernelRows[q] = [.. rows];
                kernelColumns[q] = [.. cols];
                kernelWeights[q] = [.. weights];
            }

            var offsets = new int[kernelRows.Max(r => r.Length)];
            var first = tile.Y - _ry;
            for (var j = 0; j < 2 * _ry; j++)
            {
                LoadRow(source, first + j, tile.X - _rx, padded, ring.AsSpan((j % ringRows) * stride, rowFloats), rgba);
            }

            for (var y = tile.Y; y < tile.Bottom; y++)
            {
                var newest = y - first + _ry;
                LoadRow(source, first + newest, tile.X - _rx, padded, ring.AsSpan((newest % ringRows) * stride, rowFloats), rgba);
                for (var q = 0; q < count; q++)
                {
                    var rows = kernelRows[q];
                    var o = offsets.AsSpan(0, rows.Length);
                    for (var t = 0; t < rows.Length; t++)
                    {
                        o[t] = ((y - first - _ry + rows[t]) % ringRows) * stride + kernelColumns[q][t];
                    }

                    Taps.Apply(ring, o, kernelWeights[q], responses.AsSpan(q * outFloats, outFloats), outFloats, accumulate: false);
                }

                if (_edges is not { } kind)
                {
                    var convolved = responses.AsSpan(0, outFloats);
                    PremultipliedRows.NormalizeAlpha(convolved, ring.AsSpan(((y - first) % ringRows) * stride + _rx * 4, outFloats), _sum);
                    PremultipliedRows.Write(destination, y, tile.X, tile.Width, convolved);
                    continue;
                }

                var strength = responses.AsSpan(0, outFloats);
                Combine(kind, responses.AsSpan(0, count * outFloats), outFloats, count);

                // Edge strength as straight colour over the source's own alpha.
                var output = rgba.AsSpan(0, tile.Width * 4);
                PremultipliedRows.ReadStraight(source, y, tile.X, tile.Width, output);
                if (channels == 1)
                {
                    for (var x = 0; x < tile.Width; x++)
                    {
                        var v = Math.Clamp(strength[x], 0, 1);
                        output[x * 4] = v;
                        output[x * 4 + 1] = v;
                        output[x * 4 + 2] = v;
                    }
                }
                else
                {
                    for (var x = 0; x < tile.Width; x++)
                    {
                        output[x * 4] = Math.Clamp(strength[x * 4], 0, 1);
                        output[x * 4 + 1] = Math.Clamp(strength[x * 4 + 1], 0, 1);
                        output[x * 4 + 2] = Math.Clamp(strength[x * 4 + 2], 0, 1);
                    }
                }

                PremultipliedRows.WriteStraight(destination, y, tile.X, tile.Width, output);
            }
        }
        finally
        {
            pool.Return(ring);
            pool.Return(responses);
            pool.Return(rgba);
        }
    }

    private void LoadRow(PixelBuffer source, int virtualRow, int x0, int count, Span<float> row, float[] scratch)
    {
        var y = Border.Map(virtualRow, source.Height, _border);
        if (row.Length == count * 4)
        {
            PremultipliedRows.ReadPadded(source, y, x0, count, _border, row);
            return;
        }

        // Luma of the premultiplied colour (BT.709 weights on encoded values).
        var rgba = scratch.AsSpan(0, count * 4);
        PremultipliedRows.ReadPadded(source, y, x0, count, _border, rgba);
        for (var x = 0; x < count; x++)
        {
            row[x] = 0.2126f * rgba[x * 4] + 0.7152f * rgba[x * 4 + 1] + 0.0722f * rgba[x * 4 + 2];
        }
    }

    /// <summary>Combine <paramref name="count"/> response rows into the first one.</summary>
    private static void Combine(EdgeKernelKind kind, Span<float> responses, int length, int count)
    {
        ref var r = ref MemoryMarshal.GetReference(responses);
        var i = 0;
        switch (kind)
        {
            case EdgeKernelKind.TwoDirection:
                for (; i + 8 <= length; i += 8)
                {
                    var gx = Vector256.LoadUnsafe(ref r, (nuint)i);
                    var gy = Vector256.LoadUnsafe(ref r, (nuint)(length + i));
                    Vector256.Sqrt(gx * gx + gy * gy).StoreUnsafe(ref r, (nuint)i);
                }

                for (; i < length; i++)
                {
                    var gx = responses[i];
                    var gy = responses[length + i];
                    responses[i] = MathF.Sqrt(gx * gx + gy * gy);
                }

                break;

            case EdgeKernelKind.Compass:
                for (; i + 8 <= length; i += 8)
                {
                    var max = Vector256.LoadUnsafe(ref r, (nuint)i);
                    for (var q = 1; q < count; q++)
                    {
                        max = Vector256.Max(max, Vector256.LoadUnsafe(ref r, (nuint)(q * length + i)));
                    }

                    Vector256.Max(max, Vector256<float>.Zero).StoreUnsafe(ref r, (nuint)i);
                }

                for (; i < length; i++)
                {
                    var max = responses[i];
                    for (var q = 1; q < count; q++)
                    {
                        max = MathF.Max(max, responses[q * length + i]);
                    }

                    responses[i] = MathF.Max(max, 0);
                }

                break;

            default:
                for (; i + 8 <= length; i += 8)
                {
                    Vector256.Abs(Vector256.LoadUnsafe(ref r, (nuint)i)).StoreUnsafe(ref r, (nuint)i);
                }

                for (; i < length; i++)
                {
                    responses[i] = MathF.Abs(responses[i]);
                }

                break;
        }
    }
}
