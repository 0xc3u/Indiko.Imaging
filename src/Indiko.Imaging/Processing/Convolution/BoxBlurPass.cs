using System.Buffers;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using Indiko.Imaging.Memory;

namespace Indiko.Imaging.Processing.Convolution;

/// <summary>
/// The mean over a (2r+1)² window by running sums: constant work per pixel whatever the radius.
/// </summary>
/// <remarks>
/// Vertically, each tile keeps a column sum per padded pixel and moves it down a row by adding the
/// row entering the window and subtracting the row leaving it. Horizontally, a running sum slides
/// along the column sums. Sums are float; a band restarts them from scratch, which bounds the
/// rounding drift to a few hundred updates (far below 1/255).
/// </remarks>
internal sealed class BoxBlurPass(int radius, BorderMode border, Rectangle? area) : NeighbourhoodPass(area)
{
    private const int StripWidth = 512;

    protected override void Process(PassContext context, PixelBuffer source, PixelBuffer destination, Rectangle area) =>
        Tiles.Run(context, area, StripWidth, Math.Max(32, 4 * radius), 8, tile => RunTile(source, destination, tile));

    private void RunTile(PixelBuffer source, PixelBuffer destination, Rectangle tile)
    {
        var r = radius;
        var padded = tile.Width + 2 * r;
        var rowFloats = padded * 4;
        var ringRows = 2 * r + 2;
        var scale = 1f / ((2 * r + 1) * (2 * r + 1));

        var pool = ArrayPool<float>.Shared;
        var ring = pool.Rent(ringRows * rowFloats);
        var sums = pool.Rent(rowFloats);
        var output = pool.Rent(tile.Width * 4);
        try
        {
            var first = tile.Y - r;
            var sum = sums.AsSpan(0, rowFloats);
            sum.Clear();
            for (var j = 0; j <= 2 * r; j++)
            {
                var row = ring.AsSpan((j % ringRows) * rowFloats, rowFloats);
                PremultipliedRows.ReadPadded(source, Border.Map(first + j, source.Height, border), tile.X - r, padded, border, row);
                Add(sum, row);
            }

            var outputSpan = output.AsSpan(0, tile.Width * 4);
            for (var y = tile.Y; y < tile.Bottom; y++)
            {
                if (y > tile.Y)
                {
                    // Slide the window down: row j enters, row j − (2r + 1) leaves.
                    var entering = y - first + r;
                    var row = ring.AsSpan((entering % ringRows) * rowFloats, rowFloats);
                    PremultipliedRows.ReadPadded(source, Border.Map(first + entering, source.Height, border), tile.X - r, padded, border, row);
                    var leaving = ring.AsSpan(((entering - 2 * r - 1) % ringRows) * rowFloats, rowFloats);
                    AddDifference(sum, row, leaving);
                }

                Horizontal(sum, outputSpan, tile.Width, r, scale);
                PremultipliedRows.Write(destination, y, tile.X, tile.Width, outputSpan);
            }
        }
        finally
        {
            pool.Return(ring);
            pool.Return(sums);
            pool.Return(output);
        }
    }

    private static void Add(Span<float> sum, ReadOnlySpan<float> row)
    {
        ref var s = ref MemoryMarshal.GetReference(sum);
        ref var a = ref MemoryMarshal.GetReference(row);
        var n = sum.Length;
        var i = 0;
        for (; i + 8 <= n; i += 8)
        {
            (Vector256.LoadUnsafe(ref s, (nuint)i) + Vector256.LoadUnsafe(ref a, (nuint)i)).StoreUnsafe(ref s, (nuint)i);
        }

        for (; i < n; i++)
        {
            sum[i] += row[i];
        }
    }

    private static void AddDifference(Span<float> sum, ReadOnlySpan<float> entering, ReadOnlySpan<float> leaving)
    {
        ref var s = ref MemoryMarshal.GetReference(sum);
        ref var a = ref MemoryMarshal.GetReference(entering);
        ref var b = ref MemoryMarshal.GetReference(leaving);
        var n = sum.Length;
        var i = 0;
        for (; i + 8 <= n; i += 8)
        {
            (Vector256.LoadUnsafe(ref s, (nuint)i) + (Vector256.LoadUnsafe(ref a, (nuint)i) - Vector256.LoadUnsafe(ref b, (nuint)i))).StoreUnsafe(ref s, (nuint)i);
        }

        for (; i < n; i++)
        {
            sum[i] += entering[i] - leaving[i];
        }
    }

    /// <summary>A running sum of 2r + 1 column sums along the row, scaled to a mean.</summary>
    private static void Horizontal(ReadOnlySpan<float> columns, Span<float> output, int width, int r, float scale)
    {
        ref var c = ref MemoryMarshal.GetReference(columns);
        ref var o = ref MemoryMarshal.GetReference(output);
        var window = Vector128<float>.Zero;
        for (var k = 0; k <= 2 * r; k++)
        {
            window += Vector128.LoadUnsafe(ref c, (nuint)(k * 4));
        }

        var factor = Vector128.Create(scale);
        (window * factor).StoreUnsafe(ref o);
        for (var x = 1; x < width; x++)
        {
            var delta = Vector128.LoadUnsafe(ref c, (nuint)((x + 2 * r) * 4)) - Vector128.LoadUnsafe(ref c, (nuint)((x - 1) * 4));
            window += delta;
            (window * factor).StoreUnsafe(ref o, (nuint)(x * 4));
        }
    }
}
