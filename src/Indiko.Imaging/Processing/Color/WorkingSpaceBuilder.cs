using System.Runtime.CompilerServices;
using Indiko.Imaging.ColorSpaces;

namespace Indiko.Imaging.Processing;

/// <summary>Conversion of pixels between RGB working spaces.</summary>
public sealed partial class ProcessingBuilder
{
    /// <summary>
    /// Convert the pixels from one RGB working space to another: expand by the source's transfer
    /// function, one 3×3 matrix (source RGB to XYZ, chromatic adaptation between the whites, XYZ to
    /// target RGB), compress by the target's transfer function. Alpha is untouched. Colours outside the
    /// target gamut are kept in float storages and clamped by integer ones. Fuses with the point steps
    /// around it. Nothing is recorded when the two spaces are the same.
    /// </summary>
    /// <param name="from">The space the pixels are in.</param>
    /// <param name="to">The space to convert them to.</param>
    /// <param name="adaptation">How to adapt between the whites; Bradford when null.</param>
    public ProcessingBuilder ConvertWorkingSpace(RgbWorkingSpace from, RgbWorkingSpace to, ChromaticAdaptation? adaptation = null)
    {
        ArgumentNullException.ThrowIfNull(from);
        ArgumentNullException.ThrowIfNull(to);
        var route = Route.Build(Hub.Rgb(from), Hub.Rgb(to), adaptation ?? ChromaticAdaptation.Bradford);
        if (route.Expand is null && route.Compress is null && !route.HasMatrix)
        {
            return this;
        }

        return Add(new RowFunctionStep($"ConvertWorkingSpace({from}, {to})", (pixels, _) => WorkingSpaceKernel.Apply(pixels, route)));
    }
}

/// <summary>A working-space route applied to rows of straight float RGBA.</summary>
internal static class WorkingSpaceKernel
{
    private const int Chunk = 256;

    [SkipLocalsInit]
    public static void Apply(Span<RgbaF> pixels, in Route route)
    {
        Span<float> buffer = stackalloc float[Chunk * 3];
        for (var start = 0; start < pixels.Length; start += Chunk)
        {
            var run = pixels.Slice(start, Math.Min(Chunk, pixels.Length - start));
            var n = run.Length;
            var all = buffer[..(n * 3)];
            var r = all[..n];
            var g = all.Slice(n, n);
            var b = all.Slice(2 * n, n);
            for (var i = 0; i < n; i++)
            {
                ref readonly var p = ref run[i];
                r[i] = p.R;
                g[i] = p.G;
                b[i] = p.B;
            }

            route.Expand?.Expand(all);
            if (route.HasMatrix)
            {
                route.ApplyMatrix(r, g, b);
            }

            route.Compress?.Compress(all);
            for (var i = 0; i < n; i++)
            {
                ref var p = ref run[i];
                p.R = r[i];
                p.G = g[i];
                p.B = b[i];
            }
        }
    }
}
