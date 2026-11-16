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

/// <summary>How quantisation error is spread.</summary>
public enum Dithering
{
    /// <summary>Each pixel takes its nearest palette colour.</summary>
    None,

    /// <summary>Floyd–Steinberg error diffusion.</summary>
    FloydSteinberg,
}

/// <summary>Chooses a palette for pixels and maps the pixels onto it.</summary>
public abstract class ColorQuantizer
{
    /// <summary>The most colours the palette may have, 2..256.</summary>
    public int MaxColors { get; init; } = 256;

    /// <summary>How error is spread when mapping.</summary>
    public Dithering Dithering { get; init; } = Dithering.FloydSteinberg;

    /// <summary>How much of the error is spread, 0..1.</summary>
    public float DitherStrength { get; init; } = 1;

    /// <summary>Choose a palette for <paramref name="pixels"/>.</summary>
    public abstract Rgba8[] BuildPalette(PixelBuffer pixels, ImagingConfiguration configuration);

    /// <summary>Choose a palette and map the pixels onto it.</summary>
    public IndexedFrame Quantize(PixelBuffer pixels, ImagingConfiguration? configuration = null)
    {
        ArgumentNullException.ThrowIfNull(pixels);
        configuration ??= ImagingConfiguration.Default;
        var palette = BuildPalette(pixels, configuration);
        return PaletteMapper.Map(pixels, palette, Dithering, DitherStrength, configuration);
    }
}
