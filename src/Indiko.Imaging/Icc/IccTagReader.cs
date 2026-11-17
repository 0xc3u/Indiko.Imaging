namespace Indiko.Imaging.Icc;

/// <summary>Reads tag data by its type signature. Every read is bounds-checked; nothing recurses.</summary>
internal static class IccTagReader
{
    public static IccTagData Read(ReadOnlySpan<byte> bytes, bool strict)
    {
        if (bytes.Length < 8)
        {
            throw new InvalidImageContentException("An ICC tag is shorter than its type header.");
        }

        var s = new IccSpan(bytes);
        IccTagData tag;
        try
        {
            tag = Parse(s, strict);
        }
        catch (ArgumentException e)
        {
            throw new InvalidImageContentException($"An ICC '{s.Sig(0)}' tag is inconsistent: {e.Message}", e);
        }
        catch (OverflowException e)
        {
            throw new InvalidImageContentException($"An ICC '{s.Sig(0)}' tag has sizes out of range.", e);
        }

        tag.Original = bytes.ToArray();
        return tag;
    }

    private static IccTagData Parse(IccSpan s, bool strict)
    {
        var body = s.Length - 8;
        switch (s.Sig(0).ToString())
        {
            case "curv":
            case "para":
                return ReadCurve(s, 0, out _);

            case "XYZ ":
            {
                var values = new IccXyz[body / 12];
                for (var i = 0; i < values.Length; i++)
                {
                    values[i] = s.Xyz(8 + i * 12L);
                }

                return new IccXyzTag(values);
            }

            case "sf32":
            {
                var values = new double[body / 4];
                for (var i = 0; i < values.Length; i++)
                {
                    values[i] = s.S15(8 + i * 4L);
                }

                return new IccS15Fixed16ArrayTag(values);
            }

            case "uf32":
            {
                var values = new double[body / 4];
                for (var i = 0; i < values.Length; i++)
                {
                    values[i] = IccFixed.FromU16Fixed16(s.U32(8 + i * 4L));
                }

                return new IccU16Fixed16ArrayTag(values);
            }

            case "ui08":
                return UInts(s, 8);
            case "ui16":
                return UInts(s, 16);
            case "ui32":
                return UInts(s, 32);
            case "ui64":
                return UInts(s, 64);

            case "text":
                return IccTextTag.Read(s);
            case "desc":
                return IccTextDescriptionTag.Read(s, strict);
            case "mluc":
                return IccMultiLocalizedUnicodeTag.Read(s);

            case "dtim":
                return new IccDateTimeTag(new IccDateTime(s.U16(8), s.U16(10), s.U16(12), s.U16(14), s.U16(16), s.U16(18)));

            case "meas":
                return new IccMeasurementTag(s.U32(8), s.Xyz(12), s.U32(24), IccFixed.FromU16Fixed16(s.U32(28)), s.U32(32));

            case "view":
                return new IccViewingConditionsTag(s.Xyz(8), s.Xyz(20), s.U32(32));

            case "sig ":
                return new IccSignatureTag(s.Sig(8));

            case "chrm":
            {
                int channels = s.U16(8);
                var type = s.U16(10);
                var colorants = new (double, double)[channels];
                for (var i = 0; i < channels; i++)
                {
                    colorants[i] = (IccFixed.FromU16Fixed16(s.U32(12 + i * 8L)), IccFixed.FromU16Fixed16(s.U32(16 + i * 8L)));
                }

                return new IccChromaticityTag(type, colorants);
            }

            case "clro":
            {
                var count = s.U32(8);
                return new IccColorantOrderTag(s.Slice(12, count).ToArray());
            }

            case "clrt":
                return IccColorantTableTag.Read(s);
            case "ncl2":
                return IccNamedColor2Tag.Read(s);

            case "mft1":
                return IccLutTag.Read(s, 8);
            case "mft2":
                return IccLutTag.Read(s, 16);
            case "mAB ":
                return IccLutABTag.Read(s, aToB: true);
            case "mBA ":
                return IccLutABTag.Read(s, aToB: false);
            case "mpet":
                return IccMultiProcessElementsTag.Read(s);

            case "data":
                return new IccDataTag(s.U32(8), s.Bytes[12..]);

            case "cicp":
                return new IccCicpTag(new Cicp(s.U8(8), s.U8(9), s.U8(10), s.U8(11) != 0));

            default:
                return new IccUnknownTag(s.Bytes);
        }
    }

    private static IccUIntArrayTag UInts(IccSpan s, int bits)
    {
        var size = bits / 8;
        var values = new ulong[(s.Length - 8) / size];
        for (var i = 0; i < values.Length; i++)
        {
            var at = 8 + i * (long)size;
            values[i] = bits switch
            {
                8 => s.U8(at),
                16 => s.U16(at),
                32 => s.U32(at),
                _ => s.U64(at),
            };
        }

        return new IccUIntArrayTag(bits, values);
    }

    /// <summary>A 'curv' or 'para' curve at <paramref name="at"/>; <paramref name="length"/> is its size without padding.</summary>
    public static IccCurveData ReadCurve(IccSpan s, long at, out long length)
    {
        var signature = s.Sig(at);
        if (signature == IccCurveTag.Signature)
        {
            var count = s.U32(at + 8);
            length = 12 + count * 2L;
            var data = s.Slice(at + 12, count * 2L);
            var entries = new ushort[count];
            for (var i = 0; i < entries.Length; i++)
            {
                entries[i] = (ushort)((data[i * 2] << 8) | data[i * 2 + 1]);
            }

            return new IccCurveTag(entries);
        }

        if (signature == IccParametricCurveTag.Signature)
        {
            int type = s.U16(at + 8);
            var count = IccParametricCurveTag.ParameterCount(type);
            if (count == 0)
            {
                throw new InvalidImageContentException($"An ICC parametric curve has the unknown function type {type}.");
            }

            length = 12 + count * 4L;
            var parameters = new double[count];
            for (var i = 0; i < count; i++)
            {
                parameters[i] = s.S15(at + 12 + i * 4L);
            }

            return new IccParametricCurveTag(type, parameters);
        }

        throw new InvalidImageContentException($"An ICC curve has the type '{signature}', not 'curv' or 'para'.");
    }

    /// <summary><paramref name="count"/> curves stored one after another, each padded to four bytes.</summary>
    public static IccCurveData[] ReadCurves(IccSpan s, long at, int count)
    {
        var curves = new IccCurveData[count];
        for (var i = 0; i < count; i++)
        {
            var curve = ReadCurve(s, at, out var length);
            curve.Original = s.Slice(at, length).ToArray();
            curves[i] = curve;
            at += (length + 3) & ~3L;
        }

        return curves;
    }
}
