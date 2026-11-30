using Indiko.Imaging.Formats;
using Indiko.Imaging.Memory;

namespace Indiko.Imaging;

/// <summary>A width and height in pixels.</summary>
public readonly record struct Size(int Width, int Height)
{
    /// <inheritdoc/>
    public override string ToString() => $"{Width}×{Height}";
}

/// <summary>How a decoder treats damaged content.</summary>
public enum DecodeIntegrity
{
    /// <summary>Any damage is an error.</summary>
    Strict,

    /// <summary>Damaged metadata and other ancillary data are skipped; damaged pixel data is an error.</summary>
    TolerateAncillary,

    /// <summary>Damaged pixel data is decoded as far as the format allows; the rest is left blank.</summary>
    TolerateImageData,
}

/// <summary>What a decoder does with an embedded colour profile.</summary>
public enum ColorProfileHandling
{
    /// <summary>Pixels stay as encoded; the profile is kept in the metadata.</summary>
    Preserve,

    /// <summary>As <see cref="Preserve"/>, but a profile equivalent to sRGB is replaced by a compact one.</summary>
    Compact,

    /// <summary>Pixels are converted to sRGB and the profile is dropped.</summary>
    ConvertToSrgb,
}

/// <summary>Library-wide settings: formats, memory, parallelism.</summary>
public sealed class ImagingConfiguration
{
    /// <summary>The configuration used when none is given: every built-in format, pooled native memory.</summary>
    public static ImagingConfiguration Default { get; } = new();

    /// <summary>The formats that can be detected, read and written.</summary>
    public FormatRegistry Formats { get; init; } = FormatRegistry.CreateDefault();

    /// <summary>Where pixel memory comes from.</summary>
    public ImageAllocator Allocator { get; init; } = ImageAllocator.Default;

    /// <summary>How many threads one operation may use. 1 disables parallelism.</summary>
    public int MaxDegreeOfParallelism { get; init; } = Environment.ProcessorCount;

    /// <summary>Hold each frame in one block, whatever its size. Costs large allocations; helps interop.</summary>
    public bool PreferContiguousBuffers { get; init; }

    /// <summary>Buffer size for reading and writing streams.</summary>
    public int StreamBufferSize { get; init; } = 64 * 1024;
}

/// <summary>Options for loading and identifying images.</summary>
public sealed record LoadOptions
{
    /// <summary>The defaults.</summary>
    public static LoadOptions Default { get; } = new();

    /// <summary>Settings for formats, memory and parallelism.</summary>
    public ImagingConfiguration Configuration { get; init; } = ImagingConfiguration.Default;

    /// <summary>
    /// Decode to no larger than this, keeping the aspect ratio, by the fastest route the format
    /// offers. Null decodes at full size.
    /// </summary>
    public Size? TargetSize { get; init; }

    /// <summary>Skip metadata entirely.</summary>
    public bool SkipMetadata { get; init; }

    /// <summary>Decode at most this many frames.</summary>
    public int MaxFrames { get; init; } = int.MaxValue;

    /// <summary>How damaged content is treated.</summary>
    public DecodeIntegrity Integrity { get; init; } = DecodeIntegrity.TolerateAncillary;

    /// <summary>What happens with an embedded colour profile.</summary>
    public ColorProfileHandling ColorProfiles { get; init; } = ColorProfileHandling.Preserve;

    /// <summary>The largest ancillary block a decoder accepts before treating it as damage, in bytes.</summary>
    public int MaxAncillaryBytes { get; init; } = 64 * 1024 * 1024;

    /// <summary>
    /// The most pixels one decode may produce, summed over its frames. A file that declares more
    /// is rejected with <see cref="InvalidImageContentException"/> before any pixel memory is
    /// allocated: a header is only a claim, and a few hostile bytes can otherwise ask for
    /// gigabytes. The default, 2^28, is one frame of 16384 × 16384; raise it for larger images.
    /// </summary>
    public long MaxPixels { get; init; } = 1L << 28;
}
