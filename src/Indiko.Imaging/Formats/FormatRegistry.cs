namespace Indiko.Imaging.Formats;

/// <summary>The formats a configuration knows.</summary>
public sealed class FormatRegistry
{
    private readonly List<ImageFormat> _formats = [];
    private int _headerSize;

    /// <summary>The registered formats, in detection order.</summary>
    public IReadOnlyList<ImageFormat> Formats => _formats;

    /// <summary>A registry of every built-in format.</summary>
    public static FormatRegistry CreateDefault()
    {
        var registry = new FormatRegistry();
        foreach (var format in ImageFormats.All)
        {
            registry.Add(format);
        }

        return registry;
    }

    /// <summary>Register a format. Formats with a signature are always tried before weak matches.</summary>
    public void Add(ImageFormat format)
    {
        ArgumentNullException.ThrowIfNull(format);
        if (_formats.Contains(format))
        {
            return;
        }

        var index = format.IsWeakMatch ? _formats.Count : _formats.FindIndex(f => f.IsWeakMatch);
        _formats.Insert(index < 0 ? _formats.Count : index, format);
        _headerSize = Math.Max(_headerSize, format.HeaderSize);
    }

    /// <summary>The format of content starting with <paramref name="header"/>, or null.</summary>
    public ImageFormat? Detect(ReadOnlySpan<byte> header)
    {
        foreach (var format in _formats)
        {
            if (format.IsMatch(header))
            {
                return format;
            }
        }

        return null;
    }

    internal ImageFormat? Detect(ImageSource source)
    {
        Span<byte> header = stackalloc byte[Math.Max(_headerSize, 1)];
        var n = source.ReadAt(0, header);
        return Detect(header[..n]);
    }

    /// <summary>The format registered for a file extension (with or without the dot), or null.</summary>
    public ImageFormat? FindByExtension(string extension)
    {
        ArgumentNullException.ThrowIfNull(extension);
        var bare = extension.TrimStart('.');
        return _formats.FirstOrDefault(f => f.Extensions.Contains(bare, StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>The format registered for a MIME type, or null.</summary>
    public ImageFormat? FindByMimeType(string mimeType) =>
        _formats.FirstOrDefault(f => f.MimeTypes.Contains(mimeType, StringComparer.OrdinalIgnoreCase));
}
