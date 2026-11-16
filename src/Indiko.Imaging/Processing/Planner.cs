using Indiko.Imaging.Memory;

namespace Indiko.Imaging.Processing;

/// <summary>
/// Turns recorded steps into passes and runs them. Consecutive point steps become one
/// <see cref="PointPass"/>; every other step is a pass of its own.
/// </summary>
internal static class Planner
{
    public static IReadOnlyList<Pass> Plan(IReadOnlyList<ProcessingStep> steps)
    {
        var passes = new List<Pass>();
        List<PointStep>? points = null;
        foreach (var step in steps)
        {
            if (step is PointStep point)
            {
                (points ??= []).Add(point);
                continue;
            }

            if (points is not null)
            {
                passes.Add(Fuse(points));
                points = null;
            }

            passes.Add(step switch
            {
                ConvertStep convert => new ConvertPass(convert.Format),
                ResizeStep resize => new ResizePass(resize.Options),
                _ => step.CreatePass() ?? throw new NotSupportedException($"No pass runs {step.GetType().Name}."),
            });
        }

        if (points is not null)
        {
            passes.Add(Fuse(points));
        }

        return passes;
    }

    /// <summary>A run of point steps as one pass; a lone row function may bring a faster pass of its own.</summary>
    private static Pass Fuse(List<PointStep> points) =>
        points is [RowFunctionStep { Standalone: { } standalone }] ? standalone() : new PointPass(points);

    /// <summary>
    /// Run the steps on every frame of <paramref name="image"/>. When <paramref name="inPlace"/>
    /// is false the image's buffers belong to someone else: they are read, never written or
    /// disposed, and every frame ends with a buffer of its own.
    /// </summary>
    public static void Run(Image image, IReadOnlyList<ProcessingStep> steps, bool inPlace)
    {
        var passes = Plan(steps);
        var context = new PassContext(image.Configuration);
        foreach (var frame in image.Frames)
        {
            var current = frame.Pixels;
            var owned = inPlace;
            foreach (var pass in passes)
            {
                var next = pass.Run(context, current, owned);
                if (!ReferenceEquals(next, current))
                {
                    if (owned)
                    {
                        current.Dispose();
                    }

                    current = next;
                    owned = true;
                }
            }

            if (!owned)
            {
                current = current.Clone(image.Configuration.Allocator);
            }

            frame.Pixels = current;
        }
    }
}

/// <summary>What a pass needs from its surroundings.</summary>
internal sealed class PassContext(ImagingConfiguration configuration)
{
    public ImagingConfiguration Configuration { get; } = configuration;

    public PixelBuffer Allocate(int width, int height, PixelFormat format) =>
        PixelBuffer.Allocate(Configuration.Allocator, width, height, format, clear: false, Configuration.PreferContiguousBuffers);

    /// <summary>
    /// Run <paramref name="body"/> over bands of rows, in parallel when the work is large enough
    /// to pay for it.
    /// </summary>
    public void ForBands(int height, long workPerRow, Action<int, int> body)
    {
        var threads = Configuration.MaxDegreeOfParallelism;
        if (threads <= 1 || height < 2 || workPerRow * height < 128 * 1024)
        {
            body(0, height);
            return;
        }

        // A few bands per thread balances uneven cores without making bands tiny.
        var bands = Math.Min(height, threads * 4);
        var rowsPerBand = (height + bands - 1) / bands;
        bands = (height + rowsPerBand - 1) / rowsPerBand;
        Parallel.For(0, bands, new ParallelOptions { MaxDegreeOfParallelism = threads }, band =>
        {
            var start = band * rowsPerBand;
            body(start, Math.Min(height, start + rowsPerBand));
        });
    }
}

/// <summary>One traversal of a frame.</summary>
internal abstract class Pass
{
    /// <summary>
    /// Run on <paramref name="source"/>. May return <paramref name="source"/> itself when it worked
    /// in place, which it may only do when <paramref name="mayModify"/>.
    /// </summary>
    public abstract PixelBuffer Run(PassContext context, PixelBuffer source, bool mayModify);
}

internal sealed class ConvertPass(PixelFormat format) : Pass
{
    public override PixelBuffer Run(PassContext context, PixelBuffer source, bool mayModify)
    {
        if (source.Format == format)
        {
            return source;
        }

        var destination = context.Allocate(source.Width, source.Height, format);
        var convert = Conversion.PixelConverter.Resolve(source.Format, format);
        context.ForBands(source.Height, source.RowBytes, (from, to) =>
        {
            for (var y = from; y < to; y++)
            {
                convert(source.GetRow(y), destination.GetRow(y), source.Width);
            }
        });
        return destination;
    }
}
