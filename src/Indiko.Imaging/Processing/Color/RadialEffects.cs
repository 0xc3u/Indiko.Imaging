using Indiko.Imaging.Memory;

namespace Indiko.Imaging.Processing;

/// <summary>
/// Vignette and glow: a colour blended over the image with a weight that depends on the
/// elliptical distance from the centre of the image (or of the area).
/// </summary>
/// <remarks>
/// With <c>d</c> the distance from the centre measured in radii (1 on the ellipse with the given
/// radii) and <c>s(t) = t²(3 - 2t)</c> on t clamped to 0..1, the colour weight is
/// <c>A × s(2d - 1)</c> for a vignette (nothing inside half the radius, the full colour from the
/// radius outwards) and <c>A × (1 - s(d))</c> for a glow (the full colour at the centre, nothing
/// from the radius outwards), where <c>A</c> is the colour's alpha. Colour channels become
/// <c>c + (colour - c) × weight</c>; alpha is untouched. Pixel centres lie at half-integer positions.
/// </remarks>
internal sealed class RadialBlend
{
    private readonly float _r;
    private readonly float _g;
    private readonly float _b;
    private readonly float _strength;
    private readonly float _radiusX;
    private readonly float _radiusY;
    private readonly Rectangle? _area;
    private readonly bool _glow;
    private readonly float _defaultScale;

    private RadialBlend(RgbaF color, float radiusX, float radiusY, Rectangle? area, bool glow, float defaultScale)
    {
        _r = ColorKernels.Clamp01(color.R);
        _g = ColorKernels.Clamp01(color.G);
        _b = ColorKernels.Clamp01(color.B);
        _strength = ColorKernels.Clamp01(color.A);
        _radiusX = radiusX;
        _radiusY = radiusY;
        _area = area;
        _glow = glow;
        _defaultScale = defaultScale;
    }

    /// <summary>
    /// A vignette step. Radii of 0 or less mean the default, the ellipse through the corners
    /// (width ÷ √2, height ÷ √2), times <paramref name="defaultScale"/>.
    /// </summary>
    public static RowFunctionStep Vignette(string name, RgbaF color, float radiusX, float radiusY, Rectangle? area, float defaultScale = 1) =>
        new RadialBlend(color, radiusX, radiusY, area, glow: false, defaultScale).Step(name);

    /// <summary>A glow step. A radius of 0 or less means the default, half the shorter side.</summary>
    public static RowFunctionStep Glow(string name, RgbaF color, float radius, Rectangle? area) =>
        new RadialBlend(color, radius, radius, area, glow: true, 1).Step(name);

    /// <summary>The step: restricted to the area, and with a pass on 8-bit storage for when it stands alone.</summary>
    private RowFunctionStep Step(string name)
    {
        PixelRowFunction function = _area is { } a ? ColorKernels.Within(a, Apply) : Apply;
        RowFunctionStep? step = null;
        step = new RowFunctionStep(name, function) { Standalone = () => new BytePass(this, step!) };
        return step;
    }

    /// <summary>Where row <paramref name="y"/> lies relative to the ellipse; false when the row is left alone.</summary>
    private bool Row(int y, int width, int height, out float centerX, out float dy2, out float inverseRx, out float half)
    {
        var (ax, ay, aw, ah) = _area is { } a ? (a.X, a.Y, a.Width, a.Height) : (0, 0, width, height);
        float rx, ry;
        if (_glow)
        {
            var r = _radiusX > 0 ? _radiusX : _defaultScale * Math.Min(aw, ah) / 2f;
            (rx, ry) = (r, r);
        }
        else
        {
            rx = _radiusX > 0 ? _radiusX : _defaultScale * aw / MathF.Sqrt(2);
            ry = _radiusY > 0 ? _radiusY : _defaultScale * ah / MathF.Sqrt(2);
        }

        centerX = ax + aw / 2f;
        var dy = (y + 0.5f - (ay + ah / 2f)) / ry;
        dy2 = dy * dy;
        inverseRx = 1 / rx;

        // Half the width of the columns where d < limit: untouched by a vignette, the only ones a glow touches.
        var limit = _glow ? 1f : 0.25f;
        half = dy2 < limit ? rx * MathF.Sqrt(limit - dy2) : -1f;
        if (!(rx > 0 && ry > 0) || _strength == 0)
        {
            return false;
        }

        return !_glow || half > 0;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private float Weight(float px, float inverseRx, float dy2)
    {
        var dx = px * inverseRx;
        var d = MathF.Sqrt(dx * dx + dy2);
        return _strength * (_glow ? 1 - Smooth(d) : Smooth(2 * d - 1));
    }

    private void Apply(Span<RgbaF> pixels, RowPosition position)
    {
        if (!Row(position.Y, position.Width, position.Height, out var cx, out var dy2, out var inverseRx, out var half))
        {
            return;
        }

        var start = position.X + 0.5f - cx;
        for (var i = 0; i < pixels.Length; i++)
        {
            var px = start + i;
            if (MathF.Abs(px) < half != _glow)
            {
                continue;
            }

            var w = Weight(px, inverseRx, dy2);
            ref var p = ref pixels[i];
            p.R += (_r - p.R) * w;
            p.G += (_g - p.G) * w;
            p.B += (_b - p.B) * w;
        }
    }

    private void ApplyBytes(Span<byte> pixels, int bpp, RowPosition position)
    {
        if (!Row(position.Y, position.Width, position.Height, out var cx, out var dy2, out var inverseRx, out var half))
        {
            return;
        }

        var (r, g, b) = (_r * 255, _g * 255, _b * 255);
        var start = position.X + 0.5f - cx;
        var count = pixels.Length / bpp;
        for (var i = 0; i < count; i++)
        {
            var px = start + i;
            if (MathF.Abs(px) < half != _glow)
            {
                continue;
            }

            var w = Weight(px, inverseRx, dy2);
            var o = i * bpp;
            pixels[o] = (byte)(pixels[o] + (r - pixels[o]) * w + 0.5f);
            pixels[o + 1] = (byte)(pixels[o + 1] + (g - pixels[o + 1]) * w + 0.5f);
            pixels[o + 2] = (byte)(pixels[o + 2] + (b - pixels[o + 2]) * w + 0.5f);
        }
    }

    private static float Smooth(float t)
    {
        t = ColorKernels.Clamp01(t);
        return t * t * (3 - 2 * t);
    }

    private sealed class BytePass(RadialBlend blend, RowFunctionStep step) : ByteRowPass(step, blend._area)
    {
        protected override void ApplyBytes(Span<byte> pixels, int bpp, RowPosition position) => blend.ApplyBytes(pixels, bpp, position);
    }
}

/// <summary>
/// A lone row function on 8-bit straight RGBA or RGB, working on the stored bytes; every other
/// storage goes through the fused float path.
/// </summary>
internal abstract class ByteRowPass(RowFunctionStep step, Rectangle? area) : Pass
{
    /// <summary>
    /// Change <paramref name="pixels"/>, the part of a row inside the area; <paramref name="position"/>
    /// gives the column of its first pixel, the row and the size of the image.
    /// </summary>
    protected abstract void ApplyBytes(Span<byte> pixels, int bpp, RowPosition position);

    public override PixelBuffer Run(PassContext context, PixelBuffer source, bool mayModify)
    {
        var format = source.Format;
        if (format != PixelFormat.Rgba8 && format != PixelFormat.Rgb8)
        {
            return new PointPass([step]).Run(context, source, mayModify);
        }

        var width = source.Width;
        var height = source.Height;
        var region = ColorKernels.Clip(area, width, height);
        var destination = ColorKernels.Target(context, source, mayModify);
        var bpp = format.BytesPerPixel;
        context.ForBands(height, source.RowBytes, (from, to) =>
        {
            for (var y = from; y < to; y++)
            {
                var row = ColorKernels.BeginRow(source, destination, y);
                if (y >= region.Y && y < region.Bottom && region.Width > 0)
                {
                    ApplyBytes(row.Slice(region.X * bpp, region.Width * bpp), bpp, new RowPosition(region.X, y, width, height));
                }
            }
        });
        return destination;
    }
}
