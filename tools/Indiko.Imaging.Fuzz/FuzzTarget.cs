using System.Buffers;
using System.Diagnostics;
using Indiko.Imaging.Formats;
using Indiko.Imaging.Formats.Icon;
using Indiko.Imaging.Formats.Jpeg;
using Indiko.Imaging.Formats.Tiff;
using Indiko.Imaging.Icc;
using Indiko.Imaging.Memory;
using Indiko.Imaging.Metadata;

namespace Indiko.Imaging.Fuzz;

/// <summary>
/// Runs one input through every entry point that reads untrusted bytes and checks the contract:
/// the input is either read, or rejected with an <see cref="ImagingException"/>. Any other
/// exception, and any step that allocates more than the budget, is a finding.
/// </summary>
/// <remarks>Shared with the test project, which replays the inputs that once failed.</remarks>
internal static class FuzzTarget
{
    /// <summary>
    /// The pixel limit every decode runs under: small, so that a decoder that ignores it shows
    /// up against the budgets below rather than as a slow run.
    /// </summary>
    public const long MaxPixels = 1L << 22;

    /// <summary>Managed bytes one step may allocate before it counts as unbounded.</summary>
    public const long ManagedBudget = 256L * 1024 * 1024;

    /// <summary>Pixel bytes that may be live at once before it counts as unbounded: the limit at 16 bytes a pixel, and twice that for a frame being composed.</summary>
    public const long PixelBudget = 2 * 16 * MaxPixels;

    /// <summary>A configuration on one thread, so that allocation can be measured per thread.</summary>
    public static ImagingConfiguration CreateConfiguration() => new()
    {
        Allocator = new BudgetAllocator(PixelBudget),
        MaxDegreeOfParallelism = 1,
    };

    private delegate void Step(byte[] data, ImagingConfiguration configuration, int seed);

    private static readonly (string Name, Step Run)[] Steps =
    [
        ("identify", (d, c, _) => Image.Identify(d, Options(c))),
        ("load-strict", (d, c, _) => Inspect(Image.Load(d, Options(c) with { Integrity = DecodeIntegrity.Strict }))),
        ("load", (d, c, _) => Inspect(Image.Load(d, Options(c)))),
        ("load-tolerant", (d, c, _) => Inspect(Image.Load(d, Options(c) with { Integrity = DecodeIntegrity.TolerateImageData }))),
        ("load-reduced", (d, c, _) => Inspect(Image.Load(d, Options(c) with { TargetSize = new Size(13, 9), ColorProfiles = ColorProfileHandling.ConvertToSrgb }))),
        ("load-stream", (d, c, s) => Inspect(Image.Load(new TrickleStream(d, s), Options(c) with { Integrity = DecodeIntegrity.TolerateImageData }))),
        ("tiff", (d, c, _) => Tiff(d, c)),
        ("icon", (d, c, _) => Icon(d, c)),
        ("jpeg-transform", (d, c, _) => Transform(d, c)),
        ("exif", (d, _, _) => ExifProfile.TryParse(d, out _)),
        ("icc", (d, _, _) => IccProfile.TryParse(d, out _)),
        ("iptc", (d, _, _) => IptcProfile.Parse(d, DecodeIntegrity.TolerateAncillary)),
    ];

    /// <summary>The names of the steps, in the order they run.</summary>
    public static IEnumerable<string> StepNames => Steps.Select(s => s.Name);

    /// <summary>
    /// Run every step. <paramref name="tokens"/> receives one token per step describing where it
    /// ended, which the fuzzer uses to tell an input that reached somewhere new.
    /// </summary>
    public static Finding? Run(byte[] data, ImagingConfiguration configuration, int seed, ICollection<string>? tokens = null)
    {
        var allocator = (BudgetAllocator)configuration.Allocator;
        foreach (var (name, run) in Steps)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            var started = DateTime.UtcNow;
            allocator.Baseline = allocator.LiveBytes;
            try
            {
                run(data, configuration, seed);
                tokens?.Add($"{name}:ok");
            }
            catch (ImagingException e)
            {
                tokens?.Add($"{name}:{e.GetType().Name}@{ThrowSite(e)}");
            }
            catch (Exception e)
            {
                return new Finding(name, e);
            }

            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            if (allocated > ManagedBudget)
            {
                return new Finding(name, new AllocationBudgetExceededException($"The step allocated {allocated:N0} managed bytes for an input of {data.Length:N0}."), Image.DetectFormat(data, configuration)?.Name ?? "?");
            }

            // Every pixel buffer a step allocates is released by the time it returns, whether
            // the decode succeeded or failed: anything else is a leak.
            if (allocator.LiveBytes != allocator.Baseline)
            {
                var stacks = allocator.GetLiveAllocations().Where(r => r.Time >= started).Select(r => $"{r.Bytes:N0} bytes allocated at\n{r.StackTrace}");
                var leak = new PixelBufferLeakException($"{allocator.LiveBytes - allocator.Baseline:N0} pixel bytes were not released.\n{string.Join("\n", stacks)}");
                return new Finding(name, leak, Image.DetectFormat(data, configuration)?.Name ?? "?");
            }
        }

        return null;
    }

    private static LoadOptions Options(ImagingConfiguration configuration) => new() { Configuration = configuration, MaxPixels = MaxPixels };

    /// <summary>Touch what a caller would touch after a successful decode.</summary>
    private static void Inspect(Image image)
    {
        using (image)
        {
            _ = image.ExifOrientation;
            _ = image.GetColorProfile();
            _ = image.Metadata.GetExifProfile();
            _ = image.Metadata.GetIptcProfile();
            _ = image.Metadata.GetIccProfile();
            _ = image.Metadata.GetXmpProfile()?.GetDocument();
            if ((long)image.Width * image.Height > 4 * 1024 * 1024)
            {
                return;
            }

            var pixels = ArrayPool<byte>.Shared.Rent(image.Width * image.Height * 4);
            try
            {
                for (var i = 0; i < image.Frames.Count; i++)
                {
                    image.CopyPixels(pixels.AsSpan(0, image.Width * image.Height * 4), ExchangeFormat.Rgba8, i);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(pixels);
            }
        }
    }

    private static void Tiff(byte[] data, ImagingConfiguration configuration)
    {
        if (Image.DetectFormat(data, configuration) != ImageFormats.Tiff)
        {
            return;
        }

        using var file = TiffFile.Open(data, Options(configuration));
        for (var i = 0; i < Math.Min(file.PageCount, 8); i++)
        {
            _ = file.GetPageKind(i);
            _ = file.GetPageInfo(i);
            Inspect(file.LoadPage(i));
        }
    }

    private static void Icon(byte[] data, ImagingConfiguration configuration)
    {
        var format = Image.DetectFormat(data, configuration);
        if (format != ImageFormats.Ico && format != ImageFormats.Cur)
        {
            return;
        }

        using var file = IconFile.Load(data, Options(configuration));
        foreach (var entry in file.Entries)
        {
            _ = entry.Image.Size;
        }
    }

    /// <summary>A lossless turn, where the frame header says it is exact; the result must decode.</summary>
    private static void Transform(byte[] data, ImagingConfiguration configuration)
    {
        if (!JpegTransform.IsExact(data, ExifOrientation.RightTop))
        {
            return;
        }

        try
        {
            Inspect(Image.Load(JpegTransform.Apply(data, ExifOrientation.RightTop, Options(configuration)), Options(configuration)));
        }
        catch (InvalidOperationException)
        {
            // Documented: the decoded frame need not be the one the first header described.
        }
    }

    /// <summary>The innermost frame of the library on the exception's stack.</summary>
    internal static string ThrowSite(Exception e)
    {
        foreach (var frame in new StackTrace(e, false).GetFrames())
        {
            if (frame.GetMethod() is { DeclaringType: { } type } method
                && type.FullName is { } full
                && full.StartsWith("Indiko.Imaging.", StringComparison.Ordinal)
                && !full.StartsWith("Indiko.Imaging.Fuzz.", StringComparison.Ordinal))
            {
                return $"{Outer(type).Name}.{method.Name}";
            }
        }

        return "?";

        static Type Outer(Type t) => t.Name.Contains('<', StringComparison.Ordinal) && t.DeclaringType is { } d ? Outer(d) : t;
    }
}

/// <summary>A broken contract: which step, and what escaped it.</summary>
internal sealed record Finding(string Step, Exception Exception, string? Site = null)
{
    /// <summary>What makes two findings the same defect: the step, the exception type and where it was thrown.</summary>
    public string Signature => $"{Step}|{Exception.GetType().Name}|{Site ?? FuzzTarget.ThrowSite(Exception)}";
}

/// <summary>A step returned with pixel buffers still allocated.</summary>
internal sealed class PixelBufferLeakException(string message) : Exception(message);

/// <summary>A step allocated more than a hostile input should be able to make it allocate.</summary>
internal sealed class AllocationBudgetExceededException(string message) : Exception(message);

/// <summary>Hands out managed blocks, and refuses any that would take the live total over the budget.</summary>
internal sealed class BudgetAllocator(long budget) : ImageAllocator
{
    /// <summary>What was live before the current step: leaks of earlier steps do not count against it.</summary>
    public long Baseline { get; set; }

    public override IMemoryOwner<byte> Allocate(int bytes, bool clear)
    {
        var live = LiveBytes - Baseline;
        if (live + bytes > budget)
        {
            throw new AllocationBudgetExceededException($"{bytes:N0} pixel bytes requested with {live:N0} live; the budget is {budget:N0}.");
        }

        return new Owner(new byte[bytes]);
    }

    private sealed class Owner(byte[] array) : IMemoryOwner<byte>
    {
        public Memory<byte> Memory => array;

        public void Dispose()
        {
        }
    }
}

/// <summary>A stream that cannot seek and returns fewer bytes than asked, as a network stream may.</summary>
internal sealed class TrickleStream(byte[] data, int seed) : Stream
{
    private readonly Random _random = new(seed);
    private int _position;

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        var n = Math.Min(Math.Min(buffer.Length, data.Length - _position), 1 + _random.Next(4096));
        data.AsSpan(_position, n).CopyTo(buffer);
        _position += n;
        return n;
    }

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
