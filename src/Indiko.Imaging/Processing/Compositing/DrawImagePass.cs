using System.Runtime.CompilerServices;
using Indiko.Imaging.Conversion;
using Indiko.Imaging.Memory;

namespace Indiko.Imaging.Processing.Compositing;

/// <summary>
/// Draws an overlay onto a frame. Rows outside the overlay's area are copied (or left alone when
/// working in place); rows inside are composited while they are in cache.
/// </summary>
/// <remarks>
/// 8-bit RGB(A) destinations with an 8-bit straight overlay, source-over and a blend mode with an
/// exact integer form take an integer path; everything else goes through straight float RGBA and
/// <see cref="Blending.Composite"/>.
/// </remarks>
internal sealed class DrawImagePass(DrawImageStep step) : Pass
{
    public override PixelBuffer Run(PassContext context, PixelBuffer source, bool mayModify)
    {
        var overlay = step.Overlay.Frames.Root.Pixels;
        PixelBuffer? owned = null;
        try
        {
            // Resample to the target rectangle, unless tiling.
            if (step.Target is { } target && !step.Repeat && (target.Width != overlay.Width || target.Height != overlay.Height))
            {
                owned = new ResizePass(new ResizeOptions { Size = new Size(target.Width, target.Height), Filter = step.Resampler })
                    .Run(context, overlay, mayModify: false);
                overlay = owned;
            }
            else if (ReferenceEquals(overlay, source) && mayModify)
            {
                owned = overlay.Clone(context.Configuration.Allocator);
                overlay = owned;
            }

            return Draw(context, source, mayModify, overlay);
        }
        finally
        {
            owned?.Dispose();
        }
    }

    private PixelBuffer Draw(PassContext context, PixelBuffer source, bool mayModify, PixelBuffer overlay)
    {
        // The covered area, before clipping.
        var origin = step.Location;
        Rectangle area = step.Target is { } target
            ? target
            : step.Repeat ? new Rectangle(0, 0, source.Width, source.Height) : new Rectangle(origin.X, origin.Y, overlay.Width, overlay.Height);
        var x0 = Math.Max(0, area.X);
        var y0 = Math.Max(0, area.Y);
        var x1 = (int)Math.Min(source.Width, (long)area.X + area.Width);
        var y1 = (int)Math.Min(source.Height, (long)area.Y + area.Height);
        var transparentIsNoOp = KeepsBackdropUnderEmptySource(step.Composition);
        if (x0 >= x1 || y0 >= y1 || (transparentIsNoOp && step.Opacity == 0) || step.Composition == AlphaComposition.Destination)
        {
            return source;
        }

        var destination = mayModify ? source : context.Allocate(source.Width, source.Height, source.Format);
        var integer = !step.Linear && IntegerPath(source.Format, overlay.Format, step.BlendMode, step.Composition);
        var overlayLight = new LightTransfer(overlay.Format, step.Linear);
        var destinationLight = new LightTransfer(source.Format, step.Linear);
        var overlayBytes8 = overlay.Format.Component == ComponentType.U8 && !overlay.Format.Premultiplied;
        var destinationBytes8 = source.Format.Component == ComponentType.U8 && !source.Format.Premultiplied;
        var opacity = step.Opacity;
        var ow = overlay.Width;
        var oh = overlay.Height;
        var span = x1 - x0;

        if (!mayModify)
        {
            Copy(context, source, destination);
        }

        context.ForBands(y1 - y0, (long)span * 16, (from, to) =>
        {
            byte[]? overlayBytes = null;
            float[]? overlayFloats = null;
            float[]? backdropFloats = null;
            for (var y = y0 + from; y < y0 + to; y++)
            {
                var oy = Mod(y - origin.Y, oh);
                if (integer)
                {
                    var row = OverlayBytes(overlay, oy, ref overlayBytes);
                    var dest = destination.GetRow(y);
                    var bpp = destination.Format.BytesPerPixel;
                    for (var x = x0; x < x1;)
                    {
                        var ox = Mod(x - origin.X, ow);
                        var run = Math.Min(x1 - x, ow - ox);
                        BlendBytes(step.BlendMode, dest.Slice(x * bpp, run * bpp), bpp, row.Slice(ox * 4, run * 4), opacity);
                        x += run;
                    }
                }
                else
                {
                    overlayFloats ??= new float[ow * 4];
                    backdropFloats ??= new float[span * 4];
                    FloatRows.Read(overlay, oy, overlayFloats, premultiplied: false);
                    FloatRows.Read(destination, y, x0, span, backdropFloats, premultiplied: false);
                    overlayLight.ToWorking(overlayFloats, overlayBytes8);
                    destinationLight.ToWorking(backdropFloats.AsSpan(0, span * 4), destinationBytes8);
                    for (var x = x0; x < x1; x++)
                    {
                        var ox = Mod(x - origin.X, ow);
                        var s = overlayFloats.AsSpan(ox * 4, 4);
                        var alpha = s[3] * opacity;
                        if (alpha <= 0 && transparentIsNoOp)
                        {
                            continue;
                        }

                        Span<float> withOpacity = [s[0], s[1], s[2], alpha];
                        Blending.Composite(backdropFloats.AsSpan((x - x0) * 4, 4), withOpacity, step.BlendMode, step.Composition);
                    }

                    destinationLight.FromWorking(backdropFloats.AsSpan(0, span * 4));
                    FloatRows.Write(destination, y, x0, span, backdropFloats, premultiplied: false);
                }
            }
        });

        return destination;
    }

    /// <summary>
    /// Copy every row. The copy is bound by memory bandwidth, which a few threads saturate; more
    /// bands than that only add scheduling, so this uses at most 16.
    /// </summary>
    private static void Copy(PassContext context, PixelBuffer source, PixelBuffer destination)
    {
        var height = source.Height;
        var threads = context.Configuration.MaxDegreeOfParallelism;
        var bands = (long)source.RowBytes * height < 1024 * 1024 || threads <= 1 ? 1 : Math.Min(Math.Min(threads, 16), height);
        var rows = (height + bands - 1) / bands;
        Parallel.For(0, bands, new ParallelOptions { MaxDegreeOfParallelism = threads }, band =>
        {
            var end = Math.Min(height, (band + 1) * rows);
            for (var y = band * rows; y < end; y++)
            {
                source.GetRow(y).CopyTo(destination.GetRow(y));
            }
        });
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Mod(int v, int m)
    {
        var r = v % m;
        return r < 0 ? r + m : r;
    }

    /// <summary>Whether a fully transparent source leaves the backdrop exactly as it was (Fb = 1 when αs = 0).</summary>
    private static bool KeepsBackdropUnderEmptySource(AlphaComposition composition) =>
        composition is AlphaComposition.SourceOver or AlphaComposition.DestinationOver or AlphaComposition.Destination
            or AlphaComposition.SourceAtop or AlphaComposition.DestinationOut or AlphaComposition.Xor or AlphaComposition.Plus;

    private static bool IntegerPath(PixelFormat destination, PixelFormat overlay, BlendMode mode, AlphaComposition composition) =>
        (destination == PixelFormat.Rgba8 || destination == PixelFormat.Rgb8)
        && overlay.Component == ComponentType.U8 && !overlay.Premultiplied
        && composition == AlphaComposition.SourceOver
        && mode is BlendMode.Normal or BlendMode.Multiply or BlendMode.Screen or BlendMode.Darken or BlendMode.Lighten
            or BlendMode.Difference or BlendMode.Exclusion or BlendMode.Add or BlendMode.Subtract;

    /// <summary>One overlay row as 8-bit RGBA: the row itself when it already is, else a conversion.</summary>
    private static ReadOnlySpan<byte> OverlayBytes(PixelBuffer overlay, int y, ref byte[]? scratch)
    {
        if (overlay.Format == PixelFormat.Rgba8)
        {
            return overlay.GetRow(y);
        }

        scratch ??= new byte[overlay.Width * 4];
        PixelConverter.Convert(overlay.Format, overlay.GetRow(y), PixelFormat.Rgba8, scratch, overlay.Width);
        return scratch;
    }

    private static void BlendBytes(BlendMode mode, Span<byte> destination, int bpp, ReadOnlySpan<byte> source, float opacity)
    {
        var o = (int)MathF.Round(opacity * 255);
        switch (mode)
        {
            case BlendMode.Normal: SourceOver8<NormalBlend>(destination, bpp, source, o); break;
            case BlendMode.Multiply: SourceOver8<MultiplyBlend>(destination, bpp, source, o); break;
            case BlendMode.Screen: SourceOver8<ScreenBlend>(destination, bpp, source, o); break;
            case BlendMode.Darken: SourceOver8<DarkenBlend>(destination, bpp, source, o); break;
            case BlendMode.Lighten: SourceOver8<LightenBlend>(destination, bpp, source, o); break;
            case BlendMode.Difference: SourceOver8<DifferenceBlend>(destination, bpp, source, o); break;
            case BlendMode.Exclusion: SourceOver8<ExclusionBlend>(destination, bpp, source, o); break;
            case BlendMode.Add: SourceOver8<AddBlend>(destination, bpp, source, o); break;
            default: SourceOver8<SubtractBlend>(destination, bpp, source, o); break;
        }
    }

    /// <summary>
    /// Source-over on 8-bit straight values, exactly the general formula with every product kept
    /// as an integer. The source alpha after opacity is w = αs·opacity in 255ths of 255ths, so
    /// opacity costs no precision: Cs′·255 = (255 − αb)·Cs + αb·B; co = w·Cs′ + (255² − w)·αb·Cb
    /// over αo·255³ = 255·w + (255² − w)·αb, rounded once at the end.
    /// </summary>
    private static void SourceOver8<TBlend>(Span<byte> destination, int bpp, ReadOnlySpan<byte> source, int opacity)
        where TBlend : struct, IByteBlend
    {
        const int One = 255 * 255;
        var count = source.Length / 4;
        var hasAlpha = bpp == 4;
        for (var i = 0; i < count; i++)
        {
            var s = i * 4;
            var w = source[s + 3] * opacity;
            if (w == 0)
            {
                continue;
            }

            var d = i * bpp;
            int ab = hasAlpha ? destination[d + 3] : 255;
            if (ab == 255)
            {
                if (w == One && typeof(TBlend) == typeof(NormalBlend))
                {
                    destination[d] = source[s];
                    destination[d + 1] = source[s + 1];
                    destination[d + 2] = source[s + 2];
                    continue;
                }

                var keep = One - w;
                for (var c = 0; c < 3; c++)
                {
                    int cb = destination[d + c];
                    var bv = TBlend.Blend(cb, source[s + c]);
                    destination[d + c] = (byte)((w * bv + keep * cb + One / 2) / One);
                }

                continue;
            }

            if (ab == 0)
            {
                // Nothing below: the source's own colour, with its coverage.
                destination[d] = source[s];
                destination[d + 1] = source[s + 1];
                destination[d + 2] = source[s + 2];
                destination[d + 3] = (byte)((w + 127) / 255);
                continue;
            }

            long under = (One - w) * ab;
            var den = (long)w * 255 + under;
            var half = den / 2;
            for (var c = 0; c < 3; c++)
            {
                int cb = destination[d + c];
                int cs = source[s + c];
                var blended = (255 - ab) * cs + ab * TBlend.Blend(cb, cs);
                destination[d + c] = (byte)(((long)w * blended + under * cb + half) / den);
            }

            destination[d + 3] = (byte)((den + One / 2) / One);
        }
    }

    private interface IByteBlend
    {
        static abstract int Blend(int cb, int cs);
    }

    private struct NormalBlend : IByteBlend
    {
        public static int Blend(int cb, int cs) => cs;
    }

    private struct MultiplyBlend : IByteBlend
    {
        public static int Blend(int cb, int cs) => (cb * cs + 127) / 255;
    }

    private struct ScreenBlend : IByteBlend
    {
        public static int Blend(int cb, int cs) => cb + cs - (cb * cs + 127) / 255;
    }

    private struct DarkenBlend : IByteBlend
    {
        public static int Blend(int cb, int cs) => Math.Min(cb, cs);
    }

    private struct LightenBlend : IByteBlend
    {
        public static int Blend(int cb, int cs) => Math.Max(cb, cs);
    }

    private struct DifferenceBlend : IByteBlend
    {
        public static int Blend(int cb, int cs) => Math.Abs(cb - cs);
    }

    private struct ExclusionBlend : IByteBlend
    {
        public static int Blend(int cb, int cs) => cb + cs - (2 * cb * cs + 127) / 255;
    }

    private struct AddBlend : IByteBlend
    {
        public static int Blend(int cb, int cs) => Math.Min(255, cb + cs);
    }

    private struct SubtractBlend : IByteBlend
    {
        public static int Blend(int cb, int cs) => Math.Max(0, cb - cs);
    }
}
