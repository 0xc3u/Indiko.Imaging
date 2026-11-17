using Indiko.Imaging.Formats;

namespace Indiko.Imaging;

/// <summary>The unit of <see cref="Resolution"/>.</summary>
public enum ResolutionUnit : byte
{
    /// <summary>Only the ratio of horizontal to vertical is meaningful.</summary>
    AspectRatio,

    /// <summary>Pixels per inch.</summary>
    PerInch,

    /// <summary>Pixels per centimetre.</summary>
    PerCentimeter,

    /// <summary>Pixels per metre.</summary>
    PerMeter,
}

/// <summary>Physical pixel density.</summary>
public readonly record struct Resolution(double Horizontal, double Vertical, ResolutionUnit Unit)
{
    /// <summary>The density most formats assume when none is stored: 96 per inch.</summary>
    public static Resolution Default { get; } = new(96, 96, ResolutionUnit.PerInch);

    /// <summary>This density in pixels per inch, if it is a physical density.</summary>
    public (double Horizontal, double Vertical)? PerInch => Unit switch
    {
        ResolutionUnit.PerInch => (Horizontal, Vertical),
        ResolutionUnit.PerCentimeter => (Horizontal * 2.54, Vertical * 2.54),
        ResolutionUnit.PerMeter => (Horizontal * 0.0254, Vertical * 0.0254),
        _ => null,
    };
}

/// <summary>
/// What an image carries besides pixels. The profile blocks are kept as the bytes the file
/// held, so they survive a round trip unchanged.
/// </summary>
public sealed class ImageMetadata
{
    /// <summary>Pixel density.</summary>
    public Resolution Resolution { get; set; } = Resolution.Default;

    /// <summary>The EXIF block (a TIFF structure, starting with the byte-order mark), or null.</summary>
    public byte[]? Exif { get; set; }

    /// <summary>The ICC profile, or null.</summary>
    public byte[]? Icc { get; set; }

    /// <summary>The IPTC-IIM records, or null.</summary>
    public byte[]? Iptc { get; set; }

    /// <summary>The XMP packet as UTF-8, or null.</summary>
    public byte[]? Xmp { get; set; }

    /// <summary>The format the image was read from, or null for an image made in memory.</summary>
    public ImageFormat? SourceFormat { get; set; }

    /// <summary>
    /// For animations: how many times the animation plays, 0 for forever, or null when the file
    /// does not say. A GIF's loop extension counts repetitions after the first showing, so a GIF
    /// repeating twice reads as 3.
    /// </summary>
    public int? LoopCount { get; set; }

    /// <summary>A deep copy.</summary>
    public ImageMetadata Clone() => new()
    {
        Resolution = Resolution,
        Exif = (byte[]?)Exif?.Clone(),
        Icc = (byte[]?)Icc?.Clone(),
        Iptc = (byte[]?)Iptc?.Clone(),
        Xmp = (byte[]?)Xmp?.Clone(),
        SourceFormat = SourceFormat,
        LoopCount = LoopCount,
    };
}

/// <summary>What an image carries per frame besides pixels.</summary>
public sealed class FrameMetadata
{
    /// <summary>How long the frame shows in an animation.</summary>
    public TimeSpan Duration { get; set; }

    /// <summary>A deep copy.</summary>
    public FrameMetadata Clone() => new() { Duration = Duration };
}
