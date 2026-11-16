using Indiko.Imaging.Conversion;
using Indiko.Imaging.Memory;

namespace Indiko.Imaging.Processing.Quantization;

/// <summary>
/// An octree quantiser after Gervautz and Purgathofer ("A simple method for color quantization:
/// octree quantization", 1988), extended to alpha: each level splits on one bit of red, green, blue
/// and alpha, so a node has up to sixteen children and a leaf at depth 8 is one exact colour.
/// </summary>
/// <remarks>
/// <para>
/// The tree is reduced by merging, among the nodes whose children are all leaves, the one that the
/// fewest pixels reached, until no more leaves remain than the palette may hold. Each leaf's
/// palette entry is the mean of its pixels. An image with no more distinct colours than
/// <see cref="ColorQuantizer.MaxColors"/> is therefore reproduced exactly.
/// </para>
/// <para>
/// Bands of rows are analysed in parallel, each into a tree of its own that is reduced to a few
/// thousand leaves whenever it outgrows that; the band trees' leaves are then merged into one tree.
/// With <see cref="TransparencyHandling.Clear"/>, fully transparent pixels stay out of the tree and
/// get one palette entry of their own.
/// </para>
/// </remarks>
public sealed class OctreeQuantizer : ColorQuantizer
{
    /// <inheritdoc/>
    public override Rgba8[] BuildPalette(PixelBuffer pixels, ImagingConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(pixels);
        ArgumentNullException.ThrowIfNull(configuration);
        var maxColors = Math.Clamp(MaxColors, 2, 256);
        var limit = Math.Max(2048, maxColors * 8);
        var clear = Transparency == TransparencyHandling.Clear;
        var step = Sampling.StepFor(pixels.Width, pixels.Height);
        var width = pixels.Width;
        var rows = (pixels.Height + step - 1) / step;

        // One band per thread: each band builds a whole tree, so fewer, larger bands are cheaper.
        var threads = Math.Max(1, configuration.MaxDegreeOfParallelism);
        var bands = (long)rows * width / step < 256 * 1024 ? 1 : Math.Min(threads, Math.Max(1, rows / 8));
        var perBand = (rows + bands - 1) / bands;
        var trees = new Octree[bands];
        var transparentCounts = new long[bands];
        Parallel.For(0, bands, new ParallelOptions { MaxDegreeOfParallelism = threads }, band =>
        {
            var tree = new Octree(limit);
            var row = new byte[width * 4];
            var transparent = 0L;
            var end = Math.Min(rows, (band + 1) * perBand);
            for (var y = band * perBand; y < end; y++)
            {
                PixelConverter.Convert(pixels.Format, pixels.GetRow(y * step), PixelFormat.Rgba8, row, width);
                var run = 0;
                uint last = 0;
                for (var x = 0; x < row.Length; x += 4 * step)
                {
                    if (clear && row[x + 3] == 0)
                    {
                        transparent++;
                        continue;
                    }

                    var color = (uint)(row[x] | (row[x + 1] << 8) | (row[x + 2] << 16) | (row[x + 3] << 24));
                    if (run > 0 && color == last)
                    {
                        run++;
                        continue;
                    }

                    if (run > 0)
                    {
                        tree.Add(last, run);
                    }

                    last = color;
                    run = 1;
                }

                if (run > 0)
                {
                    tree.Add(last, run);
                }
            }

            trees[band] = tree;
            transparentCounts[band] = transparent;
        });

        var transparentTotal = transparentCounts.Sum();
        Octree whole;
        if (trees.Length == 1)
        {
            whole = trees[0];
        }
        else
        {
            whole = new Octree(limit);
            foreach (var tree in trees)
            {
                tree.CopyLeavesInto(whole);
            }
        }

        var opaque = transparentTotal > 0 ? maxColors - 1 : maxColors;
        whole.Reduce(opaque);
        var palette = whole.Palette();
        if (transparentTotal > 0)
        {
            palette.Add(default);
        }

        if (palette.Count == 0)
        {
            palette.Add(new Rgba8(0, 0, 0, 255));
        }

        return [.. palette];
    }
}

/// <summary>
/// The tree: nodes in parallel arrays, sixteen child slots each. Only leaves hold pixel counts
/// and channel sums; merging a node moves its children's into it.
/// </summary>
internal sealed class Octree
{
    private const int Depth = 8;
    private const int Fan = 16;

    private readonly int _limit;
    private readonly Stack<int> _free = new();
    private int[] _children;
    private int[] _parent;
    private byte[] _level;
    private bool[] _leaf;
    private long[] _count;
    private long[] _r;
    private long[] _g;
    private long[] _b;
    private long[] _a;
    private int _nodes;
    private int _leaves;

    public Octree(int limit)
    {
        _limit = limit;
        const int capacity = 1024;
        _children = new int[capacity * Fan];
        _parent = new int[capacity];
        _level = new byte[capacity];
        _leaf = new bool[capacity];
        _count = new long[capacity];
        _r = new long[capacity];
        _g = new long[capacity];
        _b = new long[capacity];
        _a = new long[capacity];
        _nodes = 1; // the root, an empty interior node
    }

    public int Leaves => _leaves;

    /// <summary>Add <paramref name="count"/> pixels of one colour (R in the low byte, A in the high).</summary>
    public void Add(uint color, int count)
    {
        int r = (byte)color, g = (byte)(color >> 8), b = (byte)(color >> 16), a = (byte)(color >> 24);
        Add(r, g, b, a, count, (long)r * count, (long)g * count, (long)b * count, (long)a * count);
    }

    /// <summary>Add pixels whose colours lie in the cell of (r, g, b, a), with their sums.</summary>
    public void Add(int r, int g, int b, int a, long count, long sumR, long sumG, long sumB, long sumA)
    {
        var node = 0;
        for (var level = 0; level < Depth && !_leaf[node]; level++)
        {
            var shift = 7 - level;
            var slot = (((r >> shift) & 1) << 3) | (((g >> shift) & 1) << 2) | (((b >> shift) & 1) << 1) | ((a >> shift) & 1);
            var child = _children[node * Fan + slot];
            if (child == 0)
            {
                child = Allocate(node, level + 1);
                _children[node * Fan + slot] = child;
            }

            node = child;
        }

        _count[node] += count;
        _r[node] += sumR;
        _g[node] += sumG;
        _b[node] += sumB;
        _a[node] += sumA;
        if (_leaves > _limit)
        {
            Reduce(_limit / 2);
        }
    }

    /// <summary>Add every leaf of this tree to <paramref name="target"/>.</summary>
    public void CopyLeavesInto(Octree target)
    {
        for (var n = 0; n < _nodes; n++)
        {
            if (_leaf[n] && _count[n] > 0)
            {
                var c = _count[n];
                target.Add(Mean(_r[n], c), Mean(_g[n], c), Mean(_b[n], c), Mean(_a[n], c), c, _r[n], _g[n], _b[n], _a[n]);
            }
        }
    }

    /// <summary>
    /// Merge nodes until at most <paramref name="target"/> leaves remain: always the node, among
    /// those whose children are all leaves, that the fewest pixels reached (the deeper on ties).
    /// </summary>
    public void Reduce(int target)
    {
        if (_leaves <= target)
        {
            return;
        }

        var queue = new PriorityQueue<int, long>();
        for (var n = 0; n < _nodes; n++)
        {
            if (!_leaf[n] && IsLive(n) && ChildrenAreLeaves(n))
            {
                queue.Enqueue(n, Priority(n));
            }
        }

        while (_leaves > target && queue.TryDequeue(out var node, out _))
        {
            Merge(node);
            if (node != 0)
            {
                var parent = _parent[node];
                if (ChildrenAreLeaves(parent))
                {
                    queue.Enqueue(parent, Priority(parent));
                }
            }
        }
    }

    /// <summary>The mean colour of each leaf.</summary>
    public List<Rgba8> Palette()
    {
        var palette = new List<Rgba8>(_leaves);
        for (var n = 0; n < _nodes; n++)
        {
            if (_leaf[n] && IsLive(n) && _count[n] > 0)
            {
                var c = _count[n];
                palette.Add(new Rgba8((byte)Mean(_r[n], c), (byte)Mean(_g[n], c), (byte)Mean(_b[n], c), (byte)Mean(_a[n], c)));
            }
        }

        return palette;
    }

    private static int Mean(long sum, long count) => (int)((sum + count / 2) / count);

    /// <summary>Whether the node is in the tree (freed nodes have no parent and are not the root).</summary>
    private bool IsLive(int n) => n == 0 || _parent[n] >= 0;

    private long Priority(int node)
    {
        var count = 0L;
        for (var i = 0; i < Fan; i++)
        {
            var child = _children[node * Fan + i];
            if (child != 0)
            {
                count += _count[child];
            }
        }

        return count * 16 + (Depth - _level[node]);
    }

    private bool ChildrenAreLeaves(int node)
    {
        var any = false;
        for (var i = 0; i < Fan; i++)
        {
            var child = _children[node * Fan + i];
            if (child != 0)
            {
                if (!_leaf[child])
                {
                    return false;
                }

                any = true;
            }
        }

        return any;
    }

    private void Merge(int node)
    {
        var merged = 0;
        for (var i = 0; i < Fan; i++)
        {
            ref var slot = ref _children[node * Fan + i];
            var child = slot;
            if (child == 0)
            {
                continue;
            }

            _count[node] += _count[child];
            _r[node] += _r[child];
            _g[node] += _g[child];
            _b[node] += _b[child];
            _a[node] += _a[child];
            slot = 0;
            _parent[child] = -1;
            _leaf[child] = false;
            _free.Push(child);
            merged++;
        }

        _leaf[node] = true;
        _leaves -= merged - 1;
    }

    private int Allocate(int parent, int level)
    {
        int node;
        if (_free.Count > 0)
        {
            node = _free.Pop();
            Array.Clear(_children, node * Fan, Fan);
        }
        else
        {
            if (_nodes == _parent.Length)
            {
                Grow();
            }

            node = _nodes++;
        }

        _parent[node] = parent;
        _level[node] = (byte)level;
        _leaf[node] = level == Depth;
        _count[node] = 0;
        _r[node] = _g[node] = _b[node] = _a[node] = 0;
        if (_leaf[node])
        {
            _leaves++;
        }

        return node;
    }

    private void Grow()
    {
        var capacity = _parent.Length * 2;
        Array.Resize(ref _children, capacity * Fan);
        Array.Resize(ref _parent, capacity);
        Array.Resize(ref _level, capacity);
        Array.Resize(ref _leaf, capacity);
        Array.Resize(ref _count, capacity);
        Array.Resize(ref _r, capacity);
        Array.Resize(ref _g, capacity);
        Array.Resize(ref _b, capacity);
        Array.Resize(ref _a, capacity);
    }
}
