namespace Indiko.Imaging.Formats.Png;

/// <summary>The rendering intent of a PNG sRGB chunk (ICC intents).</summary>
public enum PngRenderingIntent : byte
{
    /// <summary>Perceptual.</summary>
    Perceptual = 0,

    /// <summary>Relative colorimetric.</summary>
    RelativeColorimetric = 1,

    /// <summary>Saturation.</summary>
    Saturation = 2,

    /// <summary>Absolute colorimetric.</summary>
    AbsoluteColorimetric = 3,
}

/// <summary>The chromaticities of a PNG cHRM chunk: CIE 1931 x and y of the white point and the primaries.</summary>
/// <param name="WhiteX">White point x.</param>
/// <param name="WhiteY">White point y.</param>
/// <param name="RedX">Red x.</param>
/// <param name="RedY">Red y.</param>
/// <param name="GreenX">Green x.</param>
/// <param name="GreenY">Green y.</param>
/// <param name="BlueX">Blue x.</param>
/// <param name="BlueY">Blue y.</param>
public readonly record struct PngChromaticities(
    double WhiteX, double WhiteY, double RedX, double RedY, double GreenX, double GreenY, double BlueX, double BlueY);

/// <summary>Which PNG chunk holds a text entry.</summary>
public enum PngTextKind
{
    /// <summary>tEXt: ISO 8859-1, uncompressed.</summary>
    Text,

    /// <summary>zTXt: ISO 8859-1, compressed.</summary>
    CompressedText,

    /// <summary>iTXt: UTF-8, with language tag and translated keyword, compressed or not.</summary>
    InternationalText,
}

/// <summary>A text entry of a PNG (tEXt, zTXt or iTXt).</summary>
/// <param name="Keyword">The keyword, 1 to 79 Latin-1 characters ("Title", "Author", "Description", ...).</param>
/// <param name="Value">The text.</param>
/// <param name="Kind">The chunk it is stored in.</param>
/// <param name="LanguageTag">For iTXt, the language tag (RFC 3066), or empty.</param>
/// <param name="TranslatedKeyword">For iTXt, the keyword in that language, or empty.</param>
public sealed record PngTextEntry(string Keyword, string Value, PngTextKind Kind = PngTextKind.InternationalText, string LanguageTag = "", string TranslatedKeyword = "")
{
    /// <summary>Whether the text is stored compressed (zTXt, or iTXt with the compression flag).</summary>
    public bool Compressed { get; init; } = Kind == PngTextKind.CompressedText;
}

/// <summary>
/// What a PNG states besides pixels and the format-neutral metadata: read on decode, and used by
/// <see cref="PngEncoder"/> for settings that are not set explicitly.
/// </summary>
/// <remarks>
/// The encoder takes the colour type and bit depth from here only where they hold the image
/// without loss: a palette only when every pixel is still in <see cref="ImageMetadata.Palette"/>,
/// grey only for a grey image, fewer bits only when the samples still fit them. Otherwise it
/// chooses by the image, as without metadata.
/// </remarks>
public sealed class PngMetadata : IFormatMetadata
{
    /// <summary>The colour type of IHDR.</summary>
    public PngColorType ColorType { get; set; } = PngColorType.Rgba;

    /// <summary>Bits per sample (per index for palettes): 1, 2, 4, 8 or 16.</summary>
    public int BitDepth { get; set; } = 8;

    /// <summary>Whether the image was Adam7-interlaced.</summary>
    public bool Interlaced { get; set; }

    /// <summary>The gAMA chunk's gamma (the file's encoding exponent, e.g. 0.45455), or null.</summary>
    public double? Gamma { get; set; }

    /// <summary>The cHRM chunk, or null.</summary>
    public PngChromaticities? Chromaticities { get; set; }

    /// <summary>The sRGB chunk's rendering intent, or null when there is no sRGB chunk.</summary>
    public PngRenderingIntent? SrgbIntent { get; set; }

    /// <summary>For grey and RGB images, the colour tRNS makes transparent (as 8-bit or 16-bit samples), or null.</summary>
    public (ushort R, ushort G, ushort B)? TransparentColor { get; set; }

    /// <summary>The text entries (tEXt, zTXt, iTXt) except XMP, which is <see cref="ImageMetadata.Xmp"/>.</summary>
    public List<PngTextEntry> TextEntries { get; } = [];

    /// <inheritdoc/>
    public IFormatMetadata Clone()
    {
        var copy = new PngMetadata
        {
            ColorType = ColorType,
            BitDepth = BitDepth,
            Interlaced = Interlaced,
            Gamma = Gamma,
            Chromaticities = Chromaticities,
            SrgbIntent = SrgbIntent,
            TransparentColor = TransparentColor,
        };
        copy.TextEntries.AddRange(TextEntries);
        return copy;
    }
}

/// <summary>An APNG frame's fcTL delay as the file stated it, so that it is written back exactly.</summary>
public sealed class PngFrameMetadata : IFormatMetadata
{
    /// <summary>The delay numerator.</summary>
    public ushort DelayNumerator { get; set; }

    /// <summary>The delay denominator; 0 means 100.</summary>
    public ushort DelayDenominator { get; set; }

    /// <inheritdoc/>
    public IFormatMetadata Clone() => new PngFrameMetadata { DelayNumerator = DelayNumerator, DelayDenominator = DelayDenominator };
}
