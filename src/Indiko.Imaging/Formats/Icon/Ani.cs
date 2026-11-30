using System.Buffers.Binary;
using Indiko.Imaging.Memory;
using Indiko.Imaging.Processing;
using Indiko.Imaging.Processing.Quantization;

namespace Indiko.Imaging.Formats.Icon;

/// <summary>
/// The structure of a Windows animated cursor: a RIFF "ACON" form with an "anih" header,
/// optional "rate" and "seq " chunks, and a "LIST" of type "fram" holding one "icon" chunk per
/// frame, each a complete icon or cursor file.
/// </summary>
internal sealed class AniStructure
{
    private const uint IconFlag = 1;

    public int Frames { get; private set; }

    public int Steps { get; private set; }

    public int DisplayRate { get; private set; }

    public uint Flags { get; private set; }

    public uint[]? Rates { get; private set; }

    public uint[]? Sequence { get; private set; }

    public List<ReadOnlyMemory<byte>> Icons { get; } = [];

    /// <summary>The frame index of every step, in play order.</summary>
    public int[] StepFrames()
    {
        // The header's count is only a claim: a step is a sequence entry, or without a sequence a
        // frame, so there are never more steps than those.
        var available = Sequence?.Length ?? Icons.Count;
        var steps = Steps > 0 ? Math.Min(Steps, available) : Icons.Count;
        var result = new int[steps];
        for (var i = 0; i < steps; i++)
        {
            result[i] = Sequence is not null && i < Sequence.Length ? (int)Sequence[i] : i;
        }

        return result;
    }

    /// <summary>How long a step shows, in jiffies of 1/60 s.</summary>
    public uint Jiffies(int step) => Rates is not null && step < Rates.Length ? Rates[step] : (uint)DisplayRate;

    public static AniStructure Read(ReadOnlyMemory<byte> data, DecodeIntegrity integrity)
    {
        var span = data.Span;
        if (span.Length < 12 || !span.StartsWith("RIFF"u8) || !span[8..12].SequenceEqual("ACON"u8))
        {
            throw new InvalidImageContentException("An animated cursor is a RIFF \"ACON\" form.");
        }

        var ani = new AniStructure();
        var end = (int)Math.Min(span.Length, 8L + BinaryPrimitives.ReadUInt32LittleEndian(span[4..]));
        var seenHeader = false;
        ani.Walk(data, 12, end, integrity, ref seenHeader, inFrameList: false);
        if (!seenHeader)
        {
            throw new InvalidImageContentException("The animated cursor has no \"anih\" header.");
        }

        if ((ani.Flags & IconFlag) == 0 && ani.Icons.Count == 0)
        {
            throw new ImageFormatNotSupportedException("Animated cursors with raw bitmap frames are not supported.");
        }

        if (ani.Icons.Count == 0)
        {
            throw new InvalidImageContentException("The animated cursor holds no frames.");
        }

        return ani;
    }

    private void Walk(ReadOnlyMemory<byte> data, int position, int end, DecodeIntegrity integrity, ref bool seenHeader, bool inFrameList)
    {
        var span = data.Span;
        while (position + 8 <= end)
        {
            var id = span.Slice(position, 4);
            var size = BinaryPrimitives.ReadUInt32LittleEndian(span[(position + 4)..]);
            var body = position + 8;
            if (body + (long)size > end)
            {
                if (integrity == DecodeIntegrity.Strict)
                {
                    throw new InvalidImageContentException($"The RIFF chunk at offset {position} runs past the end.");
                }

                size = (uint)(end - body);
            }

            var chunk = data.Slice(body, (int)size);
            if (id.SequenceEqual("anih"u8) && size >= 36)
            {
                var h = chunk.Span;
                Frames = (int)Math.Min(int.MaxValue, BinaryPrimitives.ReadUInt32LittleEndian(h[4..]));
                Steps = (int)Math.Min(int.MaxValue, BinaryPrimitives.ReadUInt32LittleEndian(h[8..]));
                DisplayRate = (int)Math.Min(int.MaxValue, BinaryPrimitives.ReadUInt32LittleEndian(h[28..]));
                Flags = BinaryPrimitives.ReadUInt32LittleEndian(h[32..]);
                seenHeader = true;
            }
            else if (id.SequenceEqual("rate"u8))
            {
                Rates = ReadWords(chunk.Span);
            }
            else if (id.SequenceEqual("seq "u8))
            {
                Sequence = ReadWords(chunk.Span);
            }
            else if (!inFrameList && id.SequenceEqual("LIST"u8) && size >= 4 && chunk.Span[..4].SequenceEqual("fram"u8))
            {
                Walk(data, body + 4, body + (int)size, integrity, ref seenHeader, inFrameList: true);
            }
            else if (inFrameList && id.SequenceEqual("icon"u8))
            {
                Icons.Add(chunk);
            }

            position = body + (int)size + (int)(size & 1);
        }
    }

    private static uint[] ReadWords(ReadOnlySpan<byte> chunk)
    {
        var words = new uint[chunk.Length / 4];
        for (var i = 0; i < words.Length; i++)
        {
            words[i] = BinaryPrimitives.ReadUInt32LittleEndian(chunk[(i * 4)..]);
        }

        return words;
    }
}

/// <summary>Decodes animated cursors.</summary>
internal static class AniDecoder
{
    /// <summary>
    /// The steps in play order, each the largest image of its frame's icon, with its duration.
    /// Frames of another size than the first step's are placed at the top-left corner of a
    /// transparent canvas of that size.
    /// </summary>
    public static Image Decode(ReadOnlyMemory<byte> data, LoadOptions options)
    {
        var ani = AniStructure.Read(data, options.Integrity);
        var steps = ani.StepFrames();
        var count = Math.Max(1, Math.Min(steps.Length, options.MaxFrames));
        var decoded = new Dictionary<int, Image>();
        var frames = new List<ImageFrame>(count);
        var budget = new PixelBudget(options);
        try
        {
            int width = 0, height = 0;
            for (var s = 0; s < count; s++)
            {
                var index = steps[s];
                if ((uint)index >= (uint)ani.Icons.Count)
                {
                    throw new InvalidImageContentException($"Step {s} names frame {index}; the cursor has {ani.Icons.Count}.");
                }

                if (!decoded.TryGetValue(index, out var icon))
                {
                    icon = IconDirectory.DecodeLargest(ani.Icons[index], budget.Remaining);
                    decoded[index] = icon;
                    budget.Add(icon.Width, icon.Height);
                }

                if (s == 0)
                {
                    (width, height) = (icon.Width, icon.Height);
                }

                var pixels = Place(icon.Frames.Root.Pixels, width, height, budget);
                var duration = TimeSpan.FromTicks(ani.Jiffies(s) * TimeSpan.TicksPerSecond / 60);
                frames.Add(new ImageFrame(pixels, new FrameMetadata { Duration = duration }));
            }
        }
        catch
        {
            foreach (var frame in frames)
            {
                frame.Dispose();
            }

            throw;
        }
        finally
        {
            foreach (var image in decoded.Values)
            {
                image.Dispose();
            }
        }

        return new Image(options.Configuration, frames);
    }

    private static PixelBuffer Place(PixelBuffer source, int width, int height, PixelBudget budget)
    {
        var same = source.Width == width && source.Height == height;
        var target = budget.Allocate(width, height, PixelFormat.Rgba8, clear: !same);
        var rows = Math.Min(height, source.Height);
        var bytes = Math.Min(width, source.Width) * 4;
        for (var y = 0; y < rows; y++)
        {
            source.GetRow(y)[..bytes].CopyTo(target.GetRow(y));
        }

        return target;
    }

    /// <summary>Size and step count without decoding pixels.</summary>
    public static ImageInfo Identify(ReadOnlyMemory<byte> data, ImageFormat format, LoadOptions options)
    {
        var ani = AniStructure.Read(data, options.Integrity);
        var steps = ani.StepFrames();
        var first = steps.Length > 0 && (uint)steps[0] < (uint)ani.Icons.Count ? steps[0] : 0;
        var icon = ani.Icons[first];
        var largest = IconDirectory.Read(icon.Span, options.Integrity).Largest;
        return new ImageInfo
        {
            Format = format,
            Width = largest.Width,
            Height = largest.Height,
            PixelFormat = PixelFormat.Rgba8,
            BitsPerPixel = largest.BitsPerPixel,
            FrameCount = Math.Max(1, steps.Length),
        };
    }
}

/// <summary>
/// Writes Windows animated cursors (RIFF "ACON"). Every frame of the image becomes one cursor
/// (or icon) of one image; frame durations become the display rate, in jiffies of 1/60 s, and a
/// "rate" chunk when they differ.
/// </summary>
public sealed class AniEncoder : ImageEncoder
{
    /// <inheritdoc/>
    public override ImageFormat Format => ImageFormats.Ani;

    /// <summary>Write the frames as cursors with <see cref="Hotspot"/> rather than as icons.</summary>
    public bool Cursor { get; init; } = true;

    /// <summary>The pointer's position within every frame.</summary>
    public Point Hotspot { get; init; }

    /// <summary>How each frame is stored. Bitmaps are what animated cursors use by convention.</summary>
    public IconCompression Compression { get; init; } = IconCompression.Bitmap;

    /// <summary>Bits per pixel of frames stored as bitmaps: 1, 4, 8, 24 or 32.</summary>
    public int BitsPerPixel { get; init; } = 32;

    /// <summary>The quantiser for 1- to 8-bit frames.</summary>
    public ColorQuantizer? Quantizer { get; init; }

    /// <summary>How long a frame without a duration shows.</summary>
    public TimeSpan DefaultDuration { get; init; } = TimeSpan.FromSeconds(0.1);

    /// <inheritdoc/>
    protected override void EncodeCore(Image image, Stream destination)
    {
        if (image.Width > 256 || image.Height > 256)
        {
            throw new ArgumentException("Animated cursor frames are at most 256 × 256.", nameof(image));
        }

        var count = image.Frames.Count;
        var icons = new List<byte[]>(count);
        var rates = new uint[count];
        for (var f = 0; f < count; f++)
        {
            var frame = image.Frames[f];
            using var single = new Image(image.Configuration, [new ImageFrame(frame.Pixels.Clone(image.Configuration.Allocator))]);
            icons.Add(IconWriter.Build([single], null, Compression, BitsPerPixel, Quantizer, Cursor, Hotspot));
            var duration = frame.Metadata.Duration > TimeSpan.Zero ? frame.Metadata.Duration : DefaultDuration;
            rates[f] = (uint)Math.Clamp(Math.Round(duration.Ticks * 60.0 / TimeSpan.TicksPerSecond), 1, uint.MaxValue);
        }

        var uniform = rates.All(r => r == rates[0]);
        using var output = new MemoryStream();
        var word = new byte[4];

        void U32(uint value)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(word, value);
            output.Write(word);
        }

        output.Write("RIFF"u8);
        U32(0); // patched below
        output.Write("ACON"u8);

        output.Write("anih"u8);
        U32(36);
        U32(36);
        U32((uint)count); // frames
        U32((uint)count); // steps
        U32(0); // width, height, bits and planes are for raw frames; icons carry their own
        U32(0);
        U32(0);
        U32(0);
        U32(rates[0]);
        U32(1); // AF_ICON

        if (!uniform)
        {
            output.Write("rate"u8);
            U32((uint)(count * 4));
            foreach (var rate in rates)
            {
                U32(rate);
            }
        }

        var listSize = 4 + icons.Sum(i => 8L + i.Length + (i.Length & 1));
        output.Write("LIST"u8);
        U32((uint)listSize);
        output.Write("fram"u8);
        foreach (var icon in icons)
        {
            output.Write("icon"u8);
            U32((uint)icon.Length);
            output.Write(icon);
            if ((icon.Length & 1) != 0)
            {
                output.WriteByte(0);
            }
        }

        var bytes = output.GetBuffer().AsSpan(0, (int)output.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes[4..], (uint)(bytes.Length - 8));
        destination.Write(bytes);
    }
}
