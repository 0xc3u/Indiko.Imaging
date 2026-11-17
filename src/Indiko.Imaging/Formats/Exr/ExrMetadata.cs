namespace Indiko.Imaging.Formats.Exr;

/// <summary>How the pixel data of an OpenEXR file is compressed (the <c>compression</c> attribute).</summary>
public enum ExrCompression : byte
{
    /// <summary>Uncompressed; one scanline per chunk.</summary>
    None = 0,

    /// <summary>Run-length encoded after a byte-plane split and a difference predictor; one scanline per chunk.</summary>
    Rle = 1,

    /// <summary>zlib after a byte-plane split and a difference predictor; one scanline per chunk.</summary>
    Zips = 2,

    /// <summary>As <see cref="Zips"/>, sixteen scanlines per chunk: smaller files.</summary>
    Zip = 3,

    /// <summary>Wavelet and Huffman coding; 32 scanlines per chunk. Not supported.</summary>
    Piz = 4,

    /// <summary>
    /// Lossy for 32-bit float (rounded to 24 bits), lossless for half and uint; differences and
    /// zlib; sixteen scanlines per chunk. Decoded only.
    /// </summary>
    Pxr24 = 5,

    /// <summary>Lossy 4×4 blocks of half values in 14 bytes; 32 scanlines per chunk. Decoded only.</summary>
    B44 = 6,

    /// <summary>As <see cref="B44"/>, with flat blocks in three bytes. Decoded only.</summary>
    B44A = 7,

    /// <summary>Lossy DCT coding, 32 scanlines per chunk. Not supported.</summary>
    Dwaa = 8,

    /// <summary>Lossy DCT coding, 256 scanlines per chunk. Not supported.</summary>
    Dwab = 9,
}

/// <summary>The numeric type of an OpenEXR channel.</summary>
public enum ExrPixelType
{
    /// <summary>32-bit unsigned integer. Decoded to 32-bit float holding the integer value itself, not scaled to 0..1.</summary>
    UnsignedInt = 0,

    /// <summary>16-bit IEEE half float.</summary>
    Half = 1,

    /// <summary>32-bit IEEE float.</summary>
    SingleFloat = 2,
}

/// <summary>The order in which the chunks of an OpenEXR file are stored.</summary>
public enum ExrLineOrder : byte
{
    /// <summary>Top chunk first.</summary>
    IncreasingY = 0,

    /// <summary>Bottom chunk first.</summary>
    DecreasingY = 1,

    /// <summary>Any order (tiled files only).</summary>
    RandomY = 2,
}

/// <summary>
/// CIE xy chromaticities of the RGB primaries and the white point (the <c>chromaticities</c>
/// attribute). Without one, OpenEXR pixels are in BT.709 primaries with a D65 white.
/// </summary>
/// <param name="RedX">Red x.</param>
/// <param name="RedY">Red y.</param>
/// <param name="GreenX">Green x.</param>
/// <param name="GreenY">Green y.</param>
/// <param name="BlueX">Blue x.</param>
/// <param name="BlueY">Blue y.</param>
/// <param name="WhiteX">White point x.</param>
/// <param name="WhiteY">White point y.</param>
public readonly record struct ExrChromaticities(
    float RedX, float RedY, float GreenX, float GreenY, float BlueX, float BlueY, float WhiteX, float WhiteY);

/// <summary>
/// What an OpenEXR file says about itself beyond the pixels. Read by the decoder; the encoder
/// writes <see cref="Chromaticities"/> and <see cref="WhiteLuminance"/> back.
/// </summary>
/// <remarks>
/// Colour values are left as stored: chromaticities are recorded, never converted.
/// </remarks>
public sealed class ExrMetadata : IFormatMetadata
{
    /// <summary>The compression of the pixel data.</summary>
    public ExrCompression Compression { get; set; }

    /// <summary>The order in which chunks were stored.</summary>
    public ExrLineOrder LineOrder { get; set; }

    /// <summary>The rectangle of pixels the file holds, in the file's own coordinates.</summary>
    public Processing.Rectangle DataWindow { get; set; }

    /// <summary>The rectangle that makes up the picture; the decoded image covers exactly this.</summary>
    public Processing.Rectangle DisplayWindow { get; set; }

    /// <summary>Width over height of one pixel, 1 for square pixels.</summary>
    public float PixelAspectRatio { get; set; } = 1;

    /// <summary>The primaries and white point, if the file states them.</summary>
    public ExrChromaticities? Chromaticities { get; set; }

    /// <summary>The luminance in nits of RGB (1, 1, 1), if the file states it.</summary>
    public float? WhiteLuminance { get; set; }

    /// <summary>Every channel of the file with its type, in file order, including those the decoder ignores.</summary>
    public IReadOnlyList<(string Name, ExrPixelType Type)> Channels { get; set; } = [];

    /// <inheritdoc/>
    public IFormatMetadata Clone() => (ExrMetadata)MemberwiseClone();
}
