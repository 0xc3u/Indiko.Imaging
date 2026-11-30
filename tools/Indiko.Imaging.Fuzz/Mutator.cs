using System.Buffers.Binary;

namespace Indiko.Imaging.Fuzz;

/// <summary>
/// Damages an input the way files get damaged and the way hostile files are built: flipped bits,
/// boundary values in length and size fields, cut, repeated and spliced ranges. PNG chunk
/// checksums are repaired afterwards most of the time, or nearly every change would stop at the
/// checksum and never reach the code behind it.
/// </summary>
internal sealed class Mutator(Random random)
{
    /// <summary>No mutated input grows past this.</summary>
    public const int MaxLength = 1 << 20;

    private static readonly byte[] InterestingBytes = [0, 1, 0x7F, 0x80, 0xFF, 0x10, 0x20, 0x40];
    private static readonly short[] InterestingShorts = [0, 1, -1, 0x7F, 0x80, 0xFF, 0x100, 0x7FFF, short.MinValue, 0x3FFF, 0x4000];
    private static readonly int[] InterestingInts = [0, 1, -1, 0xFF, 0xFFFF, 0x10000, 0x7FFF, int.MaxValue, int.MinValue, 0x3FFFFFFF, 0x40000000, 0x01000000];

    public byte[] Mutate(byte[] parent, IReadOnlyList<byte[]> corpus)
    {
        var data = new List<byte>(parent);
        var count = 1 << random.Next(5);
        for (var i = 0; i < count; i++)
        {
            MutateOnce(data, corpus);
        }

        if (data.Count > MaxLength)
        {
            data.RemoveRange(MaxLength, data.Count - MaxLength);
        }

        var result = data.ToArray();
        if (random.Next(10) < 8)
        {
            Png.RepairChecksums(result);
        }

        return result;
    }

    private void MutateOnce(List<byte> data, IReadOnlyList<byte[]> corpus)
    {
        if (data.Count == 0)
        {
            data.Add((byte)random.Next(256));
            return;
        }

        var at = Offset(data.Count);
        switch (random.Next(13))
        {
            case 0:
                data[at] ^= (byte)(1 << random.Next(8));
                break;
            case 1:
                data[at] = (byte)random.Next(256);
                break;
            case 2:
                data[at] = InterestingBytes[random.Next(InterestingBytes.Length)];
                break;
            case 3:
                data[at] = (byte)(data[at] + random.Next(-16, 17));
                break;
            case 4:
                Write(data, at, InterestingShorts[random.Next(InterestingShorts.Length)], 2);
                break;
            case 5:
                Write(data, at, InterestingInts[random.Next(InterestingInts.Length)], 4);
                break;
            case 6:
                Write(data, at, (int)Read(data, at, 4) + random.Next(-64, 65), 4);
                break;
            case 7:
                data.RemoveRange(at, data.Count - at);
                break;
            case 8:
                data.RemoveRange(at, Math.Min(Length(), data.Count - at));
                break;
            case 9:
                {
                    var length = Math.Min(Length(), data.Count - at);
                    data.InsertRange(Offset(data.Count + 1), data.GetRange(at, length));
                    break;
                }

            case 10:
                {
                    var insert = new byte[Length()];
                    random.NextBytes(insert);
                    data.InsertRange(at, insert);
                    break;
                }

            case 11:
                {
                    var from = Offset(data.Count);
                    var length = Math.Min(Length(), Math.Min(data.Count - from, data.Count - at));
                    var copy = data.GetRange(from, length);
                    for (var i = 0; i < length; i++)
                    {
                        data[at + i] = copy[i];
                    }

                    break;
                }

            default:
                {
                    // Splice: this input's head on another's tail.
                    var other = corpus[random.Next(corpus.Count)];
                    if (other.Length == 0)
                    {
                        break;
                    }

                    var from = random.Next(other.Length);
                    data.RemoveRange(at, data.Count - at);
                    data.AddRange(other.AsSpan(from, Math.Min(other.Length - from, MaxLength / 2)).ToArray());
                    break;
                }
        }
    }

    /// <summary>Offsets near the start are where the headers are: favour them.</summary>
    private int Offset(int length) => random.Next(2) == 0 ? random.Next(Math.Min(length, 64)) : random.Next(length);

    private int Length() => 1 + (random.Next(4) == 0 ? random.Next(1024) : random.Next(16));

    private void Write(List<byte> data, int at, int value, int size)
    {
        if (at + size > data.Count)
        {
            return;
        }

        Span<byte> bytes = stackalloc byte[4];
        if (random.Next(2) == 0)
        {
            BinaryPrimitives.WriteInt32LittleEndian(bytes, value);
        }
        else
        {
            BinaryPrimitives.WriteInt32BigEndian(bytes, size == 2 ? value << 16 : value);
        }

        for (var i = 0; i < size; i++)
        {
            data[at + i] = bytes[i];
        }
    }

    private static uint Read(List<byte> data, int at, int size)
    {
        uint value = 0;
        for (var i = 0; i < size && at + i < data.Count; i++)
        {
            value |= (uint)data[at + i] << (8 * i);
        }

        return value;
    }

    /// <summary>PNG chunk checksums, recomputed so that a changed chunk is still read.</summary>
    internal static class Png
    {
        private static readonly uint[] Table = CreateTable();

        public static void RepairChecksums(byte[] data)
        {
            ReadOnlySpan<byte> signature = [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A];
            if (!data.AsSpan().StartsWith(signature))
            {
                return;
            }

            var at = 8;
            while (at + 12 <= data.Length)
            {
                var length = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(at));
                if (length > data.Length - at - 12)
                {
                    return;
                }

                var crc = Crc(data.AsSpan(at + 4, 4 + (int)length));
                BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(at + 8 + (int)length), crc);
                at += 12 + (int)length;
            }
        }

        private static uint Crc(ReadOnlySpan<byte> bytes)
        {
            var crc = 0xFFFFFFFFu;
            foreach (var b in bytes)
            {
                crc = Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
            }

            return crc ^ 0xFFFFFFFFu;
        }

        private static uint[] CreateTable()
        {
            var table = new uint[256];
            for (var n = 0u; n < 256; n++)
            {
                var c = n;
                for (var k = 0; k < 8; k++)
                {
                    c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
                }

                table[n] = c;
            }

            return table;
        }
    }
}
