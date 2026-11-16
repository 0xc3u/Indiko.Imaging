namespace Indiko.Imaging.Processing;

/// <summary>How a picture is fitted to a requested size.</summary>
public enum FitMode
{
    /// <summary>Exactly the requested size; the aspect ratio may change.</summary>
    Stretch,

    /// <summary>Cover the requested size, keeping the aspect ratio, and crop the overflow at the anchor.</summary>
    Crop,

    /// <summary>Fit inside the requested size, keeping the aspect ratio, and pad to it at the anchor.</summary>
    Pad,

    /// <summary>As <see cref="Pad"/>, but a picture smaller than the requested size is padded, never enlarged.</summary>
    BoxPad,

    /// <summary>Fit inside the requested size, keeping the aspect ratio. The result may be smaller in one dimension.</summary>
    Max,

    /// <summary>Cover the requested size, keeping the aspect ratio, without cropping. The result may be larger in one dimension.</summary>
    Min,

    /// <summary>Place the picture into <see cref="ResizeOptions.TargetRectangle"/> on a canvas of the requested size.</summary>
    Manual,
}

/// <summary>Where a cropped or padded picture sits.</summary>
public enum Anchor
{
    /// <summary>Centre.</summary>
    Center,

    /// <summary>Top edge, centred horizontally.</summary>
    Top,

    /// <summary>Bottom edge, centred horizontally.</summary>
    Bottom,

    /// <summary>Left edge, centred vertically.</summary>
    Left,

    /// <summary>Right edge, centred vertically.</summary>
    Right,

    /// <summary>Top-left corner.</summary>
    TopLeft,

    /// <summary>Top-right corner.</summary>
    TopRight,

    /// <summary>Bottom-left corner.</summary>
    BottomLeft,

    /// <summary>Bottom-right corner.</summary>
    BottomRight,
}

/// <summary>An axis-aligned rectangle in pixels.</summary>
public readonly record struct Rectangle(int X, int Y, int Width, int Height)
{
    /// <summary>The right edge, exclusive.</summary>
    public int Right => X + Width;

    /// <summary>The bottom edge, exclusive.</summary>
    public int Bottom => Y + Height;
}

/// <summary>Everything a resize can be told.</summary>
public sealed record ResizeOptions
{
    /// <summary>The requested size. One dimension may be 0 to derive it from the aspect ratio.</summary>
    public required Size Size { get; init; }

    /// <summary>How the picture is fitted.</summary>
    public FitMode Mode { get; init; } = FitMode.Stretch;

    /// <summary>Where the picture sits when cropped or padded.</summary>
    public Anchor Anchor { get; init; } = Anchor.Center;

    /// <summary>
    /// For <see cref="FitMode.Crop"/>: the point of the source, as fractions of its size (0..1),
    /// to keep in the middle. Overrides <see cref="Anchor"/>.
    /// </summary>
    public (float X, float Y)? Center { get; init; }

    /// <summary>For <see cref="FitMode.Manual"/>: where the picture goes on the canvas.</summary>
    public Rectangle? TargetRectangle { get; init; }

    /// <summary>The reconstruction filter.</summary>
    public Resampler Filter { get; init; } = Resampler.Bicubic;

    /// <summary>
    /// Resample in linear light. Averages light correctly, which keeps fine bright detail from
    /// darkening; costs about twice the time.
    /// </summary>
    public bool Linear { get; init; }

    /// <summary>Resample with colour multiplied by alpha, so transparent pixels do not bleed their colour.</summary>
    public bool PremultiplyAlpha { get; init; } = true;

    /// <summary>The colour padding is filled with, as straight RGBA 0..1.</summary>
    public RgbaF PadColor { get; init; }
}

/// <summary>A recorded resize.</summary>
public sealed class ResizeStep : ProcessingStep
{
    /// <summary>A resize.</summary>
    public ResizeStep(ResizeOptions options)
    {
        Options = options;
    }

    /// <summary>The options.</summary>
    public ResizeOptions Options { get; }

    /// <inheritdoc/>
    public override string ToString() => $"Resize({Options.Size}, {Options.Mode}, {Options.Filter})";
}
