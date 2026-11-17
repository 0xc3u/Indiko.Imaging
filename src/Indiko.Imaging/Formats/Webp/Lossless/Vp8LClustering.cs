namespace Indiko.Imaging.Formats.Webp.Lossless;

/// <summary>
/// Meta prefix codes: groups the tiles of the entropy image so that tiles with similar
/// statistics share a set of prefix codes (RFC 9649, section 3.7.2.2). Agglomerative: every
/// tile starts as its own group, and the pair whose merge saves the most estimated bits is
/// merged until no merge saves any. Large tile counts are first reduced by merging tiles of
/// similar per-channel entropy where that saves bits. Finally every tile moves to the group whose
/// codes suit it best, and merging resumes.
/// </summary>
internal static class Vp8LClustering
{
    private const int BinsPerAxis = 8;

    public static Vp8LHistogram[] Cluster(Vp8LTokens[] stripes, uint[] pixels, int width, int height, int bits, int cacheBits, int maxClusters, int refinements, int greedyLimit, int threads, out int[] tileGroups)
    {
        var tw = Vp8LCommon.DivRoundUp(width, bits);
        var th = Vp8LCommon.DivRoundUp(height, bits);
        var tiles = new Vp8LHistogram[tw * th];
        var options = new ParallelOptions { MaxDegreeOfParallelism = threads };

        // Tile histograms, one tile row per task: tokens are attributed to the tile they start in.
        Parallel.For(0, th, options, ty =>
        {
            for (var tx = 0; tx < tw; tx++)
            {
                tiles[ty * tw + tx] = new Vp8LHistogram(cacheBits);
            }

            var first = (long)(ty << bits) * width;
            var last = (long)Math.Min(height, (ty + 1) << bits) * width;
            foreach (var t in stripes)
            {
                if (t.End <= first || t.Start >= last)
                {
                    continue;
                }

                var pos = t.Start;
                var code = 0;
                for (var k = 0; k < t.Count; k++)
                {
                    var item = t.Items[k];
                    var kind = item & Vp8LTokens.KindMask;
                    var length = kind == Vp8LTokens.CopyKind ? (int)(item & 0xFFFF) : 1;
                    if (pos >= first && pos < last)
                    {
                        var h = tiles[(ty * tw) + ((pos % width) >> bits)];
                        if (kind == 0)
                        {
                            h.AddLiteral(pixels[pos]);
                        }
                        else if (kind == Vp8LTokens.CacheKind)
                        {
                            h.AddCache((int)(item & 0xFFFF));
                        }
                        else
                        {
                            h.AddCopy(length, t.Codes[code]);
                        }
                    }

                    if (kind == Vp8LTokens.CopyKind)
                    {
                        code++;
                    }

                    pos += length;
                }
            }
        });

        var assignment = new int[tiles.Length];
        var nonEmpty = 0;
        foreach (var t in tiles)
        {
            nonEmpty += Total(t) > 0 ? 1 : 0;
        }

        var clusters = nonEmpty > greedyLimit ? PreMerge(tiles, assignment) : Singletons(tiles, assignment);
        clusters = GreedyMerge(clusters, assignment, maxClusters, options);

        // Moving tiles between groups is judged by the codes as they were; a round is kept only
        // when, merged again, it is smaller in total.
        var total = TotalCost(clusters);
        for (var r = 0; r < refinements && clusters.Count > 1; r++)
        {
            var savedAssignment = (int[])assignment.Clone();
            var saved = clusters.ConvertAll(c => c.Clone());
            if (!Refine(tiles, clusters, assignment, options))
            {
                break;
            }

            clusters = GreedyMerge(clusters, assignment, maxClusters, options);
            var cost = TotalCost(clusters);
            if (cost >= total)
            {
                clusters = saved;
                savedAssignment.CopyTo(assignment, 0);
                break;
            }

            total = cost;
        }

        // Tiles where no token starts follow their left neighbour: cheaper to code.
        for (var i = 0; i < tiles.Length; i++)
        {
            if (assignment[i] < 0)
            {
                assignment[i] = i > 0 ? assignment[i - 1] : 0;
            }
        }

        tileGroups = assignment;
        return [.. clusters];
    }


    private static double TotalCost(List<Vp8LHistogram> clusters)
    {
        double total = 0;
        foreach (var c in clusters)
        {
            total += c.Cost();
        }

        return total;
    }

    private static long Total(Vp8LHistogram h)
    {
        long total = 0;
        foreach (var c in h.Green)
        {
            total += c;
        }

        return total;
    }

    private static List<Vp8LHistogram> Singletons(Vp8LHistogram[] tiles, int[] assignment)
    {
        var clusters = new List<Vp8LHistogram>();
        for (var i = 0; i < tiles.Length; i++)
        {
            if (Total(tiles[i]) == 0)
            {
                assignment[i] = -1;
                continue;
            }

            assignment[i] = clusters.Count;
            clusters.Add(tiles[i].Clone());
        }

        if (clusters.Count == 0)
        {
            clusters.Add(tiles[0].Clone());
        }

        return clusters;
    }

    /// <summary>
    /// Bins tiles by the bits per symbol of green, red and blue, and within a bin merges a tile
    /// into the group it saves most bits with, if any.
    /// </summary>
    private static List<Vp8LHistogram> PreMerge(Vp8LHistogram[] tiles, int[] assignment)
    {
        var features = new double[tiles.Length * 3];
        double[] min = [double.MaxValue, double.MaxValue, double.MaxValue];
        double[] max = [double.MinValue, double.MinValue, double.MinValue];
        for (var i = 0; i < tiles.Length; i++)
        {
            var total = Total(tiles[i]);
            if (total == 0)
            {
                continue;
            }

            for (var k = 0; k < 3; k++)
            {
                var f = Vp8LHistogram.AlphabetCost(tiles[i].Alphabet(k)) / total;
                features[(i * 3) + k] = f;
                min[k] = Math.Min(min[k], f);
                max[k] = Math.Max(max[k], f);
            }
        }

        var bins = new Dictionary<int, List<int>>();
        var clusters = new List<Vp8LHistogram>();
        var costs = new List<double>();
        for (var i = 0; i < tiles.Length; i++)
        {
            if (Total(tiles[i]) == 0)
            {
                assignment[i] = -1;
                continue;
            }

            var key = 0;
            for (var k = 0; k < 3; k++)
            {
                var span = max[k] - min[k];
                var b = span > 0 ? (int)((features[(i * 3) + k] - min[k]) / span * BinsPerAxis) : 0;
                key = (key * BinsPerAxis) + Math.Min(b, BinsPerAxis - 1);
            }

            if (!bins.TryGetValue(key, out var members))
            {
                members = [];
                bins[key] = members;
            }

            var tileCost = tiles[i].Cost();
            var best = -1;
            var bestGain = 0.0;
            foreach (var c in members)
            {
                var gain = costs[c] + tileCost - Vp8LHistogram.CombinedCost(clusters[c], tiles[i]);
                if (gain > bestGain)
                {
                    bestGain = gain;
                    best = c;
                }
            }

            if (best >= 0)
            {
                clusters[best].Add(tiles[i]);
                costs[best] = clusters[best].Cost();
            }
            else
            {
                best = clusters.Count;
                clusters.Add(tiles[i].Clone());
                costs.Add(tileCost);
                members.Add(best);
            }

            assignment[i] = best;
        }

        if (clusters.Count == 0)
        {
            clusters.Add(tiles[0].Clone());
        }

        return clusters;
    }

    /// <summary>
    /// Merges the pair of groups that saves most bits until no merge saves any (or, beyond the
    /// limit, until within it). Each group remembers its best partner, so a merge recomputes one
    /// row of gains rather than all of them.
    /// </summary>
    private static List<Vp8LHistogram> GreedyMerge(List<Vp8LHistogram> clusters, int[] assignment, int maxClusters, ParallelOptions options)
    {
        var k = clusters.Count;
        if (k <= 1)
        {
            return clusters;
        }

        var cost = new double[k];
        Parallel.For(0, k, options, i => cost[i] = clusters[i].Cost());
        var gain = new float[k * k];
        // Each task writes only its own row (the upper triangle); the mirror is filled after, so
        // no two tasks write to the same cache lines.
        Parallel.For(0, k, options, i =>
        {
            for (var j = i + 1; j < k; j++)
            {
                gain[(i * k) + j] = (float)(cost[i] + cost[j] - Vp8LHistogram.CombinedCost(clusters[i], clusters[j]));
            }
        });
        Parallel.For(0, k, options, j =>
        {
            for (var i = 0; i < j; i++)
            {
                gain[(j * k) + i] = gain[(i * k) + j];
            }
        });

        var alive = new bool[k];
        Array.Fill(alive, true);
        var bestGain = new float[k];
        var bestPartner = new int[k];
        for (var i = 0; i < k; i++)
        {
            Rescan(i);
        }

        var target = new int[k];
        for (var i = 0; i < k; i++)
        {
            target[i] = i;
        }

        var remaining = k;
        while (remaining > 1)
        {
            var a = -1;
            for (var i = 0; i < k; i++)
            {
                if (alive[i] && bestPartner[i] >= 0 && (a < 0 || bestGain[i] > bestGain[a]))
                {
                    a = i;
                }
            }

            if (a < 0 || (bestGain[a] <= 0 && remaining <= maxClusters))
            {
                break;
            }

            var b = bestPartner[a];
            clusters[a].Add(clusters[b]);
            alive[b] = false;
            target[b] = a;
            remaining--;
            cost[a] = clusters[a].Cost();
            var merged = a;
            Parallel.For(0, k, options, o =>
            {
                if (o != merged && alive[o])
                {
                    var g = (float)(cost[merged] + cost[o] - Vp8LHistogram.CombinedCost(clusters[merged], clusters[o]));
                    gain[(merged * k) + o] = g;
                    gain[(o * k) + merged] = g;
                }
            });

            Rescan(a);
            for (var o = 0; o < k; o++)
            {
                if (!alive[o] || o == a)
                {
                    continue;
                }

                if (bestPartner[o] == a || bestPartner[o] == b)
                {
                    Rescan(o);
                }
                else if (gain[(o * k) + a] > bestGain[o])
                {
                    bestGain[o] = gain[(o * k) + a];
                    bestPartner[o] = a;
                }
            }
        }

        // Compact, and follow merges in the assignment.
        var index = new int[k];
        var result = new List<Vp8LHistogram>(remaining);
        for (var i = 0; i < k; i++)
        {
            if (alive[i])
            {
                index[i] = result.Count;
                result.Add(clusters[i]);
            }
        }

        for (var i = 0; i < assignment.Length; i++)
        {
            if (assignment[i] >= 0)
            {
                var c = assignment[i];
                while (target[c] != c)
                {
                    c = target[c];
                }

                assignment[i] = index[c];
            }
        }

        return result;

        void Rescan(int i)
        {
            var best = float.MinValue;
            var partner = -1;
            var row = i * k;
            for (var j = 0; j < k; j++)
            {
                if (j != i && alive[j] && gain[row + j] > best)
                {
                    best = gain[row + j];
                    partner = j;
                }
            }

            bestGain[i] = best;
            bestPartner[i] = partner;
        }
    }

    /// <summary>
    /// Moves every tile to the group whose bit costs code it in the fewest bits, then rebuilds the
    /// groups. Returns whether any tile moved.
    /// </summary>
    private static bool Refine(Vp8LHistogram[] tiles, List<Vp8LHistogram> clusters, int[] assignment, ParallelOptions options)
    {
        var k = clusters.Count;
        var size = clusters[0].Counts.Length;
        var costs = new float[k][];
        Parallel.For(0, k, options, c =>
        {
            var h = clusters[c];
            var table = new float[size];
            for (var a = 0; a < 5; a++)
            {
                var offset = a switch
                {
                    0 => 0,
                    1 => h.RedOffset,
                    2 => h.BlueOffset,
                    3 => h.AlphaOffset,
                    _ => h.DistanceOffset,
                };
                Vp8LHistogram.BitCosts(h.Alphabet(a), table.AsSpan(offset, h.Alphabet(a).Length));
            }

            costs[c] = table;
        });

        var moved = 0;
        Parallel.For(0, tiles.Length, options, () => new int[size], (i, _, nonzero) =>
        {
            if (assignment[i] < 0)
            {
                return nonzero;
            }

            var counts = tiles[i].Counts;
            var used = 0;
            for (var s = 0; s < size; s++)
            {
                if (counts[s] != 0)
                {
                    nonzero[used++] = s;
                }
            }

            var best = assignment[i];
            var bestCost = double.MaxValue;
            for (var c = 0; c < k; c++)
            {
                var table = costs[c];
                double cost = 0;
                for (var u = 0; u < used; u++)
                {
                    var s = nonzero[u];
                    cost += counts[s] * table[s];
                }

                if (cost < bestCost)
                {
                    bestCost = cost;
                    best = c;
                }
            }

            if (best != assignment[i])
            {
                Interlocked.Increment(ref moved);
                assignment[i] = best;
            }

            return nonzero;
        }, _ => { });

        if (moved == 0)
        {
            return false;
        }

        foreach (var c in clusters)
        {
            c.Clear();
        }

        for (var i = 0; i < tiles.Length; i++)
        {
            if (assignment[i] >= 0)
            {
                clusters[assignment[i]].Add(tiles[i]);
            }
        }

        // Drop groups nobody chose.
        var map = new int[k];
        var write = 0;
        for (var c = 0; c < k; c++)
        {
            if (Total(clusters[c]) > 0)
            {
                map[c] = write;
                clusters[write++] = clusters[c];
            }
            else
            {
                map[c] = -1;
            }
        }

        clusters.RemoveRange(write, k - write);
        for (var i = 0; i < assignment.Length; i++)
        {
            if (assignment[i] >= 0)
            {
                assignment[i] = map[assignment[i]];
            }
        }

        return true;
    }
}
