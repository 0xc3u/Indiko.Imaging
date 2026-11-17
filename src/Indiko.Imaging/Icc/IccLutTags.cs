namespace Indiko.Imaging.Icc;

/// <summary>
/// A multi-dimensional colour lookup table: a grid over 0..1 in each input, with an output vector
/// at every grid point. The first input varies slowest.
/// </summary>
public sealed class IccClut
{
    private readonly byte[] _grid;
    private readonly float[] _values;

    /// <summary>A table.</summary>
    /// <param name="gridPoints">Grid points per input, each at least 2; one entry per input channel (1–15).</param>
    /// <param name="outputChannels">Values per grid point (1–15).</param>
    /// <param name="values">
    /// The values, grid point by grid point. For 8- and 16-bit tables they are normalised to 0..1
    /// and rounded to the precision on write; float tables keep them as they are.
    /// </param>
    /// <param name="precision">Bytes per stored value: 1, 2, or 4 for float (multi-process elements).</param>
    /// <exception cref="ArgumentException">The sizes do not fit together.</exception>
    public IccClut(ReadOnlySpan<byte> gridPoints, int outputChannels, ReadOnlySpan<float> values, int precision = 2)
    {
        if (gridPoints.Length is < 1 or > 15 || outputChannels is < 1 or > 15 || precision is not (1 or 2 or 4))
        {
            throw new ArgumentException("A table has 1 to 15 inputs and outputs and a precision of 1, 2 or 4 bytes.");
        }

        long count = outputChannels;
        foreach (var g in gridPoints)
        {
            if (g < 2)
            {
                throw new ArgumentException("Each input needs at least two grid points.", nameof(gridPoints));
            }

            count *= g;
            if (count > int.MaxValue / 4)
            {
                throw new ArgumentException("The table is too large.", nameof(gridPoints));
            }
        }

        if (values.Length != count)
        {
            throw new ArgumentException($"The table needs {count} values, not {values.Length}.", nameof(values));
        }

        _grid = gridPoints.ToArray();
        _values = values.ToArray();
        if (precision != 4)
        {
            // Hold what the encoding will hold, so a table behaves the same before and after writing.
            var scale = precision == 1 ? 255f : 65535f;
            for (var i = 0; i < _values.Length; i++)
            {
                _values[i] = MathF.Round(Math.Clamp(_values[i], 0, 1) * scale) / scale;
            }
        }

        OutputChannels = outputChannels;
        Precision = precision;
    }

    /// <summary>A table of 16-bit precision filled from a function of the inputs (each 0..1).</summary>
    public static IccClut Sample(int inputChannels, int gridPoints, int outputChannels, Action<ReadOnlySpan<float>, Span<float>> function, int precision = 2)
    {
        ArgumentNullException.ThrowIfNull(function);
        var grid = Enumerable.Repeat((byte)gridPoints, inputChannels).ToArray();
        var total = 1;
        for (var i = 0; i < inputChannels; i++)
        {
            total *= gridPoints;
        }

        var values = new float[total * outputChannels];
        Span<float> input = stackalloc float[inputChannels];
        for (var n = 0; n < total; n++)
        {
            var rest = n;
            for (var i = inputChannels - 1; i >= 0; i--)
            {
                input[i] = rest % gridPoints / (float)(gridPoints - 1);
                rest /= gridPoints;
            }

            function(input, values.AsSpan(n * outputChannels, outputChannels));
        }

        if (precision != 4)
        {
            var scale = precision == 1 ? 255f : 65535f;
            for (var i = 0; i < values.Length; i++)
            {
                values[i] = MathF.Round(Math.Clamp(values[i], 0, 1) * scale) / scale;
            }
        }

        return new IccClut(grid, outputChannels, values, precision);
    }

    /// <summary>Grid points per input.</summary>
    public IReadOnlyList<byte> GridPoints => _grid;

    /// <summary>Number of inputs.</summary>
    public int InputChannels => _grid.Length;

    /// <summary>Values per grid point.</summary>
    public int OutputChannels { get; }

    /// <summary>Bytes per stored value: 1, 2 or 4.</summary>
    public int Precision { get; }

    /// <summary>The values (normalised for 8- and 16-bit tables).</summary>
    public IReadOnlyList<float> Values => _values;

    internal float[] RawValues => _values;

    internal byte[] RawGrid => _grid;

    internal void WriteValues(IccWriter writer)
    {
        foreach (var v in _values)
        {
            switch (Precision)
            {
                case 1:
                    writer.U8((byte)Math.Clamp(MathF.Round(v * 255f), 0, 255));
                    break;
                case 2:
                    writer.U16((ushort)Math.Clamp(MathF.Round(v * 65535f), 0, 65535));
                    break;
                default:
                    writer.F32(v);
                    break;
            }
        }
    }

    
    internal static IccClut Read(IccSpan s, long at, ReadOnlySpan<byte> grid, int outputs, int precision)
    {
        long count = outputs;
        foreach (var g in grid)
        {
            if (g < 2)
            {
                throw new InvalidImageContentException("An ICC lookup table has a dimension with fewer than two grid points.");
            }

            count *= g;
            if (count * precision > s.Length)
            {
                IccSpan.ThrowTruncated();
            }
        }

        var bytes = s.Slice(at, count * precision);
        var values = new float[count];
        switch (precision)
        {
            case 1:
                for (var i = 0; i < values.Length; i++)
                {
                    values[i] = bytes[i] / 255f;
                }

                break;
            case 2:
                for (var i = 0; i < values.Length; i++)
                {
                    values[i] = (ushort)((bytes[i * 2] << 8) | bytes[i * 2 + 1]) / 65535f;
                }

                break;
            default:
                for (var i = 0; i < values.Length; i++)
                {
                    values[i] = BitConverter.Int32BitsToSingle(System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(bytes[(i * 4)..]));
                }

                break;
        }

        return new IccClut(grid, outputs, values, precision);
    }
}

/// <summary>
/// 'mft1' (lut8, ICC.1 10.11) or 'mft2' (lut16, 10.10): matrix, input tables, CLUT with the same
/// number of grid points per input, output tables. Tables are normalised to 0..1.
/// </summary>
public sealed class IccLutTag : IccTagData
{
    private readonly double[] _matrix;
    private readonly float[][] _inputTables;
    private readonly float[][] _outputTables;

    /// <summary>A lut8 or lut16 tag.</summary>
    /// <param name="precision">8 for 'mft1', 16 for 'mft2'.</param>
    /// <param name="matrix">The 3×3 matrix, row by row; identity unless the input is PCS XYZ.</param>
    /// <param name="inputTables">One table per input channel, 0..1 (256 entries each for lut8).</param>
    /// <param name="clut">The lookup table; all inputs the same number of grid points.</param>
    /// <param name="outputTables">One table per output channel, 0..1 (256 entries each for lut8).</param>
    /// <exception cref="ArgumentException">The parts do not fit together.</exception>
    public IccLutTag(int precision, double[] matrix, float[][] inputTables, IccClut clut, float[][] outputTables)
    {
        ArgumentNullException.ThrowIfNull(matrix);
        ArgumentNullException.ThrowIfNull(inputTables);
        ArgumentNullException.ThrowIfNull(clut);
        ArgumentNullException.ThrowIfNull(outputTables);
        if (precision is not (8 or 16) || matrix.Length != 9 || inputTables.Length != clut.InputChannels || outputTables.Length != clut.OutputChannels
            || clut.GridPoints.Any(g => g != clut.GridPoints[0]))
        {
            throw new ArgumentException("A lut8 or lut16 tag needs a 3×3 matrix, a table per input and output, and a uniform grid.");
        }

        var lengths = inputTables.Concat(outputTables).Select(t => t.Length).ToArray();
        if (precision == 8 ? lengths.Any(l => l != 256) : lengths.Any(l => l is < 2 or > 4096) || inputTables.Any(t => t.Length != inputTables[0].Length) || outputTables.Any(t => t.Length != outputTables[0].Length))
        {
            throw new ArgumentException("lut8 tables have 256 entries; lut16 tables 2 to 4096, the same for every input and for every output.");
        }

        Precision = precision;
        _matrix = [.. matrix.Select(IccFixed.RoundS15)];
        var scale = precision == 8 ? 255f : 65535f;
        _inputTables = [.. inputTables.Select(t => t.Select(v => MathF.Round(Math.Clamp(v, 0, 1) * scale) / scale).ToArray())];
        _outputTables = [.. outputTables.Select(t => t.Select(v => MathF.Round(Math.Clamp(v, 0, 1) * scale) / scale).ToArray())];
        Clut = clut;
    }

    internal static IccSignature Lut8Signature { get; } = IccSignature.FromString("mft1");

    internal static IccSignature Lut16Signature { get; } = IccSignature.FromString("mft2");

    /// <inheritdoc/>
    public override IccSignature TypeSignature => Precision == 8 ? Lut8Signature : Lut16Signature;

    /// <summary>8 for 'mft1', 16 for 'mft2'.</summary>
    public int Precision { get; }

    /// <summary>The 3×3 matrix, row by row.</summary>
    public IReadOnlyList<double> Matrix => _matrix;

    /// <summary>The input tables.</summary>
    public IReadOnlyList<IReadOnlyList<float>> InputTables => _inputTables;

    /// <summary>The lookup table.</summary>
    public IccClut Clut { get; }

    /// <summary>The output tables.</summary>
    public IReadOnlyList<IReadOnlyList<float>> OutputTables => _outputTables;

    /// <summary>Number of inputs.</summary>
    public int InputChannels => Clut.InputChannels;

    /// <summary>Number of outputs.</summary>
    public int OutputChannels => Clut.OutputChannels;

    internal float[][] RawInputTables => _inputTables;

    internal float[][] RawOutputTables => _outputTables;

    internal override void WriteBody(IccWriter writer)
    {
        writer.U8((byte)InputChannels);
        writer.U8((byte)OutputChannels);
        writer.U8(Clut.GridPoints[0]);
        writer.U8(0);
        foreach (var m in _matrix)
        {
            writer.S15(m);
        }

        if (Precision == 16)
        {
            writer.U16((ushort)_inputTables[0].Length);
            writer.U16((ushort)_outputTables[0].Length);
        }

        WriteTables(writer, _inputTables);
        Clut.WriteValues(writer);
        WriteTables(writer, _outputTables);
    }

    private void WriteTables(IccWriter writer, float[][] tables)
    {
        foreach (var table in tables)
        {
            foreach (var v in table)
            {
                if (Precision == 8)
                {
                    writer.U8((byte)Math.Clamp(MathF.Round(v * 255f), 0, 255));
                }
                else
                {
                    writer.U16((ushort)Math.Clamp(MathF.Round(v * 65535f), 0, 65535));
                }
            }
        }
    }

    internal static IccLutTag Read(IccSpan s, int precision)
    {
        int inputs = s.U8(8), outputs = s.U8(9), grid = s.U8(10);
        if (inputs is < 1 or > 15 || outputs is < 1 or > 15 || grid < 2)
        {
            throw new InvalidImageContentException("An ICC lut tag has bad channel or grid counts.");
        }

        var matrix = new double[9];
        for (var i = 0; i < 9; i++)
        {
            matrix[i] = s.S15(12 + i * 4);
        }

        int inEntries = 256, outEntries = 256;
        long at = 48;
        var bytes = precision / 8;
        if (precision == 16)
        {
            inEntries = s.U16(48);
            outEntries = s.U16(50);
            at = 52;
            if (inEntries is < 2 or > 4096 || outEntries is < 2 or > 4096)
            {
                throw new InvalidImageContentException("An ICC lut16 tag has bad table sizes.");
            }
        }

        var inputTables = ReadTables(s, ref at, inputs, inEntries, bytes);
        var gridPoints = Enumerable.Repeat((byte)grid, inputs).ToArray();
        var clut = IccClut.Read(s, at, gridPoints, outputs, bytes);
        at += (long)clut.RawValues.Length * bytes;
        var outputTables = ReadTables(s, ref at, outputs, outEntries, bytes);
        return new IccLutTag(precision, matrix, inputTables, clut, outputTables);
    }

    private static float[][] ReadTables(IccSpan s, ref long at, int count, int entries, int bytes)
    {
        var tables = new float[count][];
        var data = s.Slice(at, (long)count * entries * bytes);
        for (var c = 0; c < count; c++)
        {
            var table = tables[c] = new float[entries];
            for (var i = 0; i < entries; i++)
            {
                var k = (c * entries + i) * bytes;
                table[i] = bytes == 1 ? data[k] / 255f : (ushort)((data[k] << 8) | data[k + 1]) / 65535f;
            }
        }

        at += data.Length;
        return tables;
    }
}

/// <summary>
/// 'mAB ' (lutAToB, ICC.1 10.12) or 'mBA ' (lutBToA, 10.13): up to five elements. Device to PCS
/// runs A curves, CLUT, M curves, matrix, B curves; PCS to device runs them in reverse order.
/// </summary>
public sealed class IccLutABTag : IccTagData
{
    private readonly IccCurveData[]? _a;
    private readonly IccCurveData[]? _m;
    private readonly IccCurveData[] _b;
    private readonly double[]? _matrix;

    /// <summary>A lutAToB or lutBToA tag.</summary>
    /// <param name="aToB">True for 'mAB ', false for 'mBA '.</param>
    /// <param name="inputChannels">Inputs of the whole tag.</param>
    /// <param name="outputChannels">Outputs of the whole tag.</param>
    /// <param name="bCurves">The B curves (always present): one per output for 'mAB ', per input for 'mBA '.</param>
    /// <param name="matrix">Twelve numbers: a 3×3 matrix row by row, then three offsets; or null.</param>
    /// <param name="mCurves">The M curves (three, with the matrix), or null.</param>
    /// <param name="clut">The lookup table, or null.</param>
    /// <param name="aCurves">The A curves (with the CLUT): one per input for 'mAB ', per output for 'mBA '.</param>
    /// <exception cref="ArgumentException">The parts do not fit together.</exception>
    public IccLutABTag(bool aToB, int inputChannels, int outputChannels, IccCurveData[] bCurves, double[]? matrix = null, IccCurveData[]? mCurves = null, IccClut? clut = null, IccCurveData[]? aCurves = null)
    {
        ArgumentNullException.ThrowIfNull(bCurves);
        var deviceSide = aToB ? inputChannels : outputChannels;
        var pcsSide = aToB ? outputChannels : inputChannels;
        if (inputChannels is < 1 or > 15 || outputChannels is < 1 or > 15 || bCurves.Length != pcsSide
            || (matrix is not null && (matrix.Length != 12 || pcsSide != 3)) || (mCurves is not null && mCurves.Length != pcsSide)
            || (aCurves is not null && aCurves.Length != deviceSide)
            || (clut is not null && (clut.InputChannels != (aToB ? inputChannels : pcsSide) || clut.OutputChannels != (aToB ? pcsSide : outputChannels)))
            || (clut is null && inputChannels != outputChannels))
        {
            throw new ArgumentException("The curves, matrix and lookup table do not fit the channel counts.");
        }

        IsAToB = aToB;
        InputChannels = inputChannels;
        OutputChannels = outputChannels;
        _b = (IccCurveData[])bCurves.Clone();
        _matrix = matrix is null ? null : [.. matrix.Select(IccFixed.RoundS15)];
        _m = (IccCurveData[]?)mCurves?.Clone();
        Clut = clut;
        _a = (IccCurveData[]?)aCurves?.Clone();
    }

    internal static IccSignature AToBSignature { get; } = IccSignature.FromString("mAB ");

    internal static IccSignature BToASignature { get; } = IccSignature.FromString("mBA ");

    /// <inheritdoc/>
    public override IccSignature TypeSignature => IsAToB ? AToBSignature : BToASignature;

    /// <summary>True for 'mAB ' (device to PCS), false for 'mBA '.</summary>
    public bool IsAToB { get; }

    /// <summary>Inputs.</summary>
    public int InputChannels { get; }

    /// <summary>Outputs.</summary>
    public int OutputChannels { get; }

    /// <summary>The B curves.</summary>
    public IReadOnlyList<IccCurveData> BCurves => _b;

    /// <summary>The matrix and offsets (twelve numbers), or null.</summary>
    public IReadOnlyList<double>? Matrix => _matrix;

    /// <summary>The M curves, or null.</summary>
    public IReadOnlyList<IccCurveData>? MCurves => _m;

    /// <summary>The lookup table, or null.</summary>
    public IccClut? Clut { get; }

    /// <summary>The A curves, or null.</summary>
    public IReadOnlyList<IccCurveData>? ACurves => _a;

    internal override void WriteBody(IccWriter writer)
    {
        var start = writer.Position - 8;
        writer.U8((byte)InputChannels);
        writer.U8((byte)OutputChannels);
        writer.U16(0);
        var table = writer.Position;
        writer.Zeros(20);

        writer.PatchU32(table, (uint)(writer.Position - start));
        WriteCurves(writer, _b);

        if (_matrix is not null)
        {
            writer.PatchU32(table + 4, (uint)(writer.Position - start));
            foreach (var m in _matrix)
            {
                writer.S15(m);
            }
        }

        if (_m is not null)
        {
            writer.PatchU32(table + 8, (uint)(writer.Position - start));
            WriteCurves(writer, _m);
        }

        if (Clut is not null)
        {
            writer.PatchU32(table + 12, (uint)(writer.Position - start));
            Span<byte> grid = stackalloc byte[16];
            grid.Clear();
            Clut.RawGrid.CopyTo(grid);
            writer.Bytes(grid);
            writer.U8((byte)Clut.Precision);
            writer.Zeros(3);
            Clut.WriteValues(writer);
            writer.Pad4();
        }

        if (_a is not null)
        {
            writer.PatchU32(table + 16, (uint)(writer.Position - start));
            WriteCurves(writer, _a);
        }
    }

    private static void WriteCurves(IccWriter writer, IccCurveData[] curves)
    {
        foreach (var curve in curves)
        {
            curve.Write(writer);
            writer.Pad4();
        }
    }

    internal static IccLutABTag Read(IccSpan s, bool aToB)
    {
        int inputs = s.U8(8), outputs = s.U8(9);
        if (inputs is < 1 or > 15 || outputs is < 1 or > 15)
        {
            throw new InvalidImageContentException("An ICC lutAToB/lutBToA tag has bad channel counts.");
        }

        uint bAt = s.U32(12), matrixAt = s.U32(16), mAt = s.U32(20), clutAt = s.U32(24), aAt = s.U32(28);
        var deviceSide = aToB ? inputs : outputs;
        var pcsSide = aToB ? outputs : inputs;
        if (bAt == 0)
        {
            throw new InvalidImageContentException("An ICC lutAToB/lutBToA tag has no B curves.");
        }

        var b = IccTagReader.ReadCurves(s, bAt, pcsSide);
        double[]? matrix = null;
        if (matrixAt != 0)
        {
            matrix = new double[12];
            for (var i = 0; i < 12; i++)
            {
                matrix[i] = s.S15(matrixAt + i * 4L);
            }
        }

        var m = mAt != 0 ? IccTagReader.ReadCurves(s, mAt, pcsSide) : null;
        IccClut? clut = null;
        if (clutAt != 0)
        {
            var clutInputs = aToB ? inputs : pcsSide;
            var clutOutputs = aToB ? pcsSide : outputs;
            var grid = s.Slice(clutAt, 16)[..clutInputs];
            var precision = s.U8(clutAt + 16);
            if (precision is not (1 or 2))
            {
                throw new InvalidImageContentException("An ICC lookup table has a precision other than 1 or 2 bytes.");
            }

            clut = IccClut.Read(s, clutAt + 20, grid, clutOutputs, precision);
        }

        var a = aAt != 0 ? IccTagReader.ReadCurves(s, aAt, deviceSide) : null;
        try
        {
            return new IccLutABTag(aToB, inputs, outputs, b, matrix, m, clut, a);
        }
        catch (ArgumentException e)
        {
            throw new InvalidImageContentException($"An ICC lutAToB/lutBToA tag is inconsistent: {e.Message}", e);
        }
    }
}

// ---------------- multi-process elements ----------------

/// <summary>
/// 'mpet' (ICC.1 10.16): a chain of float processing elements, used by the D2Bx and B2Dx tags.
/// </summary>
public sealed class IccMultiProcessElementsTag : IccTagData
{
    private readonly IccProcessElement[] _elements;

    /// <summary>A chain of elements; each element's inputs must match the previous element's outputs.</summary>
    /// <exception cref="ArgumentException">The channel counts do not chain.</exception>
    public IccMultiProcessElementsTag(int inputChannels, int outputChannels, params IccProcessElement[] elements)
    {
        ArgumentNullException.ThrowIfNull(elements);
        if (elements.Length == 0)
        {
            throw new ArgumentException("At least one element is needed.", nameof(elements));
        }

        var channels = inputChannels;
        foreach (var e in elements)
        {
            if (e.InputChannels != channels)
            {
                throw new ArgumentException("The channel counts of the elements do not chain.", nameof(elements));
            }

            channels = e.OutputChannels;
        }

        if (channels != outputChannels)
        {
            throw new ArgumentException("The last element's outputs do not match the tag's.", nameof(elements));
        }

        InputChannels = inputChannels;
        OutputChannels = outputChannels;
        _elements = (IccProcessElement[])elements.Clone();
    }

    internal static IccSignature Signature { get; } = IccSignature.FromString("mpet");

    /// <inheritdoc/>
    public override IccSignature TypeSignature => Signature;

    /// <summary>Inputs.</summary>
    public int InputChannels { get; }

    /// <summary>Outputs.</summary>
    public int OutputChannels { get; }

    /// <summary>The elements, in processing order.</summary>
    public IReadOnlyList<IccProcessElement> Elements => _elements;

    /// <summary>Whether every element can be evaluated (no element of an unknown type).</summary>
    public bool IsSupported => _elements.All(e => e is not IccUnknownElement u || u.IsPassThrough);

    internal override void WriteBody(IccWriter writer)
    {
        var start = writer.Position - 8;
        writer.U16((ushort)InputChannels);
        writer.U16((ushort)OutputChannels);
        writer.U32((uint)_elements.Length);
        var table = writer.Position;
        writer.Zeros(8 * _elements.Length);
        var written = new Dictionary<IccProcessElement, (int Offset, int Size)>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < _elements.Length; i++)
        {
            var e = _elements[i];
            if (!written.TryGetValue(e, out var place))
            {
                var at = writer.Position;
                e.Write(writer);
                place = (at - start, writer.Position - at);
                writer.Pad4();
                written[e] = place;
            }

            writer.PatchU32(table + i * 8, (uint)place.Offset);
            writer.PatchU32(table + i * 8 + 4, (uint)place.Size);
        }
    }

    internal static IccMultiProcessElementsTag Read(IccSpan s)
    {
        int inputs = s.U16(8), outputs = s.U16(10);
        var count = s.U32(12);
        if (count == 0 || count > (s.Length - 16L) / 8)
        {
            throw new InvalidImageContentException("An ICC 'mpet' tag has a bad element count.");
        }

        var elements = new IccProcessElement[count];
        var byOffset = new Dictionary<(uint, uint), IccProcessElement>();
        for (var i = 0; i < count; i++)
        {
            var offset = s.U32(16 + i * 8L);
            var size = s.U32(20 + i * 8L);
            if (!byOffset.TryGetValue((offset, size), out var element))
            {
                element = IccProcessElement.Read(new IccSpan(s.Slice(offset, size)));
                byOffset[(offset, size)] = element;
            }

            elements[i] = element;
        }

        try
        {
            return new IccMultiProcessElementsTag(inputs, outputs, elements);
        }
        catch (ArgumentException e)
        {
            throw new InvalidImageContentException($"An ICC 'mpet' tag is inconsistent: {e.Message}", e);
        }
    }
}

/// <summary>One element of a <see cref="IccMultiProcessElementsTag"/>.</summary>
public abstract class IccProcessElement
{
    private protected IccProcessElement(int inputChannels, int outputChannels)
    {
        if (inputChannels is < 1 or > ushort.MaxValue || outputChannels is < 1 or > ushort.MaxValue)
        {
            throw new ArgumentException("An element has at least one input and output.");
        }

        InputChannels = inputChannels;
        OutputChannels = outputChannels;
    }

    /// <summary>The element signature.</summary>
    public abstract IccSignature Signature { get; }

    /// <summary>Inputs.</summary>
    public int InputChannels { get; }

    /// <summary>Outputs.</summary>
    public int OutputChannels { get; }

    internal byte[]? Original { get; set; }

    internal void Write(IccWriter writer)
    {
        if (Original is not null)
        {
            writer.Bytes(Original);
            return;
        }

        var start = writer.Position;
        writer.Sig(Signature);
        writer.U32(0);
        writer.U16((ushort)InputChannels);
        writer.U16((ushort)OutputChannels);
        WriteBody(writer, start);
    }

    internal abstract void WriteBody(IccWriter writer, int start);

    internal static IccProcessElement Read(IccSpan s)
    {
        var signature = s.Sig(0);
        int inputs = s.U16(8), outputs = s.U16(10);
        IccProcessElement element;
        if (signature == IccCurveSetElement.Sig)
        {
            element = IccCurveSetElement.Read(s, inputs, outputs);
        }
        else if (signature == IccMatrixElement.Sig)
        {
            element = IccMatrixElement.Read(s, inputs, outputs);
        }
        else if (signature == IccClutElement.Sig)
        {
            var grid = s.Slice(12, 16)[..Math.Min(inputs, 16)];
            if (inputs is < 1 or > 15)
            {
                throw new InvalidImageContentException("An ICC 'clut' element has a bad input count.");
            }

            element = new IccClutElement(IccClut.Read(s, 28, grid, outputs, 4));
        }
        else
        {
            element = new IccUnknownElement(s.Bytes);
        }

        element.Original = s.Bytes.ToArray();
        return element;
    }
}

/// <summary>An element of a type this library does not evaluate, kept as its bytes. 'bACS' and 'eACS' pass data through.</summary>
public sealed class IccUnknownElement : IccProcessElement
{
    private readonly byte[] _data;

    /// <summary>An element from its complete encoding.</summary>
    public IccUnknownElement(ReadOnlySpan<byte> data)
        : base(Channels(data, 8), Channels(data, 10))
    {
        _data = data.ToArray();
        Signature = new IccSignature(System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(data));
    }

    /// <inheritdoc/>
    public override IccSignature Signature { get; }

    /// <summary>The complete encoding.</summary>
    public ReadOnlySpan<byte> Data => _data;

    /// <summary>Whether this is a 'bACS' or 'eACS' placeholder, which passes data unchanged.</summary>
    public bool IsPassThrough => Signature.ToString() is "bACS" or "eACS";

    internal override void WriteBody(IccWriter writer, int start) => writer.Bytes(_data.AsSpan(12));

    private static int Channels(ReadOnlySpan<byte> data, int at) =>
        data.Length >= 12 ? System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(data[at..]) : throw new ArgumentException("An element has at least twelve bytes.", nameof(data));
}

/// <summary>'matf' (ICC.1 10.16.2.3): y = M·x + offset with a q×p float matrix.</summary>
public sealed class IccMatrixElement : IccProcessElement
{
    private readonly float[] _matrix;
    private readonly float[] _offsets;

    /// <summary>A matrix element.</summary>
    /// <param name="inputChannels">p.</param>
    /// <param name="outputChannels">q.</param>
    /// <param name="matrix">q rows of p numbers.</param>
    /// <param name="offsets">q offsets.</param>
    /// <exception cref="ArgumentException">The sizes do not match.</exception>
    public IccMatrixElement(int inputChannels, int outputChannels, float[] matrix, float[] offsets)
        : base(inputChannels, outputChannels)
    {
        ArgumentNullException.ThrowIfNull(matrix);
        ArgumentNullException.ThrowIfNull(offsets);
        if (matrix.Length != inputChannels * outputChannels || offsets.Length != outputChannels)
        {
            throw new ArgumentException("The matrix has q×p numbers and q offsets.");
        }

        _matrix = (float[])matrix.Clone();
        _offsets = (float[])offsets.Clone();
    }

    internal static IccSignature Sig { get; } = IccSignature.FromString("matf");

    /// <inheritdoc/>
    public override IccSignature Signature => Sig;

    /// <summary>q rows of p numbers.</summary>
    public IReadOnlyList<float> Matrix => _matrix;

    /// <summary>q offsets.</summary>
    public IReadOnlyList<float> Offsets => _offsets;

    internal float[] RawMatrix => _matrix;

    internal float[] RawOffsets => _offsets;

    internal override void WriteBody(IccWriter writer, int start)
    {
        foreach (var m in _matrix)
        {
            writer.F32(m);
        }

        foreach (var o in _offsets)
        {
            writer.F32(o);
        }
    }

    internal static IccMatrixElement Read(IccSpan s, int p, int q)
    {
        var count = (long)p * q;
        s.Check(12, (count + q) * 4);
        var matrix = new float[count];
        var offsets = new float[q];
        for (var i = 0; i < count; i++)
        {
            matrix[i] = s.F32(12 + i * 4L);
        }

        for (var i = 0; i < q; i++)
        {
            offsets[i] = s.F32(12 + (count + i) * 4);
        }

        return new IccMatrixElement(p, q, matrix, offsets);
    }
}

/// <summary>'clut' (ICC.1 10.16.2.4): a float lookup table; inputs are clipped to 0..1.</summary>
public sealed class IccClutElement : IccProcessElement
{
    /// <summary>A lookup table element; the table's precision should be 4 (float).</summary>
    public IccClutElement(IccClut clut)
        : base(clut?.InputChannels ?? 1, clut?.OutputChannels ?? 1)
    {
        ArgumentNullException.ThrowIfNull(clut);
        Clut = clut;
    }

    internal static IccSignature Sig { get; } = IccSignature.FromString("clut");

    /// <inheritdoc/>
    public override IccSignature Signature => Sig;

    /// <summary>The table.</summary>
    public IccClut Clut { get; }

    internal override void WriteBody(IccWriter writer, int start)
    {
        Span<byte> grid = stackalloc byte[16];
        grid.Clear();
        Clut.RawGrid.CopyTo(grid);
        writer.Bytes(grid);
        foreach (var v in Clut.RawValues)
        {
            writer.F32(v);
        }
    }
}

/// <summary>'cvst' (ICC.1 10.16.2.2): one segmented curve per channel.</summary>
public sealed class IccCurveSetElement : IccProcessElement
{
    private readonly IccSegmentedCurve[] _curves;

    /// <summary>A curve set, one curve per channel.</summary>
    public IccCurveSetElement(params IccSegmentedCurve[] curves)
        : base(curves?.Length ?? 0, curves?.Length ?? 0)
    {
        ArgumentNullException.ThrowIfNull(curves);
        _curves = (IccSegmentedCurve[])curves.Clone();
    }

    internal static IccSignature Sig { get; } = IccSignature.FromString("cvst");

    /// <inheritdoc/>
    public override IccSignature Signature => Sig;

    /// <summary>The curves.</summary>
    public IReadOnlyList<IccSegmentedCurve> Curves => _curves;

    internal override void WriteBody(IccWriter writer, int start)
    {
        var table = writer.Position;
        writer.Zeros(8 * _curves.Length);
        var written = new Dictionary<IccSegmentedCurve, (int Offset, int Size)>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < _curves.Length; i++)
        {
            if (!written.TryGetValue(_curves[i], out var place))
            {
                var at = writer.Position;
                _curves[i].Write(writer);
                place = (at - start, writer.Position - at);
                writer.Pad4();
                written[_curves[i]] = place;
            }

            writer.PatchU32(table + i * 8, (uint)place.Offset);
            writer.PatchU32(table + i * 8 + 4, (uint)place.Size);
        }
    }

    internal static IccCurveSetElement Read(IccSpan s, int p, int q)
    {
        if (p != q || p > (s.Length - 12) / 8)
        {
            throw new InvalidImageContentException("An ICC 'cvst' element has bad channel counts.");
        }

        var curves = new IccSegmentedCurve[p];
        var byOffset = new Dictionary<(uint, uint), IccSegmentedCurve>();
        for (var i = 0; i < p; i++)
        {
            var offset = s.U32(12 + i * 8L);
            var size = s.U32(16 + i * 8L);
            if (!byOffset.TryGetValue((offset, size), out var curve))
            {
                curve = IccSegmentedCurve.Read(new IccSpan(s.Slice(offset, size)));
                byOffset[(offset, size)] = curve;
            }

            curves[i] = curve;
        }

        return new IccCurveSetElement(curves);
    }
}

/// <summary>
/// A segmented curve ('curf'): segments separated by break-points. The first segment covers
/// everything up to the first break-point (included), the last everything after the last.
/// </summary>
public sealed class IccSegmentedCurve
{
    private readonly float[] _breakPoints;
    private readonly IccCurveSegment[] _segments;
    private readonly float[] _startValues;

    /// <summary>A curve of n segments and n − 1 non-decreasing break-points.</summary>
    /// <exception cref="ArgumentException">The counts do not match, the break-points decrease, or the first or last segment is sampled.</exception>
    public IccSegmentedCurve(float[] breakPoints, params IccCurveSegment[] segments)
    {
        ArgumentNullException.ThrowIfNull(breakPoints);
        ArgumentNullException.ThrowIfNull(segments);
        if (segments.Length == 0 || breakPoints.Length != segments.Length - 1 || segments[0] is not IccFormulaSegment || segments[^1] is not IccFormulaSegment)
        {
            throw new ArgumentException("A curve has n segments, n − 1 break-points, and formula segments first and last.");
        }

        for (var i = 1; i < breakPoints.Length; i++)
        {
            if (!(breakPoints[i] >= breakPoints[i - 1]))
            {
                throw new ArgumentException("Break-points must not decrease.", nameof(breakPoints));
            }
        }

        _breakPoints = (float[])breakPoints.Clone();
        _segments = (IccCurveSegment[])segments.Clone();

        // The value each sampled segment starts from: the end of the segment before it.
        _startValues = new float[_segments.Length];
        for (var k = 1; k < _segments.Length; k++)
        {
            _startValues[k] = _segments[k - 1] switch
            {
                IccSampledSegment sampled => sampled.RawSamples[^1],
                IccFormulaSegment formula => formula.Evaluate(_breakPoints[k - 1]),
                _ => 0,
            };
        }
    }

    internal static IccSignature Signature { get; } = IccSignature.FromString("curf");

    /// <summary>The break-points.</summary>
    public IReadOnlyList<float> BreakPoints => _breakPoints;

    /// <summary>The segments.</summary>
    public IReadOnlyList<IccCurveSegment> Segments => _segments;

    internal byte[]? Original { get; set; }

    /// <summary>The curve at <paramref name="x"/>.</summary>
    public float Evaluate(float x)
    {
        var k = 0;
        while (k < _breakPoints.Length && x > _breakPoints[k])
        {
            k++;
        }

        switch (_segments[k])
        {
            case IccFormulaSegment formula:
                return formula.Evaluate(x);
            case IccSampledSegment sampled:
            {
                var from = _breakPoints[k - 1];
                var to = _breakPoints[k];
                var samples = sampled.RawSamples;
                var n = samples.Length;
                var t = to > from ? (x - from) / (to - from) * n : n;
                var j = Math.Clamp((int)t, 0, n - 1);
                var f = Math.Clamp(t - j, 0, 1);
                var left = j == 0 ? _startValues[k] : samples[j - 1];
                return left + f * (samples[j] - left);
            }

            default:
                return x;
        }
    }

    internal void Write(IccWriter writer)
    {
        if (Original is not null)
        {
            writer.Bytes(Original);
            return;
        }

        writer.TypeHeader(Signature);
        writer.U16((ushort)_segments.Length);
        writer.U16(0);
        foreach (var b in _breakPoints)
        {
            writer.F32(b);
        }

        foreach (var segment in _segments)
        {
            segment.Write(writer);
        }
    }

    internal static IccSegmentedCurve Read(IccSpan s)
    {
        if (s.Sig(0) != Signature)
        {
            throw new InvalidImageContentException("An ICC curve set holds something other than a segmented curve.");
        }

        int n = s.U16(8);
        if (n == 0 || n > (s.Length - 12) / 4)
        {
            throw new InvalidImageContentException("An ICC segmented curve has a bad segment count.");
        }

        var breakPoints = new float[n - 1];
        for (var i = 0; i < n - 1; i++)
        {
            breakPoints[i] = s.F32(12 + i * 4L);
        }

        var at = 12 + (n - 1) * 4L;
        var segments = new IccCurveSegment[n];
        for (var i = 0; i < n; i++)
        {
            var signature = s.Sig(at);
            if (signature == IccFormulaSegment.Sig)
            {
                int type = s.U16(at + 8);
                var count = IccFormulaSegment.ParameterCount(type);
                if (count == 0)
                {
                    throw new InvalidImageContentException($"An ICC formula segment has the unknown function type {type}.");
                }

                var parameters = new float[count];
                for (var j = 0; j < count; j++)
                {
                    parameters[j] = s.F32(at + 12 + j * 4L);
                }

                segments[i] = new IccFormulaSegment(type, parameters);
                at += 12 + count * 4L;
            }
            else if (signature == IccSampledSegment.Sig)
            {
                var count = s.U32(at + 8);
                if (count == 0 || count > (s.Length - at - 12) / 4)
                {
                    throw new InvalidImageContentException("An ICC sampled segment has a bad count.");
                }

                var samples = new float[count];
                for (var j = 0; j < count; j++)
                {
                    samples[j] = s.F32(at + 12 + j * 4L);
                }

                segments[i] = new IccSampledSegment(samples);
                at += 12 + count * 4L;
            }
            else
            {
                throw new InvalidImageContentException($"An ICC segmented curve holds an unknown segment '{signature}'.");
            }
        }

        try
        {
            return new IccSegmentedCurve(breakPoints, segments) { Original = s.Bytes.ToArray() };
        }
        catch (ArgumentException e)
        {
            throw new InvalidImageContentException($"An ICC segmented curve is inconsistent: {e.Message}", e);
        }
    }
}

/// <summary>One segment of a <see cref="IccSegmentedCurve"/>.</summary>
public abstract class IccCurveSegment
{
    private protected IccCurveSegment()
    {
    }

    internal abstract void Write(IccWriter writer);
}

/// <summary>
/// 'parf': a formula segment. Type 0: y = (a·x + b)^g + c with (g, a, b, c); type 1:
/// y = a·log10(b·x^g + c) + d with (g, a, b, c, d); type 2: y = a·b^(c·x + d) + e with (a, b, c, d, e).
/// </summary>
public sealed class IccFormulaSegment : IccCurveSegment
{
    private readonly float[] _p;

    /// <summary>A formula segment.</summary>
    /// <exception cref="ArgumentException">Unknown function type or wrong parameter count.</exception>
    public IccFormulaSegment(int functionType, params float[] parameters)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        if (ParameterCount(functionType) == 0 || parameters.Length != ParameterCount(functionType))
        {
            throw new ArgumentException("Function types 0, 1 and 2 take 4, 5 and 5 parameters.");
        }

        FunctionType = functionType;
        _p = (float[])parameters.Clone();
    }

    internal static IccSignature Sig { get; } = IccSignature.FromString("parf");

    /// <summary>The function type, 0–2.</summary>
    public int FunctionType { get; }

    /// <summary>The parameters.</summary>
    public IReadOnlyList<float> Parameters => _p;

    internal static int ParameterCount(int type) => type switch
    {
        0 => 4,
        1 or 2 => 5,
        _ => 0,
    };

    /// <summary>The formula at <paramref name="x"/>.</summary>
    public float Evaluate(float x)
    {
        double r;
        switch (FunctionType)
        {
            case 0:
            {
                var b = _p[1] * (double)x + _p[2];
                r = (_p[0] == 1 ? b : b > 0 ? Math.Pow(b, _p[0]) : 0) + _p[3];
                break;
            }

            case 1:
            {
                var inner = _p[2] * (x > 0 ? Math.Pow(x, _p[0]) : 0) + _p[3];
                r = inner > 0 ? _p[1] * Math.Log10(inner) + _p[4] : _p[4];
                break;
            }

            default:
                r = _p[0] * Math.Pow(_p[1], _p[2] * (double)x + _p[3]) + _p[4];
                break;
        }

        return double.IsFinite(r) ? (float)r : 0f;
    }

    internal override void Write(IccWriter writer)
    {
        writer.TypeHeader(Sig);
        writer.U16((ushort)FunctionType);
        writer.U16(0);
        foreach (var p in _p)
        {
            writer.F32(p);
        }
    }
}

/// <summary>
/// 'samf': a sampled segment of n equally spaced samples; the n-th falls on the segment's right
/// break-point, and the value at its left break-point comes from the segment before.
/// </summary>
public sealed class IccSampledSegment : IccCurveSegment
{
    private readonly float[] _samples;

    /// <summary>A sampled segment.</summary>
    public IccSampledSegment(params float[] samples)
    {
        ArgumentNullException.ThrowIfNull(samples);
        if (samples.Length == 0)
        {
            throw new ArgumentException("A sampled segment has at least one sample.", nameof(samples));
        }

        _samples = (float[])samples.Clone();
    }

    internal static IccSignature Sig { get; } = IccSignature.FromString("samf");

    /// <summary>The samples.</summary>
    public IReadOnlyList<float> Samples => _samples;

    internal float[] RawSamples => _samples;

    internal override void Write(IccWriter writer)
    {
        writer.TypeHeader(Sig);
        writer.U32((uint)_samples.Length);
        foreach (var v in _samples)
        {
            writer.F32(v);
        }
    }
}
