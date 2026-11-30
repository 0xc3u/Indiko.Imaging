using System.Buffers;
using System.Runtime.InteropServices;
using Indiko.Imaging.Formats.Webp.Lossless;
using Indiko.Imaging.Formats.Webp.Lossy;
using Indiko.Imaging.Memory;

namespace Indiko.Imaging.Formats.Webp;

/// <summary>What an animation's canvas shows where no frame has drawn, and where a frame was disposed of.</summary>
public enum WebpBackground
{
    /// <summary>Transparent black. The format leaves the choice to the reader, and most show transparency.</summary>
    Transparent,

    /// <summary>The background colour the file's animation header states.</summary>
    AnimationColor,
}

/// <summary>
/// Decodes WebP files with options beyond <see cref="LoadOptions"/>. <see cref="Image.Load(byte[], LoadOptions?)"/>
/// decodes WebP as <see cref="Default"/> does.
/// </summary>
/// <remarks>
/// Lossy images without alpha decode to <see cref="PixelFormat.Rgb8"/>; lossy images with an alpha
/// chunk to <see cref="PixelFormat.Rgba8"/>. Lossless images decode to <see cref="PixelFormat.Rgba8"/>
/// when the file says they use alpha and to <see cref="PixelFormat.Rgb8"/> otherwise. Animations
/// decode to <see cref="PixelFormat.Rgba8"/>, one full canvas per frame, composed as the format
/// prescribes: the previous frame's disposal applied, then the frame alpha-blended or copied onto
/// the canvas. Each frame's <see cref="FrameMetadata"/> records its duration, blending, disposal
/// and the rectangle the file stored.
/// </remarks>
public sealed class WebpDecoder
{
    /// <summary>The decoder <see cref="Image.Load(byte[], LoadOptions?)"/> uses.</summary>
    public static WebpDecoder Default { get; } = new();

    /// <summary>What the canvas of an animation starts as and is disposed to. Default: transparent.</summary>
    public WebpBackground Background { get; init; } = WebpBackground.Transparent;

    /// <summary>Decode a WebP file held in memory.</summary>
    /// <exception cref="InvalidImageContentException">The content is not a valid WebP file.</exception>
    public Image Decode(ReadOnlyMemory<byte> data, LoadOptions? options = null)
    {
        var image = DecodeCore(data, options ?? LoadOptions.Default, Background);
        image.Metadata.SourceFormat ??= ImageFormats.Webp;
        return image;
    }

    /// <summary>Decode a WebP file from a stream, from its current position.</summary>
    /// <exception cref="InvalidImageContentException">The content is not a valid WebP file.</exception>
    public Image Decode(Stream stream, LoadOptions? options = null)
    {
        options ??= LoadOptions.Default;
        using var source = ImageSource.FromStream(stream, options.Configuration);
        return Decode(source.GetAllMemory(), options);
    }

    internal static Image DecodeCore(ReadOnlyMemory<byte> data, LoadOptions options, WebpBackground background)
    {
        byte[] bytes;
        int baseOffset;
        if (MemoryMarshal.TryGetArray(data, out var segment) && segment.Array is not null)
        {
            bytes = segment.Array;
            baseOffset = segment.Offset;
        }
        else
        {
            bytes = data.ToArray();
            baseOffset = 0;
        }

        var file = bytes.AsSpan(baseOffset, data.Length);
        var container = WebpContainer.Parse(file, options);
        var metadata = new ImageMetadata
        {
            Icc = container.Icc,
            Exif = container.Exif,
            Xmp = container.Xmp,
        };

        if (container.Animated)
        {
            metadata.LoopCount = container.LoopCount;
            metadata.BackgroundColor = ToRgba(container.Background);
            return DecodeAnimation(bytes, baseOffset, container, options, background, metadata);
        }

        var frame = container.Frames[0];
        var alpha = frame.Lossless ? container.AlphaFlag : frame.AlphaOffset >= 0;
        var pixels = DecodeFrame(bytes, baseOffset, frame, alpha ? PixelFormat.Rgba8 : PixelFormat.Rgb8, options, Math.Max(1, options.Configuration.MaxDegreeOfParallelism));
        return new Image(options.Configuration, [new ImageFrame(pixels)], metadata);
    }

    /// <summary>Decode one frame's bitstream (and alpha) into a buffer of its own size.</summary>
    private static PixelBuffer DecodeFrame(byte[] bytes, int baseOffset, WebpFrameInfo frame, PixelFormat format, LoadOptions options, int threads)
    {
        var configuration = options.Configuration;

        // A still's one frame, or an animation frame's temporary: each held to the limit on its own.
        var pixels = PixelBudget.AllocateSingle(options, frame.Width, frame.Height, format, clear: false);
        try
        {
            if (frame.Lossless)
            {
                DecodeLossless(bytes.AsSpan(baseOffset + frame.BitstreamOffset, frame.BitstreamLength), frame, pixels, configuration);
            }
            else
            {
                byte[]? alpha = null;
                if (frame.AlphaOffset >= 0 && format == PixelFormat.Rgba8)
                {
                    alpha = WebpAlpha.Decode(bytes.AsSpan(baseOffset + frame.AlphaOffset, frame.AlphaLength), frame.Width, frame.Height, options);
                }

                Vp8Decoder.Decode(bytes, baseOffset + frame.BitstreamOffset, frame.BitstreamLength, pixels, alpha, options.Integrity, threads);
            }

            return pixels;
        }
        catch
        {
            pixels.Dispose();
            throw;
        }
    }

    private static void DecodeLossless(ReadOnlySpan<byte> bitstream, WebpFrameInfo frame, PixelBuffer pixels, ImagingConfiguration configuration)
    {
        var count = frame.Width * frame.Height;
        var argb = ArrayPool<uint>.Shared.Rent(count);
        try
        {
            Vp8LDecoder.Decode(bitstream, frame.Width, frame.Height, headerless: false, argb.AsSpan(0, count), configuration);

            // 0xAARRGGBB in memory on a little-endian machine is B, G, R, A.
            if (!BitConverter.IsLittleEndian)
            {
                for (var i = 0; i < count; i++)
                {
                    argb[i] = System.Buffers.Binary.BinaryPrimitives.ReverseEndianness(argb[i]);
                }
            }

            var rowBytes = frame.Width * 4;
            var width = frame.Width;
            void ConvertRows(int from, int to)
            {
                var all = MemoryMarshal.AsBytes(argb.AsSpan(0, count));
                for (var y = from; y < to; y++)
                {
                    Conversion.PixelConverter.Convert(ExchangeFormat.Bgra8, all.Slice(y * rowBytes, rowBytes), pixels.Format, pixels.GetRow(y), width);
                }
            }

            var bands = Math.Min(configuration.MaxDegreeOfParallelism, count / (512 * 1024));
            if (bands > 1)
            {
                var per = (frame.Height + bands - 1) / bands;
                Parallel.For(0, bands, new ParallelOptions { MaxDegreeOfParallelism = bands }, b => ConvertRows(b * per, Math.Min(frame.Height, (b + 1) * per)));
            }
            else
            {
                ConvertRows(0, frame.Height);
            }
        }
        finally
        {
            ArrayPool<uint>.Shared.Return(argb);
        }
    }

    private static Rgba8 ToRgba(uint bgra) => new((byte)(bgra >> 16), (byte)(bgra >> 8), (byte)bgra, (byte)(bgra >> 24));

    // ---------------------------------------------------------------------------------------------
    // Animation

    /// <summary>Frames decoded ahead in parallel at most this many bytes at a time.</summary>
    private const long BatchBytes = 64L * 1024 * 1024;

    private static Image DecodeAnimation(byte[] bytes, int baseOffset, WebpContainer container, LoadOptions options, WebpBackground background, ImageMetadata metadata)
    {
        var configuration = options.Configuration;
        var width = container.CanvasWidth;
        var height = container.CanvasHeight;
        var frames = container.Frames;
        var threads = Math.Max(1, configuration.MaxDegreeOfParallelism);
        var fill = background == WebpBackground.AnimationColor ? ToRgba(container.Background) : default;
        var outputs = new List<ImageFrame>(frames.Count);
        var budget = new PixelBudget(options);
        PixelBuffer? previous = null;
        WebpFrameInfo? previousInfo = null;
        try
        {
            for (var batchStart = 0; batchStart < frames.Count;)
            {
                var batchEnd = batchStart;
                long batchBytes = 0;
                while (batchEnd < frames.Count && batchEnd - batchStart < threads * 2
                    && (batchEnd == batchStart || batchBytes + 4L * frames[batchEnd].Width * frames[batchEnd].Height <= BatchBytes))
                {
                    batchBytes += 4L * frames[batchEnd].Width * frames[batchEnd].Height;
                    batchEnd++;
                }

                var count = batchEnd - batchStart;
                var decoded = new PixelBuffer[count];
                try
                {
                    var first = batchStart;
                    if (count > 1 && threads > 1)
                    {
                        try
                        {
                            Parallel.For(0, count, new ParallelOptions { MaxDegreeOfParallelism = threads }, i =>
                                decoded[i] = DecodeFrame(bytes, baseOffset, frames[first + i], PixelFormat.Rgba8, options, 1));
                        }
                        catch (AggregateException e) when (e.InnerExceptions.Count > 0)
                        {
                            // Report the first damaged frame as itself, as a sequential decode would.
                            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e.InnerExceptions[0]).Throw();
                        }
                    }
                    else
                    {
                        for (var i = 0; i < count; i++)
                        {
                            decoded[i] = DecodeFrame(bytes, baseOffset, frames[first + i], PixelFormat.Rgba8, options, threads);
                        }
                    }

                    for (var i = 0; i < count; i++)
                    {
                        var info = frames[batchStart + i];
                        var canvas = budget.Allocate(width, height, PixelFormat.Rgba8, clear: false);
                        var covers = !info.Blend && info.X == 0 && info.Y == 0 && info.Width >= width && info.Height >= height;
                        if (covers)
                        {
                            // The frame replaces every pixel: nothing earlier shows through.
                        }
                        else if (previous is null)
                        {
                            FillRect(canvas, 0, 0, width, height, fill);
                        }
                        else
                        {
                            for (var y = 0; y < height; y++)
                            {
                                previous.GetRow(y).CopyTo(canvas.GetRow(y));
                            }

                            if (previousInfo!.DisposeToBackground)
                            {
                                FillRect(canvas, previousInfo.X, previousInfo.Y, previousInfo.Width, previousInfo.Height, fill);
                            }
                        }

                        Draw(canvas, decoded[i], info);
                        var frameMetadata = new FrameMetadata
                        {
                            Duration = TimeSpan.FromMilliseconds(info.Duration),
                            BlendMode = info.Blend ? FrameBlendMode.Over : FrameBlendMode.Source,
                            Disposal = info.DisposeToBackground ? FrameDisposal.Background : FrameDisposal.None,
                            EncodedBounds = new Rectangle(info.X, info.Y, info.Width, info.Height),
                        };

                        outputs.Add(new ImageFrame(canvas, frameMetadata));
                        previous = canvas;
                        previousInfo = info;
                    }
                }
                finally
                {
                    foreach (var buffer in decoded)
                    {
                        buffer?.Dispose();
                    }
                }

                batchStart = batchEnd;
            }
        }
        catch
        {
            foreach (var frame in outputs)
            {
                frame.Dispose();
            }

            throw;
        }

        return new Image(configuration, outputs, metadata);
    }

    private static void FillRect(PixelBuffer canvas, int x, int y, int width, int height, Rgba8 color)
    {
        var x1 = Math.Min(canvas.Width, x + width);
        var y1 = Math.Min(canvas.Height, y + height);
        if (x >= x1)
        {
            return;
        }

        for (var row = y; row < y1; row++)
        {
            canvas.GetRow<Rgba8>(row)[x..x1].Fill(color);
        }
    }

    /// <summary>Put a decoded frame on the canvas: alpha-blended (RFC 9649 section 2.7.1.1) or copied.</summary>
    internal static void Draw(PixelBuffer canvas, PixelBuffer frame, WebpFrameInfo info)
    {
        var x1 = Math.Min(canvas.Width, info.X + info.Width);
        var y1 = Math.Min(canvas.Height, info.Y + info.Height);
        var count = x1 - info.X;
        if (count <= 0)
        {
            return;
        }

        for (var y = info.Y; y < y1; y++)
        {
            var source = frame.GetRow<Rgba8>(y - info.Y)[..count];
            var destination = canvas.GetRow<Rgba8>(y).Slice(info.X, count);
            if (!info.Blend)
            {
                source.CopyTo(destination);
                continue;
            }

            Blend(source, destination);
        }
    }

    /// <summary>Non-premultiplied "source over": the formula of RFC 9649, rounded to nearest.</summary>
    internal static void Blend(ReadOnlySpan<Rgba8> source, Span<Rgba8> destination)
    {
        for (var x = 0; x < source.Length; x++)
        {
            var s = source[x];
            if (s.A == 255)
            {
                destination[x] = s;
                continue;
            }

            if (s.A == 0)
            {
                continue;
            }

            var d = destination[x];
            var dstWeight = d.A * (255 - s.A);           // dst.A * (1 - src.A) in 255² units
            var total = s.A * 255 + dstWeight;            // blend.A in 255² units
            var half = total >> 1;
            destination[x] = new Rgba8(
                (byte)((s.R * s.A * 255 + d.R * dstWeight + half) / total),
                (byte)((s.G * s.A * 255 + d.G * dstWeight + half) / total),
                (byte)((s.B * s.A * 255 + d.B * dstWeight + half) / total),
                (byte)((total + 127) / 255));
        }
    }
}
