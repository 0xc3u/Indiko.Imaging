namespace Indiko.Imaging.Formats.Webp.Lossless;

/// <summary>
/// Two-level lookup tables for canonical prefix codes. An entry holds the symbol (or, in the root
/// table, the offset of a second-level table) in its upper 16 bits and the number of bits it
/// consumes in its lower 8. A root entry consuming more than <see cref="RootBits"/> points to a
/// second-level table indexed by the next (bits - RootBits) bits.
/// </summary>
internal static class Vp8LHuffman
{
    public const int RootBits = 8;
    public const uint RootMask = (1u << RootBits) - 1;

    /// <summary>A growable table store; the tables of every code of an image live in one array.</summary>
    internal sealed class Store
    {
        public uint[] Table = new uint[4096];
        public int Used;

        /// <summary>
        /// Tables of single-symbol codes, shared: a stream may declare thousands of groups, and
        /// most of their codes are single symbols.
        /// </summary>
        public readonly Dictionary<int, int> Singles = [];

        public void Ensure(int extra)
        {
            if (Used + extra > Table.Length)
            {
                Array.Resize(ref Table, Math.Max(Table.Length * 2, Used + extra));
            }
        }
    }

    /// <summary>
    /// Builds the table of a code from its code lengths at the end of the store. Returns the
    /// table's offset, or -1 when the lengths do not form a valid code: all zero, over-subscribed,
    /// or incomplete with more than one symbol. A code of one symbol consumes no bits.
    /// </summary>
    public static int Build(Store store, ReadOnlySpan<byte> lengths, int rootBits, out int singleSymbol)
    {
        singleSymbol = -1;
        Span<int> count = stackalloc int[Vp8LCommon.MaxCodeLength + 1];
        Span<int> offset = stackalloc int[Vp8LCommon.MaxCodeLength + 2];
        var last = -1;
        for (var s = 0; s < lengths.Length; s++)
        {
            int len = lengths[s];
            if (len > Vp8LCommon.MaxCodeLength)
            {
                return -1;
            }

            count[len]++;
            if (len != 0)
            {
                last = s;
            }
        }

        var symbols = lengths.Length - count[0];
        var rootSize = 1 << rootBits;
        if (symbols == 0)
        {
            return -1;
        }

        var start = store.Used;
        if (symbols == 1)
        {
            singleSymbol = last;
            if (store.Singles.TryGetValue(last, out var shared))
            {
                return shared;
            }

            store.Ensure(rootSize);
            store.Table.AsSpan(start, rootSize).Fill((uint)last << 16);
            store.Used += rootSize;
            store.Singles[last] = start;
            return start;
        }

        var left = 1;
        for (var len = 1; len <= Vp8LCommon.MaxCodeLength; len++)
        {
            left = (left << 1) - count[len];
            if (left < 0)
            {
                return -1;
            }
        }

        if (left != 0)
        {
            return -1;
        }

        offset[1] = 0;
        for (var len = 1; len < Vp8LCommon.MaxCodeLength; len++)
        {
            offset[len + 1] = offset[len] + count[len];
        }

        Span<ushort> sorted = symbols <= 512 ? stackalloc ushort[symbols] : new ushort[symbols];
        for (var s = 0; s < lengths.Length; s++)
        {
            int len = lengths[s];
            if (len != 0)
            {
                sorted[offset[len]++] = (ushort)s;
            }
        }

        store.Ensure(rootSize);
        store.Used += rootSize;
        var key = 0;
        var index = 0;
        for (var len = 1; len <= rootBits; len++)
        {
            for (; count[len] > 0; count[len]--)
            {
                var entry = ((uint)sorted[index++] << 16) | (uint)len;
                var table = store.Table;
                for (var i = key; i < rootSize; i += 1 << len)
                {
                    table[start + i] = entry;
                }

                key = NextKey(key, len);
            }
        }

        var low = -1;
        var subStart = 0;
        var subBits = 0;
        for (var len = rootBits + 1; len <= Vp8LCommon.MaxCodeLength; len++)
        {
            for (; count[len] > 0; count[len]--)
            {
                if ((key & (rootSize - 1)) != low)
                {
                    subBits = NextTableBits(count, len, rootBits);
                    store.Ensure(1 << subBits);
                    subStart = store.Used - start;
                    store.Used += 1 << subBits;
                    low = key & (rootSize - 1);
                    store.Table[start + low] = ((uint)subStart << 16) | (uint)(subBits + rootBits);
                }

                var entry = ((uint)sorted[index++] << 16) | (uint)(len - rootBits);
                var table = store.Table;
                var subSize = 1 << subBits;
                for (var i = key >> rootBits; i < subSize; i += 1 << (len - rootBits))
                {
                    table[start + subStart + i] = entry;
                }

                key = NextKey(key, len);
            }
        }

        if (store.Used - start > 0xFFFF)
        {
            return -1;
        }

        return start;
    }

    /// <summary>Checks that code lengths form a valid code without building a table.</summary>
    public static bool IsValid(ReadOnlySpan<byte> lengths)
    {
        Span<int> count = stackalloc int[Vp8LCommon.MaxCodeLength + 1];
        foreach (var len in lengths)
        {
            if (len > Vp8LCommon.MaxCodeLength)
            {
                return false;
            }

            count[len]++;
        }

        var symbols = lengths.Length - count[0];
        if (symbols <= 1)
        {
            return symbols == 1;
        }

        var left = 1;
        for (var len = 1; len <= Vp8LCommon.MaxCodeLength; len++)
        {
            left = (left << 1) - count[len];
            if (left < 0)
            {
                return false;
            }
        }

        return left == 0;
    }

    /// <summary>The bit-reversed successor of a bit-reversed code of the given length.</summary>
    private static int NextKey(int key, int len)
    {
        var step = 1 << (len - 1);
        while ((key & step) != 0)
        {
            step >>= 1;
        }

        return step != 0 ? (key & (step - 1)) + step : key;
    }

    /// <summary>The index width of a second-level table that starts with a code of the given length.</summary>
    private static int NextTableBits(ReadOnlySpan<int> count, int len, int rootBits)
    {
        var left = 1 << (len - rootBits);
        while (len < Vp8LCommon.MaxCodeLength)
        {
            left -= count[len];
            if (left <= 0)
            {
                break;
            }

            len++;
            left <<= 1;
        }

        return len - rootBits;
    }
}
