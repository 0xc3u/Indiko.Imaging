using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Indiko.Imaging.Memory;

namespace Indiko.Imaging.Processing;

/// <summary>A crop to the part of the picture that holds detail.</summary>
public sealed class EntropyCropStep : PassStep
{
    internal EntropyCropStep(float threshold)
    {
        Threshold = threshold;
    }

    /// <summary>The edge strength, 0..1 of a full black-to-white step, above which a pixel counts as content.</summary>
    public float Threshold { get; }

    internal override Pass Build() => new EntropyCropPass(Threshold);

    /// <inheritdoc/>
    public override string ToString() => $"EntropyCrop({Threshold})";
}

/// <summary>
/// Finds the bounding box of every pixel whose edge strength exceeds the threshold and crops to it.
/// </summary>
/// <remarks>
/// Edge strength is the magnitude of the Sobel gradient (I. Sobel and G. Feldman, 1968) of the
/// BT.709 luma of the premultiplied colour, divided by 4 so that a sharp step from black to white
/// measures 1. Borders repeat the outermost pixels. Because the Sobel operator responds on both
/// sides of a step, the box includes one pixel of the flat surroundings around a sharp-edged
/// subject. A picture with no pixel above the threshold is left as it is.
/// </remarks>
internal sealed class EntropyCropPass(float threshold) : Pass
{
    public override PixelBuffer Run(PassContext context, PixelBuffer source, bool mayModify)
    {
        var width = source.Width;
        var height = source.Height;

        // Luma is measured on 0..255; the Sobel magnitude of a full step is 4 × 255.
        var limit = threshold * 4 * 255f;
        var limitSquared = limit * limit;
        var gate = new object();
        int minX = int.MaxValue, maxX = -1, minY = int.MaxValue, maxY = -1;
        context.ForBands(height, width * 24L, (from, to) =>
        {
            var lines = new float[3 * width];
            var scratch = source.Format == PixelFormat.Rgba8 ? null : new float[width * 4];
            int bandMinX = int.MaxValue, bandMaxX = -1, bandMinY = int.MaxValue, bandMaxY = -1;

            // Rolling window of three luma rows: index (y + 1) % 3 holds row y, clamped at the borders.
            Luma(source, Math.Max(from - 1, 0), lines.AsSpan(Slot(from - 1) * width, width), scratch);
            Luma(source, from, lines.AsSpan(Slot(from) * width, width), scratch);
            for (var y = from; y < to; y++)
            {
                Luma(source, Math.Min(y + 1, height - 1), lines.AsSpan(Slot(y + 1) * width, width), scratch);
                var above = lines.AsSpan(Slot(y - 1) * width, width);
                var here = lines.AsSpan(Slot(y) * width, width);
                var below = lines.AsSpan(Slot(y + 1) * width, width);

                // Scan in from the left for the first content pixel, then in from the right; the
                // middle of a row never needs looking at.
                var first = -1;
                for (var x = 0; x < width; x++)
                {
                    if (Strong(above, here, below, x, width, limitSquared))
                    {
                        first = x;
                        break;
                    }
                }

                if (first < 0)
                {
                    continue;
                }

                var last = first;
                for (var x = width - 1; x > first; x--)
                {
                    if (x <= bandMaxX)
                    {
                        // Content from here leftwards cannot widen the box the band already has.
                        break;
                    }

                    if (Strong(above, here, below, x, width, limitSquared))
                    {
                        last = x;
                        break;
                    }
                }

                bandMinX = Math.Min(bandMinX, first);
                bandMaxX = Math.Max(bandMaxX, last);
                bandMinY = Math.Min(bandMinY, y);
                bandMaxY = y;
            }

            if (bandMaxY >= 0)
            {
                lock (gate)
                {
                    minX = Math.Min(minX, bandMinX);
                    maxX = Math.Max(maxX, bandMaxX);
                    minY = Math.Min(minY, bandMinY);
                    maxY = Math.Max(maxY, bandMaxY);
                }
            }
        });

        if (maxY < 0)
        {
            return source;
        }

        return new CropPass(new Rectangle(minX, minY, maxX - minX + 1, maxY - minY + 1)).Run(context, source, mayModify);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Slot(int y) => (y + 3) % 3;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Strong(Span<float> above, Span<float> here, Span<float> below, int x, int width, float limitSquared)
    {
        var l = x > 0 ? x - 1 : 0;
        var r = x < width - 1 ? x + 1 : x;
        var gx = above[r] + 2 * here[r] + below[r] - above[l] - 2 * here[l] - below[l];
        var gy = below[l] + 2 * below[x] + below[r] - above[l] - 2 * above[x] - above[r];
        return gx * gx + gy * gy > limitSquared;
    }

    /// <summary>Luma of the premultiplied colour on 0..255; for alpha-only storage, the alpha.</summary>
    private static void Luma(PixelBuffer source, int y, Span<float> luma, float[]? scratch)
    {
        var width = source.Width;
        if (scratch is null)
        {
            ref var p = ref MemoryMarshal.GetReference(source.GetRow(y));
            for (var x = 0; x < width; x++)
            {
                ref var px = ref Unsafe.Add(ref p, x * 4);
                var y709 = 0.2126f * px + 0.7152f * Unsafe.Add(ref px, 1) + 0.0722f * Unsafe.Add(ref px, 2);
                luma[x] = y709 * Unsafe.Add(ref px, 3) * (1f / 255f);
            }

            return;
        }

        FloatRows.Read(source, y, scratch, premultiplied: true);
        var alphaOnly = source.Format.Model == ColorModel.Alpha;
        for (var x = 0; x < width; x++)
        {
            var i = x * 4;
            luma[x] = 255f * (alphaOnly ? scratch[i + 3] : 0.2126f * scratch[i] + 0.7152f * scratch[i + 1] + 0.0722f * scratch[i + 2]);
        }
    }
}
