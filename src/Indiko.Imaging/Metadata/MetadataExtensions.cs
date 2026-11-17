using Indiko.Imaging.Icc;

namespace Indiko.Imaging.Metadata;

/// <summary>
/// Typed views of the profile blocks of <see cref="ImageMetadata"/>. The blocks stay bytes: a view
/// is parsed from them on request, and setting one writes its bytes back.
/// </summary>
public static class MetadataExtensions
{
    /// <summary>The EXIF block parsed, or null when there is none or it has no TIFF header. Damaged fields are skipped.</summary>
    public static ExifProfile? GetExifProfile(this ImageMetadata metadata)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        return metadata.Exif is { } exif && ExifProfile.TryParse(exif, out var profile) ? profile : null;
    }

    /// <summary>Replace the EXIF block with <paramref name="profile"/>'s bytes; null or an empty profile removes it.</summary>
    public static void SetExifProfile(this ImageMetadata metadata, ExifProfile? profile)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        metadata.Exif = profile is null || profile.IsEmpty ? null : profile.ToBytes();
    }

    /// <summary>The IPTC records parsed, or null when there are none.</summary>
    public static IptcProfile? GetIptcProfile(this ImageMetadata metadata)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        return metadata.Iptc is { } iptc ? IptcProfile.Parse(iptc) : null;
    }

    /// <summary>Replace the IPTC records with <paramref name="profile"/>'s bytes; null or an empty profile removes them.</summary>
    public static void SetIptcProfile(this ImageMetadata metadata, IptcProfile? profile)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        metadata.Iptc = profile is null || profile.DataSets.Count == 0 ? null : profile.ToBytes();
    }

    /// <summary>The ICC profile parsed, or null when there is none. Damaged tags are skipped.</summary>
    /// <exception cref="InvalidImageContentException">The profile cannot be read at all.</exception>
    public static IccProfile? GetIccProfile(this ImageMetadata metadata)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        return metadata.Icc is { Length: > 0 } icc ? IccProfile.Parse(icc, DecodeIntegrity.TolerateAncillary) : null;
    }

    /// <summary>
    /// Replace the ICC profile with <paramref name="profile"/>'s bytes; null removes it. The pixels
    /// are not converted: see <see cref="Image.ConvertColorProfile"/> for that.
    /// </summary>
    public static void SetIccProfile(this ImageMetadata metadata, IccProfile? profile)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        metadata.Icc = profile?.ToBytes();
    }

    /// <summary>The XMP packet, or null.</summary>
    public static XmpProfile? GetXmpProfile(this ImageMetadata metadata)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        return metadata.Xmp is { } xmp ? new XmpProfile(xmp) : null;
    }

    /// <summary>Replace the XMP packet with <paramref name="profile"/>'s bytes; null removes it.</summary>
    public static void SetXmpProfile(this ImageMetadata metadata, XmpProfile? profile)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        metadata.Xmp = profile?.ToBytes();
    }
}
