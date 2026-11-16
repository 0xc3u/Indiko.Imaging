namespace Indiko.Imaging.Formats;

/// <summary>An image file format: how to recognise it, and what can be done with it.</summary>
public abstract class ImageFormat
{
    /// <summary>Short name, e.g. "PNG".</summary>
    public abstract string Name { get; }

    /// <summary>MIME types, the preferred one first.</summary>
    public abstract IReadOnlyList<string> MimeTypes { get; }

    /// <summary>File extensions without the dot, lower case, the preferred one first.</summary>
    public abstract IReadOnlyList<string> Extensions { get; }

    /// <summary>How many leading bytes <see cref="IsMatch"/> needs.</summary>
    public abstract int HeaderSize { get; }

    /// <summary>Whether content starting with <paramref name="header"/> is in this format.</summary>
    /// <param name="header">The first bytes of the content; may be shorter than <see cref="HeaderSize"/> for tiny files.</param>
    public abstract bool IsMatch(ReadOnlySpan<byte> header);

    /// <summary>Whether size and metadata can be read without decoding.</summary>
    public virtual bool CanIdentify => false;

    /// <summary>Whether pixels can be decoded.</summary>
    public virtual bool CanDecode => false;

    /// <summary>Whether images can be encoded in this format.</summary>
    public virtual bool CanEncode => false;

    /// <summary>A new encoder with default settings, or null if the format cannot be encoded yet.</summary>
    public virtual ImageEncoder? CreateEncoder() => null;

    /// <summary>
    /// Formats without a signature match weakly. They are tried after every format with one, so
    /// that a plausibility check never claims a file another format recognises exactly.
    /// </summary>
    internal virtual bool IsWeakMatch => false;

    internal virtual ImageInfo Identify(ImageSource source, LoadOptions options) =>
        throw new ImageFormatNotSupportedException($"Identifying {Name} is not available yet.");

    internal virtual Image Decode(ImageSource source, LoadOptions options) =>
        throw new ImageFormatNotSupportedException($"Decoding {Name} is not available yet.");

    /// <inheritdoc/>
    public override string ToString() => Name;
}

/// <summary>Writes an image in one format.</summary>
public abstract class ImageEncoder
{
    /// <summary>The format written.</summary>
    public abstract ImageFormat Format { get; }

    /// <summary>Write no metadata.</summary>
    public bool SkipMetadata { get; init; }

    /// <summary>Encode <paramref name="image"/> to <paramref name="destination"/>.</summary>
    public void Encode(Image image, Stream destination)
    {
        ArgumentNullException.ThrowIfNull(image);
        ArgumentNullException.ThrowIfNull(destination);
        EncodeCore(image, destination);
    }

    /// <summary>Encode. Arguments are checked.</summary>
    protected abstract void EncodeCore(Image image, Stream destination);
}

/// <summary>What identification reads: everything but the pixels.</summary>
public sealed record ImageInfo
{
    /// <summary>The format.</summary>
    public required ImageFormat Format { get; init; }

    /// <summary>Width in pixels. For multi-image formats, of the image a decoder would return first.</summary>
    public required int Width { get; init; }

    /// <summary>Height in pixels.</summary>
    public required int Height { get; init; }

    /// <summary>The storage a decoder will produce.</summary>
    public required PixelFormat PixelFormat { get; init; }

    /// <summary>Bits per pixel as stored in the file.</summary>
    public required int BitsPerPixel { get; init; }

    /// <summary>Number of frames or pages; 1 for still images.</summary>
    public int FrameCount { get; init; } = 1;

    /// <summary>Metadata found in the header.</summary>
    public ImageMetadata Metadata { get; init; } = new();

    /// <summary>Width and height.</summary>
    public Size Size => new(Width, Height);
}
