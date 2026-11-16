using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using Indiko.Imaging.Memory;

namespace Indiko.Imaging.Processing;

/// <summary>Helpers shared by the colour operations.</summary>
internal static class ColorKernels
{
    /// <summary>BT.709 luma of straight encoded RGB.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float Luma(float r, float g, float b) =>
        ColorMatrices.LumaR * r + ColorMatrices.LumaG * g + ColorMatrices.LumaB * b;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float Clamp01(float v) => v < 0 ? 0 : v > 1 ? 1 : v;

    /// <summary>
    /// The step for a point operation, restricted to <paramref name="area"/> when one is given.
    /// Without an area the step is returned as it is, so it fuses with its neighbours as before.
    /// </summary>
    public static ProcessingStep Restrict(PointStep step, Rectangle? area)
    {
        if (area is not { } a)
        {
            return step;
        }

        ValidateArea(a);
        return step switch
        {
            MatrixStep m => new RowFunctionStep($"{m.Name} in {a}", Within(a, MatrixFunction(m.Matrix))),
            CurveStep c => new RowFunctionStep($"{c.Name} in {a}", Within(a, CurveFunction(c.Function))),
            RowFunctionStep f => new RowFunctionStep($"{f.Name} in {a}", Within(a, f.Function)),
            _ => throw new NotSupportedException(step.GetType().Name),
        };
    }

    public static void ValidateArea(Rectangle area)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(area.Width, nameof(area));
        ArgumentOutOfRangeException.ThrowIfNegative(area.Height, nameof(area));
    }

    /// <summary>
    /// <paramref name="function"/> applied only to the part of each row inside <paramref name="area"/>.
    /// The position handed on gives the column of the first pixel of that part.
    /// </summary>
    public static PixelRowFunction Within(Rectangle area, PixelRowFunction function) => (pixels, position) =>
    {
        if (position.Y < area.Y || position.Y >= area.Bottom)
        {
            return;
        }

        var start = Math.Max(area.X, position.X);
        var end = Math.Min(area.Right, position.X + pixels.Length);
        if (start >= end)
        {
            return;
        }

        function(pixels.Slice(start - position.X, end - start), position with { X = start });
    };

    /// <summary>A matrix as a row function, with the same arithmetic as a fused matrix stage (no clamping).</summary>
    public static PixelRowFunction MatrixFunction(ColorMatrix m)
    {
        var c0 = Vector128.Create(m.M11, m.M21, m.M31, m.M41);
        var c1 = Vector128.Create(m.M12, m.M22, m.M32, m.M42);
        var c2 = Vector128.Create(m.M13, m.M23, m.M33, m.M43);
        var c3 = Vector128.Create(m.M14, m.M24, m.M34, m.M44);
        var offset = Vector128.Create(m.O1, m.O2, m.O3, m.O4);
        return (pixels, _) =>
        {
            var floats = MemoryMarshal.Cast<RgbaF, float>(pixels);
            ref var p = ref MemoryMarshal.GetReference(floats);
            for (var i = 0; i < floats.Length; i += 4)
            {
                var v = Vector128.LoadUnsafe(ref p, (nuint)i);
                var r = offset
                    + c0 * Vector128.Create(v.GetElement(0))
                    + c1 * Vector128.Create(v.GetElement(1))
                    + c2 * Vector128.Create(v.GetElement(2))
                    + c3 * Vector128.Create(v.GetElement(3));
                r.StoreUnsafe(ref p, (nuint)i);
            }
        };
    }

    /// <summary>A per-channel curve as a row function, clamped like a curve step.</summary>
    public static PixelRowFunction CurveFunction(Func<float, float> f) => (pixels, _) =>
    {
        foreach (ref var p in pixels)
        {
            p.R = Clamp01(f(Clamp01(p.R)));
            p.G = Clamp01(f(Clamp01(p.G)));
            p.B = Clamp01(f(Clamp01(p.B)));
        }
    };

    /// <summary>The part of an image a pass works on: the area clipped to the image, or the whole image.</summary>
    public static Rectangle Clip(Rectangle? area, int width, int height)
    {
        if (area is not { } a)
        {
            return new Rectangle(0, 0, width, height);
        }

        var x0 = Math.Clamp(a.X, 0, width);
        var y0 = Math.Clamp(a.Y, 0, height);
        var x1 = Math.Clamp(a.Right, x0, width);
        var y1 = Math.Clamp(a.Bottom, y0, height);
        return new Rectangle(x0, y0, x1 - x0, y1 - y0);
    }

    /// <summary>
    /// The buffer a pass that rewrites part of an image writes to: the source itself when it may,
    /// otherwise a new buffer whose rows the pass fills with <see cref="BeginRow"/>.
    /// </summary>
    public static PixelBuffer Target(PassContext context, PixelBuffer source, bool mayModify) =>
        mayModify ? source : context.Allocate(source.Width, source.Height, source.Format);

    /// <summary>Copy row <paramref name="y"/> across when the pass does not work in place; returns the row to change.</summary>
    public static Span<byte> BeginRow(PixelBuffer source, PixelBuffer destination, int y)
    {
        var row = destination.GetRow(y);
        if (!ReferenceEquals(source, destination))
        {
            source.GetRow(y).CopyTo(row);
        }

        return row;
    }
}
