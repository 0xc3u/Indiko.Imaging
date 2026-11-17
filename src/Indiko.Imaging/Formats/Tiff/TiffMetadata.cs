namespace Indiko.Imaging.Formats.Tiff;

/// <summary>What a TIFF file states as a whole: its byte order.</summary>
public sealed class TiffMetadata : IFormatMetadata
{
    /// <summary>Whether the file was big-endian ("MM"). The encoder writes little-endian files.</summary>
    public bool BigEndian { get; set; }

    /// <inheritdoc/>
    public IFormatMetadata Clone() => new TiffMetadata { BigEndian = BigEndian };
}

/// <summary>
/// What a TIFF page states about its coding: read on decode, one per frame, and used by
/// <see cref="TiffEncoder"/> for settings not set explicitly (compression, predictor, photometric
/// interpretation and depth), where the image still fits them.
/// </summary>
public sealed class TiffFrameMetadata : IFormatMetadata
{
    /// <summary>The Compression tag's value as stored (1 none, 5 LZW, 7 JPEG, 8 Deflate, 32773 PackBits, ...).</summary>
    public int CompressionTag { get; set; } = 1;

    /// <summary>The compression as the encoder names it, or null for a scheme the encoder does not write.</summary>
    public TiffCompression? Compression => CompressionTag switch
    {
        1 => TiffCompression.None,
        3 => TiffCompression.CcittT4,
        4 => TiffCompression.CcittT6,
        5 => TiffCompression.Lzw,
        7 => TiffCompression.Jpeg,
        8 or 32946 => TiffCompression.Deflate,
        32773 => TiffCompression.PackBits,
        _ => null,
    };

    /// <summary>The Predictor tag's value (1 none, 2 horizontal, 3 floating point).</summary>
    public int PredictorTag { get; set; } = 1;

    /// <summary>The predictor as the encoder names it.</summary>
    public TiffPredictor Predictor => PredictorTag is 2 or 3 ? TiffPredictor.Horizontal : TiffPredictor.None;

    /// <summary>The PhotometricInterpretation tag's value (0 white is zero, 1 black is zero, 2 RGB, 3 palette, 5 separated, 6 YCbCr, ...).</summary>
    public int PhotometricTag { get; set; } = 1;

    /// <summary>The photometric interpretation as the encoder names it, or null for one it does not write.</summary>
    public TiffPhotometric? Photometric => PhotometricTag switch
    {
        0 => TiffPhotometric.WhiteIsZero,
        1 => TiffPhotometric.BlackIsZero,
        2 or 6 => TiffPhotometric.Rgb,
        3 => TiffPhotometric.Palette,
        5 => TiffPhotometric.Separated,
        _ => null,
    };

    /// <summary>Bits per sample.</summary>
    public int BitsPerSample { get; set; } = 8;

    /// <summary>Samples per pixel.</summary>
    public int SamplesPerPixel { get; set; } = 1;

    /// <summary>Bits per pixel: <see cref="BitsPerSample"/> × <see cref="SamplesPerPixel"/>.</summary>
    public int BitsPerPixel => BitsPerSample * SamplesPerPixel;

    /// <summary>The SampleFormat (1 unsigned integer, 2 signed integer, 3 IEEE float).</summary>
    public int SampleFormat { get; set; } = 1;

    /// <summary>Whether samples were stored in separate planes (PlanarConfiguration 2).</summary>
    public bool Planar { get; set; }

    /// <summary>Whether the page was stored in tiles rather than strips.</summary>
    public bool Tiled { get; set; }

    /// <inheritdoc/>
    public IFormatMetadata Clone() => (TiffFrameMetadata)MemberwiseClone();
}
