using System.Collections;
using Indiko.Imaging.Memory;

namespace Indiko.Imaging;

/// <summary>One frame of an image: its pixels and per-frame metadata.</summary>
public sealed class ImageFrame : IDisposable
{
    internal ImageFrame(PixelBuffer pixels, FrameMetadata? metadata = null)
    {
        Pixels = pixels;
        Metadata = metadata ?? new FrameMetadata();
    }

    /// <summary>The pixels.</summary>
    public PixelBuffer Pixels { get; internal set; }

    /// <summary>Per-frame metadata.</summary>
    public FrameMetadata Metadata { get; }

    /// <summary>Width in pixels.</summary>
    public int Width => Pixels.Width;

    /// <summary>Height in pixels.</summary>
    public int Height => Pixels.Height;

    /// <summary>The storage of each pixel.</summary>
    public PixelFormat Format => Pixels.Format;

    /// <summary>One row of raw pixel bytes.</summary>
    public Span<byte> GetRow(int y) => Pixels.GetRow(y);

    /// <summary>One row as typed pixels.</summary>
    public Span<TPixel> GetRow<TPixel>(int y)
        where TPixel : unmanaged, IPixel => Pixels.GetRow<TPixel>(y);

    /// <inheritdoc/>
    public void Dispose() => Pixels.Dispose();
}

/// <summary>The frames of an image. There is always at least one; all share size and format.</summary>
public sealed class FrameCollection : IReadOnlyList<ImageFrame>
{
    private readonly List<ImageFrame> _frames;
    private readonly Image _image;

    internal FrameCollection(Image image, IEnumerable<ImageFrame> frames)
    {
        _image = image;
        _frames = [.. frames];
        if (_frames.Count == 0)
        {
            throw new ArgumentException("An image needs at least one frame.", nameof(frames));
        }
    }

    /// <inheritdoc/>
    public int Count => _frames.Count;

    /// <summary>The first frame.</summary>
    public ImageFrame Root => _frames[0];

    /// <inheritdoc/>
    public ImageFrame this[int index] => _frames[index];

    /// <summary>Append a frame made from pixels, which must match the image's size and format.</summary>
    public ImageFrame Add(PixelBuffer pixels, FrameMetadata? metadata = null) => Insert(_frames.Count, pixels, metadata);

    /// <summary>Insert a frame made from pixels, which must match the image's size and format.</summary>
    public ImageFrame Insert(int index, PixelBuffer pixels, FrameMetadata? metadata = null)
    {
        ArgumentNullException.ThrowIfNull(pixels);
        if (pixels.Width != _image.Width || pixels.Height != _image.Height || pixels.Format != _image.Format)
        {
            throw new ArgumentException(
                $"A frame of {pixels.Width}×{pixels.Height} {pixels.Format} does not fit an image of {_image.Width}×{_image.Height} {_image.Format}.",
                nameof(pixels));
        }

        var frame = new ImageFrame(pixels, metadata);
        _frames.Insert(index, frame);
        return frame;
    }

    /// <summary>Append a copy of a frame of this image.</summary>
    public ImageFrame AddCopyOf(int index) =>
        Add(_frames[index].Pixels.Clone(_image.Configuration.Allocator), _frames[index].Metadata.Clone());

    /// <summary>Remove and dispose a frame. The last frame cannot be removed.</summary>
    public void RemoveAt(int index)
    {
        if (_frames.Count == 1)
        {
            throw new InvalidOperationException("The last frame of an image cannot be removed.");
        }

        var frame = _frames[index];
        _frames.RemoveAt(index);
        frame.Dispose();
    }

    /// <summary>Move a frame to another position.</summary>
    public void Move(int from, int to)
    {
        var frame = _frames[from];
        _frames.RemoveAt(from);
        _frames.Insert(to, frame);
    }

    /// <summary>Take a frame out of this image as an image of its own.</summary>
    public Image Export(int index)
    {
        if (_frames.Count == 1)
        {
            throw new InvalidOperationException("The last frame of an image cannot be exported; clone the image instead.");
        }

        var frame = _frames[index];
        _frames.RemoveAt(index);
        return new Image(_image.Configuration, [frame], _image.Metadata.Clone());
    }

    /// <inheritdoc/>
    public IEnumerator<ImageFrame> GetEnumerator() => _frames.GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    internal void ReplaceAll(IEnumerable<PixelBuffer> buffers)
    {
        var i = 0;
        foreach (var buffer in buffers)
        {
            var old = _frames[i].Pixels;
            _frames[i].Pixels = buffer;
            if (!ReferenceEquals(old, buffer))
            {
                old.Dispose();
            }

            i++;
        }
    }
}
