using System.IO.Compression;

namespace Indiko.Imaging.Compression;

/// <summary>
/// zlib streams (RFC 1950/1951) in one piece, as the formats that embed them need them: PNG's
/// compressed chunks, TIFF's and EXR's Deflate. Large PNG image data goes through
/// <see cref="ParallelZlib"/> instead.
/// </summary>
internal static class Zlib
{
    /// <summary>Compress <paramref name="data"/> at zlib level <paramref name="level"/> (clamped to 0..9).</summary>
    public static byte[] Compress(ReadOnlySpan<byte> data, int level) => [.. CompressInPlace(data, level)];

    /// <summary>
    /// <see cref="Compress"/> without the final copy: the stream's own buffer, of which the
    /// segment is the compressed data.
    /// </summary>
    public static ArraySegment<byte> CompressInPlace(ReadOnlySpan<byte> data, int level)
    {
        var output = new MemoryStream(data.Length / 2 + 64);
        using (var zlib = new ZLibStream(output, new ZLibCompressionOptions { CompressionLevel = Math.Clamp(level, 0, 9) }, leaveOpen: true))
        {
            zlib.Write(data);
        }

        return new ArraySegment<byte>(output.GetBuffer(), 0, (int)output.Length);
    }

    /// <summary>
    /// Inflate <paramref name="input"/> into <paramref name="output"/>, stopping when it is full.
    /// Returns the bytes written; when the stream is damaged, those that came out before it, with
    /// <paramref name="damaged"/> set.
    /// </summary>
    public static int Inflate(ReadOnlyMemory<byte> input, Span<byte> output, out bool damaged)
    {
        damaged = false;
        using var zlib = new ZLibStream(new ReadOnlyMemoryStream(input), CompressionMode.Decompress);
        var total = 0;
        try
        {
            while (total < output.Length)
            {
                var n = zlib.Read(output[total..]);
                if (n == 0)
                {
                    break;
                }

                total += n;
            }
        }
        catch (Exception e) when (IsDamage(e))
        {
            damaged = true;
        }

        return total;
    }

    /// <summary>Inflate all of <paramref name="input"/>.</summary>
    /// <exception cref="InvalidDataException">The stream is damaged, or inflates to more than <paramref name="limit"/> bytes.</exception>
    public static byte[] Inflate(ReadOnlyMemory<byte> input, int limit)
    {
        using var zlib = new ZLibStream(new ReadOnlyMemoryStream(input), CompressionMode.Decompress);
        using var output = new MemoryStream();
        var buffer = new byte[16 * 1024];
        int n;
        try
        {
            while ((n = zlib.Read(buffer)) > 0)
            {
                if (output.Length + n > limit)
                {
                    throw new InvalidDataException($"A zlib stream inflates beyond the limit of {limit} bytes.");
                }

                output.Write(buffer, 0, n);
            }
        }
        catch (IOException e)
        {
            throw new InvalidDataException("A zlib stream is damaged.", e);
        }

        return output.ToArray();
    }

    /// <summary>
    /// Whether <paramref name="e"/> is how the runtime's inflater reports damaged input: mostly
    /// <see cref="InvalidDataException"/>, but some damage surfaces as its internal ZLibException,
    /// an <see cref="IOException"/>. The input is always in memory, so no other I/O can fail.
    /// </summary>
    public static bool IsDamage(Exception e) => e is InvalidDataException or IOException;

    /// <summary>A read-only stream over memory, without copying it.</summary>
    private sealed class ReadOnlyMemoryStream(ReadOnlyMemory<byte> memory) : Stream
    {
        private int _position;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => memory.Length;

        public override long Position { get => _position; set => throw new NotSupportedException(); }

        public override int Read(Span<byte> buffer)
        {
            var n = Math.Min(buffer.Length, memory.Length - _position);
            memory.Span.Slice(_position, n).CopyTo(buffer);
            _position += n;
            return n;
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
