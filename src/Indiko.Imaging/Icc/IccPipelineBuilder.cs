using Indiko.Imaging.ColorSpaces;

namespace Indiko.Imaging.Icc;

/// <summary>
/// Builds the device-to-PCS and PCS-to-device halves of a conversion from a profile's tags
/// (ICC.1 clause 8 and Table 25), with the PCS side always actual XYZ relative to D50.
/// </summary>
internal static class IccPipelineBuilder
{
    /// <summary>
    /// One half of a conversion. For matrix/TRC and grey TRC profiles the per-channel curves are
    /// kept apart in <see cref="Shaper"/> (applied before <see cref="Pipeline"/> going to the PCS,
    /// inverted after it coming from the PCS), so the fast path can treat them exactly.
    /// </summary>
    internal readonly record struct Half(IccPipeline Pipeline, IccCurveData[]? Shaper, bool IsAbsolute, bool IsFloat, string Source)
    {
        /// <summary>Shaper and pipeline as one pipeline.</summary>
        public IccPipeline Full(bool toPcs)
        {
            if (Shaper is null)
            {
                return Pipeline;
            }

            var curves = new CurvesStage(Shaper, inverse: !toPcs);
            return toPcs
                ? new IccPipeline(Shaper.Length).Add(curves).Add(Pipeline)
                : new IccPipeline(Pipeline.Inputs).Add(Pipeline).Add(curves);
        }
    }

    public static Half ToPcs(IccProfile p, IccRenderingIntent intent, IccInterpolation interpolation)
    {
        var channels = DeviceChannels(p);
        if (Select(p, intent, toPcs: true, out var floatTag, out var absolute) is { } tag)
        {
            var pipeline = new IccPipeline(channels).Add(Tag(tag, interpolation, pcsInput: false));
            pipeline.Add(DecodePcs(p, tag));
            return new Half(pipeline, null, absolute, floatTag, tag.TypeSignature.ToString());
        }

        if (p.ColorSpace == IccColorSpaces.Gray && p.GetTag(IccTags.GrayTrc) is IccCurveData gray)
        {
            var lab = p.Pcs == IccColorSpaces.Lab;
            var pipeline = new IccPipeline(1)
                .Add(new FunctionStage(1, 3, v =>
                {
                    var c = v[0];
                    if (lab)
                    {
                        v[0] = c * 100;
                        v[1] = v[2] = 0;
                        IccMath.LabToXyz(v, v);
                    }
                    else
                    {
                        v[0] = (float)(c * IccMath.D50X);
                        v[1] = c;
                        v[2] = (float)(c * IccMath.D50Z);
                    }
                }));
            return new Half(pipeline, [gray], false, false, "kTRC");
        }

        if (MatrixTrc(p) is var (matrix, curves))
        {
            var pipeline = new IccPipeline(3).Add(new MatrixStage(3, 3, matrix.ToRowMajor(), null, clip: false));
            return new Half(pipeline, curves, false, false, "matrix/TRC");
        }

        throw new InvalidImageContentException($"The ICC profile has no transform from {p.ColorSpace} to the PCS.");
    }

    public static Half FromPcs(IccProfile p, IccRenderingIntent intent, IccInterpolation interpolation)
    {
        if (Select(p, intent, toPcs: false, out var floatTag, out var absolute) is { } tag)
        {
            var pipeline = new IccPipeline(3).Add(EncodePcs(p, tag)).Add(Tag(tag, interpolation, pcsInput: true));
            return new Half(pipeline, null, absolute, floatTag, tag.TypeSignature.ToString());
        }

        if (p.ColorSpace == IccColorSpaces.Gray && p.GetTag(IccTags.GrayTrc) is IccCurveData gray)
        {
            var lab = p.Pcs == IccColorSpaces.Lab;
            var pipeline = new IccPipeline(3)
                .Add(new FunctionStage(3, 1, v =>
                {
                    if (lab)
                    {
                        IccMath.XyzToLab(v, v);
                        v[0] /= 100;
                    }
                    else
                    {
                        v[0] = v[1];
                    }
                }));
            return new Half(pipeline, [gray], false, false, "kTRC");
        }

        if (MatrixTrc(p) is var (matrix, curves))
        {
            var inverse = matrix.TryInvert(1e-12) ?? throw new InvalidImageContentException("The ICC profile's colorant matrix cannot be inverted.");
            // No clipping here: the inverse curves clip their input to 0..1.
            var pipeline = new IccPipeline(3).Add(new MatrixStage(3, 3, inverse.ToRowMajor(), null, clip: false));
            return new Half(pipeline, curves, false, false, "matrix/TRC");
        }

        throw new InvalidImageContentException($"The ICC profile has no transform from the PCS to {p.ColorSpace}.");
    }

    /// <summary>The A2B0 (or D2B0) transform of a device link, device to device.</summary>
    public static IccPipeline DeviceLink(IccProfile p, IccInterpolation interpolation)
    {
        var tag = (p.GetTag(IccTags.DToB0) is IccMultiProcessElementsTag { IsSupported: true } m ? m : null)
            ?? p.GetTag(IccTags.AToB0)
            ?? throw new InvalidImageContentException("The device link profile has no A2B0 transform.");
        return new IccPipeline(DeviceChannels(p)).Add(Tag(tag, interpolation, pcsInput: false));
    }

    public static int DeviceChannels(IccProfile p)
    {
        var channels = p.ChannelCount;
        if (channels is < 1 or > 15)
        {
            throw new InvalidImageContentException($"The ICC colour space {p.ColorSpace} is not supported.");
        }

        return channels;
    }

    /// <summary>The lookup tag for an intent, following the fallbacks of ICC.1 Table 25.</summary>
    private static IccTagData? Select(IccProfile p, IccRenderingIntent intent, bool toPcs, out bool isFloat, out bool absolute)
    {
        var index = (int)intent & 3;
        IccSignature[] floats = toPcs
            ? [IccTags.DToB0, IccTags.DToB1, IccTags.DToB2, IccTags.DToB3]
            : [IccTags.BToD0, IccTags.BToD1, IccTags.BToD2, IccTags.BToD3];
        IccSignature[] luts = toPcs ? [IccTags.AToB0, IccTags.AToB1, IccTags.AToB2] : [IccTags.BToA0, IccTags.BToA1, IccTags.BToA2];

        isFloat = true;
        absolute = index == 3 && Usable(p.GetTag(floats[3]));
        if (absolute)
        {
            return p.GetTag(floats[3]);
        }

        var exact = floats[index == 3 ? 1 : index];
        if (Usable(p.GetTag(exact)))
        {
            return p.GetTag(exact);
        }

        isFloat = false;
        var lut = p.GetTag(luts[index == 3 ? 1 : index]) ?? p.GetTag(luts[0]);
        if (Usable(lut))
        {
            return lut;
        }

        isFloat = true;
        if (Usable(p.GetTag(floats[0])))
        {
            return p.GetTag(floats[0]);
        }

        isFloat = false;
        return null;

        static bool Usable(IccTagData? t) => t is IccLutTag or IccLutABTag || t is IccMultiProcessElementsTag { IsSupported: true };
    }

    private static (Matrix3x3 Matrix, IccCurveData[] Curves)? MatrixTrc(IccProfile p)
    {
        if (p.GetTag(IccTags.RedColorant) is IccXyzTag { Values.Count: > 0 } r
            && p.GetTag(IccTags.GreenColorant) is IccXyzTag { Values.Count: > 0 } g
            && p.GetTag(IccTags.BlueColorant) is IccXyzTag { Values.Count: > 0 } b
            && p.GetTag(IccTags.RedTrc) is IccCurveData rc
            && p.GetTag(IccTags.GreenTrc) is IccCurveData gc
            && p.GetTag(IccTags.BlueTrc) is IccCurveData bc)
        {
            var (rx, gx, bx) = (r.Values[0], g.Values[0], b.Values[0]);
            return (new Matrix3x3(rx.X, gx.X, bx.X, rx.Y, gx.Y, bx.Y, rx.Z, gx.Z, bx.Z), [rc, gc, bc]);
        }

        return null;
    }

    /// <summary>The stages of a lookup tag, normalised values in and out.</summary>
    private static IccPipeline Tag(IccTagData tag, IccInterpolation interpolation, bool pcsInput)
    {
        switch (tag)
        {
            case IccLutTag lut:
            {
                var pipeline = new IccPipeline(lut.InputChannels);
                var m = lut.Matrix;
                var identity = m[0] == 1 && m[1] == 0 && m[2] == 0 && m[3] == 0 && m[4] == 1 && m[5] == 0 && m[6] == 0 && m[7] == 0 && m[8] == 1;
                if (pcsInput && lut.InputChannels == 3 && !identity)
                {
                    pipeline.Add(new MatrixStage(3, 3, [.. m], null, clip: true));
                }

                return pipeline
                    .Add(new TablesStage(lut.RawInputTables))
                    .Add(new ClutStage(lut.Clut, interpolation))
                    .Add(new TablesStage(lut.RawOutputTables));
            }

            case IccLutABTag ab when ab.IsAToB:
            {
                var pipeline = new IccPipeline(ab.InputChannels);
                if (ab.ACurves is { } a)
                {
                    pipeline.Add(new CurvesStage([.. a]));
                }

                if (ab.Clut is { } clut)
                {
                    pipeline.Add(new ClutStage(clut, interpolation));
                }

                if (ab.MCurves is { } mc)
                {
                    pipeline.Add(new CurvesStage([.. mc]));
                }

                if (ab.Matrix is { } matrix)
                {
                    pipeline.Add(Matrix12(matrix));
                }

                return pipeline.Add(new CurvesStage([.. ab.BCurves]));
            }

            case IccLutABTag ba:
            {
                var pipeline = new IccPipeline(ba.InputChannels).Add(new CurvesStage([.. ba.BCurves]));
                if (ba.Matrix is { } matrix)
                {
                    pipeline.Add(Matrix12(matrix));
                }

                if (ba.MCurves is { } mc)
                {
                    pipeline.Add(new CurvesStage([.. mc]));
                }

                if (ba.Clut is { } clut)
                {
                    pipeline.Add(new ClutStage(clut, interpolation));
                }

                if (ba.ACurves is { } a)
                {
                    pipeline.Add(new CurvesStage([.. a]));
                }

                return pipeline;
            }

            case IccMultiProcessElementsTag mpet:
            {
                var pipeline = new IccPipeline(mpet.InputChannels);
                foreach (var e in mpet.Elements)
                {
                    switch (e)
                    {
                        case IccCurveSetElement set:
                            pipeline.Add(new SegmentedCurvesStage([.. set.Curves]));
                            break;
                        case IccMatrixElement matf:
                            pipeline.Add(new MatrixStage(matf.InputChannels, matf.OutputChannels, [.. matf.RawMatrix.Select(x => (double)x)], [.. matf.RawOffsets.Select(x => (double)x)], clip: false));
                            break;
                        case IccClutElement clut:
                            pipeline.Add(new ClutStage(clut.Clut, interpolation));
                            break;
                    }
                }

                return pipeline;
            }

            default:
                throw new InvalidImageContentException($"The ICC tag type '{tag.TypeSignature}' cannot be used as a transform.");
        }
    }

    private static MatrixStage Matrix12(IReadOnlyList<double> m) =>
        new(3, 3, [m[0], m[1], m[2], m[3], m[4], m[5], m[6], m[7], m[8]], [m[9], m[10], m[11]], clip: true);

    /// <summary>From the tag's PCS encoding to actual XYZ.</summary>
    private static FunctionStage DecodePcs(IccProfile p, IccTagData tag)
    {
        var lab = p.Pcs == IccColorSpaces.Lab;
        var isFloat = tag is IccMultiProcessElementsTag;
        var legacy = tag is IccLutTag { Precision: 16 };
        if (lab)
        {
            return new FunctionStage(3, 3, v =>
            {
                if (!isFloat)
                {
                    IccMath.DecodeLab(v, legacy);
                }

                IccMath.LabToXyz(v, v);
            });
        }

        return new FunctionStage(3, 3, v =>
        {
            if (!isFloat)
            {
                v[0] *= IccMath.XyzScale;
                v[1] *= IccMath.XyzScale;
                v[2] *= IccMath.XyzScale;
            }
        });
    }

    /// <summary>From actual XYZ to the tag's PCS encoding.</summary>
    private static FunctionStage EncodePcs(IccProfile p, IccTagData tag)
    {
        var lab = p.Pcs == IccColorSpaces.Lab;
        var isFloat = tag is IccMultiProcessElementsTag;
        var legacy = tag is IccLutTag { Precision: 16 };
        if (lab)
        {
            return new FunctionStage(3, 3, v =>
            {
                IccMath.XyzToLab(v, v);
                if (!isFloat)
                {
                    IccMath.EncodeLab(v, legacy);
                }
            });
        }

        return new FunctionStage(3, 3, v =>
        {
            if (!isFloat)
            {
                v[0] = Math.Clamp(v[0] / IccMath.XyzScale, 0, 1);
                v[1] = Math.Clamp(v[1] / IccMath.XyzScale, 0, 1);
                v[2] = Math.Clamp(v[2] / IccMath.XyzScale, 0, 1);
            }
        });
    }
}
