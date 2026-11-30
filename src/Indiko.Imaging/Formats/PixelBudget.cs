using Indiko.Imaging.Memory;

namespace Indiko.Imaging.Formats;

/// <summary>
/// Holds one decode to <see cref="LoadOptions.MaxPixels"/>: every frame a decoder outputs is
/// claimed here before its memory is allocated, so a file that declares more pixels than allowed,
/// in one frame or over many, is rejected while it has cost nothing.
/// </summary>
/// <remarks>
/// A file's header is only a claim. Without a limit a few hostile bytes can ask for gigabytes, and
/// most formats cannot tell before decoding whether their data will fill what they declare.
/// </remarks>
internal sealed class PixelBudget(LoadOptions options)
{
    private long _claimed;

    /// <summary>
    /// Claim a frame of <paramref name="width"/> × <paramref name="height"/> pixels of
    /// <paramref name="format"/>, and allocate it from the configured allocator.
    /// </summary>
    /// <exception cref="InvalidImageContentException">The frame is empty, or takes the decode past the limit.</exception>
    public PixelBuffer Allocate(int width, int height, PixelFormat format, bool clear)
    {
        Claim(width, height, format);
        var configuration = options.Configuration;
        return PixelBuffer.Allocate(configuration.Allocator, width, height, format, clear, configuration.PreferContiguousBuffers);
    }

    /// <summary>Claim a frame without allocating it here.</summary>
    /// <exception cref="InvalidImageContentException">The frame is empty, or takes the decode past the limit.</exception>
    public void Claim(long width, long height, PixelFormat format)
    {
        if (width <= 0 || height <= 0)
        {
            throw new InvalidImageContentException($"An image of {width}×{height} pixels is invalid.");
        }

        if (width * format.BytesPerPixel > int.MaxValue)
        {
            throw new InvalidImageContentException($"An image {width} pixels wide has rows of more than 2 GiB.");
        }

        var total = _claimed + width * height;
        if (total > options.MaxPixels || total < 0)
        {
            throw new InvalidImageContentException(_claimed == 0
                ? $"The image declares {width}×{height} pixels, more than the {options.MaxPixels:N0} LoadOptions.MaxPixels allows."
                : $"The image's frames declare more than the {options.MaxPixels:N0} pixels LoadOptions.MaxPixels allows.");
        }

        _claimed = total;
    }

    /// <summary>
    /// The options for a nested decode whose output this decode keeps alive alongside its own,
    /// such as the icons an animated cursor is made of: limited to what is left.
    /// </summary>
    public LoadOptions Remaining => options with { MaxPixels = options.MaxPixels - _claimed };

    /// <summary>Count pixels a nested decode with <see cref="Remaining"/> has already allocated.</summary>
    public void Add(int width, int height) => _claimed += (long)width * height;

    /// <summary>Allocate one frame for a decode that outputs only one.</summary>
    public static PixelBuffer AllocateSingle(LoadOptions options, int width, int height, PixelFormat format, bool clear) =>
        new PixelBudget(options).Allocate(width, height, format, clear);
}
