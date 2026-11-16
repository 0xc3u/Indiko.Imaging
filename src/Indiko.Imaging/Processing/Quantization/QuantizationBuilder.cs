using System.Runtime.InteropServices;
using Indiko.Imaging.Conversion;
using Indiko.Imaging.Memory;
using Indiko.Imaging.Processing.Quantization;

namespace Indiko.Imaging.Processing;

/// <content>Quantisation and dithering.</content>
public sealed partial class ProcessingBuilder
{
    /// <summary>
    /// Reduce each frame to a palette chosen by <paramref name="quantizer"/> (Wu, 256 colours,
    /// Floyd–Steinberg when null) and write the palette colours back in the image's own storage.
    /// </summary>
    public ProcessingBuilder Quantize(ColorQuantizer? quantizer = null) => Add(new QuantizeStep(quantizer ?? new WuQuantizer()));

    /// <summary>
    /// Reduce to two colours by luminance (ITU-R BT.709 weights on encoded values), with
    /// <paramref name="ditherer"/> deciding where the boundary falls: pixels become
    /// <paramref name="upper"/> (white when null) or <paramref name="lower"/> (black when null).
    /// </summary>
    /// <param name="ditherer">Error diffusion or an ordered matrix.</param>
    /// <param name="upper">The colour of light pixels, straight RGBA 0..1.</param>
    /// <param name="lower">The colour of dark pixels, straight RGBA 0..1.</param>
    /// <param name="strength">How much dither, 0..1; 0 is a plain threshold at mid-grey.</param>
    public ProcessingBuilder BinaryDither(Ditherer ditherer, RgbaF? upper = null, RgbaF? lower = null, float strength = 1)
    {
        ArgumentNullException.ThrowIfNull(ditherer);
        return Add(new BinaryDitherStep(ditherer, upper ?? new RgbaF(1, 1, 1, 1), lower ?? new RgbaF(0, 0, 0, 1), strength));
    }
}

/// <summary>A recorded quantisation: each frame mapped to its own palette.</summary>
public sealed class QuantizeStep : PassStep
{
    /// <summary>A quantisation.</summary>
    public QuantizeStep(ColorQuantizer quantizer)
    {
        ArgumentNullException.ThrowIfNull(quantizer);
        Quantizer = quantizer;
    }

    /// <summary>The quantiser.</summary>
    public ColorQuantizer Quantizer { get; }

    /// <inheritdoc/>
    public override string ToString() => $"Quantize({Quantizer.GetType().Name}, {Quantizer.MaxColors}, {Quantizer.Dither?.ToString() ?? "None"})";

    internal override Pass Build() => new QuantizePass(Quantizer);
}

/// <summary>A recorded two-colour dither.</summary>
public sealed class BinaryDitherStep : PassStep
{
    /// <summary>A two-colour dither.</summary>
    public BinaryDitherStep(Ditherer ditherer, RgbaF upper, RgbaF lower, float strength = 1)
    {
        ArgumentNullException.ThrowIfNull(ditherer);
        Ditherer = ditherer;
        Upper = upper;
        Lower = lower;
        Strength = strength;
    }

    /// <summary>The dither.</summary>
    public Ditherer Ditherer { get; }

    /// <summary>The colour of light pixels.</summary>
    public RgbaF Upper { get; }

    /// <summary>The colour of dark pixels.</summary>
    public RgbaF Lower { get; }

    /// <summary>How much dither, 0..1.</summary>
    public float Strength { get; }

    /// <inheritdoc/>
    public override string ToString() => $"BinaryDither({Ditherer})";

    internal override Pass Build() => new BinaryDitherPass(this);
}

internal sealed class QuantizePass(ColorQuantizer quantizer) : Pass
{
    public override PixelBuffer Run(PassContext context, PixelBuffer source, bool mayModify)
    {
        var indexed = quantizer.Quantize(source, context.Configuration);
        var format = source.Format;
        var bpp = format.BytesPerPixel;
        var palette = indexed.Palette.ToArray();
        var colors = new byte[palette.Length * bpp];
        PixelConverter.Convert(PixelFormat.Rgba8, MemoryMarshal.AsBytes(palette.AsSpan()), format, colors, palette.Length);

        var destination = mayModify ? source : context.Allocate(source.Width, source.Height, format);
        var width = source.Width;
        context.ForBands(source.Height, (long)width * bpp, (from, to) =>
        {
            for (var y = from; y < to; y++)
            {
                PixelWriter.Write(destination.GetRow(y), indexed.Row(y), colors, bpp);
            }
        });
        return destination;
    }
}

internal sealed class BinaryDitherPass(BinaryDitherStep step) : Pass
{
    private const float BtR = 0.2126f;
    private const float BtG = 0.7152f;
    private const float BtB = 0.0722f;

    public override PixelBuffer Run(PassContext context, PixelBuffer source, bool mayModify)
    {
        var format = source.Format;
        var bpp = format.BytesPerPixel;
        Span<float> both = [step.Lower.R, step.Lower.G, step.Lower.B, step.Lower.A, step.Upper.R, step.Upper.G, step.Upper.B, step.Upper.A];
        var colors = new byte[2 * bpp];
        PixelConverter.Convert(ExchangeFormat.RgbaF32, MemoryMarshal.AsBytes(both), format, colors, 2);

        var destination = mayModify ? source : context.Allocate(source.Width, source.Height, format);
        var strength = Math.Clamp(step.Strength, 0, 1);
        switch (step.Ditherer)
        {
            case OrderedDither ordered:
                Ordered(context, source, destination, ordered, strength, colors);
                break;
            case ErrorDiffusion diffusion:
                Diffuse(source, destination, diffusion, strength, colors);
                break;
            default:
                throw new NotSupportedException(step.Ditherer.GetType().Name);
        }

        return destination;
    }

    /// <summary>A pixel is light when its luma reaches ½ plus the strength times the cell's threshold offset.</summary>
    private static void Ordered(PassContext context, PixelBuffer source, PixelBuffer destination, OrderedDither ordered, float strength, byte[] colors)
    {
        var width = source.Width;
        var bpp = source.Format.BytesPerPixel;
        var mw = ordered.Width;
        var mh = ordered.Height;
        var thresholds = ordered.Thresholds.Select(t => 0.5f + t * strength).ToArray();
        context.ForBands(source.Height, (long)width * 8, (from, to) =>
        {
            var rgba = new float[width * 4];
            var choice = new byte[width];
            for (var y = from; y < to; y++)
            {
                FloatRows.Read(source, y, rgba, premultiplied: false);
                var line = thresholds.AsSpan((y % mh) * mw, mw);
                for (int x = 0, m = 0; x < width; x++)
                {
                    var luma = BtR * rgba[x * 4] + BtG * rgba[x * 4 + 1] + BtB * rgba[x * 4 + 2];
                    choice[x] = luma >= line[m] ? (byte)1 : (byte)0;
                    if (++m == mw)
                    {
                        m = 0;
                    }
                }

                PixelWriter.Write(destination.GetRow(y), choice, colors, bpp);
            }
        });
    }

    /// <summary>Error diffusion of luma between the levels 0 and 1; serial over the frame.</summary>
    private static void Diffuse(PixelBuffer source, PixelBuffer destination, ErrorDiffusion diffusion, float strength, byte[] colors)
    {
        var width = source.Width;
        var bpp = source.Format.BytesPerPixel;
        var taps = diffusion.Taps;
        var pad = taps.Max(t => Math.Abs(t.Dx));
        var lines = new float[diffusion.Rows][];
        for (var i = 0; i < lines.Length; i++)
        {
            lines[i] = new float[width + 2 * pad];
        }

        var tapRow = taps.Select(t => t.Dy).ToArray();
        var tapOffset = taps.Select(t => t.Dx).ToArray();
        var tapWeight = taps.Select(t => strength * t.W / diffusion.Divisor).ToArray();
        var rgba = new float[width * 4];
        var choice = new byte[width];
        for (var y = 0; y < source.Height; y++)
        {
            FloatRows.Read(source, y, rgba, premultiplied: false);
            var current = lines[0];
            var backwards = diffusion.Serpentine && (y & 1) == 1;
            var step = backwards ? -1 : 1;
            for (int i = 0, x = backwards ? width - 1 : 0; i < width; i++, x += step)
            {
                var e = x + pad;
                var v = BtR * rgba[x * 4] + BtG * rgba[x * 4 + 1] + BtB * rgba[x * 4 + 2] + current[e];
                var light = v >= 0.5f;
                choice[x] = light ? (byte)1 : (byte)0;
                var error = light ? v - 1 : v;
                for (var t = 0; t < tapWeight.Length; t++)
                {
                    lines[tapRow[t]][e + (backwards ? -tapOffset[t] : tapOffset[t])] += error * tapWeight[t];
                }
            }

            PixelWriter.Write(destination.GetRow(y), choice, colors, bpp);
            var first = lines[0];
            Array.Copy(lines, 1, lines, 0, lines.Length - 1);
            Array.Clear(first);
            lines[^1] = first;
        }
    }
}

/// <summary>Writes rows of palette indices as the palette's pixels.</summary>
internal static class PixelWriter
{
    /// <summary>Write one pixel per index, each copied from <paramref name="colors"/> (<paramref name="bpp"/> bytes per entry).</summary>
    public static void Write(Span<byte> row, ReadOnlySpan<byte> indices, byte[] colors, int bpp)
    {
        switch (bpp)
        {
            case 4:
            {
                var output = MemoryMarshal.Cast<byte, uint>(row);
                var table = MemoryMarshal.Cast<byte, uint>(colors.AsSpan());
                for (var x = 0; x < indices.Length; x++)
                {
                    output[x] = table[indices[x]];
                }

                break;
            }

            case 1:
                for (var x = 0; x < indices.Length; x++)
                {
                    row[x] = colors[indices[x]];
                }

                break;
            default:
                for (var x = 0; x < indices.Length; x++)
                {
                    colors.AsSpan(indices[x] * bpp, bpp).CopyTo(row.Slice(x * bpp, bpp));
                }

                break;
        }
    }
}
