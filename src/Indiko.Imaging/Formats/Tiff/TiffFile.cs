namespace Indiko.Imaging.Formats.Tiff;

/// <summary>What a TIFF page is, from its NewSubfileType tag and photometric interpretation.</summary>
[Flags]
public enum TiffPageKind
{
    /// <summary>An ordinary image.</summary>
    Image = 0,

    /// <summary>A reduced-resolution copy of another page, such as a thumbnail or a pyramid level.</summary>
    ReducedResolution = 1,

    /// <summary>One page of a multi-page document.</summary>
    DocumentPage = 2,

    /// <summary>A transparency mask for the page before it: 1 marks opaque pixels.</summary>
    TransparencyMask = 4,
}

/// <summary>
/// The pages of a TIFF file, one by one. Unlike <see cref="Image.Load(byte[], LoadOptions?)"/>,
/// which returns frames of one size and storage, every page is available here, of whatever size
/// and kind.
/// </summary>
/// <example><code>
/// using var file = TiffFile.Open("scan.tif");
/// for (var i = 0; i &lt; file.PageCount; i++)
/// {
///     using var page = file.LoadPage(i);
/// }
/// </code></example>
public sealed class TiffFile : IDisposable
{
    private readonly ImageSource _source;
    private readonly Stream? _ownedStream;
    private readonly TiffReader _reader;
    private readonly List<long> _offsets;
    private readonly LoadOptions _options;
    private readonly TiffPage?[] _pages;

    private TiffFile(ImageSource source, Stream? ownedStream, LoadOptions? options)
    {
        _source = source;
        _ownedStream = ownedStream;
        _options = options ?? LoadOptions.Default;
        try
        {
            if (!ImageFormats.Tiff.IsMatch(Header(source)))
            {
                throw new UnknownImageFormatException("The content is not a TIFF file.");
            }

            _reader = new TiffReader(source);
            _offsets = _reader.PageOffsets(TiffDecoder.MaxPages, _options.Integrity == DecodeIntegrity.Strict);
            _pages = new TiffPage?[_offsets.Count];
        }
        catch
        {
            source.Dispose();
            ownedStream?.Dispose();
            throw;
        }
    }

    private static byte[] Header(ImageSource source)
    {
        var header = new byte[4];
        return source.ReadAt(0, header) == 4 ? header : [];
    }

    /// <summary>Open TIFF content held in memory. The memory must stay unchanged while the file is open.</summary>
    /// <exception cref="UnknownImageFormatException">The content is not TIFF.</exception>
    /// <exception cref="InvalidImageContentException">The directory chain is malformed.</exception>
    public static TiffFile Open(ReadOnlyMemory<byte> data, LoadOptions? options = null) => new(ImageSource.FromMemory(data), null, options);

    /// <summary>Open TIFF content from a stream, read from its current position. The stream must stay open while the file is.</summary>
    public static TiffFile Open(Stream stream, LoadOptions? options = null) =>
        new(ImageSource.FromStream(stream, (options ?? LoadOptions.Default).Configuration), null, options);

    /// <summary>Open a TIFF file.</summary>
    public static TiffFile Open(string path, LoadOptions? options = null)
    {
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.RandomAccess);
        try
        {
            return new TiffFile(ImageSource.FromStream(stream, (options ?? LoadOptions.Default).Configuration), stream, options);
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    /// <summary>Number of pages: every directory in the file's chain.</summary>
    public int PageCount => _offsets.Count;

    private TiffPage Page(int index)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, PageCount);
        return _pages[index] ??= TiffPage.Read(_reader, _offsets[index]);
    }

    /// <summary>What kind of page <paramref name="index"/> is.</summary>
    public TiffPageKind GetPageKind(int index)
    {
        var page = Page(index);
        var kind = (TiffPageKind)(page.SubfileType & 7);
        return page.IsMask ? kind | TiffPageKind.TransparencyMask : kind;
    }

    /// <summary>Size, storage and metadata of page <paramref name="index"/>, without decoding it.</summary>
    /// <exception cref="ImageFormatNotSupportedException">The page uses a layout this decoder does not read.</exception>
    public ImageInfo GetPageInfo(int index)
    {
        var page = Page(index);
        return ((TiffFormat)ImageFormats.Tiff).Info(page, page.Storage, 1, _options);
    }

    /// <summary>Decode page <paramref name="index"/> as an image of one frame. A transparency mask decodes as 8-bit grey, 255 where opaque.</summary>
    public Image LoadPage(int index)
    {
        var page = Page(index);
        var cmyk = TiffDecoder.CmykProfile(page, _options);
        var pixels = TiffDecoder.DecodePage(_reader, page, _source.GetAllMemory(), _options, cmyk);
        var metadata = _options.SkipMetadata ? new ImageMetadata() : TiffDecoder.ReadMetadata(page.Ifd, _options);
        if (cmyk is not null)
        {
            metadata.Icc = null;
        }
        metadata.SourceFormat = ImageFormats.Tiff;
        TiffDecoder.Describe(metadata, page, _reader);
        return new Image(_options.Configuration, [new ImageFrame(pixels, TiffDecoder.Describe(page))], metadata);
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        _source.Dispose();
        _ownedStream?.Dispose();
    }
}
