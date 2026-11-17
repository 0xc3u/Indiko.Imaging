using Indiko.Imaging.Conversion;
using Indiko.Imaging.Formats;
using Indiko.Imaging.Memory;
using Indiko.Imaging.Processing;

namespace Indiko.Imaging;

/// <summary>
/// An image: one or more frames of the same size and <see cref="PixelFormat"/>, and the
/// metadata that came with them.
/// </summary>
public sealed partial class Image : IDisposable
{
    private bool _disposed;

    internal Image(ImagingConfiguration configuration, IEnumerable<ImageFrame> frames, ImageMetadata? metadata = null)
    {
        Configuration = configuration;
        Frames = new FrameCollection(this, frames);
        Metadata = metadata ?? new ImageMetadata();
    }

    /// <summary>Settings for formats, memory and parallelism used by this image.</summary>
    public ImagingConfiguration Configuration { get; }

    /// <summary>The frames; at least one.</summary>
    public FrameCollection Frames { get; }

    /// <summary>Metadata.</summary>
    public ImageMetadata Metadata { get; }

    /// <summary>Width in pixels.</summary>
    public int Width => Frames.Root.Width;

    /// <summary>Height in pixels.</summary>
    public int Height => Frames.Root.Height;

    /// <summary>Width and height.</summary>
    public Size Size => new(Width, Height);

    /// <summary>The storage of each pixel.</summary>
    public PixelFormat Format => Frames.Root.Format;

    // ---------------- creation ----------------

    /// <summary>A blank image, filled with zeros (transparent black, or black without alpha).</summary>
    public static Image Create(int width, int height, PixelFormat format, ImagingConfiguration? configuration = null)
    {
        configuration ??= ImagingConfiguration.Default;
        var buffer = PixelBuffer.Allocate(configuration.Allocator, width, height, format, clear: true, configuration.PreferContiguousBuffers);
        return new Image(configuration, [new ImageFrame(buffer)]);
    }

    /// <summary>An image filled with one colour, given as float RGBA (0..1, straight alpha).</summary>
    public static Image Create(int width, int height, PixelFormat format, RgbaF fill, ImagingConfiguration? configuration = null)
    {
        configuration ??= ImagingConfiguration.Default;
        var buffer = PixelBuffer.Allocate(configuration.Allocator, width, height, format, clear: false, configuration.PreferContiguousBuffers);
        Span<byte> pixel = stackalloc byte[format.BytesPerPixel];
        Span<float> rgba = [fill.R, fill.G, fill.B, fill.A];
        PixelConverter.Convert(ExchangeFormat.RgbaF32, System.Runtime.InteropServices.MemoryMarshal.AsBytes(rgba), format, pixel, 1);
        for (var y = 0; y < height; y++)
        {
            var row = buffer.GetRow(y);
            for (var x = 0; x < row.Length; x += pixel.Length)
            {
                pixel.CopyTo(row[x..]);
            }
        }

        return new Image(configuration, [new ImageFrame(buffer)]);
    }

    /// <summary>
    /// An image holding a copy of pixel data in any exchange layout. The image's format is the
    /// storage that holds that layout without loss.
    /// </summary>
    /// <param name="pixels">The pixels, rows top to bottom.</param>
    /// <param name="width">Pixels per row.</param>
    /// <param name="height">Rows.</param>
    /// <param name="layout">The layout of <paramref name="pixels"/>.</param>
    /// <param name="stride">Bytes from one row to the next; 0 for tightly packed rows.</param>
    /// <param name="configuration">Settings; the default when null.</param>
    public static Image FromPixels(ReadOnlySpan<byte> pixels, int width, int height, ExchangeFormat layout, int stride = 0, ImagingConfiguration? configuration = null)
    {
        configuration ??= ImagingConfiguration.Default;
        var bpp = PixelConverter.BytesPerPixel(layout);
        var rowBytes = width * bpp;
        stride = stride == 0 ? rowBytes : stride;
        if (stride < rowBytes || pixels.Length < (long)stride * (height - 1) + rowBytes)
        {
            throw new ArgumentException($"The data is too small for {width}×{height} {layout} with stride {stride}.", nameof(pixels));
        }

        var format = PixelConverter.StorageFor(layout);
        var buffer = PixelBuffer.Allocate(configuration.Allocator, width, height, format, clear: false, configuration.PreferContiguousBuffers);
        var convert = PixelConverter.Resolve(layout, format);
        unsafe
        {
            fixed (byte* start = pixels)
            {
                // A span cannot cross into the parallel bands; the pointer and length can.
                var source = (nint)start;
                var length = pixels.Length;
                new PassContext(configuration).ForBands(height, rowBytes, (from, to) =>
                {
                    var all = new ReadOnlySpan<byte>((void*)source, length);
                    for (var y = from; y < to; y++)
                    {
                        convert(all.Slice(y * stride, rowBytes), buffer.GetRow(y), width);
                    }
                });
            }
        }

        return new Image(configuration, [new ImageFrame(buffer)]);
    }

    /// <summary>
    /// An image over existing memory, without copying. The caller keeps ownership: the memory
    /// must outlive the image, and disposing the image does not release it.
    /// </summary>
    public static Image Wrap(Memory<byte> memory, int width, int height, PixelFormat format, int stride = 0, ImagingConfiguration? configuration = null) =>
        new(configuration ?? ImagingConfiguration.Default, [new ImageFrame(PixelBuffer.Wrap(memory, width, height, format, stride))]);

    // ---------------- reading ----------------

    /// <summary>Decode an image from bytes in memory.</summary>
    /// <exception cref="UnknownImageFormatException">No known format matches.</exception>
    /// <exception cref="InvalidImageContentException">The content is malformed.</exception>
    /// <exception cref="ImageFormatNotSupportedException">The format cannot be decoded yet.</exception>
    public static Image Load(ReadOnlyMemory<byte> data, LoadOptions? options = null)
    {
        options ??= LoadOptions.Default;
        using var source = ImageSource.FromMemory(data);
        return Decode(source, options);
    }

    /// <summary>Decode an image from a byte array.</summary>
    public static Image Load(byte[] data, LoadOptions? options = null) => Load(data.AsMemory(), options);

    /// <summary>Decode an image from a stream, which need not be seekable. Reads from the current position.</summary>
    public static Image Load(Stream stream, LoadOptions? options = null)
    {
        options ??= LoadOptions.Default;
        using var source = ImageSource.FromStream(stream, options.Configuration);
        return Decode(source, options);
    }

    /// <summary>Decode an image file.</summary>
    public static Image Load(string path, LoadOptions? options = null)
    {
        options ??= LoadOptions.Default;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, options.Configuration.StreamBufferSize, FileOptions.SequentialScan);
        return Load(stream, options);
    }

    /// <summary>Decode an image from a stream asynchronously.</summary>
    public static async Task<Image> LoadAsync(Stream stream, LoadOptions? options = null, CancellationToken cancellationToken = default)
    {
        options ??= LoadOptions.Default;
        using var source = await ImageSource.FromStreamAsync(stream, options.Configuration, cancellationToken).ConfigureAwait(false);
        return Decode(source, options);
    }

    /// <summary>Decode an image file asynchronously: the file is read with asynchronous I/O, then decoded.</summary>
    public static async Task<Image> LoadAsync(string path, LoadOptions? options = null, CancellationToken cancellationToken = default)
    {
        options ??= LoadOptions.Default;
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, options.Configuration.StreamBufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
        await using (stream.ConfigureAwait(false))
        {
            return await LoadAsync(stream, options, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Read size, format and metadata without decoding pixels.</summary>
    public static ImageInfo Identify(ReadOnlyMemory<byte> data, LoadOptions? options = null)
    {
        options ??= LoadOptions.Default;
        using var source = ImageSource.FromMemory(data);
        return Identify(source, options);
    }

    /// <summary>Read size, format and metadata without decoding pixels.</summary>
    public static ImageInfo Identify(byte[] data, LoadOptions? options = null) => Identify(data.AsMemory(), options);

    /// <summary>Read size, format and metadata from a stream without decoding pixels.</summary>
    public static ImageInfo Identify(Stream stream, LoadOptions? options = null)
    {
        options ??= LoadOptions.Default;
        using var source = ImageSource.FromStream(stream, options.Configuration, forIdentify: true);
        return Identify(source, options);
    }

    /// <summary>Read size, format and metadata of a file without decoding pixels.</summary>
    public static ImageInfo Identify(string path, LoadOptions? options = null)
    {
        options ??= LoadOptions.Default;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.RandomAccess);
        return Identify(stream, options);
    }

    /// <summary>The format of the content, or null if none matches.</summary>
    public static ImageFormat? DetectFormat(ReadOnlySpan<byte> header, ImagingConfiguration? configuration = null) =>
        (configuration ?? ImagingConfiguration.Default).Formats.Detect(header);

    private static Image Decode(ImageSource source, LoadOptions options)
    {
        var format = options.Configuration.Formats.Detect(source) ?? throw new UnknownImageFormatException();
        if (!format.CanDecode)
        {
            throw new ImageFormatNotSupportedException($"Decoding {format.Name} is not available yet.");
        }

        var image = format.Decode(source, options);
        image.Metadata.SourceFormat = format;
        try
        {
            Icc.IccDecodeHandling.Apply(image, options);
        }
        catch
        {
            image.Dispose();
            throw;
        }

        return image;
    }

    private static ImageInfo Identify(ImageSource source, LoadOptions options)
    {
        var format = options.Configuration.Formats.Detect(source) ?? throw new UnknownImageFormatException();
        if (!format.CanIdentify)
        {
            throw new ImageFormatNotSupportedException($"Identifying {format.Name} is not available yet.");
        }

        return format.Identify(source, options);
    }

    // ---------------- writing ----------------

    /// <summary>Encode to a stream.</summary>
    public void Save(Stream destination, ImageEncoder encoder)
    {
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentNullException.ThrowIfNull(encoder);
        ThrowIfDisposed();
        encoder.Encode(this, destination);
    }

    /// <summary>Encode to a file, choosing the format by the file's extension.</summary>
    public void Save(string path)
    {
        var format = Configuration.Formats.FindByExtension(Path.GetExtension(path))
            ?? throw new ImageFormatNotSupportedException($"No format is registered for '{Path.GetExtension(path)}'.");
        Save(path, format.CreateEncoder() ?? throw new ImageFormatNotSupportedException($"Encoding {format.Name} is not available yet."));
    }

    /// <summary>Encode to a file with a given encoder.</summary>
    public void Save(string path, ImageEncoder encoder)
    {
        using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, Configuration.StreamBufferSize);
        Save(stream, encoder);
    }

    // ---------------- pixels ----------------

    /// <summary>A deep copy.</summary>
    public Image Clone()
    {
        ThrowIfDisposed();
        return new Image(
            Configuration,
            Frames.Select(f => new ImageFrame(f.Pixels.Clone(Configuration.Allocator), f.Metadata.Clone())).ToArray(),
            Metadata.Clone());
    }

    /// <summary>A copy in another storage.</summary>
    public Image ConvertTo(PixelFormat format) => Derive(p => p.ConvertTo(format));

    /// <summary>Copy one frame's pixels out in any exchange layout.</summary>
    /// <param name="destination">Receives the pixels, rows top to bottom.</param>
    /// <param name="layout">The layout to write.</param>
    /// <param name="frame">Which frame.</param>
    /// <param name="stride">Bytes from one row to the next in <paramref name="destination"/>; 0 for tightly packed.</param>
    public void CopyPixels(Span<byte> destination, ExchangeFormat layout, int frame = 0, int stride = 0)
    {
        ThrowIfDisposed();
        var rowBytes = Width * PixelConverter.BytesPerPixel(layout);
        stride = stride == 0 ? rowBytes : stride;
        if (stride < rowBytes || destination.Length < (long)stride * (Height - 1) + rowBytes)
        {
            throw new ArgumentException($"The destination is too small for {Width}×{Height} {layout}.", nameof(destination));
        }

        var pixels = Frames[frame].Pixels;
        var convert = PixelConverter.Resolve(Format, layout);
        var width = Width;
        unsafe
        {
            fixed (byte* start = destination)
            {
                // A span cannot cross into the parallel bands; the pointer and length can.
                var target = (nint)start;
                var length = destination.Length;
                new PassContext(Configuration).ForBands(Height, rowBytes, (from, to) =>
                {
                    var all = new Span<byte>((void*)target, length);
                    for (var y = from; y < to; y++)
                    {
                        convert(pixels.GetRow(y), all.Slice(y * stride, rowBytes), width);
                    }
                });
            }
        }
    }

    // ---------------- processing ----------------

    /// <summary>Process this image in place.</summary>
    /// <example><code>image.Apply(p => p.Brightness(1.1f).Contrast(1.2f).Grayscale());</code></example>
    public void Apply(Action<ProcessingBuilder> describe)
    {
        ArgumentNullException.ThrowIfNull(describe);
        ThrowIfDisposed();
        var builder = new ProcessingBuilder();
        describe(builder);
        Planner.Run(this, builder.Steps, inPlace: true);
    }

    /// <summary>A processed copy. This image is not touched.</summary>
    public Image Derive(Action<ProcessingBuilder> describe)
    {
        ArgumentNullException.ThrowIfNull(describe);
        ThrowIfDisposed();
        var builder = new ProcessingBuilder();
        describe(builder);
        var result = new Image(
            Configuration,
            Frames.Select(f => new ImageFrame(f.Pixels, f.Metadata.Clone())).ToArray(),
            Metadata.Clone());
        Planner.Run(result, builder.Steps, inPlace: false);
        return result;
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        foreach (var frame in Frames)
        {
            frame.Dispose();
        }
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);
}
