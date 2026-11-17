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

    /// <summary>
    /// The quality the image was encoded with, 1–100, where the format records it or it can be
    /// estimated (for example from JPEG quantisation tables); null otherwise. Lossy encoders use it
    /// when no quality is set explicitly.
    /// </summary>
    public int? Quality { get; set; }

    /// <summary>The background colour the file states for its canvas, or null.</summary>
    public Rgba8? BackgroundColor { get; set; }

    /// <summary>The image's palette when the file stored one (the global table of an animation), or null.</summary>
    public Rgba8[]? Palette { get; set; }

    /// <summary>For animations with colour tables: whether the file used one global table or a table per frame.</summary>
    public ColorTableMode? ColorTableMode { get; set; }

    /// <summary>Coding-independent code points (ITU-T H.273) the file states, or null.</summary>
    public Cicp? Cicp { get; set; }

    private FormatMetadataSet _formats;

    /// <summary>The metadata a format attached on decode (its colour type, bit depth, compression and the like), or null.</summary>
    /// <typeparam name="T">The format's metadata type, for example the PNG metadata.</typeparam>
    public T? GetFormatMetadata<T>()
        where T : class, IFormatMetadata => _formats.Get<T>();

    /// <summary>Attach or replace a format's metadata. Its encoder uses it for settings not set explicitly.</summary>
    /// <typeparam name="T">The format's metadata type.</typeparam>
    /// <param name="value">The metadata, or null to remove it.</param>
    public void SetFormatMetadata<T>(T? value)
        where T : class, IFormatMetadata => _formats.Set(value);

    /// <summary>A deep copy.</summary>
    public ImageMetadata Clone() => new()
    {
        _formats = _formats.Clone(),
        Resolution = Resolution,
        Exif = (byte[]?)Exif?.Clone(),
        Icc = (byte[]?)Icc?.Clone(),
        Iptc = (byte[]?)Iptc?.Clone(),
        Xmp = (byte[]?)Xmp?.Clone(),
        SourceFormat = SourceFormat,
        LoopCount = LoopCount,
        Quality = Quality,
        BackgroundColor = BackgroundColor,
        Palette = (Rgba8[]?)Palette?.Clone(),
        ColorTableMode = ColorTableMode,
        Cicp = Cicp,
    };
}

/// <summary>What an image carries per frame besides pixels.</summary>
public sealed class FrameMetadata
{
    /// <summary>How long the frame shows in an animation.</summary>
    public TimeSpan Duration { get; set; }

    /// <summary>How the frame was combined with the canvas in the file.</summary>
    public FrameBlendMode BlendMode { get; set; }

    /// <summary>What the file did with the frame's area before the next frame.</summary>
    public FrameDisposal Disposal { get; set; }

    /// <summary>
    /// The rectangle of the canvas the file stored for this frame, or null when it stored the whole
    /// canvas or the image was made in memory. Decoded frames are always full canvases; this records
    /// how they were encoded.
    /// </summary>
    public Rectangle? EncodedBounds { get; set; }

    /// <summary>The frame's own palette when the file stored one (a local colour table), or null.</summary>
    public Rgba8[]? Palette { get; set; }

    private FormatMetadataSet _formats;

    /// <summary>The per-frame metadata a format attached on decode, or null.</summary>
    /// <typeparam name="T">The format's frame metadata type.</typeparam>
    public T? GetFormatMetadata<T>()
        where T : class, IFormatMetadata => _formats.Get<T>();

    /// <summary>Attach or replace a format's per-frame metadata.</summary>
    /// <typeparam name="T">The format's frame metadata type.</typeparam>
    /// <param name="value">The metadata, or null to remove it.</param>
    public void SetFormatMetadata<T>(T? value)
        where T : class, IFormatMetadata => _formats.Set(value);

    /// <summary>A deep copy.</summary>
    public FrameMetadata Clone() => new()
    {
        _formats = _formats.Clone(),
        Duration = Duration,
        BlendMode = BlendMode,
        Disposal = Disposal,
        EncodedBounds = EncodedBounds,
        Palette = (Rgba8[]?)Palette?.Clone(),
    };
}

/// <summary>How an animation frame is combined with the canvas.</summary>
public enum FrameBlendMode : byte
{
    /// <summary>The frame replaces the pixels it covers.</summary>
    Source,

    /// <summary>The frame is composited over the canvas by its alpha.</summary>
    Over,
}

/// <summary>What happens to a frame's area before the next frame is drawn.</summary>
public enum FrameDisposal : byte
{
    /// <summary>Nothing: the frame stays on the canvas.</summary>
    None,

    /// <summary>The area is cleared to the background (transparent).</summary>
    Background,

    /// <summary>The area is restored to what it was before the frame.</summary>
    Previous,
}

/// <summary>Whether an animation's colours come from one table or a table per frame.</summary>
public enum ColorTableMode : byte
{
    /// <summary>
    /// One table for every frame, chosen from all frames together (for long animations, from an
    /// even selection of them). Smallest files.
    /// </summary>
    Global,

    /// <summary>A table per frame, chosen for that frame's pixels. Best colours per frame.</summary>
    Local,
}

/// <summary>Coding-independent code points for video signal type identification (ITU-T H.273).</summary>
/// <param name="ColorPrimaries">Colour primaries code point (1 = BT.709/sRGB, 9 = BT.2020, 12 = Display P3).</param>
/// <param name="TransferCharacteristics">Transfer characteristics code point (13 = sRGB, 16 = PQ, 18 = HLG).</param>
/// <param name="MatrixCoefficients">Matrix coefficients code point (0 = identity/RGB).</param>
/// <param name="FullRange">Whether the signal uses the full numeric range.</param>
public readonly record struct Cicp(byte ColorPrimaries, byte TransferCharacteristics, byte MatrixCoefficients, bool FullRange);

/// <summary>Format-specific metadata attached to an image or a frame.</summary>
public interface IFormatMetadata
{
    /// <summary>A deep copy.</summary>
    IFormatMetadata Clone();
}

/// <summary>A small set of format metadata objects keyed by their type.</summary>
internal struct FormatMetadataSet
{
    private List<IFormatMetadata>? _items;

    public readonly T? Get<T>()
        where T : class, IFormatMetadata
    {
        if (_items is null)
        {
            return null;
        }

        foreach (var item in _items)
        {
            if (item is T match)
            {
                return match;
            }
        }

        return null;
    }

    public void Set<T>(T? value)
        where T : class, IFormatMetadata
    {
        _items?.RemoveAll(i => i is T);
        if (value is not null)
        {
            (_items ??= []).Add(value);
        }
    }

    public readonly FormatMetadataSet Clone()
    {
        if (_items is null)
        {
            return default;
        }

        var copy = new List<IFormatMetadata>(_items.Count);
        foreach (var item in _items)
        {
            copy.Add(item.Clone());
        }

        return new FormatMetadataSet { _items = copy };
    }
}
