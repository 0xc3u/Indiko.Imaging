using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using Indiko.Imaging.Conversion;
using Indiko.Imaging.Memory;

namespace Indiko.Imaging.Icc;

/// <summary>Settings of an <see cref="IccTransform"/>.</summary>
public sealed record IccTransformOptions
{
    /// <summary>The defaults: tetrahedral interpolation, no black point compensation, the fast lookup path.</summary>
    public static IccTransformOptions Default { get; } = new();

    /// <summary>
    /// Scale the source black to the destination black (in XYZ, relative to the PCS white) for
    /// the perceptual and relative colorimetric intents.
    /// </summary>
    public bool BlackPointCompensation { get; init; }

    /// <summary>How the lookup tables of the profiles and of the fast path are interpolated.</summary>
    public IccInterpolation Interpolation { get; init; } = IccInterpolation.Tetrahedral;

    /// <summary>
    /// Evaluate the profiles' full pipelines for every pixel instead of interpolating in a
    /// precomputed table. Much slower; differences are a fraction of an 8-bit step.
    /// </summary>
    public bool Exact { get; init; }

    /// <summary>Grid points per input of the precomputed table for three-input transforms (9–65).</summary>
    public int GridPoints { get; init; } = 33;
}

/// <summary>
/// A colour conversion from one profile to another (or through a device link): the
/// device-to-PCS half of the source, intent handling in the PCS, and the PCS-to-device half of
/// the destination.
/// </summary>
/// <remarks>
/// <para>
/// Values are device values normalised to 0..1 per channel; CMYK is ink (0 = none, 1 = full).
/// Transforms with one, three or four inputs and up to four outputs run, by default, through a
/// precomputed table (33³ for three inputs, 17⁴ for four, 4096 entries for one) built from the
/// exact pipeline on first use and interpolated tetrahedrally, with SIMD for 8- and 16-bit
/// pixels. <see cref="IccTransformOptions.Exact"/> runs the full pipeline instead.
/// </para>
/// <para>
/// Instances are immutable and may be used from several threads at once.
/// </para>
/// </remarks>
public sealed class IccTransform
{
    private const int Pad = 4;

    private readonly CurvesStage? _input;
    private readonly IccPipeline _middle;
    private readonly CurvesStage? _output;
    private readonly IccCurveData[]? _outputCurves;
    private readonly IccTransformOptions _options;
    private readonly bool _clampOutput;
    private readonly object _gate = new();
    private volatile Lut? _lut;
    private MatrixShaper? _shaper;
    private volatile bool _fastBuilt;

    /// <summary>A conversion from <paramref name="source"/> to <paramref name="destination"/>.</summary>
    /// <param name="source">The profile of the input values.</param>
    /// <param name="destination">The profile of the output values.</param>
    /// <param name="intent">The rendering intent; missing intents fall back as ICC.1 Table 25 says.</param>
    /// <param name="options">Settings; the defaults when null.</param>
    /// <exception cref="InvalidImageContentException">A profile has no usable transform in the needed direction.</exception>
    public IccTransform(IccProfile source, IccProfile destination, IccRenderingIntent intent = IccRenderingIntent.Perceptual, IccTransformOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destination);
        _options = options ?? IccTransformOptions.Default;
        Intent = intent;
        var interpolation = _options.Interpolation;
        var from = IccPipelineBuilder.ToPcs(source, intent, interpolation);
        var to = IccPipelineBuilder.FromPcs(destination, intent, interpolation);
        _input = from.Shaper is { } shaper ? new CurvesStage(shaper) : null;
        _middle = new IccPipeline(from.Pipeline.Inputs).Add(from.Pipeline);

        // ICC-absolute colorimetry from media-relative: scale by the media whites (ICC.1 6.3.2.2).
        if (intent == IccRenderingIntent.AbsoluteColorimetric)
        {
            var s = from.IsAbsolute ? new IccXyz(IccMath.D50X, 1, IccMath.D50Z) : source.MediaWhitePoint;
            var d = to.IsAbsolute ? new IccXyz(IccMath.D50X, 1, IccMath.D50Z) : destination.MediaWhitePoint;
            float kx = (float)(s.X / d.X), ky = (float)(s.Y / d.Y), kz = (float)(s.Z / d.Z);
            if (double.IsFinite(kx) && double.IsFinite(ky) && double.IsFinite(kz) && (kx != 1 || ky != 1 || kz != 1))
            {
                _middle.Add(new FunctionStage(3, 3, v =>
                {
                    v[0] *= kx;
                    v[1] *= ky;
                    v[2] *= kz;
                }));
            }
        }
        else if (_options.BlackPointCompensation && intent is IccRenderingIntent.Perceptual or IccRenderingIntent.RelativeColorimetric)
        {
            AddBlackPointCompensation(source, destination, from.Full(toPcs: true), interpolation);
        }

        _middle.Add(to.Pipeline);
        _outputCurves = to.Shaper;
        _output = to.Shaper is { } curves ? new CurvesStage(curves, inverse: true) : null;
        _clampOutput = !to.IsFloat;
        Source = $"{from.Source} → {to.Source}";
    }

    private IccTransform(IccPipeline pipeline, IccTransformOptions options, bool clamp)
    {
        _middle = pipeline;
        _options = options;
        _clampOutput = clamp;
        Source = "device link";
    }

    /// <summary>A conversion through a device link profile's A2B0 (or D2B0) transform.</summary>
    /// <exception cref="InvalidImageContentException">The profile has no usable transform.</exception>
    public static IccTransform FromDeviceLink(IccProfile deviceLink, IccTransformOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(deviceLink);
        options ??= IccTransformOptions.Default;
        return new IccTransform(IccPipelineBuilder.DeviceLink(deviceLink, options.Interpolation), options, deviceLink.GetTag(IccTags.DToB0) is not IccMultiProcessElementsTag);
    }

    /// <summary>The rendering intent.</summary>
    public IccRenderingIntent Intent { get; }

    /// <summary>Channels per input pixel.</summary>
    public int InputChannels => _input?.Inputs ?? _middle.Inputs;

    /// <summary>Channels per output pixel.</summary>
    public int OutputChannels => _output?.Outputs ?? _middle.Outputs;

    /// <summary>Which tags the conversion uses, for diagnostics (for example "matrix/TRC → mft2").</summary>
    public string Source { get; }

    /// <inheritdoc/>
    public override string ToString() => $"{Source} ({Intent})";

    // ---------------- float ----------------

    /// <summary>Convert pixels with the full pipeline, never through a table.</summary>
    /// <param name="source">Input pixels, <see cref="InputChannels"/> values each.</param>
    /// <param name="destination">Output pixels, <see cref="OutputChannels"/> values each.</param>
    /// <param name="pixelCount">Pixels.</param>
    public void TransformExact(ReadOnlySpan<float> source, Span<float> destination, int pixelCount)
    {
        Check(source.Length, InputChannels, InputChannels, pixelCount);
        Check(destination.Length, OutputChannels, OutputChannels, pixelCount);
        Span<float> v = stackalloc float[IccPipeline.MaxChannels];
        int inputs = InputChannels, outputs = OutputChannels;
        for (var i = 0; i < pixelCount; i++)
        {
            Evaluate(source.Slice(i * inputs, inputs), v);
            v[..outputs].CopyTo(destination.Slice(i * outputs, outputs));
        }
    }

    /// <summary>Convert pixels; through the precomputed table unless the options ask for the exact path.</summary>
    /// <param name="source">Input pixels, <see cref="InputChannels"/> values each, nominally 0..1.</param>
    /// <param name="destination">Output pixels, <see cref="OutputChannels"/> values each.</param>
    /// <param name="pixelCount">Pixels.</param>
    public void Transform(ReadOnlySpan<float> source, Span<float> destination, int pixelCount)
    {
        if (GetShaper() is { } shaper)
        {
            Check(source.Length, 3, 3, pixelCount);
            Check(destination.Length, 3, 3, pixelCount);
            shaper.RunFloat(source, destination, pixelCount);
            return;
        }

        if (GetLut() is not { } lut)
        {
            TransformExact(source, destination, pixelCount);
            return;
        }

        Check(source.Length, InputChannels, InputChannels, pixelCount);
        Check(destination.Length, OutputChannels, OutputChannels, pixelCount);
        Span<float> v = stackalloc float[Pad];
        int inputs = InputChannels, outputs = OutputChannels;
        for (var i = 0; i < pixelCount; i++)
        {
            lut.Interpolate(source.Slice(i * inputs, inputs), v);
            v[..outputs].CopyTo(destination.Slice(i * outputs, outputs));
        }
    }

    // ---------------- integers ----------------

    /// <summary>
    /// Convert 8-bit pixels. The channels are the first bytes of each pixel; other bytes (alpha)
    /// are not touched. Source and destination may be the same memory when the pixel sizes are equal.
    /// </summary>
    /// <param name="source">Input pixels.</param>
    /// <param name="sourcePixelBytes">Bytes from one input pixel to the next, at least <see cref="InputChannels"/>.</param>
    /// <param name="destination">Output pixels.</param>
    /// <param name="destinationPixelBytes">Bytes from one output pixel to the next, at least <see cref="OutputChannels"/>.</param>
    /// <param name="pixelCount">Pixels.</param>
    public void Transform(ReadOnlySpan<byte> source, int sourcePixelBytes, Span<byte> destination, int destinationPixelBytes, int pixelCount)
    {
        Check(source.Length, sourcePixelBytes, InputChannels, pixelCount);
        Check(destination.Length, destinationPixelBytes, OutputChannels, pixelCount);
        Transform8(source, sourcePixelBytes, destination, destinationPixelBytes, OutputChannels, pixelCount);
    }

    /// <summary>Convert 16-bit pixels; as the 8-bit overload, counted in 16-bit values.</summary>
    /// <param name="source">Input pixels.</param>
    /// <param name="sourcePixelValues">Values from one input pixel to the next.</param>
    /// <param name="destination">Output pixels.</param>
    /// <param name="destinationPixelValues">Values from one output pixel to the next.</param>
    /// <param name="pixelCount">Pixels.</param>
    public void Transform(ReadOnlySpan<ushort> source, int sourcePixelValues, Span<ushort> destination, int destinationPixelValues, int pixelCount)
    {
        Check(source.Length, sourcePixelValues, InputChannels, pixelCount);
        Check(destination.Length, destinationPixelValues, OutputChannels, pixelCount);
        Transform16(source, sourcePixelValues, destination, destinationPixelValues, OutputChannels, pixelCount);
    }

    private void Transform8(ReadOnlySpan<byte> source, int sourceStep, Span<byte> destination, int destinationStep, int write, int pixelCount)
    {
        if (GetShaper() is { } shaper)
        {
            shaper.Run8(source, sourceStep, destination, destinationStep, pixelCount);
            return;
        }

        var lut = GetLut();
        if (lut is { Inputs: 3 })
        {
            lut.Run8x3(source, sourceStep, destination, destinationStep, write, pixelCount);
            return;
        }

        if (lut is { Inputs: 1 })
        {
            lut.Run8x1(source, sourceStep, destination, destinationStep, write, pixelCount);
            return;
        }

        int inputs = InputChannels, outputs = OutputChannels;
        Span<float> input = stackalloc float[inputs];
        Span<float> v = stackalloc float[IccPipeline.MaxChannels];
        var first = write < outputs ? 1 : 0; // a grey destination of a colour result keeps the green
        for (var i = 0; i < pixelCount; i++)
        {
            var s = source.Slice(i * sourceStep, inputs);
            for (var c = 0; c < inputs; c++)
            {
                input[c] = s[c] * (1f / 255);
            }

            if (lut is not null)
            {
                lut.Interpolate(input, v);
            }
            else
            {
                Evaluate(input, v);
            }

            var d = destination.Slice(i * destinationStep, write);
            for (var c = 0; c < write; c++)
            {
                d[c] = (byte)(Math.Clamp(v[c + first], 0, 1) * 255f + 0.5f);
            }
        }
    }

    private void Transform16(ReadOnlySpan<ushort> source, int sourceStep, Span<ushort> destination, int destinationStep, int write, int pixelCount)
    {
        if (GetShaper() is { } shaper)
        {
            shaper.Run16(source, sourceStep, destination, destinationStep, pixelCount);
            return;
        }

        var lut = GetLut();
        if (lut is { Inputs: 3 })
        {
            lut.Run16x3(source, sourceStep, destination, destinationStep, write, pixelCount);
            return;
        }

        int inputs = InputChannels, outputs = OutputChannels;
        Span<float> input = stackalloc float[inputs];
        Span<float> v = stackalloc float[IccPipeline.MaxChannels];
        var first = write < outputs ? 1 : 0;
        for (var i = 0; i < pixelCount; i++)
        {
            var s = source.Slice(i * sourceStep, inputs);
            for (var c = 0; c < inputs; c++)
            {
                input[c] = s[c] * (1f / 65535);
            }

            if (lut is not null)
            {
                lut.Interpolate(input, v);
            }
            else
            {
                Evaluate(input, v);
            }

            var d = destination.Slice(i * destinationStep, write);
            for (var c = 0; c < write; c++)
            {
                d[c] = (ushort)(Math.Clamp(v[c + first], 0, 1) * 65535f + 0.5f);
            }
        }
    }

    // ---------------- images ----------------

    /// <summary>
    /// Convert every frame of an image in place. The image's colour channels must match the
    /// transform: three for RGB storages, one for grey (a grey image may also take a transform
    /// with three outputs, of which it keeps the green). Alpha is kept.
    /// </summary>
    /// <exception cref="ArgumentException">The channels do not match.</exception>
    public void Apply(Image image)
    {
        ArgumentNullException.ThrowIfNull(image);
        foreach (var frame in image.Frames)
        {
            Apply(frame.Pixels, image.Configuration);
        }
    }

    /// <summary>Whether <see cref="Apply(Image)"/> accepts a storage.</summary>
    public bool CanApply(PixelFormat format)
    {
        var channels = format.IsColor ? 3 : format.Model is ColorModel.Gray or ColorModel.GrayAlpha ? 1 : 0;
        return channels != 0 && InputChannels == channels && (OutputChannels == channels || (channels == 1 && OutputChannels == 3));
    }

    internal void Apply(PixelBuffer pixels, ImagingConfiguration configuration)
    {
        var format = pixels.Format;
        if (!CanApply(format))
        {
            throw new ArgumentException($"A transform from {InputChannels} to {OutputChannels} channels cannot be applied to {format} pixels.");
        }

        var channels = InputChannels;
        var width = pixels.Width;
        _ = GetShaper(); // build once, before the bands start
        _ = GetLut();
        var context = new Processing.PassContext(configuration);
        if (!format.Premultiplied && format.Component == ComponentType.U8)
        {
            var step = format.Channels;
            context.ForBands(pixels.Height, width * 8L, (from, to) =>
            {
                for (var y = from; y < to; y++)
                {
                    var row = pixels.GetRow(y);
                    Transform8(row, step, row, step, channels, width);
                }
            });
            return;
        }

        if (!format.Premultiplied && format.Component == ComponentType.U16)
        {
            var step = format.Channels;
            context.ForBands(pixels.Height, width * 16L, (from, to) =>
            {
                for (var y = from; y < to; y++)
                {
                    var row = MemoryMarshal.Cast<byte, ushort>(pixels.GetRow(y));
                    Transform16(row, step, row, step, channels, width);
                }
            });
            return;
        }

        // Everything else through straight float RGBA.
        var toFloat = PixelConverter.Resolve(format, ExchangeFormat.RgbaF32);
        var fromFloat = PixelConverter.Resolve(ExchangeFormat.RgbaF32, format);
        context.ForBands(pixels.Height, width * 32L, (from, to) =>
        {
            var rgba = new float[width * 4];
            var input = new float[width * channels];
            var output = new float[width * OutputChannels];
            var bytes = MemoryMarshal.AsBytes(rgba.AsSpan());
            for (var y = from; y < to; y++)
            {
                var row = pixels.GetRow(y);
                toFloat(row, bytes, width);
                for (var x = 0; x < width; x++)
                {
                    for (var c = 0; c < channels; c++)
                    {
                        input[x * channels + c] = rgba[x * 4 + c];
                    }
                }

                Transform(input, output, width);
                var outputs = OutputChannels;
                for (var x = 0; x < width; x++)
                {
                    if (outputs == 1)
                    {
                        rgba[x * 4] = rgba[x * 4 + 1] = rgba[x * 4 + 2] = Clamp(output[x]);
                    }
                    else
                    {
                        rgba[x * 4] = Clamp(output[x * 3]);
                        rgba[x * 4 + 1] = Clamp(output[x * 3 + 1]);
                        rgba[x * 4 + 2] = Clamp(output[x * 3 + 2]);
                    }
                }

                fromFloat(bytes, row, width);
            }
        });

        float Clamp(float v) => _clampOutput ? Math.Clamp(v, 0, 1) : v;
    }

    // ---------------- internals ----------------

    /// <summary>The exact pipeline for one pixel; the result is in the first <see cref="OutputChannels"/> values.</summary>
    internal void Evaluate(ReadOnlySpan<float> input, Span<float> v)
    {
        input.CopyTo(v);
        _input?.Run(v);
        _middle.Run(v);
        _output?.Run(v);
        if (_clampOutput)
        {
            for (var c = 0; c < OutputChannels; c++)
            {
                v[c] = float.IsNaN(v[c]) ? 0 : Math.Clamp(v[c], 0, 1);
            }
        }
    }

    /// <summary>
    /// The pipeline up to the output curves (all of it when there are none), for the tables; the
    /// values are clipped to 0..1 when output curves follow, as those clip their input.
    /// </summary>
    private void EvaluateBeforeOutput(ReadOnlySpan<float> input, Span<float> v)
    {
        if (_output is null)
        {
            Evaluate(input, v);
            return;
        }

        input.CopyTo(v);
        _input?.Run(v);
        _middle.Run(v);
        for (var c = 0; c < _middle.Outputs; c++)
        {
            v[c] = float.IsNaN(v[c]) ? 0 : Math.Clamp(v[c], 0, 1);
        }
    }

    private void AddBlackPointCompensation(IccProfile source, IccProfile destination, IccPipeline sourceHalf, IccInterpolation interpolation)
    {
        // The source black: the device's darkest colour through the source half.
        Span<float> v = stackalloc float[IccPipeline.MaxChannels];
        var space = source.ColorSpace;
        var ink = space == IccColorSpaces.Cmyk || space == IccColorSpaces.Cmy;
        if (!(ink || space == IccColorSpaces.Rgb || space == IccColorSpaces.Gray))
        {
            return;
        }

        v.Clear();
        v[..sourceHalf.Inputs].Fill(ink ? 1 : 0);
        sourceHalf.Run(v);
        var sourceBlack = (v[0], v[1], v[2]);

        // The destination black: the PCS black through the destination and back again.
        IccPipeline back;
        IccPipeline forth;
        try
        {
            forth = IccPipelineBuilder.FromPcs(destination, IccRenderingIntent.RelativeColorimetric, interpolation).Full(toPcs: false);
            back = IccPipelineBuilder.ToPcs(destination, IccRenderingIntent.RelativeColorimetric, interpolation).Full(toPcs: true);
        }
        catch (InvalidImageContentException)
        {
            return;
        }

        v.Clear();
        forth.Run(v);
        for (var c = 0; c < forth.Outputs; c++)
        {
            v[c] = Math.Clamp(v[c], 0, 1);
        }

        back.Run(v);
        var destinationBlack = (v[0], v[1], v[2]);
        if (sourceBlack == destinationBlack)
        {
            return;
        }

        // XYZ' = (XYZ - Bs) (W - Bd) / (W - Bs) + Bd per component, W the PCS white.
        var (sx, sy, sz) = sourceBlack;
        var (dx, dy, dz) = destinationBlack;
        float wx = (float)IccMath.D50X, wy = 1, wz = (float)IccMath.D50Z;
        float kx = (wx - dx) / (wx - sx), ky = (wy - dy) / (wy - sy), kz = (wz - dz) / (wz - sz);
        if (!(float.IsFinite(kx) && float.IsFinite(ky) && float.IsFinite(kz)))
        {
            return;
        }

        _middle.Add(new FunctionStage(3, 3, p =>
        {
            p[0] = (p[0] - sx) * kx + dx;
            p[1] = (p[1] - sy) * ky + dy;
            p[2] = (p[2] - sz) * kz + dz;
        }));
    }

    /// <summary>The matrix-shaper path: input curves, an affine 3×3 map, output curves; null when it does not apply.</summary>
    private MatrixShaper? GetShaper()
    {
        if (!_fastBuilt)
        {
            lock (_gate)
            {
                if (!_fastBuilt)
                {
                    _shaper = _options.Exact ? null : MatrixShaper.TryBuild(this);
                    _fastBuilt = true;
                }
            }
        }

        return _shaper;
    }

    private Lut? GetLut()
    {
        if (_options.Exact || OutputChannels > Pad || InputChannels is not (1 or 3 or 4) || GetShaper() is not null)
        {
            return null;
        }

        if (_lut is null)
        {
            lock (_gate)
            {
                _lut ??= Lut.Build(this, InputChannels switch
                {
                    3 => Math.Clamp(_options.GridPoints, 9, 65),
                    4 => 17,
                    _ => 4096,
                });
            }
        }

        return _lut;
    }

    private static void Check(int length, int step, int channels, int pixelCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(pixelCount);
        if (step < channels)
        {
            throw new ArgumentException($"A pixel needs at least {channels} values.");
        }

        if (pixelCount > 0 && length < (long)(pixelCount - 1) * step + channels)
        {
            throw new ArgumentException("The buffer is too small for the pixel count.");
        }
    }

    /// <summary>
    /// The precomputed table: grid points of the exact pipeline, four floats (padded) per point,
    /// the first input varying slowest.
    /// </summary>
    private sealed class Lut
    {
        private readonly float[] _values;
        private readonly int _grid;
        private readonly int _outputs;
        private readonly int[] _strides;

        // 8-bit fast path: per input value, its grid cell offset per dimension and its fraction.
        private readonly int[][] _offsets8;
        private readonly float[] _fractions8;
        private readonly byte[]? _table8;

        private Lut(int inputs, int grid, int outputs, float[] values)
        {
            Inputs = inputs;
            _grid = grid;
            _outputs = outputs;
            _values = values;
            _strides = new int[inputs];
            var stride = Pad;
            for (var i = inputs - 1; i >= 0; i--)
            {
                _strides[i] = stride;
                stride *= grid;
            }

            _offsets8 = new int[inputs][];
            _fractions8 = new float[256];
            for (var i = 0; i < inputs; i++)
            {
                _offsets8[i] = new int[256];
            }

            for (var v = 0; v < 256; v++)
            {
                var p = v / 255f * (grid - 1);
                var k = Math.Min((int)p, grid - 2);
                _fractions8[v] = p - k;
                for (var i = 0; i < inputs; i++)
                {
                    _offsets8[i][v] = k * _strides[i];
                }
            }
        }

        private Lut(byte[] table8, int grid, int outputs, float[] values)
            : this(1, grid, outputs, values) => _table8 = table8;

        public int Inputs { get; }

        public static Lut Build(IccTransform transform, int grid)
        {
            var inputs = transform.InputChannels;
            var outputs = transform.OutputChannels;
            var points = 1;
            for (var i = 0; i < inputs; i++)
            {
                points *= grid;
            }

            var values = new float[points * Pad];
            Parallel.For(0, grid, first =>
            {
                Span<float> input = stackalloc float[inputs];
                Span<float> v = stackalloc float[IccPipeline.MaxChannels];
                var per = points / grid;
                for (var n = first * per; n < (first + 1) * per; n++)
                {
                    var rest = n;
                    for (var i = inputs - 1; i >= 0; i--)
                    {
                        input[i] = rest % grid / (float)(grid - 1);
                        rest /= grid;
                    }

                    transform.EvaluateBeforeOutput(input, v);
                    for (var c = 0; c < outputs; c++)
                    {
                        values[n * Pad + c] = transform._clampOutput ? v[c] : Math.Clamp(v[c], -1e6f, 1e6f);
                    }
                }
            });

            var shaper = transform._outputCurves is { } curves ? new OutputShaper(curves) : null;
            if (inputs != 1)
            {
                return new Lut(inputs, grid, outputs, values) { Output = shaper };
            }

            // One input: every 8-bit value exactly.
            var table = new byte[256 * Pad];
            Span<float> one = stackalloc float[1];
            Span<float> r = stackalloc float[IccPipeline.MaxChannels];
            for (var x = 0; x < 256; x++)
            {
                one[0] = x / 255f;
                transform.Evaluate(one, r);
                for (var c = 0; c < outputs; c++)
                {
                    table[x * Pad + c] = (byte)(Math.Clamp(r[c], 0, 1) * 255f + 0.5f);
                }
            }

            return new Lut(table, grid, outputs, values) { Output = shaper };
        }

        /// <summary>The output curves applied after interpolation, or null.</summary>
        public OutputShaper? Output { get; private init; }

        /// <summary>Interpolate one pixel (inputs clamped to 0..1); writes four values.</summary>
        public void Interpolate(ReadOnlySpan<float> input, Span<float> output)
        {
            Span<float> f = stackalloc float[Inputs];
            var g = _grid;
            var base0 = 0;
            for (var i = 0; i < Inputs; i++)
            {
                var p = Math.Clamp(float.IsNaN(input[i]) ? 0 : input[i], 0, 1) * (g - 1);
                var k = Math.Min((int)p, g - 2);
                f[i] = p - k;
                base0 += k * _strides[i];
            }

            Vector128<float> result;
            if (Inputs == 1)
            {
                var a = Load(base0);
                result = a + (Load(base0 + Pad) - a) * f[0];
            }
            else if (Inputs == 3)
            {
                result = Tetrahedral(base0, f[0], f[1], f[2]);
            }
            else
            {
                var lower = Tetrahedral(base0, f[0], f[1], f[2]);
                var upper = Tetrahedral(base0 + _strides[3], f[0], f[1], f[2]);
                result = lower + (upper - lower) * f[3];
            }

            result.CopyTo(output);
            if (Output is { } shaper)
            {
                for (var c = 0; c < _outputs; c++)
                {
                    output[c] = shaper.Apply(c, output[c]);
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private Vector128<float> Load(int index) =>
            Vector128.LoadUnsafe(ref MemoryMarshal.GetArrayDataReference(_values), (nuint)index);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private Vector128<float> Tetrahedral(int c000, float fx, float fy, float fz)
        {
            int sx = _strides[0], sy = _strides[1], sz = _strides[2];
            int a, b;
            float w1, w2, w3;
            if (fx >= fy)
            {
                if (fy >= fz)
                {
                    (a, b, w1, w2, w3) = (sx, sx + sy, fx, fy, fz);
                }
                else if (fx >= fz)
                {
                    (a, b, w1, w2, w3) = (sx, sx + sz, fx, fz, fy);
                }
                else
                {
                    (a, b, w1, w2, w3) = (sz, sx + sz, fz, fx, fy);
                }
            }
            else if (fz >= fy)
            {
                (a, b, w1, w2, w3) = (sz, sy + sz, fz, fy, fx);
            }
            else if (fz >= fx)
            {
                (a, b, w1, w2, w3) = (sy, sy + sz, fy, fz, fx);
            }
            else
            {
                (a, b, w1, w2, w3) = (sy, sx + sy, fy, fx, fz);
            }

            ref var lut = ref MemoryMarshal.GetArrayDataReference(_values);
            var p0 = Vector128.LoadUnsafe(ref lut, (nuint)c000);
            var p1 = Vector128.LoadUnsafe(ref lut, (nuint)(c000 + a));
            var p2 = Vector128.LoadUnsafe(ref lut, (nuint)(c000 + b));
            var p3 = Vector128.LoadUnsafe(ref lut, (nuint)(c000 + sx + sy + sz));
            return p0 + (p1 - p0) * w1 + (p2 - p1) * w2 + (p3 - p2) * w3;
        }

        public void Run8x3(ReadOnlySpan<byte> source, int sourceStep, Span<byte> destination, int destinationStep, int write, int pixelCount)
        {
            int[] ox = _offsets8[0], oy = _offsets8[1], oz = _offsets8[2];
            var fr = _fractions8;
            var scale = Vector128.Create(255f);
            var half = Vector128.Create(0.5f);
            var first = write < _outputs ? 1 : 0;
            ref var src = ref MemoryMarshal.GetReference(source);
            ref var dst = ref MemoryMarshal.GetReference(destination);
            for (var i = 0; i < pixelCount; i++)
            {
                int r = Unsafe.Add(ref src, i * sourceStep);
                int g = Unsafe.Add(ref src, i * sourceStep + 1);
                int b = Unsafe.Add(ref src, i * sourceStep + 2);
                var v = Tetrahedral(ox[r] + oy[g] + oz[b], fr[r], fr[g], fr[b]);
                if (Output is { } shaper)
                {
                    ref var o = ref Unsafe.Add(ref dst, i * destinationStep);
                    for (var c = 0; c < write; c++)
                    {
                        Unsafe.Add(ref o, c) = shaper.Byte(c + first, v.GetElement(c + first));
                    }

                    continue;
                }

                var q = Vector128.ConvertToInt32(Vector128.Max(v, Vector128<float>.Zero) * scale + half);
                q = Vector128.Min(q, Vector128.Create(255));
                ref var d = ref Unsafe.Add(ref dst, i * destinationStep);
                for (var c = 0; c < write; c++)
                {
                    Unsafe.Add(ref d, c) = (byte)q.GetElement(c + first);
                }
            }
        }

        public void Run16x3(ReadOnlySpan<ushort> source, int sourceStep, Span<ushort> destination, int destinationStep, int write, int pixelCount)
        {
            var scale = Vector128.Create(65535f);
            var half = Vector128.Create(0.5f);
            var toGrid = (_grid - 1) / 65535f;
            var last = _grid - 2;
            int sx = _strides[0], sy = _strides[1], sz = _strides[2];
            var first = write < _outputs ? 1 : 0;
            for (var i = 0; i < pixelCount; i++)
            {
                var s = source.Slice(i * sourceStep, 3);
                float pr = s[0] * toGrid, pg = s[1] * toGrid, pb = s[2] * toGrid;
                int kr = Math.Min((int)pr, last), kg = Math.Min((int)pg, last), kb = Math.Min((int)pb, last);
                var v = Tetrahedral(kr * sx + kg * sy + kb * sz, pr - kr, pg - kg, pb - kb);
                if (Output is { } shaper)
                {
                    v = Vector128.Create(shaper.Apply(0, v[0]), _outputs > 1 ? shaper.Apply(1, v[1]) : 0, _outputs > 2 ? shaper.Apply(2, v[2]) : 0, 0);
                }

                var q = Vector128.ConvertToInt32(Vector128.Max(v, Vector128<float>.Zero) * scale + half);
                q = Vector128.Min(q, Vector128.Create(65535));
                var d = destination.Slice(i * destinationStep, write);
                for (var c = 0; c < write; c++)
                {
                    d[c] = (ushort)q.GetElement(c + first);
                }
            }
        }

        public void Run8x1(ReadOnlySpan<byte> source, int sourceStep, Span<byte> destination, int destinationStep, int write, int pixelCount)
        {
            var table = _table8!;
            var first = write < _outputs ? 1 : 0;
            for (var i = 0; i < pixelCount; i++)
            {
                var t = source[i * sourceStep] * Pad + first;
                var d = destination.Slice(i * destinationStep, write);
                for (var c = 0; c < write; c++)
                {
                    d[c] = table[t + c];
                }
            }
        }
    }

    /// <summary>
    /// The output curves as tables over the square root of their input: fine steps where
    /// inverse gamma curves are steep (near black), so nearest-entry lookup stays well inside
    /// a tenth of an 8-bit step.
    /// </summary>
    private sealed class OutputShaper
    {
        private const int N = 4096;
        private readonly float[][] _tables;
        private readonly byte[][] _bytes;

        public OutputShaper(IccCurveData[] curves)
        {
            var done = new Dictionary<IccCurveData, (float[], byte[])>(ReferenceEqualityComparer.Instance);
            _tables = new float[curves.Length][];
            _bytes = new byte[curves.Length][];
            for (var c = 0; c < curves.Length; c++)
            {
                if (!done.TryGetValue(curves[c], out var tables))
                {
                    var t = new float[N + 2];
                    var b = new byte[N + 2];
                    for (var i = 0; i <= N; i++)
                    {
                        var x = i / (double)N;
                        t[i] = (float)Math.Clamp(curves[c].EvaluateInverse(x * x), 0, 1);
                        b[i] = (byte)(t[i] * 255f + 0.5f);
                    }

                    (t[N + 1], b[N + 1]) = (t[N], b[N]);
                    tables = (t, b);
                    done[curves[c]] = tables;
                }

                (_tables[c], _bytes[c]) = tables;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public float Apply(int channel, float linear)
        {
            var p = MathF.Sqrt(Math.Clamp(linear, 0, 1)) * N;
            var k = (int)p;
            var t = _tables[channel];
            return t[k] + (p - k) * (t[k + 1] - t[k]);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public byte Byte(int channel, float linear) => _bytes[channel][(int)(MathF.Sqrt(Math.Clamp(linear, 0, 1)) * N + 0.5f)];

        public byte[] Bytes(int channel) => _bytes[channel];
    }

    /// <summary>
    /// Matrix/TRC to matrix/TRC (and anything else whose middle is affine): input curves by
    /// table, one 3×3 matrix with offset, output curves by table. Exact up to the tables' steps,
    /// including colours clipped at the gamut boundary.
    /// </summary>
    private sealed class MatrixShaper
    {
        private const int N = 4096;
        private readonly float[][] _in8;
        private readonly float[][] _in;
        private readonly Vector128<float> _c0, _c1, _c2, _bias;
        private readonly OutputShaper _out;

        private MatrixShaper(float[][] in8, float[][] input, double[] a, double[] b, OutputShaper output)
        {
            _in8 = in8;
            _in = input;
            _c0 = Vector128.Create((float)a[0], (float)a[3], (float)a[6], 0);
            _c1 = Vector128.Create((float)a[1], (float)a[4], (float)a[7], 0);
            _c2 = Vector128.Create((float)a[2], (float)a[5], (float)a[8], 0);
            _bias = Vector128.Create((float)b[0], (float)b[1], (float)b[2], 0);
            _out = output;
        }

        public static MatrixShaper? TryBuild(IccTransform t)
        {
            if (t._input is not { Inputs: 3 } input || t._output is not { Outputs: 3 } || t._outputCurves is not { } outputCurves || t._middle.Outputs != 3)
            {
                return null;
            }

            // The middle as y = A x + b, if it is affine.
            Span<float> v = stackalloc float[IccPipeline.MaxChannels];
            var b = Middle(t, 0, 0, 0, v);
            var a = new double[9];
            for (var i = 0; i < 3; i++)
            {
                var e = Middle(t, i == 0 ? 1 : 0, i == 1 ? 1 : 0, i == 2 ? 1 : 0, v);
                for (var r = 0; r < 3; r++)
                {
                    a[r * 3 + i] = e[r] - b[r];
                }
            }

            ReadOnlySpan<float> probes = [0.3f, 0.7f, 0.1f, 0.9f, 0.05f, 0.5f, 0.2f, 0.4f, 0.95f, 0.6f, 0.6f, 0.6f];
            for (var p = 0; p < probes.Length; p += 3)
            {
                var y = Middle(t, probes[p], probes[p + 1], probes[p + 2], v);
                for (var r = 0; r < 3; r++)
                {
                    var expected = b[r] + a[r * 3] * probes[p] + a[r * 3 + 1] * probes[p + 1] + a[r * 3 + 2] * probes[p + 2];
                    if (!(Math.Abs(expected - y[r]) <= 1e-5 * (1 + Math.Abs(expected))))
                    {
                        return null;
                    }
                }
            }

            var in8 = new float[3][];
            var inN = new float[3][];
            Span<float> one = stackalloc float[IccPipeline.MaxChannels];
            for (var c = 0; c < 3; c++)
            {
                in8[c] = new float[256];
                inN[c] = new float[N + 2];
            }

            for (var x = 0; x < 256; x++)
            {
                one[0] = one[1] = one[2] = x / 255f;
                input.Run(one);
                for (var c = 0; c < 3; c++)
                {
                    in8[c][x] = one[c];
                }
            }

            for (var x = 0; x <= N; x++)
            {
                one[0] = one[1] = one[2] = x / (float)N;
                input.Run(one);
                for (var c = 0; c < 3; c++)
                {
                    inN[c][x] = one[c];
                }
            }

            for (var c = 0; c < 3; c++)
            {
                inN[c][N + 1] = inN[c][N];
            }

            return new MatrixShaper(in8, inN, a, [b[0], b[1], b[2]], new OutputShaper(outputCurves));
        }

        private static double[] Middle(IccTransform t, float x, float y, float z, Span<float> v)
        {
            v.Clear();
            (v[0], v[1], v[2]) = (x, y, z);
            t._middle.Run(v);
            return [v[0], v[1], v[2]];
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private Vector128<float> Linear(float r, float g, float b) =>
            Vector128.Min(Vector128.Max(_c0 * r + _c1 * g + _c2 * b + _bias, Vector128<float>.Zero), Vector128<float>.One);

        public void Run8(ReadOnlySpan<byte> source, int sourceStep, Span<byte> destination, int destinationStep, int pixelCount)
        {
            float[] r8 = _in8[0], g8 = _in8[1], b8 = _in8[2];
            byte[] ro = _out.Bytes(0), go = _out.Bytes(1), bo = _out.Bytes(2);
            var n = Vector128.Create((float)N);
            var half = Vector128.Create(0.5f);
            ref var src = ref MemoryMarshal.GetReference(source);
            ref var dst = ref MemoryMarshal.GetReference(destination);
            for (var i = 0; i < pixelCount; i++)
            {
                ref var s = ref Unsafe.Add(ref src, i * sourceStep);
                var lin = Linear(r8[s], g8[Unsafe.Add(ref s, 1)], b8[Unsafe.Add(ref s, 2)]);
                var index = Vector128.ConvertToInt32(Vector128.Sqrt(lin) * n + half);
                ref var d = ref Unsafe.Add(ref dst, i * destinationStep);
                d = ro[index.GetElement(0)];
                Unsafe.Add(ref d, 1) = go[index.GetElement(1)];
                Unsafe.Add(ref d, 2) = bo[index.GetElement(2)];
            }
        }

        public void Run16(ReadOnlySpan<ushort> source, int sourceStep, Span<ushort> destination, int destinationStep, int pixelCount)
        {
            for (var i = 0; i < pixelCount; i++)
            {
                var s = source.Slice(i * sourceStep, 3);
                var lin = Linear(Input(0, s[0] * (1f / 65535)), Input(1, s[1] * (1f / 65535)), Input(2, s[2] * (1f / 65535)));
                var d = destination.Slice(i * destinationStep, 3);
                for (var c = 0; c < 3; c++)
                {
                    d[c] = (ushort)(_out.Apply(c, lin.GetElement(c)) * 65535f + 0.5f);
                }
            }
        }

        public void RunFloat(ReadOnlySpan<float> source, Span<float> destination, int pixelCount)
        {
            for (var i = 0; i < pixelCount; i++)
            {
                var s = source.Slice(i * 3, 3);
                var lin = Linear(Input(0, s[0]), Input(1, s[1]), Input(2, s[2]));
                var d = destination.Slice(i * 3, 3);
                for (var c = 0; c < 3; c++)
                {
                    d[c] = _out.Apply(c, lin.GetElement(c));
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private float Input(int channel, float x)
        {
            var p = Math.Clamp(float.IsNaN(x) ? 0 : x, 0, 1) * N;
            var k = (int)p;
            var t = _in[channel];
            return t[k] + (p - k) * (t[k + 1] - t[k]);
        }
    }
}
