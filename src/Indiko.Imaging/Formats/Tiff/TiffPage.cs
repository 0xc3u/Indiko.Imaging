namespace Indiko.Imaging.Formats.Tiff;

/// <summary>PhotometricInterpretation values (TIFF 6.0 section 3 and later sections).</summary>
internal enum TiffPhotometricValue
{
    WhiteIsZero = 0,
    BlackIsZero = 1,
    Rgb = 2,
    Palette = 3,
    TransparencyMask = 4,
    Separated = 5,
    YCbCr = 6,
    CieLab = 8,
    IccLab = 9,
    ItuLab = 10,
}

/// <summary>Compression values.</summary>
internal static class TiffCompressionValue
{
    public const int None = 1;
    public const int CcittRle = 2;
    public const int CcittT4 = 3;
    public const int CcittT6 = 4;
    public const int Lzw = 5;
    public const int OldJpeg = 6;
    public const int Jpeg = 7;
    public const int Deflate = 8;
    public const int PackBits = 32773;
    public const int DeflateOld = 32946;
    public const int WebP = 50001;
}

/// <summary>
/// One page, described from its directory: geometry, sample layout, coding, and the storage it
/// decodes to. Building it reads tags only, never pixel data.
/// </summary>
/// <remarks>
/// Storage rules, applied by identify and decode alike:
/// <list type="bullet">
/// <item>Unsigned integers of 1–8 bits decode to 8-bit, 9–16 bits to 16-bit, 17–32 bits to 32-bit
/// float storage, each scaled so the largest code is full scale.</item>
/// <item>Signed integers (SampleFormat 2) are offset by half the range, so the most negative value
/// is 0 and zero is mid-scale, then treated as unsigned.</item>
/// <item>IEEE floats of 16 bits decode to half-float storage; 24, 32 and 64 bits to 32-bit float.</item>
/// <item>Palette images decode to 8-bit RGB when every colour-map entry is an 8-bit value scaled by
/// 257, otherwise to 16-bit RGB. CMYK, YCbCr and the Lab variants decode to RGB.</item>
/// <item>The first extra sample that is associated alpha gives premultiplied storage; unassociated
/// alpha gives straight storage. Extra samples of unspecified meaning are dropped.</item>
/// </list>
/// </remarks>
internal sealed record TiffPage
{
    public required TiffIfd Ifd { get; init; }
    public int Width { get; private init; }
    public int Height { get; private init; }
    public int Bits { get; private init; }
    public int Samples { get; private init; }
    public int ColorSamples { get; private init; }
    public TiffPhotometricValue Photometric { get; private init; }
    public int Compression { get; private init; }
    public int Predictor { get; private init; }
    public bool Planar { get; private init; }
    public bool LsbFirst { get; private init; }
    public int SampleFormat { get; private init; }
    public long SubfileType { get; private init; }

    /// <summary>Index of the alpha sample within a pixel, or -1.</summary>
    public int AlphaSample { get; private init; } = -1;
    public bool AssociatedAlpha { get; private init; }

    public bool Tiled { get; private init; }
    public int ChunkWidth { get; private init; }
    public int ChunkHeight { get; private init; }
    public int ChunksAcross { get; private init; }
    public int ChunksDown { get; private init; }
    public long[] ChunkOffsets { get; private init; } = [];
    public long[]? ChunkCounts { get; private init; }

    public ushort[]? ColorMap { get; private init; }
    public int SubsampleH { get; private init; } = 1;
    public int SubsampleV { get; private init; } = 1;
    public double[] YCbCrCoefficients { get; private init; } = [0.299, 0.587, 0.114];
    public double[]? ReferenceBlackWhite { get; private init; }
    public double[]? DecodeRanges { get; private init; }
    public long T4Options { get; private init; }

    /// <summary>The storage the page decodes to.</summary>
    public PixelFormat Storage { get; private init; }

    /// <summary>The component type samples are unpacked to before any photometric conversion.</summary>
    public ComponentType SampleType { get; private init; }

    /// <summary>Whether samples are unpacked as raw codes (palette indices) rather than scaled.</summary>
    public bool RawSamples { get; private init; }

    public bool IsReducedResolution => (SubfileType & 1) != 0;

    public bool IsMask => (SubfileType & 4) != 0 || Photometric == TiffPhotometricValue.TransparencyMask;

    /// <summary>Samples per pixel inside one chunk: all of them, or one for planar data.</summary>
    public int ChunkSamples => Planar ? 1 : Samples;

    public int Planes => Planar ? Samples : 1;

    public int ChunksPerPlane => ChunksAcross * ChunksDown;

    public bool IsJpeg => Compression is TiffCompressionValue.Jpeg or TiffCompressionValue.OldJpeg;

    public bool IsCcitt => Compression is TiffCompressionValue.CcittRle or TiffCompressionValue.CcittT4 or TiffCompressionValue.CcittT6;

    public bool Subsampled => Photometric == TiffPhotometricValue.YCbCr && !IsJpeg && (SubsampleH > 1 || SubsampleV > 1);

    /// <summary>Bytes of one decoded row of a chunk.</summary>
    public int ChunkRowBytes => Subsampled
        ? checked((ChunkWidth + SubsampleH - 1) / SubsampleH * (SubsampleH * SubsampleV + 2))
        : (int)Math.Min(int.MaxValue, ((long)ChunkWidth * ChunkSamples * Bits + 7) / 8);

    /// <summary>Rows of the chunk at <paramref name="down"/> that hold image rows.</summary>
    public int ChunkRows(int down) => Tiled ? ChunkHeight : Math.Min(ChunkHeight, Height - down * ChunkHeight);

    /// <summary>Bytes a chunk decodes to.</summary>
    public long ChunkBytes(int down) => Subsampled
        ? (long)ChunkRowBytes * ((ChunkRows(down) + SubsampleV - 1) / SubsampleV)
        : (long)ChunkRowBytes * ChunkRows(down);

    /// <summary>Read the page at a directory offset. Throws for layouts that are malformed or unsupported.</summary>
    public static TiffPage Read(TiffReader reader, long offset) => Read(reader.ReadIfd(offset));

    public static TiffPage Read(TiffIfd ifd)
    {
        var width = ifd.Get(TiffTag.ImageWidth);
        var height = ifd.Get(TiffTag.ImageLength);
        if (width <= 0 || height <= 0 || width > int.MaxValue || height > int.MaxValue)
        {
            throw new InvalidImageContentException($"TIFF dimensions {width}×{height} are invalid.");
        }

        var compression = (int)ifd.Get(TiffTag.Compression, 1);
        var photometricValue = ifd.Get(TiffTag.Photometric, -1);
        var samples = (int)ifd.Get(TiffTag.SamplesPerPixel, 1);
        if (samples is < 1 or > 64)
        {
            throw new InvalidImageContentException($"A TIFF with {samples} samples per pixel is invalid.");
        }

        var bitsArray = ifd.GetArray(TiffTag.BitsPerSample, 64);
        var bits = (int)(bitsArray is { Length: > 0 } ? bitsArray[0] : 1);
        if (bitsArray is not null && bitsArray.Any(b => b != bits))
        {
            throw new ImageFormatNotSupportedException("TIFF pages with different bit depths per sample are not supported.");
        }

        var sampleFormat = (int)ifd.Get(TiffTag.SampleFormat, 1);
        sampleFormat = sampleFormat is 2 or 3 ? sampleFormat : 1;
        if (photometricValue < 0)
        {
            // Missing in some old files: infer the obvious.
            photometricValue = compression is >= 2 and <= 4 ? 0 : samples >= 3 ? 2 : 1;
        }

        var photometric = (TiffPhotometricValue)photometricValue;
        if (!Enum.IsDefined(photometric))
        {
            throw new ImageFormatNotSupportedException($"TIFF photometric interpretation {photometricValue} is not supported.");
        }

        var validBits = sampleFormat == 3 ? bits is 16 or 24 or 32 or 64 : bits is >= 1 and <= 32;
        if (!validBits)
        {
            throw new ImageFormatNotSupportedException($"TIFF samples of {bits} bits (sample format {sampleFormat}) are not supported.");
        }

        var extra = ifd.GetArray(TiffTag.ExtraSamples, 64) ?? [];
        var colorSamples = photometric switch
        {
            TiffPhotometricValue.WhiteIsZero or TiffPhotometricValue.BlackIsZero or TiffPhotometricValue.Palette
                or TiffPhotometricValue.TransparencyMask => 1,
            TiffPhotometricValue.Separated => ifd.Get(TiffTag.InkSet, 1) == 1 ? 4 : (int)ifd.Get(TiffTag.NumberOfInks, samples - extra.Length),
            TiffPhotometricValue.CieLab or TiffPhotometricValue.IccLab or TiffPhotometricValue.ItuLab => samples - extra.Length >= 3 ? 3 : 1,
            _ => 3,
        };
        if (samples < colorSamples)
        {
            throw new InvalidImageContentException($"A TIFF of photometric {photometric} needs {colorSamples} samples, not {samples}.");
        }

        if (photometric == TiffPhotometricValue.Separated && colorSamples != 4)
        {
            throw new ImageFormatNotSupportedException($"Separated TIFF with {colorSamples} inks is not supported; only CMYK is.");
        }

        // Alpha: the first extra sample that says it is alpha.
        var alphaSample = -1;
        var associated = false;
        for (var i = 0; i < extra.Length && colorSamples + i < samples; i++)
        {
            if (extra[i] is 1 or 2)
            {
                alphaSample = colorSamples + i;
                associated = extra[i] == 1;
                break;
            }
        }

        var planar = ifd.Get(TiffTag.PlanarConfiguration, 1) == 2 && samples > 1;
        var tiled = ifd.Has(TiffTag.TileWidth) || ifd.Has(TiffTag.TileOffsets);
        int chunkWidth, chunkHeight;
        if (tiled)
        {
            chunkWidth = (int)Math.Clamp(ifd.Get(TiffTag.TileWidth), 0, int.MaxValue);
            chunkHeight = (int)Math.Clamp(ifd.Get(TiffTag.TileLength), 0, int.MaxValue);
            if (chunkWidth <= 0 || chunkHeight <= 0)
            {
                throw new InvalidImageContentException("A tiled TIFF has no valid tile size.");
            }
        }
        else
        {
            chunkWidth = (int)width;
            var rps = ifd.Get(TiffTag.RowsPerStrip, height);
            chunkHeight = (int)Math.Clamp(rps <= 0 ? height : rps, 1, height);
        }

        var across = (int)((width + chunkWidth - 1) / chunkWidth);
        var down = (int)((height + chunkHeight - 1) / chunkHeight);
        var planes = planar ? samples : 1;
        var expected = (long)across * down * planes;
        var offsets = ifd.GetArray(tiled ? TiffTag.TileOffsets : TiffTag.StripOffsets, Math.Max(expected, 1) * 2 + 16);
        var counts = ifd.GetArray(tiled ? TiffTag.TileByteCounts : TiffTag.StripByteCounts, Math.Max(expected, 1) * 2 + 16);
        var jpegInterchange = compression == TiffCompressionValue.OldJpeg && ifd.Has(TiffTag.JpegInterchangeFormat);
        if (!jpegInterchange && (offsets is null || offsets.Length < expected))
        {
            throw new InvalidImageContentException($"The TIFF has {offsets?.Length ?? 0} {(tiled ? "tile" : "strip")} offsets; {expected} are needed.");
        }

        if (counts is not null && counts.Length < expected)
        {
            counts = null;
        }

        var page = new TiffPage
        {
            Ifd = ifd,
            Width = (int)width,
            Height = (int)height,
            Bits = bits,
            Samples = samples,
            ColorSamples = colorSamples,
            Photometric = photometric,
            Compression = compression,
            Predictor = (int)ifd.Get(TiffTag.Predictor, 1),
            Planar = planar,
            LsbFirst = ifd.Get(TiffTag.FillOrder, 1) == 2,
            SampleFormat = sampleFormat,
            SubfileType = ifd.Get(TiffTag.NewSubfileType),
            AlphaSample = alphaSample,
            AssociatedAlpha = associated,
            Tiled = tiled,
            ChunkWidth = chunkWidth,
            ChunkHeight = chunkHeight,
            ChunksAcross = across,
            ChunksDown = down,
            ChunkOffsets = offsets ?? [],
            ChunkCounts = counts,
            T4Options = ifd.Get(compression == TiffCompressionValue.CcittT6 ? TiffTag.T6Options : TiffTag.T4Options),
        };

        return page.Complete(ifd);
    }

    /// <summary>Read the photometric details and settle the storage.</summary>
    private TiffPage Complete(TiffIfd ifd)
    {
        ushort[]? colorMap = null;
        int subH = 1, subV = 1;
        double[] coefficients = [0.299, 0.587, 0.114];
        double[]? reference = null;
        double[]? decode = null;

        if (IsJpeg && (Bits != 8 || SampleFormat != 1))
        {
            throw new ImageFormatNotSupportedException($"JPEG-compressed TIFF with {Bits}-bit samples is not supported.");
        }

        if (IsCcitt && (Bits != 1 || Samples != 1 || Photometric is not (TiffPhotometricValue.WhiteIsZero or TiffPhotometricValue.BlackIsZero or TiffPhotometricValue.TransparencyMask)))
        {
            throw new InvalidImageContentException("CCITT compression needs bilevel samples.");
        }

        if (Predictor is not (1 or 2 or 3))
        {
            throw new ImageFormatNotSupportedException($"TIFF predictor {Predictor} is not supported.");
        }

        if (Predictor == 2 && !IsJpeg && !IsCcitt && Bits is not (8 or 16 or 32 or 64))
        {
            throw new ImageFormatNotSupportedException($"The horizontal predictor on {Bits}-bit samples is not supported.");
        }

        if (Predictor == 3 && SampleFormat != 3)
        {
            throw new InvalidImageContentException("The floating-point predictor needs floating-point samples.");
        }

        switch (Photometric)
        {
            case TiffPhotometricValue.Palette:
                if (Bits > 16)
                {
                    throw new ImageFormatNotSupportedException($"Palette TIFF with {Bits}-bit indices is not supported.");
                }

                var map = ifd.GetArray(TiffTag.ColorMap, 3L << 16);
                if (map is null || map.Length < 3 << Bits)
                {
                    throw new InvalidImageContentException("A palette TIFF has no colour map of the right size.");
                }

                colorMap = map.Select(v => (ushort)v).ToArray();
                break;

            case TiffPhotometricValue.YCbCr:
                var sub = ifd.GetArray(TiffTag.YCbCrSubSampling, 2);
                subH = (int)(sub is { Length: >= 1 } ? sub[0] : 2);
                subV = (int)(sub is { Length: >= 2 } ? sub[1] : 2);
                if (subH is not (1 or 2 or 4) || subV is not (1 or 2 or 4) || subV > subH)
                {
                    throw new InvalidImageContentException($"TIFF YCbCr subsampling {subH}×{subV} is invalid.");
                }

                if (ifd.GetDoubles(TiffTag.YCbCrCoefficients, 3) is { Length: 3 } c && c[1] != 0)
                {
                    coefficients = c;
                }

                reference = ifd.GetDoubles(TiffTag.ReferenceBlackWhite, 6) is { Length: 6 } r ? r : null;
                if (!IsJpeg && (Bits != 8 || SampleFormat != 1 || Samples != 3))
                {
                    throw new ImageFormatNotSupportedException($"YCbCr TIFF with {Bits}-bit samples or extra samples is not supported.");
                }

                if (!IsJpeg && Planar && (subH > 1 || subV > 1))
                {
                    throw new ImageFormatNotSupportedException("Planar subsampled YCbCr TIFF is not supported.");
                }

                break;

            case TiffPhotometricValue.CieLab or TiffPhotometricValue.IccLab or TiffPhotometricValue.ItuLab:
                if (Bits is not (8 or 16) || SampleFormat == 3)
                {
                    throw new ImageFormatNotSupportedException($"Lab TIFF with {Bits}-bit samples is not supported.");
                }

                decode = ifd.GetDoubles(TiffTag.Decode, 6) is { Length: 6 } d ? d : null;
                break;

            case TiffPhotometricValue.TransparencyMask:
                if (Bits != 1 || Samples != 1)
                {
                    throw new InvalidImageContentException("A TIFF transparency mask must be bilevel.");
                }

                break;
        }

        var (storage, sampleType, raw) = DecideStorage(colorMap);
        return this with
        {
            ColorMap = colorMap,
            SubsampleH = subH,
            SubsampleV = subV,
            YCbCrCoefficients = coefficients,
            ReferenceBlackWhite = reference,
            DecodeRanges = decode,
            Storage = storage,
            SampleType = sampleType,
            RawSamples = raw,
        };
    }

    private (PixelFormat Storage, ComponentType SampleType, bool Raw) DecideStorage(ushort[]? colorMap)
    {
        var scaled = SampleFormat == 3
            ? Bits == 16 ? ComponentType.F16 : ComponentType.F32
            : Bits <= 8 ? ComponentType.U8 : Bits <= 16 ? ComponentType.U16 : ComponentType.F32;
        var alpha = AlphaSample >= 0;

        if (IsJpeg)
        {
            var model = Photometric is TiffPhotometricValue.WhiteIsZero or TiffPhotometricValue.BlackIsZero ? ColorModel.Gray : ColorModel.Rgb;
            return (new PixelFormat(model, ComponentType.U8), ComponentType.U8, false);
        }

        switch (Photometric)
        {
            case TiffPhotometricValue.Palette:
                var eight = colorMap!.All(v => v % 257 == 0);
                var component = eight ? ComponentType.U8 : ComponentType.U16;
                return (new PixelFormat(alpha ? ColorModel.Rgba : ColorModel.Rgb, component, alpha && AssociatedAlpha),
                    Bits <= 8 ? ComponentType.U8 : ComponentType.U16, true);

            case TiffPhotometricValue.TransparencyMask:
                return (PixelFormat.Gray8, ComponentType.U8, false);

            case TiffPhotometricValue.WhiteIsZero or TiffPhotometricValue.BlackIsZero:
                return (new PixelFormat(alpha ? ColorModel.GrayAlpha : ColorModel.Gray, scaled, alpha && AssociatedAlpha), scaled, false);

            case TiffPhotometricValue.CieLab or TiffPhotometricValue.IccLab or TiffPhotometricValue.ItuLab:
                var lab = Bits == 8 ? ComponentType.U8 : ComponentType.U16;
                var labModel = ColorSamples == 1 ? (alpha ? ColorModel.GrayAlpha : ColorModel.Gray) : alpha ? ColorModel.Rgba : ColorModel.Rgb;
                return (new PixelFormat(labModel, lab, alpha && AssociatedAlpha), lab, true);

            case TiffPhotometricValue.YCbCr:
                return (PixelFormat.Rgb8, ComponentType.U8, true);

            default:
                // RGB and CMYK.
                return (new PixelFormat(alpha ? ColorModel.Rgba : ColorModel.Rgb, scaled, alpha && AssociatedAlpha), scaled, false);
        }
    }
}
