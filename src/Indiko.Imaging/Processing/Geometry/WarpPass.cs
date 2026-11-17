using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using Indiko.Imaging.Memory;

namespace Indiko.Imaging.Processing;

/// <summary>
/// A picture mapped through an affine or projective transform and resampled. Every rotation by
/// an arbitrary angle, skew and transform runs as this step.
/// </summary>
public sealed class TransformStep : PassStep
{
    private readonly Func<Size, Homography> _forward;

    internal TransformStep(string name, Func<Size, Homography> forward, Size? targetSize, Resampler filter, RgbaF background)
    {
        Name = name;
        _forward = forward;
        TargetSize = targetSize;
        Resampler = filter;
        Background = background;
    }

    /// <summary>What the step is, for diagnostics.</summary>
    public string Name { get; }

    /// <summary>
    /// The size of the result, with the transform mapping straight into it; or null for a canvas
    /// just large enough to hold the whole transformed picture.
    /// </summary>
    public Size? TargetSize { get; }

    /// <summary>The reconstruction filter.</summary>
    public Resampler Resampler { get; }

    /// <summary>The colour of the canvas where no part of the picture lands.</summary>
    public RgbaF Background { get; }

    internal override Pass Build() => new WarpPass(_forward, TargetSize, Resampler, Background);

    /// <inheritdoc/>
    public override string ToString() => $"{Name} ({Resampler.Name})";
}

/// <summary>
/// Inverse mapping: every destination pixel centre is mapped back into the source and the
/// source is reconstructed there with the filter, in premultiplied float RGBA.
/// </summary>
/// <remarks>
/// The kernel is separable along the source axes. Where the transform shrinks the picture the
/// kernel is widened along each source axis by the local reduction factor: for a source axis
/// <c>u</c> that is the reciprocal of the destination length of one source step along <c>u</c>,
/// taken from the Jacobian of the transform (constant for an affine transform, per pixel for a
/// projective one). Taps outside the source contribute the background colour, so edges blend
/// smoothly into it.
/// </remarks>
internal sealed class WarpPass(Func<Size, Homography> forward, Size? target, Resampler filter, RgbaF background) : Pass
{
    private const int LutResolution = 1024;
    private const int MaxTaps = 64;
    private const double BoundsTolerance = 1e-3;
    private const long MaxCanvasPixels = 1L << 30;

    public override PixelBuffer Run(PassContext context, PixelBuffer source, bool mayModify)
    {
        var sourceSize = new Size(source.Width, source.Height);
        var toCanvas = forward(sourceSize);
        int width, height;
        if (target is { } t)
        {
            width = t.Width;
            height = t.Height;
        }
        else
        {
            (var left, var top, width, height) = Bounds(toCanvas, source.Width, source.Height);
            toCanvas = toCanvas.Then(Homography.Translation(-left, -top));
        }

        var inverse = toCanvas.Invert() ?? throw new InvalidOperationException("The transform collapses the picture to a line or a point.");
        var destination = context.Allocate(width, height, source.Format);
        try
        {
            if (TryWholePixel(inverse, out var exact))
            {
                Nearest(context, source, destination, exact);
            }
            else if (filter.IsNearest)
            {
                Nearest(context, source, destination, inverse);
            }
            else
            {
                Filtered(context, source, destination, inverse);
            }
        }
        catch
        {
            destination.Dispose();
            throw;
        }

        return destination;
    }

    /// <summary>The smallest pixel rectangle holding the transformed source rectangle.</summary>
    internal static (double Left, double Top, int Width, int Height) Bounds(Homography transform, int width, int height)
    {
        double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
        foreach (var (x, y) in (ReadOnlySpan<(double, double)>)[(0, 0), (width, 0), (width, height), (0, height)])
        {
            var (px, py, w) = transform.Map(x, y);
            if (!(w > 1e-12) || !double.IsFinite(px) || !double.IsFinite(py))
            {
                throw new InvalidOperationException("The transform sends part of the picture to infinity.");
            }

            minX = Math.Min(minX, px);
            minY = Math.Min(minY, py);
            maxX = Math.Max(maxX, px);
            maxY = Math.Max(maxY, py);
        }

        // The canvas starts exactly at the picture's left and top edges, so a picture whose
        // transformed outline is a whole number of pixels wide lands on the pixel grid; an extent a
        // rounding error past a whole number does not earn an extra row or column.
        var w2 = Math.Max(1, Math.Ceiling(maxX - minX - BoundsTolerance));
        var h2 = Math.Max(1, Math.Ceiling(maxY - minY - BoundsTolerance));
        if (w2 * h2 > MaxCanvasPixels || w2 > int.MaxValue / 16 || h2 > int.MaxValue / 16)
        {
            throw new InvalidOperationException($"The transformed picture would be {w2}×{h2} pixels.");
        }

        return (minX, minY, (int)w2, (int)h2);
    }

    /// <summary>
    /// Whether every destination pixel centre lands exactly on a source pixel centre: a quarter
    /// turn or flip with a whole-pixel shift. Such a transform copies pixels whatever the filter.
    /// </summary>
    private static bool TryWholePixel(Homography inverse, out Homography exact)
    {
        exact = inverse;
        if (!inverse.IsAffine)
        {
            return false;
        }

        var a = Math.Round(inverse.M00);
        var b = Math.Round(inverse.M01);
        var c = Math.Round(inverse.M10);
        var d = Math.Round(inverse.M11);
        const double tolerance = 1e-9;
        if (Math.Abs(inverse.M00 - a) > tolerance || Math.Abs(inverse.M01 - b) > tolerance
            || Math.Abs(inverse.M10 - c) > tolerance || Math.Abs(inverse.M11 - d) > tolerance
            || Math.Abs(inverse.M22 - 1) > tolerance
            || Math.Abs(a) + Math.Abs(b) != 1 || Math.Abs(c) + Math.Abs(d) != 1 || a * d - b * c == 0)
        {
            return false;
        }

        // The first destination pixel centre must land on a source pixel centre.
        var (u, v, _) = inverse.Map(0.5, 0.5);
        var iu = Math.Round(u - 0.5);
        var iv = Math.Round(v - 0.5);
        if (Math.Abs(u - 0.5 - iu) > 1e-6 || Math.Abs(v - 0.5 - iv) > 1e-6)
        {
            return false;
        }

        exact = new Homography(a, b, iu + 0.5 - 0.5 * (a + b), c, d, iv + 0.5 - 0.5 * (c + d), 0, 0, 1);
        return true;
    }

    // ---------------- nearest neighbour ----------------

    private void Nearest(PassContext context, PixelBuffer source, PixelBuffer destination, Homography inverse) =>
        PixelCopy.Dispatch(source.Format.BytesPerPixel, new NearestCopy(context, source, destination, inverse, PixelCopy.Pixel(source.Format, background)));

    private readonly struct NearestCopy(PassContext context, PixelBuffer source, PixelBuffer destination, Homography inverse, byte[] backgroundPixel) : IPixelAction
    {
        public void Run<T>()
            where T : unmanaged
        {
            var src = source;
            var dst = destination;
            var m = inverse;
            var fill = MemoryMarshal.Read<T>(backgroundPixel);
            var width = src.Width;
            var height = src.Height;
            var contiguous = src.TryGetContiguous(out var all);
            context.ForBands(dst.Height, dst.Width * 8L, (from, to) =>
            {
                for (var y = from; y < to; y++)
                {
                    var output = MemoryMarshal.Cast<byte, T>(dst.GetRow(y));
                    var whole = contiguous ? MemoryMarshal.Cast<byte, T>(all.Span) : default;
                    var yc = y + 0.5;
                    for (var x = 0; x < output.Length; x++)
                    {
                        var xc = x + 0.5;
                        var w = m.M20 * xc + m.M21 * yc + m.M22;
                        if (!(w > 0))
                        {
                            output[x] = fill;
                            continue;
                        }

                        var u = (m.M00 * xc + m.M01 * yc + m.M02) / w;
                        var v = (m.M10 * xc + m.M11 * yc + m.M12) / w;
                        if (!(u >= 0 && u < width && v >= 0 && v < height))
                        {
                            output[x] = fill;
                            continue;
                        }

                        var ix = (int)u;
                        var iy = (int)v;
                        output[x] = contiguous
                            ? whole[iy * width + ix]
                            : MemoryMarshal.Cast<byte, T>(src.GetRow(iy))[ix];
                    }
                }
            });
        }
    }

    // ---------------- filtered ----------------

    private unsafe void Filtered(PassContext context, PixelBuffer source, PixelBuffer destination, Homography inverse)
    {
        var width = source.Width;
        var height = source.Height;
        var radius = filter.Radius;
        var lut = BuildLut(filter);
        var maxScale = Math.Max(1, (MaxTaps - 2) / (2 * radius));
        var bg = Vector128.Create(background.R * background.A, background.G * background.A, background.B * background.A, background.A);

        var setup = new Setup(inverse, width, height, radius, maxScale, lut);
        var work = (long)destination.Width * (long)Math.Ceiling(2 * radius * Math.Min(setup.ScaleU, maxScale) + 1) * 16;

        MemoryHandle pin = default;
        try
        {
            // Straight 8-bit storage is sampled as 8-bit RGBA, in place when it already is one
            // block of it; everything else as premultiplied float.
            var format = source.Format;
            var bytes = format.Component == ComponentType.U8 && !format.Premultiplied;
            if (format == PixelFormat.Rgba8 && source.TryGetContiguous(out var memory))
            {
                pin = memory.Pin();
            }
            else if (bytes)
            {
                pin = ByteRgbaPlane(context, source).AsMemory().Pin();
            }
            else
            {
                pin = PremultipliedPlane(context, source).AsMemory().Pin();
            }

            var data = (nint)pin.Pointer;

            var outWidth = destination.Width;
            context.ForBands(destination.Height, work, (from, to) =>
            {
                var row = ArrayPool<float>.Shared.Rent(outWidth * 4);
                try
                {
                    var span = row.AsSpan(0, outWidth * 4);
                    for (var y = from; y < to; y++)
                    {
                        if (bytes)
                        {
                            // Bytes accumulate in units of 255 × 255; the background is scaled to match.
                            setup.Row(new ByteSource((byte*)data, width), y, span, bg * (255f * 255f), 1f / (255f * 255f));
                        }
                        else
                        {
                            setup.Row(new FloatSource((float*)data, width), y, span, bg, 1f);
                        }

                        FloatRows.Write(destination, y, span, premultiplied: true);
                    }
                }
                finally
                {
                    ArrayPool<float>.Shared.Return(row);
                }
            });
        }
        finally
        {
            pin.Dispose();
        }
    }

    /// <summary>The whole source as one block of 8-bit straight RGBA.</summary>
    private static byte[] ByteRgbaPlane(PassContext context, PixelBuffer source)
    {
        var rowBytes = source.Width * 4;
        if ((long)rowBytes * source.Height > Array.MaxLength)
        {
            throw new NotSupportedException("The picture is too large to transform in this storage.");
        }

        var plane = GC.AllocateUninitializedArray<byte>(rowBytes * source.Height);
        var convert = Conversion.PixelConverter.Resolve(source.Format, PixelFormat.Rgba8);
        var width = source.Width;
        context.ForBands(source.Height, rowBytes, (from, to) =>
        {
            for (var y = from; y < to; y++)
            {
                convert(source.GetRow(y), plane.AsSpan(y * rowBytes, rowBytes), width);
            }
        });
        return plane;
    }

    /// <summary>The whole source as premultiplied float RGBA, four floats per pixel.</summary>
    private static float[] PremultipliedPlane(PassContext context, PixelBuffer source)
    {
        var count = (long)source.Width * source.Height * 4;
        if (count > Array.MaxLength)
        {
            throw new NotSupportedException("The picture is too large to transform in this storage.");
        }

        var plane = GC.AllocateUninitializedArray<float>((int)count);
        var rowFloats = source.Width * 4;
        context.ForBands(source.Height, rowFloats * 4L, (from, to) =>
        {
            for (var y = from; y < to; y++)
            {
                FloatRows.Read(source, y, plane.AsSpan(y * rowFloats, rowFloats), premultiplied: true);
            }
        });
        return plane;
    }

    /// <summary>The kernel sampled every 1/<see cref="LutResolution"/> pixel, for linear interpolation.</summary>
    private static float[] BuildLut(Resampler filter)
    {
        var n = (int)Math.Ceiling(filter.Radius * LutResolution) + 2;
        var lut = new float[n];
        for (var i = 0; i < n - 1; i++)
        {
            lut[i] = (float)filter.Evaluate((double)i / LutResolution);
        }

        return lut;
    }

    private interface ISource
    {
        /// <summary>The pixel at index <c>y × width + x</c>, premultiplied, in the source's accumulation units.</summary>
        Vector128<float> Load(nint index);
    }

    /// <summary>8-bit straight RGBA, premultiplied on the fly; values in units of 1/(255 × 255).</summary>
    private readonly unsafe struct ByteSource(byte* data, int width) : ISource
    {
        public int Width => width;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector128<float> Load(nint index)
        {
            var b = Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<uint>(data + index * 4)).AsByte();
            var f = Vector128.ConvertToSingle(Vector128.WidenLower(Vector128.WidenLower(b)).AsInt32());
            var alpha = Vector128.Shuffle(f, Vector128.Create(3, 3, 3, 3));
            return f * Vector128.ConditionalSelect(AlphaLane, Vector128.Create(255f), alpha);
        }
    }

    /// <summary>Premultiplied float RGBA.</summary>
    private readonly unsafe struct FloatSource(float* data, int width) : ISource
    {
        public int Width => width;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector128<float> Load(nint index) => Vector128.Load(data + index * 4);
    }

    private static readonly Vector128<float> AlphaLane = Vector128.Create(0, 0, 0, -1).AsSingle();

    /// <summary>Everything a row needs, fixed for the whole pass.</summary>
    private sealed class Setup
    {
        private readonly Homography _m;
        private readonly int _width;
        private readonly int _height;
        private readonly double _radius;
        private readonly double _maxScale;
        private readonly float[] _lut;
        private readonly bool _affine;

        public Setup(Homography inverse, int width, int height, double radius, double maxScale, float[] lut)
        {
            _m = inverse;
            _width = width;
            _height = height;
            _radius = radius;
            _maxScale = maxScale;
            _lut = lut;
            _affine = inverse.IsAffine;
            if (_affine)
            {
                (ScaleU, ScaleV) = Scales(inverse.M00, inverse.M01, inverse.M10, inverse.M11);
            }
            else
            {
                ScaleU = ScaleV = 1;
            }
        }

        public double ScaleU { get; }

        public double ScaleV { get; }

        /// <summary>
        /// The kernel widening along each source axis, from the Jacobian <c>[[a, b], [c, d]]</c> of
        /// the destination-to-source map: one source step along u covers
        /// <c>hypot(c, d) / |det|</c> destination pixels.
        /// </summary>
        private (double U, double V) Scales(double a, double b, double c, double d)
        {
            var det = Math.Abs(a * d - b * c);
            var lu = Math.Sqrt(c * c + d * d);
            var lv = Math.Sqrt(a * a + b * b);
            var su = lu > 0 ? det / lu : _maxScale;
            var sv = lv > 0 ? det / lv : _maxScale;
            return (Math.Clamp(su, 1, _maxScale), Math.Clamp(sv, 1, _maxScale));
        }

        public void Row<TSource>(TSource source, int y, Span<float> output, Vector128<float> background, float unit)
            where TSource : struct, ISource
        {
            var m = _m;
            var yc = y + 0.5;
            var bx = m.M01 * yc + m.M02 + m.M00 * 0.5;
            var by = m.M11 * yc + m.M12 + m.M10 * 0.5;
            var bw = m.M21 * yc + m.M22 + m.M20 * 0.5;
            var su = ScaleU;
            var sv = ScaleV;
            var finalBackground = background * unit;
            Span<float> wx = stackalloc float[MaxTaps];
            Span<float> wy = stackalloc float[MaxTaps];
            ref var o = ref MemoryMarshal.GetReference(output);
            var count = output.Length / 4;
            for (var x = 0; x < count; x++)
            {
                double u, v;
                if (_affine)
                {
                    u = bx + m.M00 * x;
                    v = by + m.M10 * x;
                }
                else
                {
                    var w = bw + m.M20 * x;
                    if (!(w > 0))
                    {
                        finalBackground.StoreUnsafe(ref o, (nuint)(x * 4));
                        continue;
                    }

                    u = (bx + m.M00 * x) / w;
                    v = (by + m.M10 * x) / w;
                    (su, sv) = Scales((m.M00 - u * m.M20) / w, (m.M01 - u * m.M21) / w, (m.M10 - v * m.M20) / w, (m.M11 - v * m.M21) / w);
                }

                // Positions relative to pixel indices: pixel i is centred at i + 0.5.
                var cu = u - 0.5;
                var cv = v - 0.5;
                var ru = _radius * su;
                var rv = _radius * sv;
                if (!(cu + ru >= 0 && cu - ru <= _width - 1 && cv + rv >= 0 && cv - rv <= _height - 1))
                {
                    finalBackground.StoreUnsafe(ref o, (nuint)(x * 4));
                    continue;
                }

                var i0 = (int)Math.Ceiling(cu - ru);
                var j0 = (int)Math.Ceiling(cv - rv);
                var nx = Math.Min(MaxTaps, (int)Math.Floor(cu + ru) - i0 + 1);
                var ny = Math.Min(MaxTaps, (int)Math.Floor(cv + rv) - j0 + 1);
                if (!Weights(wx, i0, nx, cu, su) || !Weights(wy, j0, ny, cv, sv))
                {
                    finalBackground.StoreUnsafe(ref o, (nuint)(x * 4));
                    continue;
                }

                Vector128<float> acc;
                if (i0 >= 0 && j0 >= 0 && i0 + nx <= _width && j0 + ny <= _height)
                {
                    acc = Inside(source, i0, j0, nx, ny, wx, wy);
                }
                else
                {
                    acc = Edge(source, i0, j0, nx, ny, wx, wy, background);
                }

                (acc * unit).StoreUnsafe(ref o, (nuint)(x * 4));
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool Weights(Span<float> weights, int first, int count, double centre, double scale)
        {
            if (count <= 0)
            {
                return false;
            }

            var lut = _lut;
            var last = lut.Length - 1;
            var k = LutResolution / scale;
            float sum = 0;
            for (var i = 0; i < count; i++)
            {
                var t = (float)(Math.Abs(first + i - centre) * k);
                var index = (int)t;
                var weight = index < last ? lut[index] + (lut[index + 1] - lut[index]) * (t - index) : 0;
                weights[i] = weight;
                sum += weight;
            }

            if (sum == 0)
            {
                return false;
            }

            var inv = 1 / sum;
            for (var i = 0; i < count; i++)
            {
                weights[i] *= inv;
            }

            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private Vector128<float> Inside<TSource>(TSource source, int i0, int j0, int nx, int ny, Span<float> wx, Span<float> wy)
            where TSource : struct, ISource
        {
            ref var rx = ref MemoryMarshal.GetReference(wx);
            ref var ry = ref MemoryMarshal.GetReference(wy);
            var acc = Vector128<float>.Zero;
            var index = (nint)j0 * _width + i0;
            for (var j = 0; j < ny; j++, index += _width)
            {
                var row = Vector128<float>.Zero;
                for (var i = 0; i < nx; i++)
                {
                    row += source.Load(index + i) * Unsafe.Add(ref rx, i);
                }

                acc += row * Unsafe.Add(ref ry, j);
            }

            return acc;
        }

        private Vector128<float> Edge<TSource>(TSource source, int i0, int j0, int nx, int ny, Span<float> wx, Span<float> wy, Vector128<float> background)
            where TSource : struct, ISource
        {
            var acc = Vector128<float>.Zero;
            for (var j = 0; j < ny; j++)
            {
                var sy = j0 + j;
                var row = Vector128<float>.Zero;
                for (var i = 0; i < nx; i++)
                {
                    var sx = i0 + i;
                    var pixel = (uint)sx < (uint)_width && (uint)sy < (uint)_height
                        ? source.Load((nint)sy * _width + sx)
                        : background;
                    row += pixel * wx[i];
                }

                acc += row * wy[j];
            }

            return acc;
        }
    }
}
