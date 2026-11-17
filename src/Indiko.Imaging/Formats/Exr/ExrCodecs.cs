// Parts of this file are ported from OpenEXR (https://github.com/AcademySoftwareFoundation/openexr),
// release 3.2, licensed under the BSD-3-Clause licence (see NOTICE):
//   src/lib/OpenEXR/ImfRle.cpp            run-length coding           (RleDecode, RleEncode)
//   src/lib/OpenEXR/ImfZip.cpp            byte split and predictor    (Split, Predict, Unpredict, Interleave)
//   src/lib/OpenEXR/ImfPxr24Compressor.cpp PXR24 reconstruction       (Pxr24)
//   src/lib/OpenEXR/ImfB44Compressor.cpp  B44 block unpacking         (B44, Unpack14, Unpack3)
//   src/lib/OpenEXR/b44ExpLogTable.cpp    the exp table for perceptually linear channels (ExpTable)
// Copyright Contributors to the OpenEXR Project. SPDX-License-Identifier: BSD-3-Clause.

using System.Buffers.Binary;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace Indiko.Imaging.Formats.Exr;

/// <summary>
/// The compression schemes of OpenEXR scanline chunks. Every decoder writes the chunk's
/// standard layout: line by line, and within a line channel by channel, little-endian.
/// </summary>
internal static class ExrCodecs
{
    // ---- Byte split and predictor (RLE, ZIPS, ZIP) ----

    /// <summary>
    /// Undo the predictor in place: each byte is the previous byte plus the stored difference
    /// minus 128.
    /// </summary>
    public static void Unpredict(Span<byte> t)
    {
        if (t.Length < 2)
        {
            return;
        }

        var i = 1;
        ref var p = ref MemoryMarshal.GetReference(t);
        if (Vector128.IsHardwareAccelerated && t.Length >= 17)
        {
            // A prefix sum over 16 bytes in four shifted additions, then the carry from before.
            var bias = Vector128.Create((byte)128);
            var previous = Vector128.Create(t[0]);
            for (; i + 16 <= t.Length; i += 16)
            {
                var v = Vector128.LoadUnsafe(ref p, (nuint)i) - bias;
                v += Vector128.Shuffle(v, Vector128.Create((byte)0xFF, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14));
                v += Vector128.Shuffle(v, Vector128.Create((byte)0xFF, 0xFF, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13));
                v += Vector128.Shuffle(v, Vector128.Create((byte)0xFF, 0xFF, 0xFF, 0xFF, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11));
                v += Vector128.Shuffle(v, Vector128.Create((byte)0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0, 1, 2, 3, 4, 5, 6, 7));
                v += previous;
                v.StoreUnsafe(ref p, (nuint)i);
                previous = Vector128.Create(v.GetElement(15));
            }
        }

        for (; i < t.Length; i++)
        {
            Unsafe.Add(ref p, i) = (byte)(Unsafe.Add(ref p, i - 1) + Unsafe.Add(ref p, i) - 128);
        }
    }

    /// <summary>The predictor, in place: each byte becomes its difference from the one before, plus 128.</summary>
    public static void Predict(Span<byte> t)
    {
        var i = t.Length - 1;
        ref var p = ref MemoryMarshal.GetReference(t);
        if (Vector128.IsHardwareAccelerated)
        {
            // From the end, so that the bytes before each block are still the originals.
            var bias = Vector128.Create((byte)128);
            for (; i - 16 >= 0; i -= 16)
            {
                var at = (nuint)(i - 15);
                var v = Vector128.LoadUnsafe(ref p, at) - Vector128.LoadUnsafe(ref p, at - 1) + bias;
                v.StoreUnsafe(ref p, at);
            }
        }

        for (; i >= 1; i--)
        {
            Unsafe.Add(ref p, i) = (byte)(Unsafe.Add(ref p, i) - Unsafe.Add(ref p, i - 1) + 128);
        }
    }

    /// <summary>
    /// Rebuild the data from its two halves: the first (n + 1) / 2 bytes are the even positions,
    /// the rest the odd ones.
    /// </summary>
    public static void Interleave(ReadOnlySpan<byte> t, Span<byte> output)
    {
        var n = t.Length;
        var half = (n + 1) / 2;
        var pairs = n / 2;
        ref var even = ref MemoryMarshal.GetReference(t);
        ref var odd = ref Unsafe.Add(ref even, half);
        ref var o = ref MemoryMarshal.GetReference(output);
        var k = 0;
        if (Vector128.IsHardwareAccelerated)
        {
            for (; k + 16 <= pairs; k += 16)
            {
                var a = Vector128.LoadUnsafe(ref even, (nuint)k);
                var b = Vector128.LoadUnsafe(ref odd, (nuint)k);
                var (aLo, aHi) = Vector128.Widen(a);
                var (bLo, bHi) = Vector128.Widen(b);
                (aLo | (bLo << 8)).AsByte().StoreUnsafe(ref o, (nuint)(2 * k));
                (aHi | (bHi << 8)).AsByte().StoreUnsafe(ref o, (nuint)(2 * k + 16));
            }
        }

        for (; k < pairs; k++)
        {
            Unsafe.Add(ref o, 2 * k) = Unsafe.Add(ref even, k);
            Unsafe.Add(ref o, 2 * k + 1) = Unsafe.Add(ref odd, k);
        }

        if ((n & 1) != 0)
        {
            output[n - 1] = t[half - 1];
        }
    }

    /// <summary>Split data into its even bytes followed by its odd bytes.</summary>
    public static void Split(ReadOnlySpan<byte> input, Span<byte> t)
    {
        var n = input.Length;
        var half = (n + 1) / 2;
        var pairs = n / 2;
        ref var i = ref MemoryMarshal.GetReference(input);
        ref var even = ref MemoryMarshal.GetReference(t);
        ref var odd = ref Unsafe.Add(ref even, half);
        var k = 0;
        if (Vector128.IsHardwareAccelerated)
        {
            var low = Vector128.Create((ushort)0xFF);
            for (; k + 16 <= pairs; k += 16)
            {
                var a = Vector128.LoadUnsafe(ref i, (nuint)(2 * k)).AsUInt16();
                var b = Vector128.LoadUnsafe(ref i, (nuint)(2 * k + 16)).AsUInt16();
                Vector128.Narrow(a & low, b & low).StoreUnsafe(ref even, (nuint)k);
                Vector128.Narrow(a >> 8, b >> 8).StoreUnsafe(ref odd, (nuint)k);
            }
        }

        for (; k < pairs; k++)
        {
            Unsafe.Add(ref even, k) = Unsafe.Add(ref i, 2 * k);
            Unsafe.Add(ref odd, k) = Unsafe.Add(ref i, 2 * k + 1);
        }

        if ((n & 1) != 0)
        {
            t[half - 1] = input[n - 1];
        }
    }

    // ---- Run-length coding ----

    /// <summary>
    /// Decode run-length data: a negative count byte -n is followed by n literal bytes, a count
    /// byte n ≥ 0 by one byte repeated n + 1 times. Returns the bytes written, or -1 if the data
    /// is malformed or overflows <paramref name="output"/>.
    /// </summary>
    public static int RleDecode(ReadOnlySpan<byte> input, Span<byte> output)
    {
        var i = 0;
        var o = 0;
        while (i < input.Length)
        {
            var count = (int)(sbyte)input[i++];
            if (count < 0)
            {
                count = -count;
                if (i + count > input.Length || o + count > output.Length)
                {
                    return -1;
                }

                input.Slice(i, count).CopyTo(output[o..]);
                i += count;
                o += count;
            }
            else
            {
                count++;
                if (i >= input.Length || o + count > output.Length)
                {
                    return -1;
                }

                output.Slice(o, count).Fill(input[i++]);
                o += count;
            }
        }

        return o;
    }

    /// <summary>The largest size <see cref="RleEncode"/> can produce for <paramref name="length"/> bytes.</summary>
    public static int RleBound(int length) => length + (length + 126) / 127 + 1;

    /// <summary>Run-length encode: runs of three or more equal bytes as a run, the rest as literals of up to 127 bytes.</summary>
    public static int RleEncode(ReadOnlySpan<byte> input, Span<byte> output)
    {
        const int minRun = 3;
        const int maxRun = 127;
        var end = input.Length;
        var start = 0;
        var runEnd = 1;
        var o = 0;
        while (start < end)
        {
            while (runEnd < end && input[start] == input[runEnd] && runEnd - start - 1 < maxRun)
            {
                runEnd++;
            }

            if (runEnd - start >= minRun)
            {
                output[o++] = (byte)(runEnd - start - 1);
                output[o++] = input[start];
                start = runEnd;
            }
            else
            {
                while (runEnd < end
                    && (runEnd + 1 >= end || input[runEnd] != input[runEnd + 1]
                        || runEnd + 2 >= end || input[runEnd + 1] != input[runEnd + 2])
                    && runEnd - start < maxRun)
                {
                    runEnd++;
                }

                output[o++] = (byte)(start - runEnd);
                input[start..runEnd].CopyTo(output[o..]);
                o += runEnd - start;
                start = runEnd;
            }

            runEnd++;
        }

        return o;
    }

    // ---- zlib ----

    /// <summary>Inflate a zlib stream into <paramref name="output"/>; returns the bytes written, or -1 if the stream is damaged.</summary>
    public static int Inflate(ReadOnlyMemory<byte> input, Span<byte> output)
    {
        var stream = MemoryMarshal.TryGetArray(input, out var segment)
            ? new MemoryStream(segment.Array!, segment.Offset, segment.Count, writable: false)
            : new MemoryStream(input.ToArray(), writable: false);
        try
        {
            using var zlib = new ZLibStream(stream, CompressionMode.Decompress);
            var total = 0;
            while (total < output.Length)
            {
                var n = zlib.Read(output[total..]);
                if (n == 0)
                {
                    break;
                }

                total += n;
            }

            return total;
        }
        catch (InvalidDataException)
        {
            return -1;
        }
    }

    // ---- PXR24 ----

    /// <summary>
    /// Rebuild the standard layout of rows [y0, y1] from inflated PXR24 data: per line and
    /// channel, the differences of successive samples split into byte planes, most significant
    /// first; 32-bit floats keep their top 24 bits. Returns false if the data is short.
    /// </summary>
    public static bool Pxr24(ExrHeader header, int y0, int y1, ReadOnlySpan<byte> data, Span<byte> output)
    {
        var position = 0;
        var o = 0;
        for (var y = y0; y <= y1; y++)
        {
            foreach (var c in header.Channels)
            {
                if (ExrHeader.FloorMod(y, c.YSampling) != 0)
                {
                    continue;
                }

                var n = header.SamplesInRow(c);
                switch (c.Type)
                {
                    case ExrPixelType.UnsignedInt:
                    {
                        if (position + 4 * n > data.Length)
                        {
                            return false;
                        }

                        var p0 = data.Slice(position, n);
                        var p1 = data.Slice(position + n, n);
                        var p2 = data.Slice(position + 2 * n, n);
                        var p3 = data.Slice(position + 3 * n, n);
                        position += 4 * n;
                        uint pixel = 0;
                        for (var j = 0; j < n; j++)
                        {
                            pixel += (uint)(p0[j] << 24 | p1[j] << 16 | p2[j] << 8 | p3[j]);
                            BinaryPrimitives.WriteUInt32LittleEndian(output[(o + 4 * j)..], pixel);
                        }

                        o += 4 * n;
                        break;
                    }

                    case ExrPixelType.Half:
                    {
                        if (position + 2 * n > data.Length)
                        {
                            return false;
                        }

                        var p0 = data.Slice(position, n);
                        var p1 = data.Slice(position + n, n);
                        position += 2 * n;
                        ushort pixel = 0;
                        for (var j = 0; j < n; j++)
                        {
                            pixel += (ushort)(p0[j] << 8 | p1[j]);
                            BinaryPrimitives.WriteUInt16LittleEndian(output[(o + 2 * j)..], pixel);
                        }

                        o += 2 * n;
                        break;
                    }

                    default:
                    {
                        if (position + 3 * n > data.Length)
                        {
                            return false;
                        }

                        var p0 = data.Slice(position, n);
                        var p1 = data.Slice(position + n, n);
                        var p2 = data.Slice(position + 2 * n, n);
                        position += 3 * n;
                        uint pixel = 0;
                        for (var j = 0; j < n; j++)
                        {
                            pixel += (uint)(p0[j] << 24 | p1[j] << 16 | p2[j] << 8);
                            BinaryPrimitives.WriteUInt32LittleEndian(output[(o + 4 * j)..], pixel);
                        }

                        o += 4 * n;
                        break;
                    }
                }
            }
        }

        return true;
    }

    /// <summary>Bytes of inflated PXR24 data for rows [y0, y1].</summary>
    public static int Pxr24Size(ExrHeader header, int y0, int y1)
    {
        var bytes = 0;
        foreach (var c in header.Channels)
        {
            var perSample = c.Type == ExrPixelType.SingleFloat ? 3 : c.Size;
            bytes += ExrHeader.LinesIn(c, y0, y1) * header.SamplesInRow(c) * perSample;
        }

        return bytes;
    }

    // ---- B44 / B44A ----

    /// <summary>
    /// Rebuild the standard layout of rows [y0, y1] from B44 data. Channels follow one another;
    /// a half channel is a sequence of 4×4 blocks, row of blocks by row of blocks, each in 14
    /// bytes or, if flat, 3; other channels are stored raw. Returns false if the data is short.
    /// </summary>
    public static bool B44(ExrHeader header, int y0, int y1, ReadOnlySpan<byte> data, Span<byte> output, Span<byte> planes)
    {
        var channels = header.Channels;
        Span<int> planeStart = channels.Length <= 64 ? stackalloc int[channels.Length] : new int[channels.Length];
        var position = 0;
        var offset = 0;
        Span<ushort> s = stackalloc ushort[16];
        for (var ci = 0; ci < channels.Length; ci++)
        {
            var c = channels[ci];
            var nx = header.SamplesInRow(c);
            var ny = ExrHeader.LinesIn(c, y0, y1);
            planeStart[ci] = offset;
            var bytes = nx * ny * c.Size;
            var plane = planes.Slice(offset, bytes);
            offset += bytes;
            if (c.Type != ExrPixelType.Half)
            {
                if (position + bytes > data.Length)
                {
                    return false;
                }

                data.Slice(position, bytes).CopyTo(plane);
                position += bytes;
                continue;
            }

            var values = MemoryMarshal.Cast<byte, ushort>(plane);
            var exp = c.PerceptuallyLinear ? ExpTable : null;
            for (var y = 0; y < ny; y += 4)
            {
                var rows = Math.Min(4, ny - y);
                for (var x = 0; x < nx; x += 4)
                {
                    if (position + 3 > data.Length)
                    {
                        return false;
                    }

                    if (data[position + 2] >= 13 << 2)
                    {
                        Unpack3(data.Slice(position, 3), s);
                        position += 3;
                    }
                    else
                    {
                        if (position + 14 > data.Length)
                        {
                            return false;
                        }

                        Unpack14(data.Slice(position, 14), s);
                        position += 14;
                    }

                    if (exp is not null)
                    {
                        for (var i = 0; i < 16; i++)
                        {
                            s[i] = exp[s[i]];
                        }
                    }

                    var columns = Math.Min(4, nx - x);
                    for (var r = 0; r < rows; r++)
                    {
                        s.Slice(r * 4, columns).CopyTo(values.Slice((y + r) * nx + x, columns));
                    }
                }
            }

            if (!BitConverter.IsLittleEndian)
            {
                BinaryPrimitives.ReverseEndianness(values, values);
            }
        }

        // Planes back to lines.
        var o = 0;
        Span<int> lineOf = channels.Length <= 64 ? stackalloc int[channels.Length] : new int[channels.Length];
        lineOf.Clear();
        for (var y = y0; y <= y1; y++)
        {
            for (var ci = 0; ci < channels.Length; ci++)
            {
                var c = channels[ci];
                if (ExrHeader.FloorMod(y, c.YSampling) != 0)
                {
                    continue;
                }

                var rowBytes = header.SamplesInRow(c) * c.Size;
                planes.Slice(planeStart[ci] + lineOf[ci] * rowBytes, rowBytes).CopyTo(output[o..]);
                lineOf[ci]++;
                o += rowBytes;
            }
        }

        return true;
    }

    /// <summary>Bytes of the per-channel planes <see cref="B44"/> needs for rows [y0, y1].</summary>
    public static int B44PlaneSize(ExrHeader header, int y0, int y1)
    {
        var bytes = 0;
        foreach (var c in header.Channels)
        {
            bytes += ExrHeader.LinesIn(c, y0, y1) * header.SamplesInRow(c) * c.Size;
        }

        return bytes;
    }

    /// <summary>
    /// Sixteen values from 14 bytes: the first value, a 6-bit shift, and fifteen 6-bit
    /// differences, down the first column and then along each row. Values are kept in an
    /// ordered form (sign flipped for positive, all bits for negative) and turned back at the end.
    /// </summary>
    internal static void Unpack14(ReadOnlySpan<byte> b, Span<ushort> s)
    {
        var shift = b[2] >> 2;
        var bias = 0x20 << shift;

        s[0] = (ushort)(b[0] << 8 | b[1]);
        s[4] = (ushort)(s[0] + ((((b[2] << 4) | (b[3] >> 4)) & 0x3F) << shift) - bias);
        s[8] = (ushort)(s[4] + ((((b[3] << 2) | (b[4] >> 6)) & 0x3F) << shift) - bias);
        s[12] = (ushort)(s[8] + ((b[4] & 0x3F) << shift) - bias);

        s[1] = (ushort)(s[0] + ((b[5] >> 2) << shift) - bias);
        s[5] = (ushort)(s[4] + ((((b[5] << 4) | (b[6] >> 4)) & 0x3F) << shift) - bias);
        s[9] = (ushort)(s[8] + ((((b[6] << 2) | (b[7] >> 6)) & 0x3F) << shift) - bias);
        s[13] = (ushort)(s[12] + ((b[7] & 0x3F) << shift) - bias);

        s[2] = (ushort)(s[1] + ((b[8] >> 2) << shift) - bias);
        s[6] = (ushort)(s[5] + ((((b[8] << 4) | (b[9] >> 4)) & 0x3F) << shift) - bias);
        s[10] = (ushort)(s[9] + ((((b[9] << 2) | (b[10] >> 6)) & 0x3F) << shift) - bias);
        s[14] = (ushort)(s[13] + ((b[10] & 0x3F) << shift) - bias);

        s[3] = (ushort)(s[2] + ((b[11] >> 2) << shift) - bias);
        s[7] = (ushort)(s[6] + ((((b[11] << 4) | (b[12] >> 4)) & 0x3F) << shift) - bias);
        s[11] = (ushort)(s[10] + ((((b[12] << 2) | (b[13] >> 6)) & 0x3F) << shift) - bias);
        s[15] = (ushort)(s[14] + ((b[13] & 0x3F) << shift) - bias);

        for (var i = 0; i < 16; i++)
        {
            s[i] = Unorder(s[i]);
        }
    }

    /// <summary>A flat block: one value in the first two bytes, for all sixteen pixels.</summary>
    internal static void Unpack3(ReadOnlySpan<byte> b, Span<ushort> s) => s.Fill(Unorder((ushort)(b[0] << 8 | b[1])));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ushort Unorder(ushort v) => (v & 0x8000) != 0 ? (ushort)(v & 0x7FFF) : (ushort)~v;

    private static ushort[]? _expTable;

    /// <summary>
    /// For channels stored perceptually: half x to half exp(x / 8). Non-finite inputs give 0,
    /// inputs whose result would overflow give the largest half.
    /// </summary>
    internal static ushort[] ExpTable => _expTable ??= BuildExpTable();

    private static ushort[] BuildExpTable()
    {
        var table = new ushort[65536];
        var limit = 8 * Math.Log(65504.0);
        for (var i = 0; i < table.Length; i++)
        {
            var h = BitConverter.UInt16BitsToHalf((ushort)i);
            Half result;
            if (!Half.IsFinite(h))
            {
                result = (Half)0f;
            }
            else if ((double)h >= limit)
            {
                result = Half.MaxValue;
            }
            else
            {
                result = (Half)Math.Exp((float)h / 8f);
            }

            table[i] = BitConverter.HalfToUInt16Bits(result);
        }

        return table;
    }
}
