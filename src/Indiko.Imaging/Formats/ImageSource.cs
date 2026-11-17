using System.Buffers;
using System.Buffers.Binary;

namespace Indiko.Imaging.Formats;

/// <summary>
/// Random-access bytes of an encoded image: memory, or a seekable stream read on demand.
/// Offsets are relative to where the image starts.
/// </summary>
internal abstract class ImageSource : IDisposable
{
    public abstract long Length { get; }

    /// <summary>Read up to <c>buffer.Length</c> bytes at <paramref name="offset"/>; fewer only at the end.</summary>
    public abstract int ReadAt(long offset, Span<byte> buffer);

    /// <summary>The whole content as memory, when it is held in memory.</summary>
    public virtual bool TryGetMemory(out ReadOnlyMemory<byte> memory)
    {
        memory = default;
        return false;
    }

    /// <summary>The whole content as memory, reading it in if necessary. The memory lives as long as the source.</summary>
    public abstract ReadOnlyMemory<byte> GetAllMemory();

    /// <summary>Read exactly <c>buffer.Length</c> bytes or fail as malformed content.</summary>
    public void ReadExactlyAt(long offset, Span<byte> buffer)
    {
        if (ReadAt(offset, buffer) != buffer.Length)
        {
            throw new InvalidImageContentException($"Unexpected end of data at offset {offset}.");
        }
    }

    public virtual void Dispose()
    {
    }

    public static ImageSource FromMemory(ReadOnlyMemory<byte> memory) => new MemorySource(memory);

    public static ImageSource FromStream(Stream stream, ImagingConfiguration configuration, bool forIdentify = false)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (stream is MemoryStream ms && ms.TryGetBuffer(out var segment))
        {
            var start = (int)ms.Position;
            return new MemorySource(segment.AsMemory(start, (int)ms.Length - start));
        }

        if (stream.CanSeek)
        {
            return new StreamSource(stream);
        }

        _ = forIdentify;
        return PooledSource.ReadAll(stream, configuration.StreamBufferSize);
    }

    public static async Task<ImageSource> FromStreamAsync(Stream stream, ImagingConfiguration configuration, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (stream is MemoryStream ms && ms.TryGetBuffer(out var segment))
        {
            var start = (int)ms.Position;
            return new MemorySource(segment.AsMemory(start, (int)ms.Length - start));
        }

        return await PooledSource.ReadAllAsync(stream, configuration.StreamBufferSize, cancellationToken).ConfigureAwait(false);
    }

    private sealed class MemorySource(ReadOnlyMemory<byte> memory) : ImageSource
    {
        public override long Length => memory.Length;

        public override int ReadAt(long offset, Span<byte> buffer)
        {
            if (offset >= memory.Length || offset < 0)
            {
                return 0;
            }

            var available = memory.Span[(int)offset..];
            var n = Math.Min(available.Length, buffer.Length);
            available[..n].CopyTo(buffer);
            return n;
        }

        public override bool TryGetMemory(out ReadOnlyMemory<byte> m)
        {
            m = memory;
            return true;
        }

        public override ReadOnlyMemory<byte> GetAllMemory() => memory;
    }

    private sealed class StreamSource(Stream stream) : ImageSource
    {
        private readonly long _start = stream.Position;
        private byte[]? _all;

        public override long Length => stream.Length - _start;

        public override int ReadAt(long offset, Span<byte> buffer)
        {
            if (_all is not null)
            {
                return FromMemory(_all).ReadAt(offset, buffer);
            }

            stream.Position = _start + offset;
            var total = 0;
            while (total < buffer.Length)
            {
                var n = stream.Read(buffer[total..]);
                if (n == 0)
                {
                    break;
                }

                total += n;
            }

            return total;
        }

        public override ReadOnlyMemory<byte> GetAllMemory()
        {
            if (_all is null)
            {
                var length = Length;
                if (length > Array.MaxLength)
                {
                    throw new InvalidImageContentException("The image is larger than 2 GiB.");
                }

                var all = GC.AllocateUninitializedArray<byte>((int)length);
                ReadExactlyAt(0, all);
                _all = all;
            }

            return _all;
        }
    }

    private sealed class PooledSource : ImageSource
    {
        private byte[] _buffer;
        private readonly int _length;

        private PooledSource(byte[] buffer, int length)
        {
            _buffer = buffer;
            _length = length;
        }

        public override long Length => _length;

        public static PooledSource ReadAll(Stream stream, int chunk)
        {
            var buffer = ArrayPool<byte>.Shared.Rent(Math.Max(chunk, 4096));
            var length = 0;
            while (true)
            {
                if (length == buffer.Length)
                {
                    buffer = Grow(buffer, length);
                }

                var n = stream.Read(buffer, length, buffer.Length - length);
                if (n == 0)
                {
                    return new PooledSource(buffer, length);
                }

                length += n;
            }
        }

        public static async Task<PooledSource> ReadAllAsync(Stream stream, int chunk, CancellationToken cancellationToken)
        {
            var buffer = ArrayPool<byte>.Shared.Rent(Math.Max(chunk, 4096));
            var length = 0;
            while (true)
            {
                if (length == buffer.Length)
                {
                    buffer = Grow(buffer, length);
                }

                var n = await stream.ReadAsync(buffer.AsMemory(length), cancellationToken).ConfigureAwait(false);
                if (n == 0)
                {
                    return new PooledSource(buffer, length);
                }

                length += n;
            }
        }

        private static byte[] Grow(byte[] buffer, int length)
        {
            if (buffer.Length >= Array.MaxLength)
            {
                throw new InvalidImageContentException("The image is larger than 2 GiB.");
            }

            var bigger = ArrayPool<byte>.Shared.Rent((int)Math.Min(Array.MaxLength, (long)buffer.Length * 2));
            buffer.AsSpan(0, length).CopyTo(bigger);
            ArrayPool<byte>.Shared.Return(buffer);
            return bigger;
        }

        public override int ReadAt(long offset, Span<byte> buffer) => FromMemory(_buffer.AsMemory(0, _length)).ReadAt(offset, buffer);

        public override bool TryGetMemory(out ReadOnlyMemory<byte> memory)
        {
            memory = _buffer.AsMemory(0, _length);
            return true;
        }

        public override ReadOnlyMemory<byte> GetAllMemory() => _buffer.AsMemory(0, _length);

        public override void Dispose()
        {
            var buffer = Interlocked.Exchange(ref _buffer, []);
            if (buffer.Length > 0)
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            base.Dispose();
        }
    }
}

/// <summary>
/// Sequential reading over an <see cref="ImageSource"/>, for header parsing: straight from the
/// bytes when the source is in memory, otherwise through a small window. Every read is
/// bounds-checked: running past the end is malformed content.
/// </summary>
internal sealed class SourceReader
{
    private readonly ImageSource _source;
    private readonly ReadOnlyMemory<byte> _memory;
    private readonly byte[]? _window;
    private long _windowStart;
    private int _windowLength;

    public SourceReader(ImageSource source, long position = 0)
    {
        _source = source;
        Position = position;
        _windowStart = -1;
        if (!source.TryGetMemory(out _memory))
        {
            _window = new byte[8192];
        }
    }

    public long Position { get; set; }

    public long Length => _source.Length;

    public long Remaining => _source.Length - Position;

    public bool AtEnd => Position >= _source.Length;

    public byte ReadByte()
    {
        if (_window is null)
        {
            if ((ulong)Position >= (ulong)_memory.Length)
            {
                throw new InvalidImageContentException($"Unexpected end of data at offset {Position}.");
            }

            return _memory.Span[(int)Position++];
        }

        if (Position < _windowStart || Position >= _windowStart + _windowLength)
        {
            Fill();
        }

        return _window[Position++ - _windowStart];
    }

    public void Read(Span<byte> destination)
    {
        if (_window is null)
        {
            if (Position < 0 || Position + destination.Length > _memory.Length)
            {
                throw new InvalidImageContentException($"Unexpected end of data at offset {Position}.");
            }

            _memory.Span.Slice((int)Position, destination.Length).CopyTo(destination);
        }
        else if (destination.Length <= _window.Length)
        {
            if (Position < _windowStart || Position + destination.Length > _windowStart + _windowLength)
            {
                Fill();
                if (Position + destination.Length > _windowStart + _windowLength)
                {
                    throw new InvalidImageContentException($"Unexpected end of data at offset {Position}.");
                }
            }

            _window.AsSpan((int)(Position - _windowStart), destination.Length).CopyTo(destination);
        }
        else
        {
            _source.ReadExactlyAt(Position, destination);
        }

        Position += destination.Length;
    }

    public byte[] ReadBytes(int count, int limit)
    {
        if (count < 0 || count > limit || count > Remaining)
        {
            throw new InvalidImageContentException($"A block of {count} bytes at offset {Position} is out of bounds.");
        }

        var bytes = new byte[count];
        Read(bytes);
        return bytes;
    }

    public ushort ReadU16BE()
    {
        Span<byte> b = stackalloc byte[2];
        Read(b);
        return BinaryPrimitives.ReadUInt16BigEndian(b);
    }

    public ushort ReadU16LE()
    {
        Span<byte> b = stackalloc byte[2];
        Read(b);
        return BinaryPrimitives.ReadUInt16LittleEndian(b);
    }

    public uint ReadU32BE()
    {
        Span<byte> b = stackalloc byte[4];
        Read(b);
        return BinaryPrimitives.ReadUInt32BigEndian(b);
    }

    public uint ReadU32LE()
    {
        Span<byte> b = stackalloc byte[4];
        Read(b);
        return BinaryPrimitives.ReadUInt32LittleEndian(b);
    }

    public void Skip(long count)
    {
        if (count < 0 || count > Remaining)
        {
            throw new InvalidImageContentException($"Skipping {count} bytes at offset {Position} runs past the end.");
        }

        Position += count;
    }

    private void Fill()
    {
        _windowStart = Position;
        _windowLength = _source.ReadAt(Position, _window!);
        if (_windowLength == 0)
        {
            throw new InvalidImageContentException($"Unexpected end of data at offset {Position}.");
        }
    }
}
