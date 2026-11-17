using Indiko.Imaging.Processing;

namespace Indiko.Imaging.Formats.Icon;

/// <summary>An entry of an icon or cursor directory as stored.</summary>
/// <param name="Width">Width in pixels.</param>
/// <param name="Height">Height in pixels.</param>
/// <param name="BitsPerPixel">Bits per pixel.</param>
/// <param name="IsPng">Whether the image is stored as PNG rather than as a bitmap with an AND mask.</param>
/// <param name="Hotspot">For a cursor, the hotspot; (0, 0) for an icon.</param>
public readonly record struct IconEntryInfo(int Width, int Height, int BitsPerPixel, bool IsPng, Point Hotspot);

/// <summary>
/// What an icon or cursor file holds besides the image decoded from it (its largest entry): every
/// entry's size, depth and storage, and the cursor hotspots. <see cref="IconEncoder"/> and
/// <see cref="CursorEncoder"/> use it for settings not set explicitly: the sizes to generate, the
/// storage and depth of bitmap entries, and the hotspot.
/// </summary>
public sealed class IconMetadata : IFormatMetadata
{
    /// <summary>Whether the file is a cursor.</summary>
    public bool IsCursor { get; set; }

    /// <summary>The entries in directory order.</summary>
    public List<IconEntryInfo> Entries { get; } = [];

    /// <inheritdoc/>
    public IFormatMetadata Clone()
    {
        var copy = new IconMetadata { IsCursor = IsCursor };
        copy.Entries.AddRange(Entries);
        return copy;
    }
}
