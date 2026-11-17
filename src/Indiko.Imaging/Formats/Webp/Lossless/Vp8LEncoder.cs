using static Indiko.Imaging.Formats.Webp.Lossless.Vp8LCommon;

namespace Indiko.Imaging.Formats.Webp.Lossless;

/// <summary>Options for the lossless encoder.</summary>
/// <param name="Method">0–6: effort, as in the WebP container's encoder option "method".</param>
/// <param name="Quality">0–100: further effort within a method (larger = smaller files, slower).</param>
/// <param name="NearLossless">100 = off; 0–99 = near-lossless preprocessing level (smaller = more loss).</param>
/// <param name="Exact">Keep RGB under fully transparent pixels (else they may be altered for compression).</param>
internal readonly record struct Vp8LEncodeOptions(int Method, int Quality, int NearLossless, bool Exact);

/// <summary>
/// Encoder of the WebP lossless bitstream (RFC 9649, section 3). Chooses the transforms, parses
/// with LZ77 and the colour cache, clusters prefix-code groups and writes canonical codes.
/// </summary>
internal static class Vp8LEncoder
{
    private const int MaxEntropyTiles = 2600;

    /// <summary>
    /// Encodes ARGB pixels (0xAARRGGBB, row r at r × stride) to a VP8L bitstream.
    /// <paramref name="headerless"/> writes an ALPH lossless payload, without the header; the
    /// caller then puts alpha in green.
    /// </summary>
    public static byte[] Encode(ReadOnlySpan<uint> argb, int width, int height, int stride, in Vp8LEncodeOptions options, bool headerless, ImagingConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        if (width < 1 || height < 1 || width > MaxDimension || height > MaxDimension)
        {
            throw new ArgumentOutOfRangeException(nameof(width), $"A lossless WebP image must be 1 to {MaxDimension} pixels wide and high.");
        }

        if (stride < width || argb.Length < (long)(height - 1) * stride + width)
        {
            throw new ArgumentException("The pixel buffer is too small.", nameof(argb));
        }

        var method = Math.Clamp(options.Method, 0, 6);
        var quality = Math.Clamp(options.Quality, 0, 100);
        var nearLossless = Math.Clamp(options.NearLossless, 0, 100);
        var threads = Math.Max(1, configuration.MaxDegreeOfParallelism);

        var n = width * height;
        var px = GC.AllocateUninitializedArray<uint>(n);
        for (var y = 0; y < height; y++)
        {
            argb.Slice(y * stride, width).CopyTo(px.AsSpan(y * width, width));
        }

        var hasAlpha = false;
        var hasTransparent = false;
        foreach (var p in px)
        {
            if (p < 0xFF000000u)
            {
                hasAlpha = true;
                if (p < 0x01000000u)
                {
                    hasTransparent = true;
                    break;
                }
            }
        }

        if (hasTransparent && !options.Exact)
        {
            // What is under a fully transparent pixel is not part of the picture.
            for (var i = 0; i < px.Length; i++)
            {
                if (px[i] < 0x01000000u)
                {
                    px[i] = 0;
                }
            }
        }

        var settings = Settings.For(method, quality);
        var writer = new Vp8LBitWriter(n + 1024);
        if (!headerless)
        {
            writer.Write(Signature, 8);
            writer.Write((uint)(width - 1), 14);
            writer.Write((uint)(height - 1), 14);
            writer.Write(hasAlpha ? 1u : 0u, 1);
            writer.Write(0, 3);
        }

        var image = px;
        var imageWidth = width;
        var palette = TransformsPalette(px);
        var histoBits = HistoBits(method, palette is not null, width, height);
        if (palette is not null)
        {
            var widthBits = Vp8LEncoderTransforms.WidthBits(palette.Length);
            writer.Write(1, 1);
            writer.Write(TransformColorIndexing, 2);
            writer.Write((uint)(palette.Length - 1), 8);
            var deltas = new uint[palette.Length];
            deltas[0] = palette[0];
            for (var i = 1; i < palette.Length; i++)
            {
                deltas[i] = SubPixels(palette[i], palette[i - 1]);
            }

            EncodeImage(writer, deltas, palette.Length, 1, main: false, SubImageSettings(method), 0, threads);
            image = Vp8LEncoderTransforms.PackIndices(px, width, height, palette, widthBits, threads);
            imageWidth = DivRoundUp(width, widthBits);
        }
        else
        {
            var (subtractGreen, predict) = method == 0 && n > 0 ? (true, true) : Vp8LEncoderTransforms.Analyze(px, width, height, threads);
            if (nearLossless < 100 || (hasTransparent && !options.Exact))
            {
                predict = true;
            }

            if (subtractGreen)
            {
                writer.Write(1, 1);
                writer.Write(TransformSubtractGreen, 2);
                Parallel.For(0, height, new ParallelOptions { MaxDegreeOfParallelism = threads }, y =>
                    Vp8LTransforms.SubtractGreen(px.AsSpan(y * width, width), px.AsSpan(y * width, width)));
            }

            if (predict)
            {
                var bits = Math.Max(2, Math.Min(histoBits, method < 4 ? 6 : method > 4 ? 4 : 5));
                var modes = Vp8LEncoderTransforms.SelectPredictors(px, width, height, bits, settings.PredictorModes, settings.PredictorPasses, threads);
                writer.Write(1, 1);
                writer.Write(TransformPredictor, 2);
                writer.Write((uint)(bits - 2), 3);
                EncodeImage(writer, modes, DivRoundUp(width, bits), DivRoundUp(height, bits), main: false, SubImageSettings(method), 0, threads);

                var quantBits = nearLossless < 100 ? Math.Clamp((100 - nearLossless + 19) / 20, 1, 5) : 0;
                image = quantBits > 0 || (hasTransparent && !options.Exact)
                    ? Vp8LEncoderTransforms.PredictorResidualsInOrder(px, width, height, bits, modes, subtractGreen, quantBits, hasTransparent && !options.Exact)
                    : Vp8LEncoderTransforms.PredictorResiduals(px, width, height, bits, modes, threads);

                if (method > 0)
                {
                    var elements = Vp8LEncoderTransforms.SelectCrossColor(image, width, height, bits, settings.CrossColorSearch, threads);
                    writer.Write(1, 1);
                    writer.Write(TransformCrossColor, 2);
                    writer.Write((uint)(bits - 2), 3);
                    EncodeImage(writer, elements, DivRoundUp(width, bits), DivRoundUp(height, bits), main: false, SubImageSettings(method), 0, threads);
                    Vp8LEncoderTransforms.ApplyCrossColor(image, width, height, bits, elements, threads);
                }
            }
        }

        writer.Write(0, 1);
        EncodeImage(writer, image, imageWidth, height, main: true, settings with { Lz = settings.Lz with { Window = Math.Min(settings.Lz.Window, WindowFor(quality, imageWidth)) } }, settings.MetaCodes ? histoBits : 0, threads);
        return writer.ToArray();
    }


    private static uint[]? TransformsPalette(uint[] px) => Vp8LEncoderTransforms.FindPalette(px);

    /// <summary>
    /// The tile size of the entropy image: smaller for higher methods, but never so small that the
    /// image has more than about 2600 tiles.
    /// </summary>
    private static int HistoBits(int method, bool palette, int width, int height)
    {
        var bits = Math.Clamp((palette ? 9 : 7) - method, 2, 9);
        while (bits < 9 && (long)DivRoundUp(width, bits) * DivRoundUp(height, bits) > MaxEntropyTiles)
        {
            bits++;
        }

        return bits;
    }

    private static int WindowFor(int quality, int width)
    {
        const int max = (1 << 20) - 120;
        var window = quality > 75 ? max : quality > 50 ? width << 8 : quality > 25 ? width << 6 : width << 4;
        return Math.Min(window, max);
    }

    private readonly record struct Settings(Vp8LLzParams Lz, int[] PredictorModes, int PredictorPasses, int CrossColorSearch, bool MetaCodes, int MaxClusters, int Refinements, int GreedyLimit)
    {
        private static readonly int[] AllModes = [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13];
        private static readonly int[] SomeModes = [1, 2, 7, 11, 12, 13];
        private static readonly int[] FewModes = [1, 11];

        public static Settings For(int method, int quality)
        {
            // Effort grows with the method; quality scales the hash-chain depth inside it.
            var chain = method switch
            {
                0 => 4,
                1 => 8,
                2 => 16,
                3 => 24,
                4 => 64,
                5 => 96,
                _ => 160,
            };
            chain = Math.Max(1, chain * (25 + quality) / 100);
            var nice = method < 3 ? 64 : method < 5 ? 256 : 1024;
            var lz = new Vp8LLzParams((1 << 20) - 120, chain, nice, Optimal: true, MaxCacheBits: method == 0 ? 6 : 10, Passes: method >= 4 ? 2 : 1);
            return new Settings(
                lz,
                method <= 1 ? FewModes : method <= 2 ? SomeModes : AllModes,
                method >= 4 ? 2 : 1,
                method >= 5 ? 2 : method >= 2 ? 1 : 0,
                MetaCodes: method >= 1,
                MaxClusters: 1000,
                Refinements: method >= 5 ? 3 : method <= 2 ? 0 : quality >= 50 ? 2 : 1,
                GreedyLimit: method >= 6 ? 4096 : method == 5 ? 2000 : method == 4 ? 1000 : method == 3 ? 300 : 64);
        }
    }

    private static Settings SubImageSettings(int method) =>
        new(new Vp8LLzParams((1 << 20) - 120, method == 0 ? 0 : 16, 256, Optimal: false, MaxCacheBits: 0, Passes: 1), [], 1, 0, false, 1, 0, 0);

    /// <summary>
    /// Writes an entropy-coded image: colour cache, meta prefix codes (main image only), the
    /// prefix codes and the tokens.
    /// </summary>
    private static void EncodeImage(Vp8LBitWriter writer, uint[] pixels, int width, int height, bool main, Settings settings, int histoBits, int threads)
    {
        var stripes = Vp8LBackwardRefs.Parse(pixels, width, height, settings.Lz, threads, out var cacheBits);
        if (cacheBits > 0)
        {
            writer.Write(1, 1);
            writer.Write((uint)cacheBits, 4);
        }
        else
        {
            writer.Write(0, 1);
        }

        int[]? tileGroups = null;
        Vp8LHistogram[] groups;
        var tilesWide = 0;
        if (main && histoBits > 0)
        {
            tilesWide = DivRoundUp(width, histoBits);
            groups = Vp8LClustering.Cluster(stripes, pixels, width, height, histoBits, cacheBits, settings.MaxClusters, settings.Refinements, settings.GreedyLimit, threads, out tileGroups);
        }
        else
        {
            var h = new Vp8LHistogram(cacheBits);
            foreach (var s in stripes)
            {
                Vp8LBackwardRefs.AddToHistogram(h, s, pixels, null, false);
            }

            groups = [h];
        }

        if (main)
        {
            if (groups.Length > 1)
            {
                writer.Write(1, 1);
                writer.Write((uint)(histoBits - 2), 3);
                var entropy = new uint[tileGroups!.Length];
                for (var i = 0; i < entropy.Length; i++)
                {
                    entropy[i] = (uint)tileGroups[i] << 8;
                }

                EncodeImage(writer, entropy, tilesWide, DivRoundUp(height, histoBits), main: false, SubImageSettings(4), 0, threads);
            }
            else
            {
                writer.Write(0, 1);
                tileGroups = null;
            }
        }

        var codes = new Vp8LPrefixCode[groups.Length][];
        Parallel.For(0, groups.Length, new ParallelOptions { MaxDegreeOfParallelism = threads }, g =>
        {
            codes[g] = new Vp8LPrefixCode[5];
            for (var k = 0; k < 5; k++)
            {
                codes[g][k] = new Vp8LPrefixCode(groups[g].Alphabet(k), MaxCodeLength);
            }
        });

        foreach (var group in codes)
        {
            foreach (var code in group)
            {
                code.Store(writer);
            }
        }

        // Tokens: each stripe into its own writer, in parallel, then concatenated.
        if (stripes.Length == 1)
        {
            WriteTokens(writer, stripes[0], pixels, width, codes, tileGroups, histoBits, tilesWide);
            return;
        }

        var parts = new Vp8LBitWriter[stripes.Length];
        Parallel.For(0, stripes.Length, new ParallelOptions { MaxDegreeOfParallelism = threads }, s =>
        {
            parts[s] = new Vp8LBitWriter((stripes[s].End - stripes[s].Start) + 64);
            WriteTokens(parts[s], stripes[s], pixels, width, codes, tileGroups, histoBits, tilesWide);
        });

        foreach (var part in parts)
        {
            writer.Append(part);
        }
    }

    private static void WriteTokens(Vp8LBitWriter writer, Vp8LTokens t, uint[] pixels, int width, Vp8LPrefixCode[][] codes, int[]? tileGroups, int histoBits, int tilesWide)
    {
        var pos = t.Start;
        var x = pos % width;
        var y = pos / width;
        var code = 0;
        for (var k = 0; k < t.Count; k++)
        {
            var g = tileGroups is null ? codes[0] : codes[tileGroups[(y >> histoBits) * tilesWide + (x >> histoBits)]];
            var item = t.Items[k];
            int length;
            switch (item & Vp8LTokens.KindMask)
            {
                case 0:
                {
                    var p = pixels[pos];
                    g[0].Write(writer, (int)((p >> 8) & 0xFF));
                    g[1].Write(writer, (int)((p >> 16) & 0xFF));
                    g[2].Write(writer, (int)(p & 0xFF));
                    g[3].Write(writer, (int)(p >> 24));
                    length = 1;
                    break;
                }

                case Vp8LTokens.CacheKind:
                    g[0].Write(writer, LiteralCount + LengthPrefixCount + (int)(item & 0xFFFF));
                    length = 1;
                    break;
                default:
                {
                    length = (int)(item & 0xFFFF);
                    var lp = PrefixEncode(length, out var lb, out var lx);
                    g[0].Write(writer, LiteralCount + lp);
                    writer.Write((uint)lx, lb);
                    var dp = PrefixEncode(t.Codes[code++], out var db, out var dx);
                    g[4].Write(writer, dp);
                    writer.Write((uint)dx, db);
                    break;
                }
            }

            pos += length;
            x += length;
            if (x >= width)
            {
                y += x / width;
                x %= width;
            }
        }
    }
}
