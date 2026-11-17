using Indiko.Imaging.Icc;

namespace Indiko.Imaging;

/// <content>Colour profile conversion.</content>
public sealed partial class Image
{
    /// <summary>The embedded colour profile, parsed, or null when there is none.</summary>
    /// <exception cref="InvalidImageContentException">The profile cannot be read at all.</exception>
    public IccProfile? GetColorProfile() =>
        Metadata.Icc is { Length: > 0 } bytes ? IccProfile.Parse(bytes, DecodeIntegrity.TolerateAncillary) : null;

    /// <summary>
    /// Convert the pixels of every frame, in place, from the embedded profile (sRGB when there
    /// is none) to <paramref name="destination"/>, and embed <paramref name="destination"/>.
    /// The storage stays as it is.
    /// </summary>
    /// <param name="destination">The profile to convert to; its colour space must fit the storage (RGB or grey).</param>
    /// <param name="intent">The rendering intent.</param>
    /// <param name="options">Transform settings; the defaults when null.</param>
    /// <exception cref="ArgumentException">The profiles' channels do not fit the pixels.</exception>
    /// <exception cref="InvalidImageContentException">A profile has no usable transform.</exception>
    public void ConvertColorProfile(IccProfile destination, IccRenderingIntent intent = IccRenderingIntent.Perceptual, IccTransformOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(destination);
        ThrowIfDisposed();
        var source = GetColorProfile() ?? IccProfile.SrgbInstance;
        new IccTransform(source, destination, intent, options).Apply(this);
        Metadata.Icc = destination.ToBytes();
    }
}
