using System.Buffers.Binary;

namespace Indiko.Imaging.Formats.Webp.Lossy;

/// <summary>Writes a key frame: the uncompressed chunk, the first partition (header and modes) and the token partition (RFC 6386, sections 9 and 19).</summary>
internal static unsafe class Vp8EncBitstream
{
    /// <summary>The first partition's size is a 19-bit field.</summary>
    private const int MaxFirstPartition = (1 << 19) - 1;

    /// <summary>
    /// Picks each coefficient probability from the counts when the bits saved pay for the update
    /// (8 bits plus the update flag); the others keep their default.
    /// </summary>
    public static void ChooseProbabilities(int[] counts, byte[] probs)
    {
        var defaults = Vp8Tables.DefaultCoefficientProbabilities;
        var update = Vp8Tables.CoefficientUpdateProbabilities;
        for (var i = 0; i < 1056; i++)
        {
            long n0 = counts[2 * i];
            long n1 = counts[2 * i + 1];
            var total = n0 + n1;
            int old = defaults[i];
            probs[i] = (byte)old;
            if (total == 0)
            {
                continue;
            }

            var p = (int)Math.Clamp((n0 * 256 + total / 2) / total, 1, 255);
            if (p == old)
            {
                continue;
            }

            var keep = Vp8EncCosts.CountCost(n0, n1, old) + Vp8EncCosts.BitCost(0, update[i]);
            var change = Vp8EncCosts.CountCost(n0, n1, p) + Vp8EncCosts.BitCost(1, update[i]) + 8 * 256;
            if (change < keep)
            {
                probs[i] = (byte)p;
            }
        }
    }

    /// <summary>The complete frame, or null when the first partition would overflow its size field.</summary>
    public static byte[]? Write(Vp8EncFrame frame)
    {
        var probs = new byte[1056];
        ChooseProbabilities(frame.TokenCounts, probs);

        // The token partition is independent of the first: write both at once.
        Vp8EncBoolWriter WriteTokens()
        {
            long total = 0;
            foreach (var row in frame.RowTokens)
            {
                total += row.Count;
            }

            var writer = new Vp8EncBoolWriter((int)Math.Min(int.MaxValue / 2, total / 6 + 4096));
            foreach (var row in frame.RowTokens)
            {
                writer.PutTokens(row.Data.AsSpan(0, row.Count), probs);
            }

            return writer;
        }

        var tokenTask = frame.Threads > 1 ? Task.Run(WriteTokens) : null;

        var count = frame.MbW * frame.MbH;
        var skips = frame.SkipCount;
        var skipProb = Probability(count - skips, count);

        var segmented = frame.SegmentCount > 1;
        Span<int> segmentProbs = stackalloc int[3];
        if (segmented)
        {
            Span<long> population = stackalloc long[4];
            for (var i = 0; i < count; i++)
            {
                population[frame.Info[i].Segment]++;
            }

            segmentProbs[0] = Probability(population[0] + population[1], count);
            segmentProbs[1] = Probability(population[0], population[0] + population[1]);
            segmentProbs[2] = Probability(population[2], population[2] + population[3]);
        }

        // First partition.
        var header = new Vp8EncBoolWriter(count * 8 + 4096);
        header.PutLiteral(0, 1); // colour space: BT.601
        header.PutLiteral(0, 1); // clamping required
        header.PutBit(segmented ? 1 : 0, 128);
        var frameLevel = 0;
        for (var s = 0; s < frame.SegmentCount; s++)
        {
            frameLevel = Math.Max(frameLevel, frame.Segments[s].FilterLevel);
        }

        if (segmented)
        {
            header.PutBit(1, 128); // update the map
            header.PutBit(1, 128); // update the data
            header.PutBit(1, 128); // absolute values
            for (var s = 0; s < 4; s++)
            {
                header.PutOptionalSigned(s < frame.SegmentCount ? frame.Segments[s].Quant : 0, 7);
            }

            for (var s = 0; s < 4; s++)
            {
                header.PutOptionalSigned(s < frame.SegmentCount ? frame.Segments[s].FilterLevel : 0, 6);
            }

            for (var i = 0; i < 3; i++)
            {
                header.PutBit(segmentProbs[i] != 255 ? 1 : 0, 128);
                if (segmentProbs[i] != 255)
                {
                    header.PutLiteral(segmentProbs[i], 8);
                }
            }
        }

        // Loop filter: normal type; with segments the frame level only switches filtering on.
        header.PutLiteral(0, 1);
        header.PutLiteral(frameLevel, 6);
        header.PutLiteral(frame.Options.FilterSharpness, 3);
        header.PutBit(0, 128); // no mode or reference deltas
        header.PutLiteral(0, 2); // one token partition

        header.PutLiteral(frame.Segments[0].Quant, 7);
        header.PutBit(0, 128); // y_dc_delta
        header.PutBit(0, 128); // y2_dc_delta
        header.PutBit(0, 128); // y2_ac_delta
        header.PutOptionalSigned(Vp8EncAnalysis.UvQuantDelta, 4); // uv_dc_delta
        header.PutOptionalSigned(Vp8EncAnalysis.UvQuantDelta, 4); // uv_ac_delta

        header.PutBit(1, 128); // refresh entropy probabilities

        var defaults = Vp8Tables.DefaultCoefficientProbabilities;
        var update = Vp8Tables.CoefficientUpdateProbabilities;
        for (var i = 0; i < 1056; i++)
        {
            var changed = probs[i] != defaults[i];
            header.PutBit(changed ? 1 : 0, update[i]);
            if (changed)
            {
                header.PutLiteral(probs[i], 8);
            }
        }

        header.PutBit(1, 128); // skip flags coded
        header.PutLiteral(skipProb, 8);

        var late = new byte[1060];
        probs.CopyTo(late, 0);
        late[Vp8EncModes.SkipProbIndex] = (byte)skipProb;
        for (var i = 0; i < 3; i++)
        {
            late[Vp8EncModes.SegmentProbIndex + i] = (byte)(segmented ? segmentProbs[i] : 255);
        }

        foreach (var row in frame.RowModes)
        {
            header.PutTokens(row.Data.AsSpan(0, row.Count), late);
        }

        var first = header.Finish();
        if (first.Length > MaxFirstPartition)
        {
            tokenTask?.Wait();
            return null;
        }

        var tokens = tokenTask?.GetAwaiter().GetResult() ?? WriteTokens();
        var second = tokens.Finish();

        var output = new byte[10 + first.Length + second.Length];
        var tag = (first.Length << 5) | (1 << 4); // key frame (0), version 0, shown
        output[0] = (byte)tag;
        output[1] = (byte)(tag >> 8);
        output[2] = (byte)(tag >> 16);
        output[3] = 0x9D;
        output[4] = 0x01;
        output[5] = 0x2A;
        BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(6), (ushort)frame.Width);
        BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(8), (ushort)frame.Height);
        first.CopyTo(output.AsSpan(10));
        second.CopyTo(output.AsSpan(10 + first.Length));
        return output;
    }

    /// <summary>The probability of a zero, in 1/256, from counts; 255 when there are none.</summary>
    private static int Probability(long zeros, long total) =>
        total == 0 ? 255 : (int)Math.Clamp((zeros * 256 + total / 2) / total, 1, 255);
}
