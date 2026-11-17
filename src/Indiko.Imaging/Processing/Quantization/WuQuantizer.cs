using Indiko.Imaging.Conversion;
using Indiko.Imaging.Memory;

namespace Indiko.Imaging.Processing.Quantization;

/// <summary>
/// Xiaolin Wu's colour quantiser ("Efficient Statistical Computations for Optimal Color
/// Quantization", Graphics Gems II, 1991): repeatedly splits the box of colour space with the
/// largest variance where the split reduces variance most, on a 32-level histogram per channel.
/// </summary>
/// <remarks>
/// Fully transparent pixels get one palette entry of their own, whatever
/// <see cref="ColorQuantizer.Transparency"/> says. Partial alpha is carried as a
/// fourth moment: each box's palette entry has the mean alpha of its pixels.
/// </remarks>
public sealed class WuQuantizer : ColorQuantizer
{
    private const int Side = 33;
    private const int Cells = Side * Side * Side;

    /// <inheritdoc/>
    public override Rgba8[] BuildPalette(PixelBuffer pixels, ImagingConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(pixels);
        ArgumentNullException.ThrowIfNull(configuration);
        var maxColors = Math.Clamp(MaxColors, 2, 256);
        var moments = Histogram(pixels, configuration, Sampling.StepFor(pixels.Width, pixels.Height), out var transparent);
        moments.Accumulate();

        var opaqueColors = transparent > 0 ? maxColors - 1 : maxColors;
        var boxes = Partition(moments, opaqueColors);
        var palette = new List<Rgba8>(maxColors);
        foreach (var box in boxes)
        {
            var weight = Moments.Volume(box, moments.Weight);
            if (weight <= 0)
            {
                continue;
            }

            palette.Add(new Rgba8(
                (byte)Math.Round(Moments.Volume(box, moments.Red) / (double)weight),
                (byte)Math.Round(Moments.Volume(box, moments.Green) / (double)weight),
                (byte)Math.Round(Moments.Volume(box, moments.Blue) / (double)weight),
                (byte)Math.Round(Moments.Volume(box, moments.Alpha) / (double)weight)));
        }

        if (transparent > 0)
        {
            palette.Add(default);
        }

        if (palette.Count == 0)
        {
            palette.Add(new Rgba8(0, 0, 0, 255));
        }

        return [.. palette];
    }

    private static Moments Histogram(PixelBuffer pixels, ImagingConfiguration configuration, int step, out long transparent)
    {
        var total = new Moments();
        var transparentTotal = 0L;
        var gate = new object();
        var width = pixels.Width;
        var rows = (pixels.Height + step - 1) / step;

        // One band per thread, at most eight: each band fills a histogram of its own (1.7 MB),
        // and allocating and merging those serially soon costs more than the counting they share.
        // The sums are integers (the squares exactly representable), so the order is immaterial.
        var threads = Math.Max(1, configuration.MaxDegreeOfParallelism);
        var bands = (long)rows * width / step < 256 * 1024 ? 1 : Math.Min(Math.Min(threads, 8), Math.Max(1, rows / 8));
        var perBand = (rows + bands - 1) / bands;
        Parallel.For(0, bands, new ParallelOptions { MaxDegreeOfParallelism = threads }, band =>
        {
            var from = band * perBand;
            var to = Math.Min(rows, from + perBand);
            var local = new Moments();
            var localTransparent = 0L;
            var row = new byte[width * 4];
            for (var y = from; y < to; y++)
            {
                PixelConverter.Convert(pixels.Format, pixels.GetRow(y * step), PixelFormat.Rgba8, row, width);
                for (var x = 0; x < row.Length; x += 4 * step)
                {
                    int a = row[x + 3];
                    if (a == 0)
                    {
                        localTransparent++;
                        continue;
                    }

                    int r = row[x], g = row[x + 1], b = row[x + 2];
                    var i = Index((r >> 3) + 1, (g >> 3) + 1, (b >> 3) + 1);
                    local.Weight[i]++;
                    local.Red[i] += r;
                    local.Green[i] += g;
                    local.Blue[i] += b;
                    local.Alpha[i] += a;
                    local.Squares[i] += r * r + g * g + b * b;
                }
            }

            lock (gate)
            {
                total.Add(local);
                transparentTotal += localTransparent;
            }
        });

        transparent = transparentTotal;
        return total;
    }

    private static int Index(int r, int g, int b) => (r * Side + g) * Side + b;

    private record struct Box(int R0, int R1, int G0, int G1, int B0, int B1)
    {
        public int Volume => (R1 - R0) * (G1 - G0) * (B1 - B0);
    }

    private enum Axis
    {
        Red,
        Green,
        Blue,
    }

    private static List<Box> Partition(Moments m, int colors)
    {
        var boxes = new Box[colors];
        var variance = new double[colors];
        boxes[0] = new Box(0, 32, 0, 32, 0, 32);
        var count = 1;
        var next = 0;
        for (var i = 1; i < colors; i++)
        {
            if (Cut(m, ref boxes[next], ref boxes[i]))
            {
                variance[next] = boxes[next].Volume > 1 ? Variance(m, boxes[next]) : 0;
                variance[i] = boxes[i].Volume > 1 ? Variance(m, boxes[i]) : 0;
                count = i + 1;
            }
            else
            {
                variance[next] = 0;
                i--;
            }

            next = 0;
            var best = variance[0];
            for (var k = 1; k <= i; k++)
            {
                if (variance[k] > best)
                {
                    best = variance[k];
                    next = k;
                }
            }

            if (best <= 0)
            {
                break;
            }
        }

        return [.. boxes.Take(count)];
    }

    private static double Variance(Moments m, Box box)
    {
        double r = Moments.Volume(box, m.Red), g = Moments.Volume(box, m.Green), b = Moments.Volume(box, m.Blue);
        var squares = Moments.Volume(box, m.Squares);
        var weight = Moments.Volume(box, m.Weight);
        return weight == 0 ? 0 : squares - (r * r + g * g + b * b) / weight;
    }

    private static bool Cut(Moments m, ref Box set1, ref Box set2)
    {
        var whole = (R: (double)Moments.Volume(set1, m.Red), G: (double)Moments.Volume(set1, m.Green), B: (double)Moments.Volume(set1, m.Blue), W: (double)Moments.Volume(set1, m.Weight));
        var (maxR, cutR) = Maximize(m, set1, Axis.Red, set1.R0 + 1, set1.R1, whole);
        var (maxG, cutG) = Maximize(m, set1, Axis.Green, set1.G0 + 1, set1.G1, whole);
        var (maxB, cutB) = Maximize(m, set1, Axis.Blue, set1.B0 + 1, set1.B1, whole);

        Axis axis;
        if (maxR >= maxG && maxR >= maxB)
        {
            if (cutR < 0)
            {
                return false;
            }

            axis = Axis.Red;
        }
        else
        {
            axis = maxG >= maxB ? Axis.Green : Axis.Blue;
        }

        set2 = set1;
        switch (axis)
        {
            case Axis.Red:
                set2.R0 = set1.R1 = cutR;
                break;
            case Axis.Green:
                set2.G0 = set1.G1 = cutG;
                break;
            default:
                set2.B0 = set1.B1 = cutB;
                break;
        }

        return true;
    }

    private static (double Max, int Cut) Maximize(Moments m, Box box, Axis axis, int first, int last, (double R, double G, double B, double W) whole)
    {
        var baseR = Bottom(m, box, axis, m.Red);
        var baseG = Bottom(m, box, axis, m.Green);
        var baseB = Bottom(m, box, axis, m.Blue);
        var baseW = Bottom(m, box, axis, m.Weight);
        var max = 0.0;
        var cut = -1;
        for (var i = first; i < last; i++)
        {
            double halfR = baseR + Top(m, box, axis, i, m.Red);
            double halfG = baseG + Top(m, box, axis, i, m.Green);
            double halfB = baseB + Top(m, box, axis, i, m.Blue);
            double halfW = baseW + Top(m, box, axis, i, m.Weight);
            if (halfW == 0)
            {
                continue;
            }

            var temp = (halfR * halfR + halfG * halfG + halfB * halfB) / halfW;
            halfR = whole.R - halfR;
            halfG = whole.G - halfG;
            halfB = whole.B - halfB;
            halfW = whole.W - halfW;
            if (halfW == 0)
            {
                continue;
            }

            temp += (halfR * halfR + halfG * halfG + halfB * halfB) / halfW;
            if (temp > max)
            {
                max = temp;
                cut = i;
            }
        }

        return (max, cut);
    }

    /// <summary>The part of a box's volume sum that depends on the lower bound of <paramref name="axis"/>, with its sign.</summary>
    private static long Bottom(Moments m, Box b, Axis axis, long[] v) => axis switch
    {
        Axis.Red => -v[Index(b.R0, b.G1, b.B1)] + v[Index(b.R0, b.G1, b.B0)] + v[Index(b.R0, b.G0, b.B1)] - v[Index(b.R0, b.G0, b.B0)],
        Axis.Green => -v[Index(b.R1, b.G0, b.B1)] + v[Index(b.R1, b.G0, b.B0)] + v[Index(b.R0, b.G0, b.B1)] - v[Index(b.R0, b.G0, b.B0)],
        _ => -v[Index(b.R1, b.G1, b.B0)] + v[Index(b.R1, b.G0, b.B0)] + v[Index(b.R0, b.G1, b.B0)] - v[Index(b.R0, b.G0, b.B0)],
    };

    /// <summary>The volume sum of the box's part below position <paramref name="pos"/> on <paramref name="axis"/>, minus the bottom term.</summary>
    private static long Top(Moments m, Box b, Axis axis, int pos, long[] v) => axis switch
    {
        Axis.Red => v[Index(pos, b.G1, b.B1)] - v[Index(pos, b.G1, b.B0)] - v[Index(pos, b.G0, b.B1)] + v[Index(pos, b.G0, b.B0)],
        Axis.Green => v[Index(b.R1, pos, b.B1)] - v[Index(b.R1, pos, b.B0)] - v[Index(b.R0, pos, b.B1)] + v[Index(b.R0, pos, b.B0)],
        _ => v[Index(b.R1, b.G1, pos)] - v[Index(b.R1, b.G0, pos)] - v[Index(b.R0, b.G1, pos)] + v[Index(b.R0, b.G0, pos)],
    };

    /// <summary>The histogram's moments, turned into cumulative sums by <see cref="Accumulate"/>.</summary>
    private sealed class Moments
    {
        public long[] Weight { get; } = new long[Cells];

        public long[] Red { get; } = new long[Cells];

        public long[] Green { get; } = new long[Cells];

        public long[] Blue { get; } = new long[Cells];

        public long[] Alpha { get; } = new long[Cells];

        public double[] Squares { get; } = new double[Cells];

        public void Add(Moments other)
        {
            for (var i = 0; i < Cells; i++)
            {
                Weight[i] += other.Weight[i];
                Red[i] += other.Red[i];
                Green[i] += other.Green[i];
                Blue[i] += other.Blue[i];
                Alpha[i] += other.Alpha[i];
                Squares[i] += other.Squares[i];
            }
        }

        /// <summary>Make every cell the sum of all cells at or below it on every axis.</summary>
        public void Accumulate()
        {
            Prefix(Weight);
            Prefix(Red);
            Prefix(Green);
            Prefix(Blue);
            Prefix(Alpha);
            for (var r = 1; r < Side; r++)
            {
                for (var g = 1; g < Side; g++)
                {
                    for (var b = 1; b < Side; b++)
                    {
                        var i = Index(r, g, b);
                        Squares[i] += Squares[i - 1] + Squares[i - Side] - Squares[i - Side - 1]
                            + Squares[i - Side * Side] - Squares[i - Side * Side - 1] - Squares[i - Side * Side - Side]
                            + Squares[i - Side * Side - Side - 1];
                    }
                }
            }
        }

        private static void Prefix(long[] v)
        {
            for (var r = 1; r < Side; r++)
            {
                for (var g = 1; g < Side; g++)
                {
                    for (var b = 1; b < Side; b++)
                    {
                        var i = Index(r, g, b);
                        v[i] += v[i - 1] + v[i - Side] - v[i - Side - 1]
                            + v[i - Side * Side] - v[i - Side * Side - 1] - v[i - Side * Side - Side]
                            + v[i - Side * Side - Side - 1];
                    }
                }
            }
        }

        public static long Volume(Box b, long[] v) =>
            v[Index(b.R1, b.G1, b.B1)] - v[Index(b.R1, b.G1, b.B0)] - v[Index(b.R1, b.G0, b.B1)] + v[Index(b.R1, b.G0, b.B0)]
            - v[Index(b.R0, b.G1, b.B1)] + v[Index(b.R0, b.G1, b.B0)] + v[Index(b.R0, b.G0, b.B1)] - v[Index(b.R0, b.G0, b.B0)];

        public static double Volume(Box b, double[] v) =>
            v[Index(b.R1, b.G1, b.B1)] - v[Index(b.R1, b.G1, b.B0)] - v[Index(b.R1, b.G0, b.B1)] + v[Index(b.R1, b.G0, b.B0)]
            - v[Index(b.R0, b.G1, b.B1)] + v[Index(b.R0, b.G1, b.B0)] + v[Index(b.R0, b.G0, b.B1)] - v[Index(b.R0, b.G0, b.B0)];
    }
}
