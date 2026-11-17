namespace Indiko.Imaging.Formats.Webp.Lossless;

/// <summary>
/// A canonical prefix code for the encoder: optimal length-limited code lengths by
/// package-merge, the bit-reversed codes to write, and the code's own transmission
/// (simple or normal code-length coding, RFC 9649 section 3.7.2.1).
/// </summary>
internal sealed class Vp8LPrefixCode
{
    /// <summary>The code lengths as transmitted.</summary>
    public readonly byte[] Lengths;

    /// <summary>Bits written per symbol: the code length, or 0 for a code of one symbol.</summary>
    public readonly byte[] Bits;

    /// <summary>The codes, bit-reversed for least-significant-bit-first writing.</summary>
    public readonly ushort[] Codes;

    public Vp8LPrefixCode(ReadOnlySpan<uint> counts, int maxLength)
    {
        var n = counts.Length;
        Lengths = new byte[n];
        Bits = new byte[n];
        Codes = new ushort[n];
        BuildLengths(counts, maxLength, Lengths);

        var used = 0;
        foreach (var l in Lengths)
        {
            used += l != 0 ? 1 : 0;
        }

        if (used <= 1)
        {
            return;
        }

        Lengths.CopyTo(Bits, 0);
        AssignCodes(Lengths, Codes);
    }

    /// <summary>Number of symbols with a non-zero length.</summary>
    public int UsedSymbols
    {
        get
        {
            var used = 0;
            foreach (var l in Lengths)
            {
                used += l != 0 ? 1 : 0;
            }

            return used;
        }
    }

    /// <summary>
    /// Optimal code lengths no longer than <paramref name="maxLength"/> (package-merge). A single
    /// used symbol gets length 1; no used symbol leaves all lengths zero.
    /// </summary>
    public static void BuildLengths(ReadOnlySpan<uint> counts, int maxLength, Span<byte> lengths)
    {
        lengths.Clear();
        var symbols = new List<int>();
        for (var s = 0; s < counts.Length; s++)
        {
            if (counts[s] != 0)
            {
                symbols.Add(s);
            }
        }

        var n = symbols.Count;
        if (n == 0)
        {
            return;
        }

        if (n == 1)
        {
            lengths[symbols[0]] = 1;
            return;
        }

        if (n == 2)
        {
            lengths[symbols[0]] = 1;
            lengths[symbols[1]] = 1;
            return;
        }

        var countsCopy = counts.ToArray();
        symbols.Sort((a, b) => countsCopy[a] != countsCopy[b] ? countsCopy[a].CompareTo(countsCopy[b]) : a.CompareTo(b));

        // Items of each level: weight, and for packages the index of their first child in the
        // level below (children are items 2k and 2k+1 of the packaged list); leaves have -1 - leaf.
        var levels = new (long Weight, int Ref)[maxLength][];
        var leaves = new (long Weight, int Ref)[n];
        for (var i = 0; i < n; i++)
        {
            leaves[i] = (counts[symbols[i]], -1 - i);
        }

        levels[0] = leaves;
        for (var level = 1; level < maxLength; level++)
        {
            var below = levels[level - 1];
            var packages = below.Length / 2;
            var merged = new (long Weight, int Ref)[n + packages];
            int a = 0, b = 0, m = 0;
            while (a < n || b < packages)
            {
                var packageWeight = b < packages ? below[2 * b].Weight + below[2 * b + 1].Weight : long.MaxValue;
                if (a < n && leaves[a].Weight <= packageWeight)
                {
                    merged[m++] = leaves[a++];
                }
                else
                {
                    merged[m++] = (packageWeight, 2 * b);
                    b++;
                }
            }

            levels[level] = merged;
        }

        // The 2n - 2 lightest items of the top list; each occurrence of a leaf adds one bit.
        var depth = new int[n];
        var top = maxLength - 1;
        var take = 2 * n - 2;
        var stack = new Stack<(int Level, int Index)>();
        for (var i = 0; i < take; i++)
        {
            stack.Push((top, i));
        }

        while (stack.Count > 0)
        {
            var (level, index) = stack.Pop();
            var item = levels[level][index];
            if (item.Ref < 0)
            {
                depth[-1 - item.Ref]++;
            }
            else
            {
                stack.Push((level - 1, item.Ref));
                stack.Push((level - 1, item.Ref + 1));
            }
        }

        for (var i = 0; i < n; i++)
        {
            lengths[symbols[i]] = (byte)depth[i];
        }
    }

    /// <summary>Canonical codes from lengths, bit-reversed.</summary>
    public static void AssignCodes(ReadOnlySpan<byte> lengths, Span<ushort> codes)
    {
        Span<int> count = stackalloc int[Vp8LCommon.MaxCodeLength + 1];
        Span<int> next = stackalloc int[Vp8LCommon.MaxCodeLength + 1];
        count.Clear();
        foreach (var l in lengths)
        {
            count[l]++;
        }

        count[0] = 0;
        var code = 0;
        for (var len = 1; len <= Vp8LCommon.MaxCodeLength; len++)
        {
            code = (code + count[len - 1]) << 1;
            next[len] = code;
        }

        for (var s = 0; s < lengths.Length; s++)
        {
            int len = lengths[s];
            if (len != 0)
            {
                codes[s] = (ushort)Reverse(next[len]++, len);
            }
        }
    }

    private static int Reverse(int code, int len)
    {
        var r = 0;
        for (var i = 0; i < len; i++)
        {
            r = (r << 1) | (code & 1);
            code >>= 1;
        }

        return r;
    }

    /// <summary>Writes one symbol.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public void Write(Vp8LBitWriter writer, int symbol) => writer.Write(Codes[symbol], Bits[symbol]);

    /// <summary>Transmits the code: a simple code where possible, else coded code lengths.</summary>
    public void Store(Vp8LBitWriter writer)
    {
        Span<int> used = stackalloc int[3];
        var count = 0;
        for (var s = 0; s < Lengths.Length && count < 3; s++)
        {
            if (Lengths[s] != 0)
            {
                used[count++] = s;
            }
        }

        if (count == 0)
        {
            // An unused code: one symbol, never read.
            writer.Write(1, 1);
            writer.Write(0, 1);
            writer.Write(0, 1);
            writer.Write(0, 1);
            return;
        }

        if (count <= 2 && used[count - 1] < 256)
        {
            writer.Write(1, 1);
            writer.Write((uint)(count - 1), 1);
            if (used[0] <= 1)
            {
                writer.Write(0, 1);
                writer.Write((uint)used[0], 1);
            }
            else
            {
                writer.Write(1, 1);
                writer.Write((uint)used[0], 8);
            }

            if (count == 2)
            {
                writer.Write((uint)used[1], 8);
            }

            return;
        }

        writer.Write(0, 1);
        StoreLengths(writer, Lengths);
    }

    /// <summary>Normal code-length coding: run-length tokens under a code of up to 7 bits.</summary>
    private static void StoreLengths(Vp8LBitWriter writer, ReadOnlySpan<byte> lengths)
    {
        var tokens = new List<(byte Code, byte Extra)>(lengths.Length);
        Tokenize(lengths, tokens);

        // Trailing tokens that only add zeros can be cut off by giving the token count.
        var trimmed = tokens.Count;
        while (trimmed > 0 && tokens[trimmed - 1].Code is 0 or 17 or 18)
        {
            trimmed--;
        }

        var writeCount = trimmed < tokens.Count && trimmed >= 2;
        var tokenCount = writeCount ? trimmed : tokens.Count;

        Span<uint> histogram = stackalloc uint[Vp8LCommon.CodeLengthCodes];
        histogram.Clear();
        for (var i = 0; i < tokenCount; i++)
        {
            histogram[tokens[i].Code]++;
        }

        var codeLengthCode = new Vp8LPrefixCode(histogram, 7);
        var order = Vp8LCommon.CodeLengthOrder;
        var codes = Vp8LCommon.CodeLengthCodes;
        while (codes > 4 && codeLengthCode.Lengths[order[codes - 1]] == 0)
        {
            codes--;
        }

        writer.Write((uint)(codes - 4), 4);
        for (var i = 0; i < codes; i++)
        {
            writer.Write(codeLengthCode.Lengths[order[i]], 3);
        }

        writer.Write(writeCount ? 1u : 0u, 1);
        if (writeCount)
        {
            var value = tokenCount - 2;
            var bitLength = value == 0 ? 1 : 32 - System.Numerics.BitOperations.LeadingZeroCount((uint)value);
            var pairs = (bitLength + 1) / 2;
            writer.Write((uint)(pairs - 1), 3);
            writer.Write((uint)value, pairs * 2);
        }

        for (var i = 0; i < tokenCount; i++)
        {
            var (code, extra) = tokens[i];
            codeLengthCode.Write(writer, code);
            switch (code)
            {
                case 16:
                    writer.Write(extra, 2);
                    break;
                case 17:
                    writer.Write(extra, 3);
                    break;
                case 18:
                    writer.Write(extra, 7);
                    break;
            }
        }
    }

    private static void Tokenize(ReadOnlySpan<byte> lengths, List<(byte Code, byte Extra)> tokens)
    {
        var previous = 8;
        var i = 0;
        while (i < lengths.Length)
        {
            var value = lengths[i];
            var run = 1;
            while (i + run < lengths.Length && lengths[i + run] == value)
            {
                run++;
            }

            i += run;
            if (value == 0)
            {
                while (run >= 11)
                {
                    var r = Math.Min(run, 138);
                    tokens.Add((18, (byte)(r - 11)));
                    run -= r;
                }

                if (run >= 3)
                {
                    tokens.Add((17, (byte)(run - 3)));
                    run = 0;
                }

                for (; run > 0; run--)
                {
                    tokens.Add((0, 0));
                }

                continue;
            }

            if (value != previous)
            {
                tokens.Add((value, 0));
                previous = value;
                run--;
            }

            while (run >= 3)
            {
                var r = Math.Min(run, 6);
                tokens.Add((16, (byte)(r - 3)));
                run -= r;
            }

            for (; run > 0; run--)
            {
                tokens.Add((value, 0));
            }
        }
    }
}
