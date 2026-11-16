using System.Buffers;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using Indiko.Imaging.Memory;

namespace Indiko.Imaging.Processing.Convolution;

/// <summary>
/// Every <c>size</c> × <c>size</c> block becomes the mean of its pixels, averaged in premultiplied
/// alpha. Blocks start at the area's top-left corner; blocks cut by the area's right or bottom
/// edge average only the pixels inside it.
/// </summary>
internal sealed class PixelatePass(int size, Rectangle? area) : NeighbourhoodPass(area)
{
    /// <summary>Widest block whose one-row sums fit the 32-bit vector lanes (255 × 255 per pixel).</summary>
    private const int MaxVectorBlock = 65536;

    // Alpha into the colour lanes; index 16 is out of range and gives 0, which the OR turns into 1.
    private static readonly Vector128<byte> AlphaOrOne = Vector128.Create((byte)3, 3, 3, 16, 7, 7, 7, 16, 11, 11, 11, 16, 15, 15, 15, 16);
    private static readonly Vector128<byte> AlphaBytes = Vector128.Create(0xFF000000u).AsByte();
    private static readonly Vector128<byte> AlphaLaneOne = Vector128.Create((byte)0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0, 1);

    protected override void Process(PassContext context, PixelBuffer source, PixelBuffer destination, Rectangle area)
    {
        var blockRows = (area.Height + size - 1) / size;
        var bytes = source.Format == PixelFormat.Rgba8;
        context.ForBands(blockRows, (long)area.Width * size * 4, (from, to) =>
        {
            for (var b = from; b < to; b++)
            {
                var y0 = area.Y + b * size;
                var y1 = Math.Min(area.Bottom, y0 + size);
                if (bytes)
                {
                    Rgba8Blocks(source, destination, area, y0, y1);
                }
                else
                {
                    FloatBlocks(source, destination, area, y0, y1);
                }
            }
        });
    }

    /// <summary>Straight 8-bit RGBA: exact integer sums of colour × alpha and of alpha.</summary>
    private void Rgba8Blocks(PixelBuffer source, PixelBuffer destination, Rectangle area, int y0, int y1)
    {
        var blocks = (area.Width + size - 1) / size;
        var sums = ArrayPool<ulong>.Shared.Rent(blocks * 4);
        try
        {
            var s = sums.AsSpan(0, blocks * 4);
            s.Clear();
            for (var y = y0; y < y1; y++)
            {
                var bytes = source.GetRow(y).Slice(area.X * 4, area.Width * 4);
                var row = MemoryMarshal.Cast<byte, uint>(bytes);
                ref var start = ref MemoryMarshal.GetReference(bytes);
                for (var b = 0; b < blocks; b++)
                {
                    var x0 = b * size;
                    var x1 = Math.Min(area.Width, x0 + size);
                    ulong r = 0, g = 0, bl = 0, a = 0;
                    var x = x0;
                    if (x1 - x0 >= 4 && size <= MaxVectorBlock)
                    {
                        // Four pixels at a time: (c·a, c·a, c·a, a) in 16-bit lanes, summed in 32-bit lanes.
                        // Opaque runs skip the products: their colour sums are plain sums, times 255 at the end.
                        var acc = Vector128<uint>.Zero;
                        var opaque = Vector128<uint>.Zero;
                        var plain = Vector128<ushort>.Zero;
                        var pending = 0;
                        for (; x + 4 <= x1; x += 4)
                        {
                            var v = Vector128.LoadUnsafe(ref start, (nuint)(x * 4));
                            var (vl, vh) = Vector128.Widen(v);
                            if (Vector128.EqualsAll(v & AlphaBytes, AlphaBytes))
                            {
                                plain += vl + vh;
                                if (++pending == 128)
                                {
                                    var (o0, o1) = Vector128.Widen(plain);
                                    opaque += o0 + o1;
                                    plain = Vector128<ushort>.Zero;
                                    pending = 0;
                                }

                                continue;
                            }

                            var alpha = Vector128.Shuffle(v, AlphaOrOne) | AlphaLaneOne;
                            var (al, ah) = Vector128.Widen(alpha);
                            var (p0, p1) = Vector128.Widen(vl * al);
                            var (p2, p3) = Vector128.Widen(vh * ah);
                            acc += (p0 + p1) + (p2 + p3);
                        }

                        var (q0, q1) = Vector128.Widen(plain);
                        opaque += q0 + q1;
                        r = acc.GetElement(0) + 255UL * opaque.GetElement(0);
                        g = acc.GetElement(1) + 255UL * opaque.GetElement(1);
                        bl = acc.GetElement(2) + 255UL * opaque.GetElement(2);
                        a = acc.GetElement(3) + (ulong)opaque.GetElement(3);
                    }

                    for (; x < x1; x++)
                    {
                        var p = row[x];
                        var alpha = p >> 24;
                        r += (p & 0xFF) * alpha;
                        g += ((p >> 8) & 0xFF) * alpha;
                        bl += ((p >> 16) & 0xFF) * alpha;
                        a += alpha;
                    }

                    s[b * 4] += r;
                    s[b * 4 + 1] += g;
                    s[b * 4 + 2] += bl;
                    s[b * 4 + 3] += a;
                }
            }

            var rows = (ulong)(y1 - y0);
            for (var b = 0; b < blocks; b++)
            {
                var x0 = b * size;
                var x1 = Math.Min(area.Width, x0 + size);
                var n = rows * (ulong)(x1 - x0);
                var alphaSum = s[b * 4 + 3];
                uint value = 0;
                if (alphaSum > 0)
                {
                    // Straight colour of the premultiplied mean: Σ c·a / Σ a, rounded.
                    var half = alphaSum / 2;
                    var r = (uint)((s[b * 4] + half) / alphaSum);
                    var g = (uint)((s[b * 4 + 1] + half) / alphaSum);
                    var bl = (uint)((s[b * 4 + 2] + half) / alphaSum);
                    var a = (uint)((alphaSum + n / 2) / n);
                    value = r | (g << 8) | (bl << 16) | (a << 24);
                }

                for (var y = y0; y < y1; y++)
                {
                    MemoryMarshal.Cast<byte, uint>(destination.GetRow(y)).Slice(area.X + x0, x1 - x0).Fill(value);
                }
            }
        }
        finally
        {
            ArrayPool<ulong>.Shared.Return(sums);
        }
    }

    /// <summary>Every other storage: float sums of premultiplied values.</summary>
    private void FloatBlocks(PixelBuffer source, PixelBuffer destination, Rectangle area, int y0, int y1)
    {
        var blocks = (area.Width + size - 1) / size;
        var pool = ArrayPool<float>.Shared;
        var row = pool.Rent(area.Width * 4);
        var sums = new double[blocks * 4];
        try
        {
            var pixels = row.AsSpan(0, area.Width * 4);
            for (var y = y0; y < y1; y++)
            {
                PremultipliedRows.Read(source, y, area.X, area.Width, pixels);
                for (var x = 0; x < area.Width; x++)
                {
                    var b = x / size;
                    sums[b * 4] += pixels[x * 4];
                    sums[b * 4 + 1] += pixels[x * 4 + 1];
                    sums[b * 4 + 2] += pixels[x * 4 + 2];
                    sums[b * 4 + 3] += pixels[x * 4 + 3];
                }
            }

            for (var x = 0; x < area.Width; x++)
            {
                var b = x / size;
                var n = (double)(y1 - y0) * (Math.Min(area.Width, (b + 1) * size) - b * size);
                pixels[x * 4] = (float)(sums[b * 4] / n);
                pixels[x * 4 + 1] = (float)(sums[b * 4 + 1] / n);
                pixels[x * 4 + 2] = (float)(sums[b * 4 + 2] / n);
                pixels[x * 4 + 3] = (float)(sums[b * 4 + 3] / n);
            }

            for (var y = y0; y < y1; y++)
            {
                // Writing may change the floats (alpha conversion), so each row writes from a fresh copy.
                var copy = pool.Rent(area.Width * 4);
                try
                {
                    pixels.CopyTo(copy);
                    PremultipliedRows.Write(destination, y, area.X, area.Width, copy.AsSpan(0, area.Width * 4));
                }
                finally
                {
                    pool.Return(copy);
                }
            }
        }
        finally
        {
            pool.Return(row);
        }
    }
}
