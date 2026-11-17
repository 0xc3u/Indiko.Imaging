using System.Buffers;
using System.Runtime.CompilerServices;

namespace Indiko.Imaging.Memory;

/// <summary>
/// The pixels of one frame: rows of a fixed <see cref="PixelFormat"/>, held in one or more
/// segments of whole rows.
/// </summary>
public sealed class PixelBuffer : IDisposable
{
    private readonly Memory<byte>[] _segments;
    private readonly IMemoryOwner<byte>[]? _owners;
    private readonly int _rowsPerSegment;
    private bool _disposed;

    private PixelBuffer(int width, int height, PixelFormat format, int stride, Memory<byte>[] segments, IMemoryOwner<byte>[]? owners, int rowsPerSegment)
    {
        Width = width;
        Height = height;
        Format = format;
        Stride = stride;
        _segments = segments;
        _owners = owners;
        _rowsPerSegment = rowsPerSegment;
    }

    /// <summary>Pixels per row.</summary>
    public int Width { get; }

    /// <summary>Rows.</summary>
    public int Height { get; }

    /// <summary>The storage of each pixel.</summary>
    public PixelFormat Format { get; }

    /// <summary>Bytes from the start of one row to the start of the next.</summary>
    public int Stride { get; }

    /// <summary>Bytes of pixel data in one row: width × bytes per pixel.</summary>
    public int RowBytes => Width * Format.BytesPerPixel;

    /// <summary>Number of segments the rows are held in.</summary>
    public int SegmentCount => _segments.Length;

    /// <summary>Allocate a buffer.</summary>
    /// <exception cref="ArgumentOutOfRangeException">A dimension is not positive, or a row exceeds 2 GiB.</exception>
    public static PixelBuffer Allocate(ImageAllocator allocator, int width, int height, PixelFormat format, bool clear, bool contiguous = false)
    {
        ArgumentNullException.ThrowIfNull(allocator);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);

        var rowBytes = (long)width * format.BytesPerPixel;
        if (rowBytes > int.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(width), "A single row exceeds 2 GiB.");
        }

        var stride = (int)rowBytes;
        var rowsPerSegment = contiguous
            ? height
            : (int)Math.Clamp(allocator.MaxBlockBytes / rowBytes, 1, height);
        if ((long)rowsPerSegment * stride > int.MaxValue)
        {
            rowsPerSegment = (int)(int.MaxValue / rowBytes);
        }

        var count = (height + rowsPerSegment - 1) / rowsPerSegment;
        var owners = new IMemoryOwner<byte>[count];
        var segments = new Memory<byte>[count];
        try
        {
            for (var i = 0; i < count; i++)
            {
                var rows = Math.Min(rowsPerSegment, height - i * rowsPerSegment);
                owners[i] = allocator.Rent(rows * stride, clear);
                segments[i] = owners[i].Memory[..(rows * stride)];
            }
        }
        catch
        {
            foreach (var owner in owners)
            {
                owner?.Dispose();
            }

            throw;
        }

        return new PixelBuffer(width, height, format, stride, segments, owners, rowsPerSegment);
    }

    /// <summary>
    /// Use existing memory without copying. The caller keeps ownership and must keep the memory
    /// alive and unchanged in size while the buffer is in use.
    /// </summary>
    /// <exception cref="ArgumentException">The memory is too small for the given geometry.</exception>
    public static PixelBuffer Wrap(Memory<byte> memory, int width, int height, PixelFormat format, int stride = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        var rowBytes = (long)width * format.BytesPerPixel;
        if (stride == 0)
        {
            stride = (int)rowBytes;
        }

        if (stride < rowBytes)
        {
            throw new ArgumentException($"Stride {stride} is shorter than a row of {rowBytes} bytes.", nameof(stride));
        }

        var needed = (long)stride * (height - 1) + rowBytes;
        if (memory.Length < needed)
        {
            throw new ArgumentException($"{memory.Length} bytes cannot hold {width}×{height} {format} with stride {stride}; {needed} needed.", nameof(memory));
        }

        return new PixelBuffer(width, height, format, stride, [memory], owners: null, rowsPerSegment: height);
    }

    /// <summary>Use memory from an owner without copying; disposing the buffer disposes the owner.</summary>
    /// <exception cref="ArgumentException">The memory is too small for the given geometry.</exception>
    public static PixelBuffer Wrap(IMemoryOwner<byte> owner, int width, int height, PixelFormat format, int stride = 0)
    {
        ArgumentNullException.ThrowIfNull(owner);
        var wrapped = Wrap(owner.Memory, width, height, format, stride);
        return new PixelBuffer(width, height, format, wrapped.Stride, [owner.Memory], [owner], rowsPerSegment: height);
    }

    /// <summary>One row, exactly <see cref="RowBytes"/> long.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Span<byte> GetRow(int y)
    {
        if ((uint)y >= (uint)Height)
        {
            ThrowRow(y);
        }

        var segment = y / _rowsPerSegment;
        var offset = (y - segment * _rowsPerSegment) * Stride;
        return _segments[segment].Span.Slice(offset, RowBytes);
    }

    /// <summary>One row as typed pixels.</summary>
    /// <exception cref="InvalidOperationException"><typeparamref name="TPixel"/> does not match <see cref="Format"/>.</exception>
    public Span<TPixel> GetRow<TPixel>(int y)
        where TPixel : unmanaged, IPixel
    {
        if (TPixel.Format != Format)
        {
            throw new InvalidOperationException($"The buffer holds {Format}, not {TPixel.Format}.");
        }

        return System.Runtime.InteropServices.MemoryMarshal.Cast<byte, TPixel>(GetRow(y));
    }

    /// <summary>All pixel data as one block, when it is held in one segment without padding.</summary>
    public bool TryGetContiguous(out Memory<byte> memory)
    {
        if (_segments.Length == 1 && Stride == RowBytes)
        {
            memory = _segments[0][..(RowBytes * Height)];
            return true;
        }

        memory = default;
        return false;
    }

    /// <summary>A copy in new memory from <paramref name="allocator"/>.</summary>
    public PixelBuffer Clone(ImageAllocator allocator)
    {
        var copy = Allocate(allocator, Width, Height, Format, clear: false);
        for (var y = 0; y < Height; y++)
        {
            GetRow(y).CopyTo(copy.GetRow(y));
        }

        return copy;
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_owners is not null)
        {
            foreach (var owner in _owners)
            {
                owner.Dispose();
            }
        }
    }

    private void ThrowRow(int y) => throw new ArgumentOutOfRangeException(nameof(y), y, $"Row must be in 0..{Height - 1}.");
}
