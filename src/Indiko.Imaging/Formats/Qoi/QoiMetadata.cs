namespace Indiko.Imaging.Formats.Qoi;

/// <summary>
/// What a QOI header states: read on decode, and used by <see cref="QoiEncoder"/> for settings not
/// set explicitly, so that a file is written back with the channels and colour space it had.
/// </summary>
public sealed class QoiMetadata : IFormatMetadata
{
    /// <summary>The channel count the header declared: <see cref="QoiChannels.Rgb"/> or <see cref="QoiChannels.Rgba"/>.</summary>
    public QoiChannels Channels { get; set; } = QoiChannels.Rgba;

    /// <summary>The colour-space byte.</summary>
    public QoiColorSpace ColorSpace { get; set; }

    /// <inheritdoc/>
    public IFormatMetadata Clone() => new QoiMetadata { Channels = Channels, ColorSpace = ColorSpace };
}
