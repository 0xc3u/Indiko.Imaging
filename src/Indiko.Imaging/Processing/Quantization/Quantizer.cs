using Indiko.Imaging.Memory;

namespace Indiko.Imaging.Processing.Quantization;

/// <summary>A frame reduced to a palette: one index per pixel.</summary>
public sealed class IndexedFrame
{
    internal IndexedFrame(Rgba8[] palette, byte[] indices, int width, int height)
    {
        Palette = palette;
        Indices = indices;
        Width = width;
        Height = height;
    }

    /// <summary>The palette, at most 256 entries, straight alpha.</summary>
    public IReadOnlyList<Rgba8> Palette { get; }

    /// <summary>One palette index per pixel, rows top to bottom.</summary>
    public byte[] Indices { get; }

    /// <summary>Width in pixels.</summary>
    public int Width { get; }

    /// <summary>Height in pixels.</summary>
    public int Height { get; }

    /// <summary>The indices of one row.</summary>
    public ReadOnlySpan<byte> Row(int y) => Indices.AsSpan(y * Width, Width);
}

/// <summary>
/// The common dither choices by name: a shorthand for <see cref="ColorQuantizer.Dither"/>.
/// </summary>
public enum Dithering
{
    /// <summary>Each pixel takes its nearest palette colour (<see cref="ColorQuantizer.Dither"/> is null).</summary>
    None,

    /// <summary>Floyd–Steinberg error diffusion (<see cref="Ditherer.FloydSteinberg"/>).</summary>
    FloydSteinberg,

    /// <summary>Any other <see cref="Ditherer"/>; read <see cref="ColorQuantizer.Dither"/>.</summary>
    Other,
}

/// <summary>What happens to fully transparent pixels (alpha 0).</summary>
public enum TransparencyHandling
{
    /// <summary>They are colours like any other: their red, green and blue take part in matching.</summary>
    Keep,

    /// <summary>
    /// They become transparent black: they share one palette entry, map to the most transparent
    /// entry of the palette, and neither give nor receive dither error.
    /// </summary>
    Clear,
}

/// <summary>How the nearest palette colour is found.</summary>
public enum ColorMatching
{
    /// <summary>
    /// Through a cache on a grid of 32 levels per colour channel and 8 for alpha: every colour in a
    /// cell maps to the entry nearest the cell's centre. Fast; may pick a slightly farther entry
    /// when palette colours are closer together than a cell.
    /// </summary>
    Coarse,

    /// <summary>The entry at the least squared RGBA distance from the colour itself, lowest index on ties.</summary>
    Exact,
}

/// <summary>
/// Which pixels a quantiser looks at when it chooses a palette. Mapping always uses every pixel.
/// </summary>
public sealed class PixelSampling
{
    private PixelSampling(long maxPixels)
    {
        MaxPixels = maxPixels;
    }

    /// <summary>Every pixel. The default.</summary>
    public static PixelSampling All { get; } = new(0);

    /// <summary>
    /// At most about <paramref name="maxPixels"/> pixels: when the frame is larger, rows and columns
    /// are taken at an even stride. For very large images, where the palette barely changes beyond a
    /// few million samples and the analysis would otherwise dominate.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxPixels"/> is below 4096.</exception>
    public static PixelSampling Stride(long maxPixels)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxPixels, 4096);
        return new PixelSampling(maxPixels);
    }

    /// <summary>The most pixels to analyse; 0 for all.</summary>
    public long MaxPixels { get; }

    /// <summary>The row and column stride for a frame of the given size: 1 for all pixels.</summary>
    internal int StepFor(int width, int height)
    {
        var total = (long)width * height;
        if (MaxPixels == 0 || total <= MaxPixels)
        {
            return 1;
        }

        return (int)Math.Ceiling(Math.Sqrt(total / (double)MaxPixels));
    }

    /// <inheritdoc/>
    public override string ToString() => MaxPixels == 0 ? "All" : $"Stride({MaxPixels})";
}

/// <summary>Chooses a palette for pixels and maps the pixels onto it.</summary>
public abstract class ColorQuantizer
{
    /// <summary>The most colours the palette may have, 2..256.</summary>
    public int MaxColors { get; init; } = 256;

    /// <summary>How error is hidden when mapping; null maps each pixel to its nearest colour.</summary>
    public Ditherer? Dither { get; init; } = Ditherer.FloydSteinberg;

    /// <summary>
    /// <see cref="Dither"/> by name, for the common choices. Setting <see cref="Dithering.Other"/>
    /// is not allowed: give the ditherer itself.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">Set to <see cref="Dithering.Other"/> or an undefined value.</exception>
    public Dithering Dithering
    {
        get => Dither is null ? Dithering.None : ReferenceEquals(Dither, Ditherer.FloydSteinberg) ? Dithering.FloydSteinberg : Dithering.Other;
        init => Dither = value switch
        {
            Dithering.None => null,
            Dithering.FloydSteinberg => Ditherer.FloydSteinberg,
            _ => throw new ArgumentOutOfRangeException(nameof(value), "Give the ditherer itself through Dither."),
        };
    }

    /// <summary>
    /// How much dither is applied, 0..1: the fraction of error spread, or the scale of the ordered
    /// threshold pattern. 0 is no dither.
    /// </summary>
    public float DitherStrength { get; init; } = 1;

    /// <summary>What happens to fully transparent pixels.</summary>
    public TransparencyHandling Transparency { get; init; } = TransparencyHandling.Keep;

    /// <summary>How the nearest palette colour is found.</summary>
    public ColorMatching Matching { get; init; } = ColorMatching.Coarse;

    /// <summary>Which pixels are analysed to choose the palette.</summary>
    public PixelSampling Sampling { get; init; } = PixelSampling.All;

    /// <summary>Choose a palette for <paramref name="pixels"/>.</summary>
    public abstract Rgba8[] BuildPalette(PixelBuffer pixels, ImagingConfiguration configuration);

    /// <summary>Choose a palette and map the pixels onto it.</summary>
    public IndexedFrame Quantize(PixelBuffer pixels, ImagingConfiguration? configuration = null)
    {
        ArgumentNullException.ThrowIfNull(pixels);
        configuration ??= ImagingConfiguration.Default;
        var palette = BuildPalette(pixels, configuration);
        return PaletteMapper.Map(pixels, palette, this, configuration);
    }

    /// <summary>Map pixels onto a given palette with this quantiser's dither and matching.</summary>
    /// <exception cref="ArgumentException">The palette is empty or has more than 256 entries.</exception>
    public IndexedFrame Map(PixelBuffer pixels, IReadOnlyList<Rgba8> palette, ImagingConfiguration? configuration = null)
    {
        ArgumentNullException.ThrowIfNull(pixels);
        ArgumentNullException.ThrowIfNull(palette);
        if (palette.Count is 0 or > 256)
        {
            throw new ArgumentException("A palette has 1 to 256 entries.", nameof(palette));
        }

        return PaletteMapper.Map(pixels, [.. palette], this, configuration ?? ImagingConfiguration.Default);
    }
}
