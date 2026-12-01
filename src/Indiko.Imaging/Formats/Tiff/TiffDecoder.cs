using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Indiko.Imaging.Compression;
using Indiko.Imaging.Conversion;
using Indiko.Imaging.Formats.Jpeg;
using Indiko.Imaging.Memory;

namespace Indiko.Imaging.Formats.Tiff;

/// <summary>
/// Decodes TIFF pages. Strips and tiles are independent, so they are decoded in parallel, each
/// straight into the rows of the destination it covers.
/// </summary>
internal static class TiffDecoder
{
    /// <summary>The most directories followed along a chain.</summary>
    public const int MaxPages = 65536;

    /// <summary>
    /// Which pages <see cref="Image.Load(byte[], LoadOptions?)"/> returns as frames: every page
    /// that is neither a reduced-resolution copy nor a transparency mask, when all of them share
    /// size and storage; otherwise the first of them only. A transparency mask that directly
    /// follows a page of its size becomes that page's alpha.
    /// </summary>
    internal sealed record FramePlan(List<(TiffPage Page, TiffPage? Mask)> Frames, PixelFormat Storage);

    public static FramePlan Plan(TiffReader reader, LoadOptions options)
    {
        var strict = options.Integrity == DecodeIntegrity.Strict;
        var offsets = reader.PageOffsets(MaxPages, strict);
        var pages = new List<TiffPage>(offsets.Count);
        foreach (var offset in offsets)
        {
            try
            {
                pages.Add(TiffPage.Read(reader, offset));
            }
            catch (ImagingException) when (pages.Count > 0)
            {
                break; // a later page this reader cannot use: the pages before it still can be
            }
        }

        var frames = new List<(TiffPage Page, TiffPage? Mask)>();
        for (var i = 0; i < pages.Count; i++)
        {
            var page = pages[i];
            if (page.IsReducedResolution || page.IsMask)
            {
                continue;
            }

            var mask = i + 1 < pages.Count && pages[i + 1].IsMask && pages[i + 1].Width == page.Width && pages[i + 1].Height == page.Height
                && !page.Storage.HasAlpha && !page.IsMask ? pages[i + 1] : null;
            frames.Add((page, mask));
        }

        if (frames.Count == 0)
        {
            frames.Add((pages[0], null));
        }

        var storage = StorageOf(frames[0]);
        var first = frames[0].Page;
        if (frames.Skip(1).Any(f => f.Page.Width != first.Width || f.Page.Height != first.Height || StorageOf(f) != storage))
        {
            frames.RemoveRange(1, frames.Count - 1);
        }

        if (frames.Count > Math.Max(1, options.MaxFrames))
        {
            frames.RemoveRange(Math.Max(1, options.MaxFrames), frames.Count - Math.Max(1, options.MaxFrames));
        }

        return new FramePlan(frames, storage);
    }

    private static PixelFormat StorageOf((TiffPage Page, TiffPage? Mask) frame) =>
        frame.Mask is null ? frame.Page.Storage : WithAlpha(frame.Page.Storage);

    private static PixelFormat WithAlpha(PixelFormat format) =>
        new(format.Model == ColorModel.Gray ? ColorModel.GrayAlpha : ColorModel.Rgba, format.Component);

    public static Image Decode(ImageSource source, LoadOptions options)
    {
        var reader = new TiffReader(source);
        var plan = Plan(reader, options);
        var data = source.GetAllMemory();
        var configuration = options.Configuration;
        var buffers = new List<ImageFrame>();
        var profiled = false;
        try
        {
            foreach (var (page, mask) in plan.Frames)
            {
                var cmyk = CmykProfile(page, options);
                profiled |= cmyk is not null && buffers.Count == 0;
                var pixels = DecodePage(reader, page, data, options, cmyk);
                if (mask is not null)
                {
                    pixels = ApplyMask(pixels, DecodePage(reader, mask, data, options), configuration);
                }

                buffers.Add(new ImageFrame(pixels, Describe(page)));
            }
        }
        catch
        {
            foreach (var frame in buffers)
            {
                frame.Dispose();
            }

            throw;
        }

        var metadata = options.SkipMetadata ? new ImageMetadata() : ReadMetadata(plan.Frames[0].Page.Ifd, options);
        if (profiled)
        {
            // The pixels went through the CMYK profile to sRGB; the profile no longer describes them.
            metadata.Icc = null;
        }

        Describe(metadata, plan.Frames[0].Page, reader);
        return new Image(configuration, buffers, metadata);
    }

    /// <summary>
    /// For a CMYK page whose own ICC profile should convert it to sRGB on decode (see
    /// <see cref="LoadOptions.ColorProfiles"/>), the transform; otherwise null and the plain
    /// ink-to-light complement is used. JPEG-compressed pages are converted by the JPEG decoder.
    /// </summary>
    internal static Icc.IccTransform? CmykProfile(TiffPage page, LoadOptions options)
    {
        if (page.Photometric != TiffPhotometricValue.Separated || page.IsJpeg || options.ColorProfiles != ColorProfileHandling.ConvertToSrgb)
        {
            return null;
        }

        try
        {
            return Icc.IccDecodeHandling.CmykToSrgb(page.Ifd.GetBytes(TiffTag.Icc, options.MaxAncillaryBytes), options);
        }
        catch (InvalidImageContentException) when (options.Integrity != DecodeIntegrity.Strict)
        {
            return null;
        }
    }

    /// <summary>A page's coding, as its frame's metadata.</summary>
    internal static FrameMetadata Describe(TiffPage page)
    {
        var metadata = new FrameMetadata { Palette = Palette(page) };
        metadata.SetFormatMetadata(new TiffFrameMetadata
        {
            CompressionTag = page.Compression,
            PredictorTag = page.Predictor,
            PhotometricTag = (int)page.Photometric,
            BitsPerSample = page.Bits,
            SamplesPerPixel = page.Samples,
            SampleFormat = page.SampleFormat,
            Planar = page.Planar,
            Tiled = page.Tiled,
        });
        return metadata;
    }

    /// <summary>The file's byte order and the first page's colour map, as the image's metadata.</summary>
    internal static void Describe(ImageMetadata metadata, TiffPage first, TiffReader reader)
    {
        metadata.SetFormatMetadata(new TiffMetadata { BigEndian = reader.BigEndian });
        metadata.Palette = Palette(first);
    }

    /// <summary>A palette page's colour map as 8-bit RGBA, or null.</summary>
    private static Rgba8[]? Palette(TiffPage page)
    {
        if (page.Photometric != TiffPhotometricValue.Palette || page.ColorMap is not { } map || page.Bits > 8)
        {
            return null;
        }

        var n = 1 << page.Bits;
        if (map.Length < 3 * n)
        {
            return null;
        }

        var palette = new Rgba8[n];
        for (var i = 0; i < n; i++)
        {
            palette[i] = new Rgba8((byte)(map[i] / 257), (byte)(map[n + i] / 257), (byte)(map[2 * n + i] / 257), 255);
        }

        return palette;
    }

    /// <summary>Make the mask (0 or 255 grey) the alpha of <paramref name="pixels"/>.</summary>
    private static PixelBuffer ApplyMask(PixelBuffer pixels, PixelBuffer mask, ImagingConfiguration configuration)
    {
        using (pixels)
        using (mask)
        {
            var format = WithAlpha(pixels.Format);
            var result = PixelBuffer.Allocate(configuration.Allocator, pixels.Width, pixels.Height, format, clear: false, configuration.PreferContiguousBuffers);
            var convert = PixelConverter.Resolve(pixels.Format, format);
            var channels = format.Channels;
            for (var y = 0; y < pixels.Height; y++)
            {
                var row = result.GetRow(y);
                convert(pixels.GetRow(y), row, pixels.Width);
                var m = mask.GetRow(y);
                for (var x = 0; x < pixels.Width; x++)
                {
                    var i = x * channels + channels - 1;
                    switch (format.Component)
                    {
                        case ComponentType.U8:
                            row[i] = m[x];
                            break;
                        case ComponentType.U16:
                            Unsafe.WriteUnaligned(ref row[i * 2], (ushort)(m[x] * 257));
                            break;
                        case ComponentType.F16:
                            Unsafe.WriteUnaligned(ref row[i * 2], (Half)(m[x] / 255f));
                            break;
                        default:
                            Unsafe.WriteUnaligned(ref row[i * 4], m[x] / 255f);
                            break;
                    }
                }
            }

            return result;
        }
    }

    // ---------------- one page ----------------

    /// <summary>Per-thread working memory.</summary>
    private sealed class Scratch : IDisposable
    {
        private byte[] _raw = [];
        private byte[] _input = [];
        private byte[] _samples = [];
        private byte[] _row = [];

        public byte[] Raw(int size) => Ensure(ref _raw, size);

        public byte[] Input(int size) => Ensure(ref _input, size);

        public byte[] Samples(int size) => Ensure(ref _samples, size);

        public byte[] Row(int size) => Ensure(ref _row, size);

        private static byte[] Ensure(ref byte[] array, int size)
        {
            if (array.Length < size)
            {
                if (array.Length > 0)
                {
                    ArrayPool<byte>.Shared.Return(array);
                }

                array = ArrayPool<byte>.Shared.Rent(size);
            }

            return array;
        }

        public void Dispose()
        {
            foreach (var a in new[] { _raw, _input, _samples, _row })
            {
                if (a.Length > 0)
                {
                    ArrayPool<byte>.Shared.Return(a);
                }
            }

            _raw = _input = _samples = _row = [];
        }
    }

    /// <summary>Decode one page into new pixel memory.</summary>
    public static PixelBuffer DecodePage(TiffReader reader, TiffPage page, ReadOnlyMemory<byte> data, LoadOptions options, Icc.IccTransform? cmykProfile = null)
    {
        var configuration = options.Configuration;
        if (page.Compression is not (TiffCompressionValue.None or TiffCompressionValue.CcittRle or TiffCompressionValue.CcittT4
            or TiffCompressionValue.CcittT6 or TiffCompressionValue.Lzw or TiffCompressionValue.OldJpeg or TiffCompressionValue.Jpeg
            or TiffCompressionValue.Deflate or TiffCompressionValue.DeflateOld or TiffCompressionValue.PackBits
            or TiffCompressionValue.WebP))
        {
            throw new ImageFormatNotSupportedException($"TIFF compression {page.Compression} is not supported.");
        }

        var tolerant = options.Integrity == DecodeIntegrity.TolerateImageData;
        var pixels = PixelBudget.AllocateSingle(options, page.Width, page.Height, page.Storage, clear: tolerant);
        try
        {
            var job = new PageJob(reader, page, data, options, pixels, cmykProfile);
            job.Run();
            return pixels;
        }
        catch
        {
            pixels.Dispose();
            throw;
        }
    }

    /// <summary>The decoding of one page.</summary>
    private sealed class PageJob
    {
        private readonly TiffReader _reader;
        private readonly TiffPage _page;
        private readonly ReadOnlyMemory<byte> _data;
        private readonly LoadOptions _options;
        private readonly PixelBuffer _pixels;
        private readonly TiffSamples _samples;
        private readonly bool _tolerant;
        private readonly int _storageBpp;
        private IMemoryOwner<byte>? _planarOwner; // interleaved samples of a planar page that needs converting
        private int _planarRowBytes;

        public PageJob(TiffReader reader, TiffPage page, ReadOnlyMemory<byte> data, LoadOptions options, PixelBuffer pixels, Icc.IccTransform? cmykProfile)
        {
            _reader = reader;
            _page = page;
            _data = data;
            _options = options;
            _pixels = pixels;
            _samples = new TiffSamples(page, reader.BigEndian, cmykProfile);
            _tolerant = options.Integrity == DecodeIntegrity.TolerateImageData;
            _storageBpp = page.Storage.BytesPerPixel;
        }

        public void Run()
        {
            if (_page.Compression == TiffCompressionValue.OldJpeg && _page.Ifd.Has(TiffTag.JpegInterchangeFormat))
            {
                DecodeInterchangeJpeg();
                return;
            }

            if (_page.Planar && !_samples.Direct)
            {
                _planarRowBytes = checked(_page.Width * _page.Samples * _samples.SampleBytes);
                var total = (long)_planarRowBytes * _page.Height;
                if (total > int.MaxValue)
                {
                    throw new ImageFormatNotSupportedException("The planar TIFF page is too large to convert.");
                }

                _planarOwner = _options.Configuration.Allocator.Rent((int)total, clear: _tolerant);
            }

            try
            {
                var chunks = _page.ChunksPerPlane * _page.Planes;
                var threads = _options.Configuration.MaxDegreeOfParallelism;
                if (chunks == 1 || threads <= 1)
                {
                    using var scratch = new Scratch();
                    for (var i = 0; i < chunks; i++)
                    {
                        DecodeChunk(i, scratch, parallelRows: chunks == 1 && threads > 1);
                    }
                }
                else
                {
                    Parallel.For(
                        0,
                        chunks,
                        new ParallelOptions { MaxDegreeOfParallelism = threads },
                        () => new Scratch(),
                        (i, _, scratch) =>
                        {
                            DecodeChunk(i, scratch, parallelRows: false);
                            return scratch;
                        },
                        scratch => scratch.Dispose());
                }

                if (_planarOwner is not null)
                {
                    ConvertPlanar();
                }
            }
            catch (AggregateException e) when (e.InnerExceptions.Count >= 1)
            {
                // Report what went wrong in a strip, not that something did in parallel.
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e.InnerExceptions[0]).Throw();
                throw;
            }
            finally
            {
                _planarOwner?.Dispose();
            }
        }

        private void ConvertPlanar()
        {
            var all = _planarOwner!.Memory;
            new Processing.PassContext(_options.Configuration).ForBands(_page.Height, _planarRowBytes, (from, to) =>
            {
                var span = all.Span;
                for (var y = from; y < to; y++)
                {
                    var samples = span.Slice(y * _planarRowBytes, _planarRowBytes);
                    if (_page.Photometric == TiffPhotometricValue.WhiteIsZero)
                    {
                        _samples.InvertFirst(samples, _page.Width, _page.Samples);
                    }

                    _samples.Convert(samples, _pixels.GetRow(y), _page.Width);
                }
            });
        }

        private InvalidImageContentException Damaged(int chunk, string what) =>
            new($"TIFF {(_page.Tiled ? "tile" : "strip")} {chunk} {what}.");

        /// <summary>The coded bytes of a chunk, clamped to the file; <paramref name="truncated"/> says whether clamping was needed.</summary>
        private ReadOnlyMemory<byte> Coded(int chunk, long expected, out bool truncated)
        {
            var offset = _page.ChunkOffsets[chunk];
            long count = _page.ChunkCounts is { } counts ? counts[chunk]
                : _page.Compression == TiffCompressionValue.None ? expected : _data.Length - offset;
            truncated = false;
            if (offset < 0 || offset > _data.Length || count < 0)
            {
                truncated = true;
                return ReadOnlyMemory<byte>.Empty;
            }

            // Not offset + count: a count read from a 64-bit field can make the sum wrap.
            if (count > _data.Length - offset)
            {
                truncated = true;
                count = _data.Length - offset;
            }

            return _data.Slice((int)offset, (int)count);
        }

        private void DecodeChunk(int chunk, Scratch scratch, bool parallelRows)
        {
            var plane = chunk / _page.ChunksPerPlane;
            var index = chunk % _page.ChunksPerPlane;
            var down = index / _page.ChunksAcross;
            var across = index % _page.ChunksAcross;
            var y0 = down * _page.ChunkHeight;
            var x0 = across * _page.ChunkWidth;
            var rows = Math.Min(_page.ChunkRows(down), _page.Height - y0);
            var pixels = Math.Min(_page.ChunkWidth, _page.Width - x0);
            if (rows <= 0 || pixels <= 0)
            {
                return;
            }

            var expectedLong = _page.ChunkBytes(down);
            if (expectedLong > Array.MaxLength)
            {
                throw new ImageFormatNotSupportedException("A TIFF strip or tile larger than 2 GiB is not supported.");
            }

            var expected = (int)expectedLong;
            var coded = Coded(chunk, expected, out var truncated);
            if (truncated && !_tolerant)
            {
                throw Damaged(chunk, "runs past the end of the file");
            }

            if (_page.IsJpeg)
            {
                DecodeJpegChunk(chunk, coded, x0, y0, pixels, rows);
                return;
            }

            if (_page.Compression == TiffCompressionValue.WebP)
            {
                DecodeWebpChunk(chunk, coded, x0, y0, pixels, rows);
                return;
            }

            // Where the decoded bytes go: straight into the destination rows when they are the
            // storage and contiguous, else into scratch.
            var rowBytes = _page.ChunkRowBytes;
            Span<byte> raw;
            var inDestination = false;
            if (_samples.InPlace && TryContiguous(y0, rows, out var destination) && destination.Length == expected)
            {
                raw = destination;
                inDestination = true;
            }
            else if (_page.Compression == TiffCompressionValue.None && _page.Predictor == 1 && !_page.LsbFirst && coded.Length >= expected)
            {
                // Uncompressed and unmodified: read the file's bytes where they are.
                ProcessRows(MemoryMarshal.AsMemory(coded).Span[..expected], plane, x0, y0, pixels, rows, scratch, false, parallelRows);
                return;
            }
            else
            {
                raw = scratch.Raw(expected + 16).AsSpan(0, expected);
            }

            var produced = Decompress(chunk, coded.Span, raw, scratch);
            if (produced < expected)
            {
                if (!_tolerant)
                {
                    throw Damaged(chunk, $"decodes to {produced} bytes; {expected} are needed");
                }

                raw[produced..].Clear();
            }

            ProcessRows(raw, plane, x0, y0, pixels, rows, scratch, inDestination, parallelRows);
        }

        /// <summary>The destination rows <paramref name="y0"/> onwards as one span, if they are one block.</summary>
        private bool TryContiguous(int y0, int rows, out Span<byte> span)
        {
            var first = _pixels.GetRow(y0);
            var last = _pixels.GetRow(y0 + rows - 1);
            var length = (long)_pixels.RowBytes * rows;
            if (_pixels.Stride == _pixels.RowBytes
                && Unsafe.ByteOffset(ref MemoryMarshal.GetReference(first), ref MemoryMarshal.GetReference(last)) == (nint)(length - _pixels.RowBytes)
                && length <= int.MaxValue)
            {
                span = MemoryMarshal.CreateSpan(ref MemoryMarshal.GetReference(first), (int)length);
                return true;
            }

            span = default;
            return false;
        }

        private int Decompress(int chunk, ReadOnlySpan<byte> coded, Span<byte> raw, Scratch scratch)
        {
            if (_page.LsbFirst && !_page.IsCcitt)
            {
                var reversed = scratch.Input(coded.Length).AsSpan(0, coded.Length);
                TiffBits.Reverse(coded, reversed);
                coded = reversed;
            }

            switch (_page.Compression)
            {
                case TiffCompressionValue.None:
                {
                    var n = Math.Min(coded.Length, raw.Length);
                    coded[..n].CopyTo(raw);
                    return n;
                }

                case TiffCompressionValue.Lzw:
                    return TiffLzw.Decode(coded, raw);

                case TiffCompressionValue.PackBits:
                    return TiffPackBits.Decode(coded, raw);

                case TiffCompressionValue.Deflate or TiffCompressionValue.DeflateOld:
                    unsafe
                    {
                        // The inflater reads from memory; a pinned span is wrapped without copying.
                        fixed (byte* p = coded)
                        {
                            using var manager = new UnmanagedMemoryManager(p, coded.Length);
                            return TiffBits.Inflate(manager.Memory, raw, strict: !_tolerant);
                        }
                    }

                default:
                    return DecodeCcitt(chunk, coded, raw);
            }
        }

        private int DecodeCcitt(int chunk, ReadOnlySpan<byte> coded, Span<byte> raw)
        {
            _ = chunk;
            var scheme = _page.Compression switch
            {
                TiffCompressionValue.CcittRle => CcittScheme.ModifiedHuffman,
                TiffCompressionValue.CcittT4 => CcittScheme.T4,
                _ => CcittScheme.T6,
            };
            if (scheme == CcittScheme.T4 && (_page.T4Options & 2) != 0 || scheme == CcittScheme.T6 && (_page.T4Options & 2) != 0)
            {
                throw new ImageFormatNotSupportedException("CCITT uncompressed mode is not supported.");
            }

            var parameters = new CcittParameters(scheme, _page.ChunkWidth, scheme == CcittScheme.T4 && (_page.T4Options & 1) != 0,
                scheme == CcittScheme.T4 && (_page.T4Options & 4) != 0, _page.LsbFirst);
            var rowBytes = _page.ChunkRowBytes;
            var rows = raw.Length / rowBytes;
            var decoded = CcittDecoder.Decode(coded, parameters, rows, raw, rowBytes);

            // The decoded bits are the stored samples, whatever the photometric interpretation:
            // under BlackIsZero a decoded 1 is white, as the established decoders read it.
            return decoded * rowBytes;
        }

        /// <summary>Predictor, unpacking and conversion of decoded rows into the destination.</summary>
        private void ProcessRows(Span<byte> raw, int plane, int x0, int y0, int pixels, int rows, Scratch scratch, bool inDestination, bool parallel)
        {
            if (parallel && rows >= 64)
            {
                // One large chunk: its rows are independent once decompressed.
                unsafe
                {
                    fixed (byte* p = raw)
                    {
                        var address = (nint)p;
                        var length = raw.Length;
                        var unit = _page.Subsampled ? _page.SubsampleV : 1;
                        var groups = (rows + unit - 1) / unit;
                        new Processing.PassContext(_options.Configuration).ForBands(groups, _page.ChunkRowBytes * 4L, (from, to) =>
                        {
                            using var local = new Scratch();
                            var all = new Span<byte>((void*)address, length);
                            ProcessRange(all, plane, x0, y0, pixels, rows, from * unit, Math.Min(rows, to * unit), local, inDestination);
                        });
                    }
                }

                return;
            }

            ProcessRange(raw, plane, x0, y0, pixels, rows, 0, rows, scratch, inDestination);
        }

        private void ProcessRange(Span<byte> raw, int plane, int x0, int y0, int pixels, int rows, int from, int to, Scratch scratch, bool inDestination)
        {
            var page = _page;
            var rowBytes = page.ChunkRowBytes;

            if (page.Subsampled)
            {
                var v = page.SubsampleV;
                for (var r = from; r < to; r += v)
                {
                    var units = raw.Slice(r / v * rowBytes, rowBytes);
                    for (var k = 0; k < v && r + k < rows; k++)
                    {
                        _samples.ConvertSubsampledRow(units, k, pixels, _pixels.GetRow(y0 + r + k).Slice(x0 * 3, pixels * 3));
                    }
                }

                return;
            }

            var chunkSamples = page.ChunkSamples;
            var count = pixels * chunkSamples;
            for (var r = from; r < to; r++)
            {
                var y = y0 + r;
                var packed = raw.Slice(r * rowBytes, rowBytes);
                if (page.Predictor == 2)
                {
                    TiffPrediction.UndoHorizontal(packed, page.ChunkWidth, chunkSamples, page.Bits, _reader.BigEndian);
                }
                else if (page.Predictor == 3)
                {
                    TiffPrediction.UndoFloat(packed, scratch.Row(rowBytes), page.ChunkWidth, chunkSamples, page.Bits);
                }

                if (inDestination)
                {
                    _samples.FixInPlace(packed, pixels);
                    continue;
                }

                var destination = _pixels.GetRow(y);
                if (!page.Planar)
                {
                    if (_samples.Direct)
                    {
                        var target = destination.Slice(x0 * _storageBpp, pixels * _storageBpp);
                        _samples.Unpack(packed, target, count);
                        if (page.Photometric == TiffPhotometricValue.WhiteIsZero)
                        {
                            _samples.InvertFirst(target, pixels, page.Samples);
                        }
                    }
                    else
                    {
                        var samples = scratch.Samples(count * _samples.SampleBytes).AsSpan(0, count * _samples.SampleBytes);
                        _samples.Unpack(packed, samples, count);
                        if (page.Photometric == TiffPhotometricValue.WhiteIsZero)
                        {
                            _samples.InvertFirst(samples, pixels, page.Samples);
                        }

                        _samples.Convert(samples, destination.Slice(x0 * _storageBpp, pixels * _storageBpp), pixels);
                    }

                    continue;
                }

                // Planar: one sample of each pixel, scattered into the interleaved row.
                var size = _samples.SampleBytes;
                var one = scratch.Samples(pixels * size).AsSpan(0, pixels * size);
                _samples.Unpack(packed, one, pixels);
                if (_samples.Direct && plane == 0 && page.Photometric == TiffPhotometricValue.WhiteIsZero)
                {
                    _samples.InvertFirst(one, pixels, 1);
                }

                var interleaved = _samples.Direct
                    ? destination
                    : _planarOwner!.Memory.Span.Slice(y * _planarRowBytes, _planarRowBytes);
                Scatter(one, interleaved, x0, pixels, plane, page.Samples, size);
            }
        }

        private static void Scatter(ReadOnlySpan<byte> one, Span<byte> interleaved, int x0, int pixels, int plane, int samples, int size)
        {
            var stride = samples * size;
            var start = x0 * stride + plane * size;
            switch (size)
            {
                case 1:
                    for (var x = 0; x < pixels; x++)
                    {
                        interleaved[start + x * stride] = one[x];
                    }

                    break;
                case 2:
                    for (var x = 0; x < pixels; x++)
                    {
                        Unsafe.WriteUnaligned(ref interleaved[start + x * stride], Unsafe.ReadUnaligned<ushort>(in one[x * 2]));
                    }

                    break;
                default:
                    for (var x = 0; x < pixels; x++)
                    {
                        Unsafe.WriteUnaligned(ref interleaved[start + x * stride], Unsafe.ReadUnaligned<uint>(in one[x * 4]));
                    }

                    break;
            }
        }

        // ---------------- JPEG ----------------

        private JpegColor JpegColorModel() => _page.Photometric switch
        {
            TiffPhotometricValue.WhiteIsZero or TiffPhotometricValue.BlackIsZero => JpegColor.Gray,
            TiffPhotometricValue.Rgb => JpegColor.Rgb,
            TiffPhotometricValue.Separated => JpegColor.Cmyk,
            _ => JpegColor.YCbCr,
        };

        private LoadOptions JpegOptions => _options with { TargetSize = null, SkipMetadata = true, MaxFrames = 1 };

        private void DecodeJpegChunk(int chunk, ReadOnlyMemory<byte> coded, int x0, int y0, int pixels, int rows)
        {
            if (_page.Planar || _page.Samples != _page.ColorSamples)
            {
                throw new ImageFormatNotSupportedException("JPEG-compressed TIFF with planar data or extra samples is not supported.");
            }

            var stream = coded;
            var span = coded.Span;
            var tables = _page.Ifd.GetBytes(TiffTag.JpegTables, 1 << 20);
            if (tables is { Length: > 4 } && span.Length >= 2 && span[0] == 0xFF && span[1] == 0xD8)
            {
                // Abbreviated stream: the shared tables (without their EOI) in front of the strip (without its SOI).
                var tableEnd = tables.Length >= 2 && tables[^2] == 0xFF && tables[^1] == 0xD9 ? tables.Length - 2 : tables.Length;
                var merged = new byte[tableEnd + span.Length - 2];
                tables.AsSpan(0, tableEnd).CopyTo(merged);
                span[2..].CopyTo(merged.AsSpan(tableEnd));
                stream = merged;
            }

            Image image;
            try
            {
                image = JpegDecoder.Decode(stream, JpegOptions, JpegColorModel());
            }
            catch (InvalidImageContentException) when (_tolerant)
            {
                return;
            }
            catch (IndexOutOfRangeException e)
            {
                throw Damaged(chunk, "holds invalid JPEG data: " + e.Message);
            }

            using (image)
            {
                CopyJpeg(image, x0, y0, pixels, rows);
            }
        }

        /// <summary>A strip or tile that is a complete WebP file (compression 50001).</summary>
        private void DecodeWebpChunk(int chunk, ReadOnlyMemory<byte> coded, int x0, int y0, int pixels, int rows)
        {
            if (_page.Planar || _page.Bits != 8 || _page.Photometric != TiffPhotometricValue.Rgb)
            {
                throw new ImageFormatNotSupportedException("WebP-compressed TIFF is supported for chunky 8-bit RGB and RGBA only.");
            }

            Image image;
            using var source = ImageSource.FromMemory(coded);
            try
            {
                image = ImageFormats.Webp.Decode(source, JpegOptions with { ColorProfiles = ColorProfileHandling.Preserve });
            }
            catch (InvalidImageContentException) when (_tolerant)
            {
                return;
            }
            catch (InvalidImageContentException e)
            {
                throw Damaged(chunk, "holds invalid WebP data: " + e.Message);
            }

            using (image)
            {
                CopyJpeg(image, x0, y0, pixels, rows);
            }
        }

        private void CopyJpeg(Image image, int x0, int y0, int pixels, int rows)
        {
            // A 12-bit JPEG decodes to 16 bits a sample, whatever the page stores.
            if (image.Format != _page.Storage)
            {
                using var converted = image.ConvertTo(_page.Storage);
                CopyJpeg(converted, x0, y0, pixels, rows);
                return;
            }

            var bpp = _storageBpp;
            var width = Math.Min(pixels, image.Width);
            for (var r = 0; r < Math.Min(rows, image.Height); r++)
            {
                image.Frames.Root.GetRow(r)[..(width * bpp)].CopyTo(_pixels.GetRow(y0 + r)[(x0 * bpp)..]);
            }
        }

        /// <summary>Old-style JPEG (compression 6) with the whole image as one interchange stream.</summary>
        private void DecodeInterchangeJpeg()
        {
            var offset = _page.Ifd.Get(TiffTag.JpegInterchangeFormat);
            var length = _page.Ifd.Get(TiffTag.JpegInterchangeFormatLength, _data.Length - offset);
            if (offset <= 0 || offset >= _data.Length)
            {
                throw new InvalidImageContentException("The old-style JPEG offset of the TIFF lies outside the file.");
            }

            length = Math.Min(length <= 0 ? _data.Length - offset : length, _data.Length - offset);
            using var image = JpegDecoder.Decode(_data.Slice((int)offset, (int)length), JpegOptions, JpegColorModel());
            CopyJpeg(image, 0, 0, _page.Width, _page.Height);
        }
    }

    /// <summary>Memory over a pinned block, for the duration of a fixed statement.</summary>
    private sealed unsafe class UnmanagedMemoryManager(byte* pointer, int length) : MemoryManager<byte>
    {
        public override Span<byte> GetSpan() => new(pointer, length);

        public override MemoryHandle Pin(int elementIndex = 0) => new(pointer + elementIndex);

        public override void Unpin()
        {
        }

        protected override void Dispose(bool disposing)
        {
        }
    }

    // ---------------- metadata ----------------

    public static ImageMetadata ReadMetadata(TiffIfd ifd, LoadOptions options)
    {
        var metadata = new ImageMetadata();
        var max = options.MaxAncillaryBytes;
        try
        {
            var x = ifd.GetDouble(TiffTag.XResolution);
            var y = ifd.GetDouble(TiffTag.YResolution);
            if (x > 0 && y > 0)
            {
                metadata.Resolution = new Resolution(x, y, ifd.Get(TiffTag.ResolutionUnit, 2) switch
                {
                    2 => ResolutionUnit.PerInch,
                    3 => ResolutionUnit.PerCentimeter,
                    _ => ResolutionUnit.AspectRatio,
                });
            }

            metadata.Icc = ifd.GetBytes(TiffTag.Icc, max);
            metadata.Xmp = ifd.GetBytes(TiffTag.Xmp, max);
            metadata.Iptc = ifd.GetBytes(TiffTag.Iptc, max);
            metadata.Exif = TiffExif.Extract(ifd, max);
        }
        catch (ImagingException) when (options.Integrity != DecodeIntegrity.Strict)
        {
            // Damaged metadata is skipped unless integrity is strict.
        }

        return metadata;
    }
}
