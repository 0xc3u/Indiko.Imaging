using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Indiko.Imaging.Conversion;
using Indiko.Imaging.Memory;

namespace Indiko.Imaging.Formats.Bmp;

/// <summary>
/// Decodes the pixels of a device-independent bitmap: the body of a BMP file, and the XOR image
/// and AND mask of an icon entry. Written from Microsoft's published descriptions of the bitmap
/// headers and of run-length encoding, and the OS/2 2.x bitmap documentation.
/// </summary>
internal static class DibDecoder
{
    private const int FileHeaderSize = 14;

    /// <summary>Decode a whole BMP file.</summary>
    public static Image DecodeFile(ReadOnlyMemory<byte> data, LoadOptions options, BmpSkippedPixels skipped)
    {
        var span = data.Span;
        if (span.Length < FileHeaderSize + 12 || span[0] != (byte)'B' || span[1] != (byte)'M')
        {
            throw new InvalidImageContentException("A bitmap file starts with \"BM\".");
        }

        var header = DibHeader.Parse(span, FileHeaderSize);
        var metadata = new ImageMetadata();
        if (!options.SkipMetadata)
        {
            ReadMetadata(span, FileHeaderSize, header, metadata, options);
        }

        var declaredOffset = BinaryPrimitives.ReadUInt32LittleEndian(span[10..]);
        var bmp = new BmpMetadata
        {
            BitsPerPixel = header.BitsPerPixel,
            InfoHeaderSize = header.HeaderSize,
            IsOs2 = header.IsOs2,
            Compression = (BmpCompression)(int)header.Compression,
            TopDown = header.TopDown,
            Masks = (header.RedMask, header.GreenMask, header.BlueMask, header.AlphaMask),
        };
        if (header.Compression is DibCompression.Jpeg or DibCompression.Png)
        {
            var embedded = DecodeEmbedded(data, header, declaredOffset, metadata, options);
            embedded.Metadata.SetFormatMetadata(bmp);
            return embedded;
        }

        metadata.SetFormatMetadata(bmp);
        if (header.BitsPerPixel <= 8)
        {
            var useDeclared = declaredOffset >= FileHeaderSize + header.HeaderSize && declaredOffset < span.Length;
            var table = ReadPalette(span, FileHeaderSize, header, useDeclared ? declaredOffset : span.Length, out var count);
            var palette = new Rgba8[count];
            for (var i = 0; i < count; i++)
            {
                palette[i] = new Rgba8((byte)table[i], (byte)(table[i] >> 8), (byte)(table[i] >> 16), 255);
            }

            metadata.Palette = count > 0 ? palette : null;
        }

        var pixels = DecodePixels(data, FileHeaderSize, header, declaredOffset, options, skipped, icon: false, out _);
        return new Image(options.Configuration, [new ImageFrame(pixels)], metadata);
    }

    private static Image DecodeEmbedded(ReadOnlyMemory<byte> data, in DibHeader header, uint offset, ImageMetadata metadata, LoadOptions options)
    {
        if (offset < FileHeaderSize + header.HeaderSize || offset >= data.Length)
        {
            throw new InvalidImageContentException("The embedded image of the bitmap lies outside the file.");
        }

        var length = header.ImageSize > 0 ? Math.Min(header.ImageSize, data.Length - (int)offset) : data.Length - (int)offset;
        var image = Image.Load(data.Slice((int)offset, length), options);
        if (metadata.Icc is not null)
        {
            image.Metadata.Icc ??= metadata.Icc;
        }

        return image;
    }

    /// <summary>Resolution and, for a V5 header, an embedded ICC profile. A linked profile is not followed.</summary>
    public static void ReadMetadata(ReadOnlySpan<byte> data, int headerOffset, in DibHeader header, ImageMetadata metadata, LoadOptions options)
    {
        if (header.XPixelsPerMeter > 0 && header.YPixelsPerMeter > 0)
        {
            metadata.Resolution = new Resolution(header.XPixelsPerMeter, header.YPixelsPerMeter, ResolutionUnit.PerMeter);
        }

        if (header.ColorSpaceType != DibHeader.ProfileEmbedded || header.ProfileSize <= 0)
        {
            return;
        }

        var start = (long)headerOffset + header.ProfileOffset;
        if (header.ProfileOffset < header.HeaderSize || start + header.ProfileSize > data.Length || header.ProfileSize > options.MaxAncillaryBytes)
        {
            if (options.Integrity == DecodeIntegrity.Strict)
            {
                throw new InvalidImageContentException("The embedded colour profile of the bitmap lies outside the file.");
            }

            return;
        }

        metadata.Icc = data.Slice((int)start, header.ProfileSize).ToArray();
    }

    /// <summary>The colour table as packed RGBA (R in the low byte), 256 entries, missing ones opaque black.</summary>
    public static uint[] ReadPalette(ReadOnlySpan<byte> data, int headerOffset, in DibHeader header, long limit, out int count)
    {
        var palette = new uint[256];
        Array.Fill(palette, 0xFF000000u);
        var start = (long)headerOffset + header.PaletteStart;
        var entry = header.PaletteEntrySize;
        var end = Math.Min(limit, data.Length);
        count = (int)Math.Clamp((end - start) / entry, 0, header.DeclaredPaletteCount);
        for (var i = 0; i < count; i++)
        {
            var e = data.Slice((int)(start + (i * entry)), 3);
            palette[i] = e[2] | ((uint)e[1] << 8) | ((uint)e[0] << 16) | 0xFF000000u;
        }

        return palette;
    }

    /// <summary>
    /// Decode the pixels of the bitmap whose header is at <paramref name="headerOffset"/>.
    /// <paramref name="declaredOffset"/> is the file header's pixel offset, or 0 to take the pixels
    /// right after the colour table, as icons store them. <paramref name="pixelOffset"/> receives
    /// where the pixel data starts.
    /// </summary>
    public static PixelBuffer DecodePixels(
        ReadOnlyMemory<byte> data, int headerOffset, in DibHeader header, uint declaredOffset, LoadOptions options, BmpSkippedPixels skipped, bool icon, out int pixelOffset)
    {
        // Embedded JPEG and PNG are read by Decode before it gets here. Anything else that holds a
        // bitmap header, such as an icon, embeds PNG without one.
        if (header.Compression is DibCompression.Jpeg or DibCompression.Png)
        {
            throw new InvalidImageContentException($"A bitmap with compression {header.RawCompression} is only valid as a bitmap file.");
        }

        var span = data.Span;
        var headerEnd = (long)headerOffset + header.PaletteStart;
        var computed = headerEnd + ((long)header.DeclaredPaletteCount * header.PaletteEntrySize);
        var useDeclared = declaredOffset >= headerOffset + header.HeaderSize && declaredOffset < span.Length;
        var start = useDeclared ? declaredOffset : computed;
        if (start > span.Length)
        {
            start = span.Length;
        }

        pixelOffset = (int)start;
        var palette = header.BitsPerPixel <= 8 || header.IsIndexed
            ? ReadPalette(span, headerOffset, header, useDeclared ? declaredOffset : span.Length, out _)
            : null;

        var configuration = options.Configuration;
        var pixelData = data[pixelOffset..];
        if (header.Compression is DibCompression.Rle4 or DibCompression.Rle8 or DibCompression.Rle24)
        {
            return DibRle.Decode(pixelData.Span, header, palette, skipped, options, forceRgba: icon);
        }

        var rgba = icon || header.HasAlpha;
        var format = rgba ? PixelFormat.Rgba8 : PixelFormat.Rgb8;
        new PixelBudget(options).Claim(header.Width, header.Height, format);

        // Uncompressed data says how many rows it holds before anything is allocated.
        if (options.Integrity != DecodeIntegrity.TolerateImageData && AvailableRows(pixelData.Length, header) is var available && available < header.Height)
        {
            throw new InvalidImageContentException($"The bitmap data ends at row {available} of {header.Height}.");
        }

        var pixels = PixelBuffer.Allocate(configuration.Allocator, header.Width, header.Height, format, clear: false, configuration.PreferContiguousBuffers);
        try
        {
            var rows = new DibRowDecoder(header, palette, rgba, iconAlpha: icon);
            DecodeUncompressed(pixelData, header, pixels, rows, options);
        }
        catch
        {
            pixels.Dispose();
            throw;
        }

        return pixels;
    }

    /// <summary>How many whole rows of uncompressed pixels <paramref name="length"/> bytes hold; the last row needs no padding.</summary>
    private static int AvailableRows(int length, in DibHeader header)
    {
        if (header.Stride <= 0)
        {
            throw new InvalidImageContentException($"An uncompressed bitmap of {header.BitsPerPixel} bits per pixel is invalid.");
        }

        var used = (((long)header.Width * header.BitsPerPixel) + 7) / 8;
        return length < used ? 0 : (int)Math.Min(header.Height, ((length - used) / header.Stride) + 1);
    }

    private static void DecodeUncompressed(ReadOnlyMemory<byte> data, DibHeader header, PixelBuffer pixels, DibRowDecoder rows, LoadOptions options)
    {
        var width = header.Width;
        var height = header.Height;
        var stride = header.Stride;
        var available = AvailableRows(data.Length, header);
        if (available < height && options.Integrity != DecodeIntegrity.TolerateImageData)
        {
            throw new InvalidImageContentException($"The bitmap data ends at row {available} of {height}.");
        }

        var topDown = header.TopDown;
        var rowBytes = pixels.RowBytes;
        var threads = options.Configuration.MaxDegreeOfParallelism;
        var total = (long)rowBytes * height;
        var bands = threads <= 1 || total < 512 * 1024 ? 1 : (int)Math.Min(height, Math.Min(threads * 4L, total / (128 * 1024)));
        var perBand = (height + bands - 1) / bands;

        void Band(int band)
        {
            var source = data.Span;
            var end = Math.Min(height, (band + 1) * perBand);
            for (var y = band * perBand; y < end; y++)
            {
                var stored = topDown ? y : height - 1 - y;
                var destination = pixels.GetRow(y);
                if (stored >= available)
                {
                    destination.Clear();
                    continue;
                }

                rows.Decode(source.Slice((int)(stored * stride), (int)Math.Min(stride, source.Length - (stored * stride))), destination, width);
            }
        }

        if (bands == 1)
        {
            Band(0);
        }
        else
        {
            Parallel.For(0, bands, new ParallelOptions { MaxDegreeOfParallelism = threads }, Band);
        }
    }

    /// <summary>
    /// Apply an icon's AND mask, which follows the XOR image: a set bit is transparent. A 32-bit
    /// image with any alpha keeps its alpha and the mask is ignored.
    /// </summary>
    public static void ApplyAndMask(ReadOnlySpan<byte> data, int maskOffset, in DibHeader header, PixelBuffer pixels, DecodeIntegrity integrity)
    {
        var width = pixels.Width;
        var height = pixels.Height;
        if (header.BitsPerPixel == 32)
        {
            for (var y = 0; y < height; y++)
            {
                var row = MemoryMarshal.Cast<byte, uint>(pixels.GetRow(y));
                foreach (var p in row)
                {
                    if ((p & 0xFF000000u) != 0)
                    {
                        return;
                    }
                }
            }

            for (var y = 0; y < height; y++)
            {
                DibRowDecoder.SetOpaque(pixels.GetRow(y), width);
            }
        }

        var stride = ((width + 31) / 32) * 4;
        for (var y = 0; y < height; y++)
        {
            var stored = header.TopDown ? y : height - 1 - y;
            var at = (long)maskOffset + ((long)stored * stride);
            if (at + ((width + 7) / 8) > data.Length)
            {
                // Icons without a complete mask are common enough that a missing mask is opaque.
                if (integrity == DecodeIntegrity.Strict)
                {
                    throw new InvalidImageContentException("The icon's AND mask is truncated.");
                }

                return;
            }

            var mask = data[(int)at..];
            var row = pixels.GetRow(y);
            for (var x = 0; x < width; x++)
            {
                if ((mask[x >> 3] & (0x80 >> (x & 7))) != 0)
                {
                    row[(x * 4) + 3] = 0;
                }
            }
        }
    }
}

/// <summary>Run-length encoded bitmaps: RLE4, RLE8 and the OS/2 RLE24.</summary>
internal static class DibRle
{
    public static PixelBuffer Decode(ReadOnlySpan<byte> src, in DibHeader header, uint[]? palette, BmpSkippedPixels skipped, LoadOptions options, bool forceRgba)
    {
        var width = header.Width;
        var height = header.Height;
        new PixelBudget(options).Claim(width, height, PixelFormat.Rgba8);
        var work = new uint[(long)width * height];
        var skip = skipped switch
        {
            BmpSkippedPixels.Black => 0xFF000000u,
            BmpSkippedPixels.FirstPaletteColor => palette?[0] ?? 0xFF000000u,
            _ => 0u,
        };

        var anySkipped = false;
        var compression = header.Compression;
        int x = 0, y = 0, p = 0;
        var complete = false;

        // Pixels are visited in stored order and the position only moves forward, so everything
        // a jump passes over can never be written and takes the skip colour at once.
        void SkipTo(int toX, int toY)
        {
            var from = ((long)Math.Min(y, height) * width) + (y < height ? Math.Min(x, width) : 0);
            var to = toY >= height ? (long)width * height : ((long)toY * width) + Math.Min(toX, width);
            if (to > from)
            {
                work.AsSpan((int)from, (int)(to - from)).Fill(skip);
                anySkipped = true;
            }

            (x, y) = (toX, toY);
        }

        void Put(uint color)
        {
            if (x < width && y < height)
            {
                work[(y * width) + x] = color;
            }

            x++;
        }

        while (y < height)
        {
            if (p + 2 > src.Length)
            {
                break;
            }

            int count = src[p];
            int code = src[p + 1];
            if (count > 0)
            {
                switch (compression)
                {
                    case DibCompression.Rle8:
                        for (var i = 0; i < count; i++)
                        {
                            Put(palette![code]);
                        }

                        p += 2;
                        break;
                    case DibCompression.Rle4:
                        for (var i = 0; i < count; i++)
                        {
                            Put(palette![(i & 1) == 0 ? code >> 4 : code & 15]);
                        }

                        p += 2;
                        break;
                    default:
                        if (p + 4 > src.Length)
                        {
                            p = src.Length;
                            continue;
                        }

                        var color = src[p + 3] | ((uint)src[p + 2] << 8) | ((uint)src[p + 1] << 16) | 0xFF000000u;
                        for (var i = 0; i < count; i++)
                        {
                            Put(color);
                        }

                        p += 4;
                        break;
                }

                continue;
            }

            p += 2;
            if (code == 0)
            {
                SkipTo(0, y + 1);
            }
            else if (code == 1)
            {
                complete = true;
                break;
            }
            else if (code == 2)
            {
                if (p + 2 > src.Length)
                {
                    break;
                }

                SkipTo(x + src[p], y + src[p + 1]);
                p += 2;
            }
            else
            {
                var bytes = compression switch
                {
                    DibCompression.Rle8 => code,
                    DibCompression.Rle4 => (code + 1) / 2,
                    _ => code * 3,
                };

                if (p + bytes > src.Length)
                {
                    break;
                }

                for (var i = 0; i < code; i++)
                {
                    Put(compression switch
                    {
                        DibCompression.Rle8 => palette![src[p + i]],
                        DibCompression.Rle4 => palette![(i & 1) == 0 ? src[p + (i >> 1)] >> 4 : src[p + (i >> 1)] & 15],
                        _ => src[p + (i * 3) + 2] | ((uint)src[p + (i * 3) + 1] << 8) | ((uint)src[p + (i * 3)] << 16) | 0xFF000000u,
                    });
                }

                // Absolute runs are padded to a 16-bit boundary.
                p += (bytes + 1) & ~1;
            }
        }

        if (!complete && y < height && options.Integrity != DecodeIntegrity.TolerateImageData)
        {
            throw new InvalidImageContentException($"The run-length data of the bitmap ends at row {y} of {height}.");
        }

        // Whatever was not reached is skipped too.
        SkipTo(0, height);

        var rgba = forceRgba || (anySkipped && skipped == BmpSkippedPixels.Transparent);
        var configuration = options.Configuration;
        var pixels = PixelBuffer.Allocate(configuration.Allocator, width, height, rgba ? PixelFormat.Rgba8 : PixelFormat.Rgb8, clear: false, configuration.PreferContiguousBuffers);
        var all = MemoryMarshal.AsBytes(work.AsSpan());
        for (var row = 0; row < height; row++)
        {
            var stored = header.TopDown ? row : height - 1 - row;
            var source = all.Slice(stored * width * 4, width * 4);
            if (rgba)
            {
                source.CopyTo(pixels.GetRow(row));
            }
            else
            {
                FastPaths.Rgba8ToRgb8(source, pixels.GetRow(row), width);
            }
        }

        return pixels;
    }
}
