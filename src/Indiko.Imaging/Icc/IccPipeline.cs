namespace Indiko.Imaging.Icc;

/// <summary>One processing step of a conversion, working in place on a vector of up to 16 floats.</summary>
internal abstract class IccStage(int inputs, int outputs)
{
    public int Inputs { get; } = inputs;

    public int Outputs { get; } = outputs;

    public abstract void Run(Span<float> v);
}

/// <summary>A chain of stages.</summary>
internal sealed class IccPipeline
{
    public const int MaxChannels = 16;

    private readonly List<IccStage> _stages = [];

    public IccPipeline(int inputs) => Inputs = Outputs = inputs;

    public int Inputs { get; }

    public int Outputs { get; private set; }

    public bool IsEmpty => _stages.Count == 0;

    public IccPipeline Add(IccStage stage)
    {
        if (stage.Inputs != Outputs)
        {
            throw new InvalidImageContentException($"An ICC transform stage expects {stage.Inputs} channels but receives {Outputs}.");
        }

        _stages.Add(stage);
        Outputs = stage.Outputs;
        return this;
    }

    public IccPipeline Add(IccPipeline other)
    {
        foreach (var s in other._stages)
        {
            Add(s);
        }

        return this;
    }

    public void Run(Span<float> v)
    {
        foreach (var s in _stages)
        {
            s.Run(v);
        }
    }
}

/// <summary>Per-channel curves of a profile ('curv' or 'para'), forward or inverted.</summary>
internal sealed class CurvesStage(IccCurveData[] curves, bool inverse = false) : IccStage(curves.Length, curves.Length)
{
    private readonly IccCurveData?[] _curves = curves.Select(c => c.IsIdentity ? null : c).ToArray();

    public override void Run(Span<float> v)
    {
        for (var i = 0; i < _curves.Length; i++)
        {
            var c = _curves[i];
            var x = Math.Clamp(v[i], 0, 1);
            v[i] = c is null ? x : (float)(inverse ? c.EvaluateInverse(x) : c.Evaluate(x));
        }
    }
}

/// <summary>Per-channel tables over 0..1, linearly interpolated (lut8/lut16 input and output tables).</summary>
internal sealed class TablesStage(float[][] tables) : IccStage(tables.Length, tables.Length)
{
    public override void Run(Span<float> v)
    {
        for (var i = 0; i < tables.Length; i++)
        {
            var t = tables[i];
            var p = Math.Clamp(v[i], 0, 1) * (t.Length - 1);
            var k = Math.Min((int)p, t.Length - 2);
            var f = p - k;
            v[i] = t[k] + f * (t[k + 1] - t[k]);
        }
    }
}

/// <summary>Segmented float curves of a multi-process element.</summary>
internal sealed class SegmentedCurvesStage(IccSegmentedCurve[] curves) : IccStage(curves.Length, curves.Length)
{
    public override void Run(Span<float> v)
    {
        for (var i = 0; i < curves.Length; i++)
        {
            v[i] = curves[i].Evaluate(v[i]);
        }
    }
}

/// <summary>y = M·x + offset with q rows of p columns; optionally clipped to 0..1.</summary>
internal sealed class MatrixStage : IccStage
{
    private readonly double[] _m;
    private readonly double[] _offset;
    private readonly bool _clip;

    public MatrixStage(int inputs, int outputs, double[] matrix, double[]? offset, bool clip)
        : base(inputs, outputs)
    {
        _m = matrix;
        _offset = offset ?? new double[outputs];
        _clip = clip;
    }

    public override void Run(Span<float> v)
    {
        Span<double> x = stackalloc double[Inputs];
        for (var i = 0; i < Inputs; i++)
        {
            x[i] = v[i];
        }

        for (var o = 0; o < Outputs; o++)
        {
            var sum = _offset[o];
            for (var i = 0; i < Inputs; i++)
            {
                sum += _m[o * Inputs + i] * x[i];
            }

            v[o] = _clip ? (float)Math.Clamp(sum, 0, 1) : (float)sum;
        }
    }
}

/// <summary>A colour lookup table; inputs clipped to 0..1.</summary>
internal sealed class ClutStage(IccClut clut, IccInterpolation interpolation) : IccStage(clut.InputChannels, clut.OutputChannels)
{
    private readonly ClutInterpolator _interpolator = new(clut.RawGrid, clut.OutputChannels, clut.RawValues, interpolation);

    public override void Run(Span<float> v)
    {
        Span<float> output = stackalloc float[Outputs];
        _interpolator.Interpolate(v[..Inputs], output);
        output.CopyTo(v);
    }
}

/// <summary>A per-pixel function on the vector, for PCS conversions and adjustments.</summary>
internal sealed class FunctionStage(int inputs, int outputs, FunctionStage.Body body) : IccStage(inputs, outputs)
{
    public delegate void Body(Span<float> v);

    public override void Run(Span<float> v) => body(v);
}

/// <summary>
/// Interpolation in an n-dimensional grid whose first input varies slowest: tetrahedral for
/// three inputs (and for the first three of four, linear in the fourth), multilinear otherwise.
/// </summary>
internal sealed class ClutInterpolator
{
    private readonly int[] _grid;
    private readonly int[] _strides;
    private readonly int _outputs;
    private readonly float[] _values;
    private readonly IccInterpolation _mode;

    public ClutInterpolator(ReadOnlySpan<byte> grid, int outputs, float[] values, IccInterpolation mode)
    {
        _grid = new int[grid.Length];
        _strides = new int[grid.Length];
        var stride = outputs;
        for (var i = grid.Length - 1; i >= 0; i--)
        {
            _grid[i] = grid[i];
            _strides[i] = stride;
            stride *= grid[i];
        }

        _outputs = outputs;
        _values = values;
        _mode = mode;
    }

    public void Interpolate(ReadOnlySpan<float> input, Span<float> output)
    {
        var n = _grid.Length;
        Span<int> index = stackalloc int[n];
        Span<float> frac = stackalloc float[n];
        var baseOffset = 0;
        for (var i = 0; i < n; i++)
        {
            var g = _grid[i];
            var p = Math.Clamp(float.IsNaN(input[i]) ? 0 : input[i], 0, 1) * (g - 1);
            var k = Math.Min((int)p, g - 2);
            index[i] = k;
            frac[i] = p - k;
            baseOffset += k * _strides[i];
        }

        if (n == 1)
        {
            var s = _strides[0];
            for (var o = 0; o < _outputs; o++)
            {
                var a = _values[baseOffset + o];
                output[o] = a + frac[0] * (_values[baseOffset + s + o] - a);
            }

            return;
        }

        if (_mode == IccInterpolation.Tetrahedral && n == 3)
        {
            Tetrahedral(baseOffset, frac[0], frac[1], frac[2], output);
            return;
        }

        if (_mode == IccInterpolation.Tetrahedral && n == 4)
        {
            Span<float> upper = stackalloc float[_outputs];
            Tetrahedral(baseOffset, frac[0], frac[1], frac[2], output);
            Tetrahedral(baseOffset + _strides[3], frac[0], frac[1], frac[2], upper);
            var f = frac[3];
            for (var o = 0; o < _outputs; o++)
            {
                output[o] += f * (upper[o] - output[o]);
            }

            return;
        }

        // Multilinear: every corner of the cell, weighted by the product of its fractions.
        output[.._outputs].Clear();
        var corners = 1 << n;
        for (var c = 0; c < corners; c++)
        {
            var weight = 1f;
            var offset = baseOffset;
            for (var i = 0; i < n; i++)
            {
                if ((c >> (n - 1 - i) & 1) != 0)
                {
                    weight *= frac[i];
                    offset += _strides[i];
                }
                else
                {
                    weight *= 1 - frac[i];
                }
            }

            if (weight == 0)
            {
                continue;
            }

            for (var o = 0; o < _outputs; o++)
            {
                output[o] += weight * _values[offset + o];
            }
        }
    }

    /// <summary>Tetrahedral interpolation in the first three dimensions from <paramref name="c000"/>.</summary>
    private void Tetrahedral(int c000, float fx, float fy, float fz, Span<float> output)
    {
        int sx = _strides[0], sy = _strides[1], sz = _strides[2];
        int a, b;
        float w1, w2, w3;

        // Choose the tetrahedron by the order of the fractions; walk from c000 to c111 along it.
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

        var c111 = sx + sy + sz;
        var v = _values;
        for (var o = 0; o < _outputs; o++)
        {
            var p0 = v[c000 + o];
            var p1 = v[c000 + a + o];
            var p2 = v[c000 + b + o];
            var p3 = v[c000 + c111 + o];
            output[o] = p0 + w1 * (p1 - p0) + w2 * (p2 - p1) + w3 * (p3 - p2);
        }
    }
}
