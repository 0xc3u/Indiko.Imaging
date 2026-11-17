using System.Buffers.Binary;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace Indiko.Imaging.Formats.Tiff;

/// <summary>PackBits run-length coding (TIFF 6.0 section 9).</summary>
internal static class TiffPackBits
{
    /// <summary>Decode into <paramref name="output"/>; returns the bytes written.</summary>
    public static int Decode(ReadOnlySpan<byte> input, Span<byte> output)
    {
        var i = 0;
        var o = 0;
        while (o < output.Length && i < input.Length)
        {
            var header = (sbyte)input[i++];
            if (header >= 0)
            {
                var n = Math.Min(Math.Min(header + 1, input.Length - i), output.Length - o);
                input.Slice(i, n).CopyTo(output[o..]);
                i += header + 1;
                o += n;
            }
            else if (header != -128)
            {
                if (i >= input.Length)
                {
                    break;
                }

                var n = Math.Min(1 - header, output.Length - o);
                output.Slice(o, n).Fill(input[i++]);
                o += n;
            }

            // -128 is a no-op.
        }

        return o;
    }

    /// <summary>Encode one row, appending to <paramref name="output"/> at <paramref name="length"/>.</summary>
    public static void EncodeRow(ReadOnlySpan<byte> row, ref byte[] output, ref int length)
    {
        // Worst case: a header byte per 128 literal bytes.
        var need = length + row.Length + row.Length / 128 + 2;
        if (need > output.Length)
        {
            Array.Resize(ref output, Math.Max(need, output.Length * 2));
        }

        var o = length;
        var i = 0;
        var n = row.Length;
        while (i < n)
        {
            // Length of the run starting at i.
            var run = 1;
            while (i + run < n && run < 128 && row[i + run] == row[i])
            {
                run++;
            }

            if (run >= 3 || (run == 2 && i + 2 == n))
            {
                output[o++] = (byte)(1 - run);
                output[o++] = row[i];
                i += run;
                continue;
            }

            // Literal: up to the next run of three or more.
            var start = i;
            i += run;
            while (i < n && i - start < 128)
            {
                if (i + 2 < n && row[i] == row[i + 1] && row[i] == row[i + 2])
                {
                    break;
                }

                i++;
            }

            var count = Math.Min(i - start, 128);
            i = start + count;
            output[o++] = (byte)(count - 1);
            row.Slice(start, count).CopyTo(output.AsSpan(o));
            o += count;
        }

        length = o;
    }
}

/// <summary>The horizontal predictor (TIFF 6.0 section 14) and the floating-point predictor (Adobe technical note 3).</summary>
internal static class TiffPrediction
{
    /// <summary>Undo horizontal differencing on one row of <paramref name="pixels"/> samples of <paramref name="bits"/> bits.</summary>
    public static void UndoHorizontal(Span<byte> row, int pixels, int samples, int bits, bool bigEndian)
    {
        switch (bits)
        {
            case 8:
                Undo8(row[..(pixels * samples)], samples);
                break;
            case 16:
            {
                var v = MemoryMarshal.Cast<byte, ushort>(row[..(pixels * samples * 2)]);
                if (bigEndian != !BitConverter.IsLittleEndian)
                {
                    BinaryPrimitives.ReverseEndianness(v, v);
                    Undo16(v, samples);
                    BinaryPrimitives.ReverseEndianness(v, v);
                }
                else
                {
                    Undo16(v, samples);
                }

                break;
            }

            case 32:
            {
                var v = MemoryMarshal.Cast<byte, uint>(row[..(pixels * samples * 4)]);
                var swap = bigEndian != !BitConverter.IsLittleEndian;
                if (swap)
                {
                    BinaryPrimitives.ReverseEndianness(v, v);
                }

                for (var i = samples; i < v.Length; i++)
                {
                    v[i] += v[i - samples];
                }

                if (swap)
                {
                    BinaryPrimitives.ReverseEndianness(v, v);
                }

                break;
            }

            case 64:
            {
                var v = MemoryMarshal.Cast<byte, ulong>(row[..(pixels * samples * 8)]);
                var swap = bigEndian != !BitConverter.IsLittleEndian;
                if (swap)
                {
                    BinaryPrimitives.ReverseEndianness(v, v);
                }

                for (var i = samples; i < v.Length; i++)
                {
                    v[i] += v[i - samples];
                }

                if (swap)
                {
                    BinaryPrimitives.ReverseEndianness(v, v);
                }

                break;
            }
        }
    }

    private static void Undo8(Span<byte> row, int samples)
    {
        ref var p = ref MemoryMarshal.GetReference(row);
        var n = row.Length;
        switch (samples)
        {
            case 1:
            {
                byte a = 0;
                for (var i = 0; i < n; i++)
                {
                    a += Unsafe.Add(ref p, i);
                    Unsafe.Add(ref p, i) = a;
                }

                break;
            }

            case 3:
            {
                byte r = 0, g = 0, b = 0;
                for (var i = 0; i + 2 < n; i += 3)
                {
                    r += Unsafe.Add(ref p, i);
                    g += Unsafe.Add(ref p, i + 1);
                    b += Unsafe.Add(ref p, i + 2);
                    Unsafe.Add(ref p, i) = r;
                    Unsafe.Add(ref p, i + 1) = g;
                    Unsafe.Add(ref p, i + 2) = b;
                }

                break;
            }

            case 4:
            {
                // Four bytes per pixel add as one word, byte lanes kept apart.
                var u = MemoryMarshal.Cast<byte, uint>(row[..(n & ~3)]);
                var last = 0u;
                for (var i = 0; i < u.Length; i++)
                {
                    last = AddBytes(last, u[i]);
                    u[i] = last;
                }

                break;
            }

            default:
                for (var i = samples; i < n; i++)
                {
                    Unsafe.Add(ref p, i) += Unsafe.Add(ref p, i - samples);
                }

                break;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint AddBytes(uint a, uint b) => ((a & 0x7F7F7F7Fu) + (b & 0x7F7F7F7Fu)) ^ ((a ^ b) & 0x80808080u);

    private static void Undo16(Span<ushort> v, int samples)
    {
        for (var i = samples; i < v.Length; i++)
        {
            v[i] += v[i - samples];
        }
    }

    /// <summary>Apply horizontal differencing to one row (encoder side), little-endian samples.</summary>
    public static void ApplyHorizontal(Span<byte> row, int samples, int bits)
    {
        switch (bits)
        {
            case 8:
                for (var i = row.Length - 1; i >= samples; i--)
                {
                    row[i] -= row[i - samples];
                }

                break;
            case 16:
            {
                var v = MemoryMarshal.Cast<byte, ushort>(row);
                for (var i = v.Length - 1; i >= samples; i--)
                {
                    v[i] -= v[i - samples];
                }

                break;
            }

            case 32:
            {
                var v = MemoryMarshal.Cast<byte, uint>(row);
                for (var i = v.Length - 1; i >= samples; i--)
                {
                    v[i] -= v[i - samples];
                }

                break;
            }
        }
    }

    /// <summary>
    /// Undo the floating-point predictor on one row: byte-wise horizontal differencing over the
    /// whole row, then the bytes of each value gathered back from planes, most significant first.
    /// The result is in the machine's byte order, whatever the file's.
    /// </summary>
    public static void UndoFloat(Span<byte> row, Span<byte> scratch, int pixels, int samples, int bits)
    {
        var bytes = bits / 8;
        var count = pixels * samples;
        var length = count * bytes;
        var data = row[..length];
        for (var i = samples; i < length; i++)
        {
            data[i] += data[i - samples];
        }

        data.CopyTo(scratch);
        for (var i = 0; i < count; i++)
        {
            for (var b = 0; b < bytes; b++)
            {
                // Plane b holds byte b of every value, the most significant byte in plane 0.
                var target = BitConverter.IsLittleEndian ? bytes - 1 - b : b;
                data[i * bytes + target] = scratch[b * count + i];
            }
        }
    }

    /// <summary>Apply the floating-point predictor (encoder side) to one row of little-endian 32-bit floats.</summary>
    public static void ApplyFloat(Span<byte> row, Span<byte> scratch, int samples)
    {
        var count = row.Length / 4;
        for (var i = 0; i < count; i++)
        {
            for (var b = 0; b < 4; b++)
            {
                scratch[b * count + i] = row[i * 4 + 3 - b];
            }
        }

        for (var i = row.Length - 1; i >= samples; i--)
        {
            scratch[i] -= scratch[i - samples];
        }

        scratch[..row.Length].CopyTo(row);
    }
}

/// <summary>Small helpers shared by the TIFF codec.</summary>
internal static class TiffBits
{
    private static readonly byte[] Reversed = BuildReversed();

    private static byte[] BuildReversed()
    {
        var table = new byte[256];
        for (var i = 0; i < 256; i++)
        {
            var r = 0;
            for (var b = 0; b < 8; b++)
            {
                r |= ((i >> b) & 1) << (7 - b);
            }

            table[i] = (byte)r;
        }

        return table;
    }

    /// <summary>Copy with the bits of every byte reversed (FillOrder 2).</summary>
    public static void Reverse(ReadOnlySpan<byte> source, Span<byte> destination)
    {
        var table = Reversed;
        for (var i = 0; i < source.Length; i++)
        {
            destination[i] = table[source[i]];
        }
    }

    /// <summary>Invert every bit.</summary>
    public static void Invert(Span<byte> data)
    {
        var i = 0;
        if (Vector128.IsHardwareAccelerated)
        {
            ref var p = ref MemoryMarshal.GetReference(data);
            for (; i + 16 <= data.Length; i += 16)
            {
                (~Vector128.LoadUnsafe(ref p, (nuint)i)).StoreUnsafe(ref p, (nuint)i);
            }
        }

        for (; i < data.Length; i++)
        {
            data[i] = (byte)~data[i];
        }
    }

    /// <summary>Inflate a zlib stream into <paramref name="output"/>; returns the bytes written.</summary>
    public static int Inflate(ReadOnlyMemory<byte> input, Span<byte> output, bool strict)
    {
        using var stream = new ReadOnlyMemoryStream(input);
        using var zlib = new ZLibStream(stream, CompressionMode.Decompress);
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
        catch (InvalidDataException) when (!strict)
        {
            // Damaged: keep what came out before it.
        }

        return total;
    }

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
