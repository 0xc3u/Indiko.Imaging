using Indiko.Imaging.Memory;

namespace Indiko.Imaging.Formats.Tga;

/// <summary>Decodes TGA (Truevision TGA File Format Specification 2.0).</summary>
/// <remarks>
/// Rows are independent once their start in the data is known. Uncompressed rows start at fixed
/// offsets; for run-length data one sequential pass reads only the packet headers to find where
/// each row starts. Either way the rows are then converted in parallel bands, straight into the
/// image.
/// </remarks>
internal static class TgaDecoder
{

    public static Image Decode(ImageSource source, LoadOptions options, ImageFormat format)
    {
        var header = TgaHeader.Read(source);
        var data = source.GetAllMemory();
        var span = data.Span;
        var integrity = options.Integrity;

        byte[]? palette = null;
        if (header.Mapped)
        {
            var mapStart = TgaHeader.Size + header.IdLength;
            var mapBytes = header.MapLength * header.MapEntryBytes;
            if (mapStart + mapBytes > span.Length)
            {
                throw new InvalidImageContentException("The TGA colour map ends early.");
            }

            palette = TgaPixels.BuildPalette(header, span.Slice(mapStart, mapBytes));
        }

        var configuration = options.Configuration;
        new PixelBudget(options).Claim(header.Width, header.Height, header.Format);

        // The data says whether it can fill the image before anything is allocated: raw pixels
        // have a fixed size, and a run-length packet of 1 + pixel bytes covers at most 128 pixels.
        var available = Math.Max(0, span.Length - header.DataOffset);
        var pixelCount = (long)header.Width * header.Height;
        var possible = header.RunLength ? available / (1L + header.BytesPerPixel) * 128 : available / Math.Max(1, header.BytesPerPixel);
        if (possible < pixelCount && integrity != DecodeIntegrity.TolerateImageData)
        {
            throw new InvalidImageContentException($"The TGA data cannot hold {header.Width}×{header.Height} pixels.");
        }

        var pixels = PixelBuffer.Allocate(configuration.Allocator, header.Width, header.Height, header.Format, clear: false, configuration.PreferContiguousBuffers);
        try
        {
            var offset = (int)Math.Min(header.DataOffset, span.Length);
            if (header.RunLength)
            {
                DecodeRunLength(data[offset..], header, palette, pixels, integrity, configuration);
            }
            else
            {
                DecodeRaw(data[offset..], header, palette, pixels, integrity, configuration);
            }
        }
        catch
        {
            pixels.Dispose();
            throw;
        }

        var metadata = new ImageMetadata { SourceFormat = format };
        metadata.SetFormatMetadata(new TgaMetadata
        {
            BitsPerPixel = header.Depth,
            Compression = header.RunLength ? TgaCompression.RunLength : TgaCompression.None,
            Origin = header.TopToBottom ? TgaOrigin.TopLeft : TgaOrigin.BottomLeft,
            RightToLeft = header.RightToLeft,
            AlphaBits = header.AlphaBits,
            ColorMapped = header.Mapped,
            Grayscale = header.Gray,
        });
        if (palette is not null && header.PixelKind == TgaPixelKind.Index8)
        {
            var bytes = header.Format.BytesPerPixel;
            var count = Math.Clamp(header.MapFirstEntry + header.MapLength, 0, 256);
            var entries = new Rgba8[count];
            for (var i = 0; i < count; i++)
            {
                var e = palette.AsSpan(i * bytes, bytes);
                entries[i] = new Rgba8(e[0], e[1], e[2], bytes == 4 ? e[3] : (byte)255);
            }

            metadata.Palette = entries;
        }

        return new Image(configuration, [new ImageFrame(pixels)], metadata);
    }

    private static void DecodeRaw(ReadOnlyMemory<byte> data, TgaHeader header, byte[]? palette, PixelBuffer pixels, DecodeIntegrity integrity, ImagingConfiguration configuration)
    {
        var width = header.Width;
        var height = header.Height;
        var outBytes = header.Format.BytesPerPixel;
        var stored = TgaPixels.StoredBytes(header.PixelKind, header.Format);
        var rowBytes = width * stored;
        var complete = (int)Math.Min(height, data.Length / rowBytes);
        if (complete < height && integrity != DecodeIntegrity.TolerateImageData)
        {
            throw new InvalidImageContentException($"The TGA data ends at row {complete} of {height}.");
        }

        ForBands(configuration, height, (long)rowBytes, (start, end) =>
        {
            var source = data.Span;
            for (var r = start; r < end; r++)
            {
                var row = pixels.GetRow(header.TopToBottom ? r : height - 1 - r);
                var available = r < complete ? width : r == complete ? (source.Length - r * rowBytes) / stored : 0;
                if (available > 0)
                {
                    TgaPixels.Convert(header.PixelKind, source.Slice(r * rowBytes, available * stored), row, available, palette, outBytes);
                }

                Finish(row, available, width, outBytes, header.RightToLeft);
            }
        });
    }

    private static void DecodeRunLength(ReadOnlyMemory<byte> data, TgaHeader header, byte[]? palette, PixelBuffer pixels, DecodeIntegrity integrity, ImagingConfiguration configuration)
    {
        var width = header.Width;
        var height = header.Height;
        var outBytes = header.Format.BytesPerPixel;
        var stored = TgaPixels.StoredBytes(header.PixelKind, header.Format);

        // Where each row starts: the packet holding its first pixel, and how many pixels of that
        // packet belong to earlier rows. Packets may run on from one row into the next.
        var packetAt = new int[height];
        var skip = new int[height];
        var reached = ScanPackets(data.Span, width, height, stored, packetAt, skip);
        if (reached < height && integrity != DecodeIntegrity.TolerateImageData)
        {
            throw new InvalidImageContentException($"The TGA run-length data ends in row {reached} of {height}.");
        }

        // Rows before 'reached' are complete; row 'reached' may be partly there.
        var startable = Math.Min(height, reached + 1);
        ForBands(configuration, height, (long)width * stored, (start, end) =>
        {
            var source = data.Span;
            for (var r = start; r < end; r++)
            {
                var row = pixels.GetRow(header.TopToBottom ? r : height - 1 - r);
                var decoded = r < startable ? DecodeRow(source, packetAt[r], skip[r], row, width, stored, outBytes, header.PixelKind, palette) : 0;
                Finish(row, decoded, width, outBytes, header.RightToLeft);
            }
        });
    }

    /// <summary>
    /// Read packet headers only and record where each row starts. Returns the number of rows
    /// whose data is complete.
    /// </summary>
    private static int ScanPackets(ReadOnlySpan<byte> data, int width, int height, int stored, int[] packetAt, int[] skip)
    {
        var position = 0;
        var row = 0;
        var x = 0;
        packetAt[0] = 0;
        while (row < height)
        {
            if (position >= data.Length)
            {
                return row;
            }

            var packet = position;
            var head = data[position];
            var count = (head & 0x7F) + 1;
            position += 1 + ((head & 0x80) != 0 ? stored : count * stored);
            if (position > data.Length)
            {
                return row;
            }

            var used = 0;
            while (used < count)
            {
                var take = Math.Min(count - used, width - x);
                used += take;
                x += take;
                if (x == width)
                {
                    x = 0;
                    if (++row == height)
                    {
                        break;
                    }

                    packetAt[row] = used < count ? packet : position;
                    skip[row] = used < count ? used : 0;
                }
            }
        }

        return height;
    }

    /// <summary>Decode one row from its first packet. Returns the pixels decoded, fewer when the data ends.</summary>
    private static int DecodeRow(ReadOnlySpan<byte> data, int position, int skip, Span<byte> row, int width, int stored, int outBytes, TgaPixelKind kind, byte[]? palette)
    {
        var x = 0;
        while (x < width && position < data.Length)
        {
            var head = data[position++];
            var count = (head & 0x7F) + 1 - skip;
            var n = Math.Min(count, width - x);
            var target = row[(x * outBytes)..];
            if ((head & 0x80) != 0)
            {
                if (position + stored > data.Length)
                {
                    break;
                }

                TgaPixels.Convert(kind, data.Slice(position, stored), target, 1, palette, outBytes);
                if (n > 1)
                {
                    TgaPixels.Replicate(target, n, outBytes);
                }

                position += stored;
            }
            else
            {
                position += skip * stored;
                var available = Math.Min(n, Math.Max(0, (data.Length - position) / stored));
                if (available > 0)
                {
                    TgaPixels.Convert(kind, data.Slice(position, available * stored), target, available, palette, outBytes);
                }

                if (available < n)
                {
                    return x + available;
                }

                position += count * stored;
            }

            skip = 0;
            x += n;
        }

        return x;
    }

    /// <summary>Blank what was not decoded, then mirror a right-to-left row.</summary>
    private static void Finish(Span<byte> row, int decoded, int width, int outBytes, bool rightToLeft)
    {
        if (decoded < width)
        {
            row[(decoded * outBytes)..(width * outBytes)].Clear();
        }

        if (rightToLeft)
        {
            TgaPixels.Mirror(row, width, outBytes);
        }
    }

    private static void ForBands(ImagingConfiguration configuration, int height, long workPerRow, Action<int, int> body)
    {
        var threads = configuration.MaxDegreeOfParallelism;
        if (threads <= 1 || height < 2 || workPerRow * height < 256 * 1024)
        {
            body(0, height);
            return;
        }

        // One band per thread: more, smaller bands were measured slower.
        var bands = Math.Min(height, threads);
        var rowsPerBand = (height + bands - 1) / bands;
        bands = (height + rowsPerBand - 1) / rowsPerBand;
        Parallel.For(0, bands, new ParallelOptions { MaxDegreeOfParallelism = threads }, band =>
        {
            var start = band * rowsPerBand;
            body(start, Math.Min(height, start + rowsPerBand));
        });
    }
}
