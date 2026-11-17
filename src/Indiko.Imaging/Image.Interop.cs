using System.Buffers;
using Indiko.Imaging.Formats;
using Indiko.Imaging.Memory;

namespace Indiko.Imaging;

/// <summary>Wrapping foreign memory, asynchronous saving, data URIs, and row access to several images at once.</summary>
public sealed partial class Image
{
    // ---------------- wrapping ----------------

    /// <summary>
    /// An image over memory the image takes ownership of: disposing the image disposes
    /// <paramref name="owner"/>. Nothing is copied.
    /// </summary>
    /// <exception cref="ArgumentException">The memory is too small for the given geometry.</exception>
    public static Image Wrap(IMemoryOwner<byte> owner, int width, int height, PixelFormat format, int stride = 0, ImagingConfiguration? configuration = null)
    {
        ArgumentNullException.ThrowIfNull(owner);
        return new(configuration ?? ImagingConfiguration.Default, [new ImageFrame(PixelBuffer.Wrap(owner, width, height, format, stride))]);
    }

    /// <summary>
    /// An image over unmanaged memory, without copying. The caller keeps ownership: the memory must
    /// stay valid until the image is disposed, and disposing the image does not free it.
    /// </summary>
    /// <param name="address">The first byte of the first row.</param>
    /// <param name="length">The bytes available from <paramref name="address"/>.</param>
    /// <param name="width">Width in pixels.</param>
    /// <param name="height">Height in pixels.</param>
    /// <param name="format">The storage of each pixel.</param>
    /// <param name="stride">Bytes from one row to the next; 0 for packed rows.</param>
    /// <param name="configuration">The configuration; the default when null.</param>
    /// <exception cref="ArgumentException">The memory is too small for the given geometry.</exception>
    public static unsafe Image Wrap(void* address, int length, int width, int height, PixelFormat format, int stride = 0, ImagingConfiguration? configuration = null)
    {
        if (address is null)
        {
            throw new ArgumentNullException(nameof(address));
        }

        ArgumentOutOfRangeException.ThrowIfNegative(length);
        var memory = new UnmanagedMemory((byte*)address, length).Memory;
        return Wrap(memory, width, height, format, stride, configuration);
    }

    /// <summary>A memory manager over unmanaged memory it does not own. No finaliser: the caller frees the memory.</summary>
    private sealed unsafe class UnmanagedMemory(byte* start, int length) : MemoryManager<byte>
    {
        public override Span<byte> GetSpan() => new(start, length);

        public override MemoryHandle Pin(int elementIndex = 0)
        {
            ArgumentOutOfRangeException.ThrowIfGreaterThan((uint)elementIndex, (uint)length);
            return new MemoryHandle(start + elementIndex);
        }

        public override void Unpin()
        {
        }

        protected override void Dispose(bool disposing)
        {
        }
    }

    // ---------------- asynchronous saving ----------------

    /// <summary>
    /// Encode to a stream asynchronously. The image is encoded into memory first and then written
    /// with asynchronous I/O, so the destination is never written synchronously.
    /// </summary>
    public async Task SaveAsync(Stream destination, ImageEncoder encoder, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentNullException.ThrowIfNull(encoder);
        ThrowIfDisposed();
        using var buffer = new MemoryStream();
        encoder.Encode(this, buffer);
        cancellationToken.ThrowIfCancellationRequested();
        buffer.Position = 0;
        await buffer.CopyToAsync(destination, Configuration.StreamBufferSize, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Encode to a file asynchronously, choosing the format by the file's extension.</summary>
    public Task SaveAsync(string path, CancellationToken cancellationToken = default) =>
        SaveAsync(path, EncoderFor(path), cancellationToken);

    /// <summary>Encode to a file asynchronously with a given encoder.</summary>
    public async Task SaveAsync(string path, ImageEncoder encoder, CancellationToken cancellationToken = default)
    {
        var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, Configuration.StreamBufferSize, FileOptions.Asynchronous);
        await using (stream.ConfigureAwait(false))
        {
            await SaveAsync(stream, encoder, cancellationToken).ConfigureAwait(false);
        }
    }

    private ImageEncoder EncoderFor(string path)
    {
        var format = Configuration.Formats.FindByExtension(Path.GetExtension(path))
            ?? throw new ImageFormatNotSupportedException($"No format is registered for '{Path.GetExtension(path)}'.");
        return format.CreateEncoder() ?? throw new ImageFormatNotSupportedException($"Encoding {format.Name} is not available yet.");
    }

    // ---------------- data URIs ----------------

    /// <summary>The image encoded as a Base64 data URI (RFC 2397), for example <c>data:image/png;base64,…</c>.</summary>
    /// <param name="encoder">The encoder; PNG when null.</param>
    public string ToBase64DataUri(ImageEncoder? encoder = null)
    {
        encoder ??= ImageFormats.Png.CreateEncoder()!;
        using var buffer = new MemoryStream();
        Save(buffer, encoder);
        var mime = encoder.Format.MimeTypes.Count > 0 ? encoder.Format.MimeTypes[0] : "application/octet-stream";
        return $"data:{mime};base64,{Convert.ToBase64String(buffer.GetBuffer(), 0, (int)buffer.Length)}";
    }

    /// <summary>Decode an image from a Base64 data URI (RFC 2397). The format is detected from the content, not from the stated type.</summary>
    /// <exception cref="FormatException">The text is not a Base64 data URI.</exception>
    public static Image LoadDataUri(string dataUri, LoadOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(dataUri);
        var span = dataUri.AsSpan().Trim();
        var comma = span.IndexOf(',');
        if (!span.StartsWith("data:", StringComparison.OrdinalIgnoreCase) || comma < 0
            || !span[..comma].EndsWith(";base64", StringComparison.OrdinalIgnoreCase))
        {
            throw new FormatException("A Base64 data URI starts with 'data:' and has ';base64' before the comma.");
        }

        return Load(Convert.FromBase64String(span[(comma + 1)..].ToString()), options);
    }

    // ---------------- several images row by row ----------------

    /// <summary>Visit the rows of this image's root frame, top to bottom, as bytes in its storage.</summary>
    public void ProcessPixelRows(PixelRowsAction action)
    {
        ArgumentNullException.ThrowIfNull(action);
        ThrowIfDisposed();
        var a = Frames.Root.Pixels;
        for (var y = 0; y < a.Height; y++)
        {
            action(y, a.GetRow(y));
        }
    }

    /// <summary>
    /// Visit the rows of two images' root frames together, row <c>y</c> of each at once, as bytes in
    /// each image's own storage. The images must have the same height.
    /// </summary>
    /// <exception cref="ArgumentException">The heights differ.</exception>
    public void ProcessPixelRows(Image second, PixelRowsAction2 action)
    {
        ArgumentNullException.ThrowIfNull(second);
        ArgumentNullException.ThrowIfNull(action);
        ThrowIfDisposed();
        second.ThrowIfDisposed();
        SameHeight(second);
        var (a, b) = (Frames.Root.Pixels, second.Frames.Root.Pixels);
        for (var y = 0; y < a.Height; y++)
        {
            action(y, a.GetRow(y), b.GetRow(y));
        }
    }

    /// <summary>
    /// Visit the rows of three images' root frames together, row <c>y</c> of each at once, as bytes
    /// in each image's own storage. The images must have the same height.
    /// </summary>
    /// <exception cref="ArgumentException">The heights differ.</exception>
    public void ProcessPixelRows(Image second, Image third, PixelRowsAction3 action)
    {
        ArgumentNullException.ThrowIfNull(second);
        ArgumentNullException.ThrowIfNull(third);
        ArgumentNullException.ThrowIfNull(action);
        ThrowIfDisposed();
        second.ThrowIfDisposed();
        third.ThrowIfDisposed();
        SameHeight(second);
        SameHeight(third);
        var (a, b, c) = (Frames.Root.Pixels, second.Frames.Root.Pixels, third.Frames.Root.Pixels);
        for (var y = 0; y < a.Height; y++)
        {
            action(y, a.GetRow(y), b.GetRow(y), c.GetRow(y));
        }
    }

    private void SameHeight(Image other)
    {
        if (other.Height != Height)
        {
            throw new ArgumentException($"Rows are visited together only for images of the same height; {Height} and {other.Height} differ.", nameof(other));
        }
    }
}

/// <summary>Receives one row of one image.</summary>
/// <param name="y">The row.</param>
/// <param name="row">The row's bytes, in the image's storage.</param>
public delegate void PixelRowsAction(int y, Span<byte> row);

/// <summary>Receives row <paramref name="y"/> of two images.</summary>
/// <param name="y">The row.</param>
/// <param name="first">The first image's row.</param>
/// <param name="second">The second image's row.</param>
public delegate void PixelRowsAction2(int y, Span<byte> first, Span<byte> second);

/// <summary>Receives row <paramref name="y"/> of three images.</summary>
/// <param name="y">The row.</param>
/// <param name="first">The first image's row.</param>
/// <param name="second">The second image's row.</param>
/// <param name="third">The third image's row.</param>
public delegate void PixelRowsAction3(int y, Span<byte> first, Span<byte> second, Span<byte> third);
