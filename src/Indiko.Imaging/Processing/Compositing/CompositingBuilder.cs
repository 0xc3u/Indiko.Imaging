using Indiko.Imaging.Processing.Compositing;

namespace Indiko.Imaging.Processing;

/// <content>Compositing.</content>
public sealed partial class ProcessingBuilder
{
    /// <summary>
    /// Draw <paramref name="overlay"/> (its first frame) at its own size with its top-left corner at
    /// <paramref name="location"/>, which may lie partly or wholly outside the image.
    /// </summary>
    /// <param name="overlay">The source; any pixel format. It must stay alive until the processing has run.</param>
    /// <param name="location">Where the overlay's top-left corner goes.</param>
    /// <param name="blendMode">How colours combine.</param>
    /// <param name="composition">How coverage combines.</param>
    /// <param name="opacity">Multiplies the overlay's alpha, 0..1.</param>
    /// <param name="repeat">
    /// <param name="linear">Blend and composite in linear light (see <see cref="DrawImageStep.Linear"/>).</param>
    /// Tile the overlay over the whole image, one tile's top-left corner at <paramref name="location"/>.
    /// </param>
    public ProcessingBuilder DrawImage(
        Image overlay,
        Point location,
        BlendMode blendMode = BlendMode.Normal,
        AlphaComposition composition = AlphaComposition.SourceOver,
        float opacity = 1,
        bool repeat = false,
        bool linear = false)
    {
        ArgumentNullException.ThrowIfNull(overlay);
        return Add(new DrawImageStep(overlay, location, null, blendMode, composition, opacity, repeat, Resampler.Bicubic, linear));
    }

    /// <summary>
    /// Draw <paramref name="overlay"/> (its first frame) into <paramref name="target"/>. Without
    /// <paramref name="repeat"/> the overlay is resampled to the rectangle's size when it differs;
    /// with it, the overlay keeps its size and is tiled over the rectangle from its top-left corner.
    /// </summary>
    /// <param name="overlay">The source; any pixel format. It must stay alive until the processing has run.</param>
    /// <param name="target">The area to fill; it may lie partly or wholly outside the image.</param>
    /// <param name="blendMode">How colours combine.</param>
    /// <param name="composition">How coverage combines.</param>
    /// <param name="opacity">Multiplies the overlay's alpha, 0..1.</param>
    /// <param name="repeat">Tile instead of resampling.</param>
    /// <param name="resampler">The filter for resampling; bicubic when null.</param>
    /// <param name="linear">Blend and composite in linear light (see <see cref="DrawImageStep.Linear"/>).</param>
    public ProcessingBuilder DrawImage(
        Image overlay,
        Rectangle target,
        BlendMode blendMode = BlendMode.Normal,
        AlphaComposition composition = AlphaComposition.SourceOver,
        float opacity = 1,
        bool repeat = false,
        Resampler? resampler = null,
        bool linear = false)
    {
        ArgumentNullException.ThrowIfNull(overlay);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(target.Width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(target.Height);
        return Add(new DrawImageStep(overlay, new Point(target.X, target.Y), target, blendMode, composition, opacity, repeat, resampler ?? Resampler.Bicubic, linear));
    }
}

/// <summary>
/// A recorded draw: an overlay blended and composited onto each frame as W3C Compositing and
/// Blending Level 1 defines it.
/// </summary>
/// <remarks>
/// The operation acts only on the area the overlay covers (the placed overlay, the target
/// rectangle, or with tiling the tiled area), clipped to the image. Outside that area the image is
/// unchanged, even for operators such as <see cref="AlphaComposition.Clear"/> or
/// <see cref="AlphaComposition.SourceIn"/> that would otherwise affect a backdrop the source does
/// not cover. Colour is combined with straight alpha, on encoded values or, with
/// <see cref="Linear"/>, in linear light; a destination without an alpha channel is an opaque
/// backdrop and keeps only the resulting colour.
/// </remarks>
public sealed class DrawImageStep : PassStep
{
    /// <summary>A draw.</summary>
    public DrawImageStep(Image overlay, Point location, Rectangle? target, BlendMode blendMode, AlphaComposition composition, float opacity, bool repeat, Resampler resampler, bool linear = false)
    {
        ArgumentNullException.ThrowIfNull(overlay);
        ArgumentNullException.ThrowIfNull(resampler);
        if (!Enum.IsDefined(blendMode))
        {
            throw new ArgumentOutOfRangeException(nameof(blendMode));
        }

        if (!Enum.IsDefined(composition))
        {
            throw new ArgumentOutOfRangeException(nameof(composition));
        }

        if (float.IsNaN(opacity))
        {
            throw new ArgumentOutOfRangeException(nameof(opacity));
        }

        Overlay = overlay;
        Location = location;
        Target = target;
        BlendMode = blendMode;
        Composition = composition;
        Opacity = Math.Clamp(opacity, 0, 1);
        Repeat = repeat;
        Resampler = resampler;
        Linear = linear;
    }

    /// <summary>The image drawn; its first frame.</summary>
    public Image Overlay { get; }

    /// <summary>The overlay's top-left corner (or the target rectangle's).</summary>
    public Point Location { get; }

    /// <summary>The rectangle drawn into, or null to draw at the overlay's own size.</summary>
    public Rectangle? Target { get; }

    /// <summary>How colours combine.</summary>
    public BlendMode BlendMode { get; }

    /// <summary>How coverage combines.</summary>
    public AlphaComposition Composition { get; }

    /// <summary>Multiplies the overlay's alpha, 0..1.</summary>
    public float Opacity { get; }

    /// <summary>Whether the overlay is tiled.</summary>
    public bool Repeat { get; }

    /// <summary>The filter for resampling to the target rectangle.</summary>
    public Resampler Resampler { get; }

    /// <summary>
    /// Whether colour is blended and composited in linear light: both images' colour channels go
    /// through the sRGB transfer function before the formulas and back after. Averages light
    /// correctly (a half-transparent white over black is half the light, not half the code value),
    /// at the cost of the integer fast path. Alpha is never transformed.
    /// </summary>
    public bool Linear { get; }

    /// <inheritdoc/>
    public override string ToString() => $"DrawImage({Location}, {BlendMode}, {Composition}, {Opacity}{(Linear ? ", linear" : "")})";

    internal override Pass Build() => new DrawImagePass(this);
}
