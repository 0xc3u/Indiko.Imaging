using System.Buffers;
using Indiko.Imaging.Formats.Webp.Lossless;

namespace Indiko.Imaging.Formats.Webp;

/// <summary>The 'ALPH' chunk (RFC 9649 section 2.7.1.2): alpha for a lossy image, raw or lossless-coded, with an optional spatial filter.</summary>
internal static class WebpAlpha
{
    public const int CompressionNone = 0;
    public const int CompressionLossless = 1;

    public const int FilterNone = 0;
    public const int FilterHorizontal = 1;
    public const int FilterVertical = 2;
    public const int FilterGradient = 3;

    /// <summary>Decode an ALPH payload (header byte included) to one byte per pixel.</summary>
    public static byte[] Decode(ReadOnlySpan<byte> chunk, int width, int height, LoadOptions options)
    {
        var tolerate = options.Integrity == DecodeIntegrity.TolerateImageData;
        var count = width * height;
        var alpha = new byte[count];
        if (chunk.Length < 1)
        {
            if (!tolerate)
            {
                throw new InvalidImageContentException("The WebP alpha chunk is empty.");
            }

            alpha.AsSpan().Fill(255);
            return alpha;
        }

        var header = chunk[0];
        var compression = header & 3;
        var filter = (header >> 2) & 3;
        var data = chunk[1..];
        switch (compression)
        {
            case CompressionNone:
                if (data.Length < count)
                {
                    if (!tolerate)
                    {
                        throw new InvalidImageContentException("The WebP alpha data is truncated.");
                    }

                    data.CopyTo(alpha);
                    alpha.AsSpan(data.Length).Fill(255);
                    filter = FilterNone;
                }
                else
                {
                    data[..count].CopyTo(alpha);
                }

                break;

            case CompressionLossless:
            {
                var argb = ArrayPool<uint>.Shared.Rent(count);
                try
                {
                    Vp8LDecoder.Decode(data, width, height, headerless: true, argb.AsSpan(0, count), options.Configuration);
                    for (var i = 0; i < count; i++)
                    {
                        alpha[i] = (byte)(argb[i] >> 8);
                    }
                }
                finally
                {
                    ArrayPool<uint>.Shared.Return(argb);
                }

                break;
            }

            default:
                if (!tolerate)
                {
                    throw new InvalidImageContentException($"WebP alpha compression {compression} is not defined.");
                }

                alpha.AsSpan().Fill(255);
                return alpha;
        }

        Unfilter(alpha, width, height, filter);
        return alpha;
    }

    /// <summary>Undo a spatial filter in place: each value is the residue plus its prediction, modulo 256.</summary>
    public static void Unfilter(Span<byte> alpha, int width, int height, int filter)
    {
        if (filter == FilterNone || width == 0 || height == 0)
        {
            return;
        }

        // First row: the top-left pixel is predicted by 0, the rest by their left neighbour.
        for (var x = 1; x < width; x++)
        {
            alpha[x] += alpha[x - 1];
        }

        for (var y = 1; y < height; y++)
        {
            var row = alpha.Slice(y * width, width);
            var above = alpha.Slice((y - 1) * width, width);

            // First column: predicted by the pixel above, whatever the filter.
            row[0] += above[0];
            switch (filter)
            {
                case FilterHorizontal:
                    for (var x = 1; x < width; x++)
                    {
                        row[x] += row[x - 1];
                    }

                    break;

                case FilterVertical:
                    for (var x = 1; x < width; x++)
                    {
                        row[x] += above[x];
                    }

                    break;

                default:
                    for (var x = 1; x < width; x++)
                    {
                        row[x] += (byte)Math.Clamp(row[x - 1] + above[x] - above[x - 1], 0, 255);
                    }

                    break;
            }
        }
    }

    /// <summary>Apply a spatial filter: write each value's residue against its prediction to <paramref name="residue"/>.</summary>
    public static void Filter(ReadOnlySpan<byte> alpha, Span<byte> residue, int width, int height, int filter)
    {
        if (filter == FilterNone)
        {
            alpha[..(width * height)].CopyTo(residue);
            return;
        }

        residue[0] = alpha[0];
        for (var x = 1; x < width; x++)
        {
            residue[x] = (byte)(alpha[x] - alpha[x - 1]);
        }

        for (var y = 1; y < height; y++)
        {
            var row = alpha.Slice(y * width, width);
            var above = alpha.Slice((y - 1) * width, width);
            var output = residue.Slice(y * width, width);
            output[0] = (byte)(row[0] - above[0]);
            switch (filter)
            {
                case FilterHorizontal:
                    for (var x = 1; x < width; x++)
                    {
                        output[x] = (byte)(row[x] - row[x - 1]);
                    }

                    break;

                case FilterVertical:
                    for (var x = 1; x < width; x++)
                    {
                        output[x] = (byte)(row[x] - above[x]);
                    }

                    break;

                default:
                    for (var x = 1; x < width; x++)
                    {
                        output[x] = (byte)(row[x] - Math.Clamp(row[x - 1] + above[x] - above[x - 1], 0, 255));
                    }

                    break;
            }
        }
    }

    /// <summary>
    /// The filter that leaves the smallest residues (sum of their magnitudes as signed bytes),
    /// a cheap stand-in for the coded size.
    /// </summary>
    public static int ChooseFilter(ReadOnlySpan<byte> alpha, int width, int height)
    {
        var best = FilterNone;
        var bestCost = long.MaxValue;
        var residue = ArrayPool<byte>.Shared.Rent(width * height);
        try
        {
            for (var filter = FilterNone; filter <= FilterGradient; filter++)
            {
                Filter(alpha, residue, width, height, filter);
                long cost = 0;
                foreach (var r in residue.AsSpan(0, width * height))
                {
                    cost += Math.Abs((int)(sbyte)r);
                }

                if (cost < bestCost)
                {
                    bestCost = cost;
                    best = filter;
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(residue);
        }

        return best;
    }
}
