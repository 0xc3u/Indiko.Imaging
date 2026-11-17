using System.Buffers;
using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;

namespace Indiko.Imaging.Compression;

/// <summary>
/// Reads another stream ahead on a worker thread, so that producing the bytes (inflating, as a
/// rule) overlaps with whatever the reader does with them. Read-only and forward-only.
/// </summary>
/// <remarks>
/// An error from the inner stream reaches the reader at the point in the data where it happened:
/// every byte read before it is delivered first. Disposing stops the worker and does not dispose
/// the inner stream.
/// </remarks>
internal sealed class ReadAheadStream : Stream
{
    private const int ChunkSize = 256 * 1024;
    private const int ChunksAhead = 8;

    private readonly BlockingCollection<(byte[] Buffer, int Count)> _chunks = new(ChunksAhead);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _producer;
    private Exception? _error;
    private byte[]? _current;
    private int _count;
    private int _offset;
    private bool _disposed;

    public ReadAheadStream(Stream inner)
    {
        ArgumentNullException.ThrowIfNull(inner);
        _producer = Task.Run(() => Produce(inner));
    }

    private void Produce(Stream inner)
    {
        try
        {
            var end = false;
            while (!end && !_stop.IsCancellationRequested)
            {
                var buffer = ArrayPool<byte>.Shared.Rent(ChunkSize);
                var filled = 0;
                try
                {
                    while (filled < ChunkSize)
                    {
                        var read = inner.Read(buffer, filled, ChunkSize - filled);
                        if (read == 0)
                        {
                            end = true;
                            break;
                        }

                        filled += read;
                    }
                }
                catch (Exception e)
                {
                    // Delivered after the bytes read before it.
                    _error = e;
                    end = true;
                }

                if (filled == 0)
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                    continue;
                }

                try
                {
                    _chunks.Add((buffer, filled), _stop.Token);
                }
                catch (OperationCanceledException)
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                    return;
                }
            }
        }
        finally
        {
            _chunks.CompleteAdding();
        }
    }

    public override int Read(Span<byte> buffer)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var total = 0;
        while (total < buffer.Length)
        {
            if (_offset == _count)
            {
                if (_current is not null)
                {
                    ArrayPool<byte>.Shared.Return(_current);
                    _current = null;
                    _offset = _count = 0;
                }

                // Hand over what is here before blocking for more.
                if (total > 0 && _chunks.Count == 0)
                {
                    return total;
                }

                if (!_chunks.TryTake(out var chunk, Timeout.Infinite))
                {
                    if (total == 0 && _error is { } error)
                    {
                        _error = null;
                        ExceptionDispatchInfo.Throw(error);
                    }

                    return total;
                }

                (_current, _count) = chunk;
            }

            var take = Math.Min(buffer.Length - total, _count - _offset);
            _current.AsSpan(_offset, take).CopyTo(buffer[total..]);
            _offset += take;
            total += take;
        }

        return total;
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int ReadByte()
    {
        Span<byte> one = stackalloc byte[1];
        return Read(one) == 1 ? one[0] : -1;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed)
        {
            _disposed = true;
            _stop.Cancel();

            // Drain so the worker is never left blocked on a full queue, then wait for it.
            foreach (var (chunk, _) in _chunks.GetConsumingEnumerable())
            {
                ArrayPool<byte>.Shared.Return(chunk);
            }

            _producer.Wait();
            if (_current is not null)
            {
                ArrayPool<byte>.Shared.Return(_current);
                _current = null;
            }

            _chunks.Dispose();
            _stop.Dispose();
        }

        base.Dispose(disposing);
    }

    public override bool CanRead => !_disposed;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
