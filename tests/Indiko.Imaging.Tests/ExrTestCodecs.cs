// Compressors for building OpenEXR test files, ported from OpenEXR
// (https://github.com/AcademySoftwareFoundation/openexr), release 3.2, licensed under the
// BSD-3-Clause licence (see NOTICE):
//   src/lib/OpenEXR/ImfPxr24Compressor.cpp  floatToFloat24 and the PXR24 byte planes (Pxr24, Float24)
//   src/lib/OpenEXR/ImfB44Compressor.cpp    shiftAndRound, pack and the block walk (B44, Pack)
// Copyright Contributors to the OpenEXR Project. SPDX-License-Identifier: BSD-3-Clause.

using System.Buffers.Binary;
using System.IO.Compression;
using Indiko.Imaging.Formats.Exr;

namespace Indiko.Imaging.Tests;

/// <summary>The encoding side of PXR24 and B44, which the library only decodes.</summary>
internal static class ExrTestCodecs
{
    public static byte[] Zlib(ReadOnlySpan<byte> data)
    {
        var output = new MemoryStream();
        using (var z = new ZLibStream(output, CompressionLevel.Optimal, leaveOpen: true))
        {
            z.Write(data);
        }

        return output.ToArray();
    }

    /// <summary>A 32-bit float rounded to its top 24 bits: sign, exponent and 15 mantissa bits.</summary>
    public static uint Float24(float f)
    {
        var bits = BitConverter.SingleToUInt32Bits(f);
        var s = bits & 0x80000000;
        var e = bits & 0x7F800000;
        var m = bits & 0x007FFFFF;
        uint i;
        if (e == 0x7F800000)
        {
            if (m != 0)
            {
                m >>= 8;
                i = (e >> 8) | m | (m == 0 ? 1u : 0u);
            }
            else
            {
                i = e >> 8;
            }
        }
        else
        {
            i = ((e | m) + (m & 0x00000080)) >> 8;
            if (i >= 0x7F8000)
            {
                i = (e | m) >> 8;
            }
        }

        return (s >> 8) | i;
    }

    /// <summary>PXR24: per line and channel, differences split into byte planes, then zlib. Every channel is sampled on every line.</summary>
    public static byte[] Pxr24(byte[] raw, (string Name, ExrPixelType Type)[] channels, int width, int lines)
    {
        var output = new List<byte>();
        var position = 0;
        for (var y = 0; y < lines; y++)
        {
            foreach (var (_, type) in channels)
            {
                switch (type)
                {
                    case ExrPixelType.UnsignedInt:
                    {
                        var planes = new byte[4][];
                        for (var p = 0; p < 4; p++)
                        {
                            planes[p] = new byte[width];
                        }

                        uint previous = 0;
                        for (var x = 0; x < width; x++)
                        {
                            var pixel = BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(position + 4 * x));
                            var diff = pixel - previous;
                            previous = pixel;
                            planes[0][x] = (byte)(diff >> 24);
                            planes[1][x] = (byte)(diff >> 16);
                            planes[2][x] = (byte)(diff >> 8);
                            planes[3][x] = (byte)diff;
                        }

                        output.AddRange(planes.SelectMany(p => p));
                        position += 4 * width;
                        break;
                    }

                    case ExrPixelType.Half:
                    {
                        var high = new byte[width];
                        var low = new byte[width];
                        ushort previous = 0;
                        for (var x = 0; x < width; x++)
                        {
                            var pixel = BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(position + 2 * x));
                            var diff = (ushort)(pixel - previous);
                            previous = pixel;
                            high[x] = (byte)(diff >> 8);
                            low[x] = (byte)diff;
                        }

                        output.AddRange(high);
                        output.AddRange(low);
                        position += 2 * width;
                        break;
                    }

                    default:
                    {
                        var planes = new byte[3][];
                        for (var p = 0; p < 3; p++)
                        {
                            planes[p] = new byte[width];
                        }

                        uint previous = 0;
                        for (var x = 0; x < width; x++)
                        {
                            var pixel = Float24(BinaryPrimitives.ReadSingleLittleEndian(raw.AsSpan(position + 4 * x)));
                            var diff = pixel - previous;
                            previous = pixel;
                            planes[0][x] = (byte)(diff >> 16);
                            planes[1][x] = (byte)(diff >> 8);
                            planes[2][x] = (byte)diff;
                        }

                        output.AddRange(planes.SelectMany(p => p));
                        position += 4 * width;
                        break;
                    }
                }
            }
        }

        return Zlib([.. output]);
    }

    /// <summary>
    /// B44 or B44A: channel by channel, half channels as 4×4 blocks (edges padded by repeating
    /// the last row and column), other channels raw.
    /// </summary>
    public static byte[] B44(byte[] raw, (string Name, ExrPixelType Type, bool Linear)[] channels, int width, int lines, bool flatFields)
    {
        // Lines to planes.
        var planes = channels.Select(c => new byte[width * lines * (c.Type == ExrPixelType.Half ? 2 : 4)]).ToArray();
        var position = 0;
        for (var y = 0; y < lines; y++)
        {
            for (var c = 0; c < channels.Length; c++)
            {
                var rowBytes = width * (channels[c].Type == ExrPixelType.Half ? 2 : 4);
                raw.AsSpan(position, rowBytes).CopyTo(planes[c].AsSpan(y * rowBytes));
                position += rowBytes;
            }
        }

        var output = new List<byte>();
        var block = new byte[14];
        var s = new ushort[16];
        for (var c = 0; c < channels.Length; c++)
        {
            if (channels[c].Type != ExrPixelType.Half)
            {
                output.AddRange(planes[c]);
                continue;
            }

            var values = new ushort[width * lines];
            for (var i = 0; i < values.Length; i++)
            {
                values[i] = BinaryPrimitives.ReadUInt16LittleEndian(planes[c].AsSpan(2 * i));
            }

            for (var y = 0; y < lines; y += 4)
            {
                for (var x = 0; x < width; x += 4)
                {
                    for (var r = 0; r < 4; r++)
                    {
                        var row = Math.Min(y + r, lines - 1);
                        for (var k = 0; k < 4; k++)
                        {
                            s[r * 4 + k] = values[row * width + Math.Min(x + k, width - 1)];
                        }
                    }

                    if (channels[c].Linear)
                    {
                        for (var i = 0; i < 16; i++)
                        {
                            s[i] = Log(s[i]);
                        }
                    }

                    var n = Pack(s, block, flatFields, exactMax: !channels[c].Linear);
                    output.AddRange(block.AsSpan(0, n).ToArray());
                }
            }
        }

        return [.. output];
    }

    /// <summary>Half x to half 8 ln x, 0 for non-finite or negative x: the inverse of the decoder's exp table.</summary>
    public static ushort Log(ushort bits)
    {
        var h = BitConverter.UInt16BitsToHalf(bits);
        if (!Half.IsFinite(h) || h < Half.Zero)
        {
            return 0;
        }

        return BitConverter.HalfToUInt16Bits((Half)(8 * Math.Log((float)h)));
    }

    private static int ShiftAndRound(int x, int shift)
    {
        x <<= 1;
        var a = (1 << shift) - 1;
        shift += 1;
        var b = (x >> shift) & 1;
        return (x + a + b) >> shift;
    }

    /// <summary>Pack sixteen half values into 14 bytes, or 3 when they are all equal and flat fields are on.</summary>
    public static int Pack(ReadOnlySpan<ushort> s, Span<byte> b, bool flatFields, bool exactMax)
    {
        Span<int> d = stackalloc int[16];
        Span<int> r = stackalloc int[15];
        Span<ushort> t = stackalloc ushort[16];
        const int bias = 0x20;
        for (var i = 0; i < 16; i++)
        {
            t[i] = (s[i] & 0x7C00) == 0x7C00 ? (ushort)0x8000 : (s[i] & 0x8000) != 0 ? (ushort)~s[i] : (ushort)(s[i] | 0x8000);
        }

        ushort tMax = 0;
        foreach (var v in t)
        {
            tMax = Math.Max(tMax, v);
        }

        int rMin, rMax;
        var shift = -1;
        do
        {
            shift++;
            for (var i = 0; i < 16; i++)
            {
                d[i] = ShiftAndRound(tMax - t[i], shift);
            }

            r[0] = d[0] - d[4] + bias;
            r[1] = d[4] - d[8] + bias;
            r[2] = d[8] - d[12] + bias;
            r[3] = d[0] - d[1] + bias;
            r[4] = d[4] - d[5] + bias;
            r[5] = d[8] - d[9] + bias;
            r[6] = d[12] - d[13] + bias;
            r[7] = d[1] - d[2] + bias;
            r[8] = d[5] - d[6] + bias;
            r[9] = d[9] - d[10] + bias;
            r[10] = d[13] - d[14] + bias;
            r[11] = d[2] - d[3] + bias;
            r[12] = d[6] - d[7] + bias;
            r[13] = d[10] - d[11] + bias;
            r[14] = d[14] - d[15] + bias;
            rMin = rMax = r[0];
            for (var i = 1; i < 15; i++)
            {
                rMin = Math.Min(rMin, r[i]);
                rMax = Math.Max(rMax, r[i]);
            }
        }
        while (rMin < 0 || rMax > 0x3F);

        if (rMin == bias && rMax == bias && flatFields)
        {
            b[0] = (byte)(t[0] >> 8);
            b[1] = (byte)t[0];
            b[2] = 0xFC;
            return 3;
        }

        if (exactMax)
        {
            t[0] = (ushort)(tMax - (d[0] << shift));
        }

        b[0] = (byte)(t[0] >> 8);
        b[1] = (byte)t[0];
        b[2] = (byte)((shift << 2) | (r[0] >> 4));
        b[3] = (byte)((r[0] << 4) | (r[1] >> 2));
        b[4] = (byte)((r[1] << 6) | r[2]);
        b[5] = (byte)((r[3] << 2) | (r[4] >> 4));
        b[6] = (byte)((r[4] << 4) | (r[5] >> 2));
        b[7] = (byte)((r[5] << 6) | r[6]);
        b[8] = (byte)((r[7] << 2) | (r[8] >> 4));
        b[9] = (byte)((r[8] << 4) | (r[9] >> 2));
        b[10] = (byte)((r[9] << 6) | r[10]);
        b[11] = (byte)((r[11] << 2) | (r[12] >> 4));
        b[12] = (byte)((r[12] << 4) | (r[13] >> 2));
        b[13] = (byte)((r[13] << 6) | r[14]);
        return 14;
    }
}
