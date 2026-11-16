using System.IO.Compression;

namespace Indiko.Imaging.Compression;

/// <summary>
/// zlib compression (RFC 1950/1951) of a large buffer on several threads.
/// </summary>
/// <remarks>
/// The data is cut into segments that are deflated independently. Every segment but the last ends
/// with a sync flush, which closes the current block on a byte boundary without ending the
/// stream, so the segments concatenate into one valid deflate stream. A segment cannot refer back
/// into the one before it, which costs a fraction of a percent in size on large inputs. Small
/// inputs are compressed in one piece.
/// </remarks>
internal static class ParallelZlib
{
    private const int MinSegment = 1 << 20;

    public static byte[] Compress(ReadOnlyMemory<byte> data, int level, int maxThreads)
    {
        level = Math.Clamp(level, 0, 9);
        var segments = (int)Math.Clamp(data.Length / MinSegment, 1, Math.Max(1, maxThreads) * 2);
        var parts = new byte[segments][];
        var size = (data.Length + segments - 1) / segments;

        Parallel.For(0, segments, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, maxThreads) }, i =>
        {
            var start = i * size;
            var length = Math.Min(size, data.Length - start);
            parts[i] = DeflateSegment(data.Span.Slice(start, Math.Max(0, length)), level, last: i == segments - 1);
        });

        var adler = Adler32.Update(1, data.Span);
        var total = 2 + parts.Sum(p => p.Length) + 4;
        var result = new byte[total];

        // CMF: deflate, 32 KiB window. FLG: level hint, check bits making CMF·256+FLG a multiple of 31.
        result[0] = 0x78;
        var flevel = level switch
        {
            <= 1 => 0,
            <= 5 => 1,
            6 => 2,
            _ => 3,
        };
        var flg = flevel << 6;
        flg += 31 - ((0x78 * 256 + flg) % 31);
        result[1] = (byte)flg;

        var offset = 2;
        foreach (var part in parts)
        {
            part.CopyTo(result, offset);
            offset += part.Length;
        }

        result[offset] = (byte)(adler >> 24);
        result[offset + 1] = (byte)(adler >> 16);
        result[offset + 2] = (byte)(adler >> 8);
        result[offset + 3] = (byte)adler;
        return result;
    }

    private static byte[] DeflateSegment(ReadOnlySpan<byte> data, int level, bool last)
    {
        var output = new MemoryStream(data.Length / 2 + 64);
        var deflate = new DeflateStream(output, new ZLibCompressionOptions { CompressionLevel = level }, leaveOpen: true);
        deflate.Write(data);
        if (last)
        {
            deflate.Dispose();
            return output.ToArray();
        }

        // A sync flush ends the segment on a byte boundary without a final block. Disposing
        // afterwards would append one; those bytes are not taken.
        deflate.Flush();
        var bytes = output.ToArray();
        deflate.Dispose();
        return bytes;
    }
}
