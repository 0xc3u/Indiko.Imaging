using Indiko.Imaging.Memory;

namespace Indiko.Imaging.Processing.Quantization;

/// <summary>
/// A fixed palette: pixels are mapped onto the given colours, whatever the image. When the palette
/// has more entries than <see cref="ColorQuantizer.MaxColors"/>, the first that many are used.
/// </summary>
public class PaletteQuantizer : ColorQuantizer
{
    private readonly Rgba8[] _palette;

    /// <summary>A quantiser onto <paramref name="palette"/>.</summary>
    /// <exception cref="ArgumentException">The palette is empty or has more than 256 entries.</exception>
    public PaletteQuantizer(IReadOnlyList<Rgba8> palette)
    {
        ArgumentNullException.ThrowIfNull(palette);
        if (palette.Count is 0 or > 256)
        {
            throw new ArgumentException("A palette has 1 to 256 entries.", nameof(palette));
        }

        _palette = [.. palette];
    }

    /// <summary>The palette.</summary>
    public IReadOnlyList<Rgba8> Palette => _palette;

    /// <summary>
    /// The 216 colours whose channels are each one of 0, 51, 102, 153, 204 and 255, opaque; red
    /// varies slowest and blue fastest.
    /// </summary>
    public static IReadOnlyList<Rgba8> WebSafePalette { get; } = BuildWebSafe();

    /// <inheritdoc/>
    public override Rgba8[] BuildPalette(PixelBuffer pixels, ImagingConfiguration configuration)
    {
        var count = Math.Clamp(MaxColors, 1, _palette.Length);
        return _palette[..count];
    }

    private static Rgba8[] BuildWebSafe()
    {
        var palette = new Rgba8[216];
        var i = 0;
        for (var r = 0; r < 6; r++)
        {
            for (var g = 0; g < 6; g++)
            {
                for (var b = 0; b < 6; b++)
                {
                    palette[i++] = new Rgba8((byte)(r * 51), (byte)(g * 51), (byte)(b * 51), 255);
                }
            }
        }

        return palette;
    }
}

/// <summary>The 216-colour web-safe palette (<see cref="PaletteQuantizer.WebSafePalette"/>).</summary>
public sealed class WebSafeQuantizer : PaletteQuantizer
{
    /// <summary>A quantiser onto the web-safe palette.</summary>
    public WebSafeQuantizer()
        : base(WebSafePalette)
    {
    }
}
