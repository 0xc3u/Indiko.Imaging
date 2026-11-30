using System.Buffers.Binary;
using Indiko.Imaging.Formats.Bmp;
using Indiko.Imaging.Formats.Png;
using Indiko.Imaging.Processing;

namespace Indiko.Imaging.Formats.Icon;

/// <summary>One image of an icon or cursor file.</summary>
public sealed class IconEntry
{
    internal IconEntry(Image image, int bitsPerPixel, bool isPng, Point hotspot)
    {
        Image = image;
        BitsPerPixel = bitsPerPixel;
        IsPng = isPng;
        Hotspot = hotspot;
    }

    /// <summary>The pixels, as <see cref="PixelFormat.Rgba8"/>. Owned by the <see cref="IconFile"/>.</summary>
    public Image Image { get; }

    /// <summary>Width in pixels.</summary>
    public int Width => Image.Width;

    /// <summary>Height in pixels.</summary>
    public int Height => Image.Height;

    /// <summary>Bits per pixel as stored.</summary>
    public int BitsPerPixel { get; }

    /// <summary>Whether the entry is stored as PNG rather than as a bitmap with an AND mask.</summary>
    public bool IsPng { get; }

    /// <summary>For a cursor, the point that is the pointer's position; (0, 0) for an icon.</summary>
    public Point Hotspot { get; }
}

/// <summary>
/// Every image of a Windows icon (ICO) or cursor (CUR) file. <see cref="Image.Load(byte[], LoadOptions?)"/>
/// returns only the largest; this reads them all, since they differ in size.
/// </summary>
public sealed class IconFile : IDisposable
{
    private IconFile(bool isCursor, IReadOnlyList<IconEntry> entries)
    {
        IsCursor = isCursor;
        Entries = entries;
    }

    /// <summary>Whether the file is a cursor.</summary>
    public bool IsCursor { get; }

    /// <summary>The images in the order of the file's directory.</summary>
    public IReadOnlyList<IconEntry> Entries { get; }

    /// <summary>Read an icon or cursor file held in memory.</summary>
    /// <exception cref="InvalidImageContentException">The content is not a valid icon or cursor.</exception>
    public static IconFile Load(ReadOnlyMemory<byte> data, LoadOptions? options = null)
    {
        options ??= LoadOptions.Default;
        var directory = IconDirectory.Read(data.Span, options.Integrity);
        var entries = new List<IconEntry>(directory.Entries.Count);

        // Every entry is decoded and kept, so they share one limit.
        var budget = new PixelBudget(options);
        try
        {
            foreach (var entry in directory.Entries)
            {
                var image = IconDirectory.DecodeEntry(data, entry, budget.Remaining);
                budget.Add(image.Width, image.Height);
                entries.Add(new IconEntry(image, entry.BitsPerPixel, entry.IsPng, entry.Hotspot));
            }
        }
        catch
        {
            foreach (var entry in entries)
            {
                entry.Image.Dispose();
            }

            throw;
        }

        return new IconFile(directory.IsCursor, entries);
    }

    /// <summary>Read an icon or cursor file held in a byte array.</summary>
    public static IconFile Load(byte[] data, LoadOptions? options = null) => Load(data.AsMemory(), options);

    /// <summary>Read an icon or cursor file from a stream, from its current position.</summary>
    public static IconFile Load(Stream stream, LoadOptions? options = null)
    {
        options ??= LoadOptions.Default;
        using var source = ImageSource.FromStream(stream, options.Configuration);
        return Load(source.GetAllMemory(), options);
    }

    /// <summary>Read an icon or cursor file.</summary>
    public static IconFile Load(string path, LoadOptions? options = null) => Load(File.ReadAllBytes(path), options);

    /// <inheritdoc/>
    public void Dispose()
    {
        foreach (var entry in Entries)
        {
            entry.Image.Dispose();
        }
    }
}

/// <summary>An entry of an icon directory, with the size and depth its data states.</summary>
internal readonly record struct IconDirectoryEntry(int Width, int Height, int BitsPerPixel, int Offset, int Length, bool IsPng, Point Hotspot);

/// <summary>
/// The ICONDIR / ICONDIRENTRY structure of icons and cursors, as Microsoft documents it.
/// </summary>
internal sealed class IconDirectory
{
    private static ReadOnlySpan<byte> PngSignature => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    private IconDirectory(bool isCursor, List<IconDirectoryEntry> entries)
    {
        IsCursor = isCursor;
        Entries = entries;
    }

    public bool IsCursor { get; }

    public List<IconDirectoryEntry> Entries { get; }

    /// <summary>The largest entry; between entries of equal area, the deepest; between equals, the first.</summary>
    public IconDirectoryEntry Largest
    {
        get
        {
            var best = Entries[0];
            foreach (var e in Entries)
            {
                var area = (long)e.Width * e.Height;
                var bestArea = (long)best.Width * best.Height;
                if (area > bestArea || (area == bestArea && e.BitsPerPixel > best.BitsPerPixel))
                {
                    best = e;
                }
            }

            return best;
        }
    }

    /// <summary>Read the directory. Entries whose data lies outside the file are dropped unless integrity is strict.</summary>
    public static IconDirectory Read(ReadOnlySpan<byte> data, DecodeIntegrity integrity)
    {
        if (data.Length < 6 || BinaryPrimitives.ReadUInt16LittleEndian(data) != 0 || BinaryPrimitives.ReadUInt16LittleEndian(data[2..]) is not (1 or 2))
        {
            throw new InvalidImageContentException("An icon starts with a reserved zero and type 1 or 2.");
        }

        var cursor = data[2] == 2;
        int count = BinaryPrimitives.ReadUInt16LittleEndian(data[4..]);
        var entries = new List<IconDirectoryEntry>(count);
        for (var i = 0; i < count; i++)
        {
            var at = 6 + (i * 16);
            if (at + 16 > data.Length)
            {
                if (integrity == DecodeIntegrity.Strict)
                {
                    throw new InvalidImageContentException("The icon directory is truncated.");
                }

                break;
            }

            var d = data.Slice(at, 16);
            var length = BinaryPrimitives.ReadUInt32LittleEndian(d[8..]);
            var offset = BinaryPrimitives.ReadUInt32LittleEndian(d[12..]);
            if (offset >= data.Length || length == 0)
            {
                if (integrity == DecodeIntegrity.Strict)
                {
                    throw new InvalidImageContentException($"Icon entry {i} lies outside the file.");
                }

                continue;
            }

            if (offset + (ulong)length > (ulong)data.Length)
            {
                // A truncated entry is an error only when integrity is strict; its pixels decide the rest.
                if (integrity == DecodeIntegrity.Strict)
                {
                    throw new InvalidImageContentException($"Icon entry {i} runs past the end of the file.");
                }

                length = (uint)(data.Length - (int)offset);
            }

            var body = data.Slice((int)offset, (int)length);
            var hotspot = cursor ? new Point(BinaryPrimitives.ReadUInt16LittleEndian(d[4..]), BinaryPrimitives.ReadUInt16LittleEndian(d[6..])) : default;
            if (body.StartsWith(PngSignature))
            {
                if (body.Length < 26)
                {
                    continue;
                }

                var colorType = body[25];
                var channels = colorType switch { 2 => 3, 4 => 2, 6 => 4, _ => 1 };
                entries.Add(new IconDirectoryEntry(
                    (int)BinaryPrimitives.ReadUInt32BigEndian(body[16..]),
                    (int)BinaryPrimitives.ReadUInt32BigEndian(body[20..]),
                    body[24] * channels,
                    (int)offset,
                    (int)length,
                    IsPng: true,
                    hotspot));
            }
            else
            {
                DibHeader header;
                try
                {
                    header = DibHeader.Parse(body, 0);
                }
                catch (InvalidImageContentException) when (integrity != DecodeIntegrity.Strict)
                {
                    continue;
                }

                // The bitmap's height counts the XOR image and the AND mask.
                entries.Add(new IconDirectoryEntry(header.Width, Math.Max(1, header.Height / 2), header.BitsPerPixel, (int)offset, (int)length, IsPng: false, hotspot));
            }
        }

        if (entries.Count == 0)
        {
            throw new InvalidImageContentException("The icon holds no readable image.");
        }

        return new IconDirectory(cursor, entries);
    }

    /// <summary>Decode one entry to <see cref="PixelFormat.Rgba8"/>.</summary>
    public static Image DecodeEntry(ReadOnlyMemory<byte> data, IconDirectoryEntry entry, LoadOptions options)
    {
        var body = data.Slice(entry.Offset, entry.Length);
        if (entry.IsPng)
        {
            var png = PngDecoder.Decode(body, options with { MaxFrames = 1 }, ImageFormats.Png);
            if (png.Format == PixelFormat.Rgba8 && png.Frames.Count == 1)
            {
                return png;
            }

            using (png)
            {
                var rgba = png.ConvertTo(PixelFormat.Rgba8);
                while (rgba.Frames.Count > 1)
                {
                    rgba.Frames.RemoveAt(rgba.Frames.Count - 1);
                }

                return rgba;
            }
        }

        var header = DibHeader.Parse(body.Span, 0);
        header.Height = Math.Max(1, header.Height / 2);
        var pixels = DibDecoder.DecodePixels(body, 0, header, 0, options, BmpSkippedPixels.Transparent, icon: true, out var pixelOffset);
        try
        {
            var maskOffset = pixelOffset + (header.Stride * header.Height);
            DibDecoder.ApplyAndMask(body.Span, (int)Math.Min(maskOffset, body.Length), header, pixels, options.Integrity);
        }
        catch
        {
            pixels.Dispose();
            throw;
        }

        var metadata = new ImageMetadata();
        return new Image(options.Configuration, [new ImageFrame(pixels)], metadata);
    }

    /// <summary>The largest image of an icon or cursor, as <see cref="Image.Load(byte[], LoadOptions?)"/> returns it.</summary>
    public static Image DecodeLargest(ReadOnlyMemory<byte> data, LoadOptions options)
    {
        var directory = Read(data.Span, options.Integrity);
        var image = DecodeEntry(data, directory.Largest, options);
        var icon = new IconMetadata { IsCursor = directory.IsCursor };
        foreach (var entry in directory.Entries)
        {
            icon.Entries.Add(new IconEntryInfo(entry.Width, entry.Height, entry.BitsPerPixel, entry.IsPng, entry.Hotspot));
        }

        image.Metadata.SetFormatMetadata(icon);
        return image;
    }
}
