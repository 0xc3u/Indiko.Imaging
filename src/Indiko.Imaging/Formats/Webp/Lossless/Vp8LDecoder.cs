using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using static Indiko.Imaging.Formats.Webp.Lossless.Vp8LCommon;

namespace Indiko.Imaging.Formats.Webp.Lossless;

/// <summary>
/// Decoder of the WebP lossless bitstream (RFC 9649, section 3): transforms, LZ77 backward
/// references, colour cache, meta prefix codes and canonical prefix codes.
/// </summary>
internal static class Vp8LDecoder
{
    private const int BandRows = 16;
    private const int PipelinePixels = 1 << 18;

    /// <summary>Reads the 5-byte VP8L header (signature 0x2F, 14-bit width-1, 14-bit height-1, alpha hint, version).</summary>
    public static (int Width, int Height, bool AlphaHint) ReadHeader(ReadOnlySpan<byte> data)
    {
        if (data.Length < HeaderSize)
        {
            throw new InvalidImageContentException("The VP8L bitstream is shorter than its header.");
        }

        if (data[0] != Signature)
        {
            throw new InvalidImageContentException("The VP8L bitstream has no signature.");
        }

        var v = (uint)(data[1] | (data[2] << 8) | (data[3] << 16) | (data[4] << 24));
        if ((v >> 29) != 0)
        {
            throw new InvalidImageContentException($"The VP8L version {v >> 29} is not supported.");
        }

        return ((int)(v & 0x3FFF) + 1, (int)((v >> 14) & 0x3FFF) + 1, ((v >> 28) & 1) != 0);
    }

    /// <summary>
    /// Decodes a VP8L bitstream into ARGB pixels (0xAARRGGBB, row-major, width × height).
    /// <paramref name="headerless"/> decodes an ALPH chunk's lossless payload, which has no
    /// signature or size header; the alpha values are then in the green channel.
    /// </summary>
    /// <exception cref="InvalidImageContentException">The data is damaged.</exception>
    public static void Decode(ReadOnlySpan<byte> data, int width, int height, bool headerless, Span<uint> argb, ImagingConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        if (width < 1 || height < 1 || width > MaxDimension || height > MaxDimension)
        {
            throw new InvalidImageContentException($"A lossless WebP image of {width} × {height} pixels is out of range.");
        }

        if (argb.Length < width * height)
        {
            throw new ArgumentException("The pixel buffer is too small.", nameof(argb));
        }

        var start = 0;
        if (!headerless)
        {
            var (w, h, _) = ReadHeader(data);
            if (w != width || h != height)
            {
                throw new InvalidImageContentException($"The VP8L header says {w} × {h}, the container {width} × {height}.");
            }

            start = HeaderSize;
        }

        var reader = new Vp8LBitReader(data[start..]);
        var decoder = new ImageDecoder(configuration);
        decoder.DecodeMain(ref reader, width, height, argb[..(width * height)]);
    }

    /// <summary>The 5 codes of one prefix-code group, as offsets into the table store.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct Group
    {
        public int Green;
        public int Red;
        public int Blue;
        public int Alpha;
        public int Distance;

        /// <summary>Red, blue and alpha have one symbol each: a literal needs only the green lookup.</summary>
        public bool TrivialLiteral;
        public uint LiteralArgb;
    }

    private sealed class Transform
    {
        public int Type;
        public int Bits;
        public int Width;
        public uint[] Data = [];
        public int DataWidth;
    }

    /// <summary>Everything needed to decode one entropy-coded image.</summary>
    private sealed class EntropyImage
    {
        public Group[] Groups = [];
        public int[]? TileGroups;
        public int MetaBits;
        public int MetaWidth;
        public int CacheBits;
    }

    private sealed class ImageDecoder(ImagingConfiguration configuration)
    {
        private readonly Vp8LHuffman.Store _store = new();
        private readonly Vp8LHuffman.Store _scratch = new();
        private readonly byte[] _lengths = new byte[LiteralCount + LengthPrefixCount + (1 << MaxCacheBits)];
        private readonly List<Transform> _transforms = [];
        private uint[]? _savedRow;
        private TransformWorker? _worker;

        public void DecodeMain(ref Vp8LBitReader reader, int width, int height, Span<uint> argb)
        {
            var xsize = width;
            var seen = 0;
            while (reader.ReadBits(1) != 0)
            {
                var type = (int)reader.ReadBits(2);
                if ((seen & (1 << type)) != 0)
                {
                    throw new InvalidImageContentException("A VP8L transform occurs twice.");
                }

                seen |= 1 << type;
                var t = new Transform { Type = type, Width = xsize };
                switch (type)
                {
                    case TransformPredictor:
                    case TransformCrossColor:
                        t.Bits = (int)reader.ReadBits(3) + 2;
                        t.DataWidth = DivRoundUp(xsize, t.Bits);
                        t.Data = DecodeSubImage(ref reader, t.DataWidth, DivRoundUp(height, t.Bits));
                        break;
                    case TransformColorIndexing:
                    {
                        var size = (int)reader.ReadBits(8) + 1;
                        t.Bits = size > 16 ? 0 : size > 4 ? 1 : size > 2 ? 2 : 3;
                        var table = DecodeSubImage(ref reader, size, 1);
                        var palette = new uint[256];
                        palette[0] = table[0];
                        for (var i = 1; i < size; i++)
                        {
                            palette[i] = AddPixels(table[i], palette[i - 1]);
                        }

                        t.Data = palette;
                        xsize = DivRoundUp(xsize, t.Bits);
                        break;
                    }
                }

                _transforms.Add(t);
            }

            var image = ReadEntropyImage(ref reader, xsize, height, main: true);
            if (_transforms.Count == 0)
            {
                DecodePixels(ref reader, argb, default, xsize, height, image);
                return;
            }

            using var owner = configuration.Allocator.Allocate(checked(xsize * height * 4), clear: false);
            var residual = MemoryMarshal.Cast<byte, uint>(owner.Memory.Span)[..(xsize * height)];
            if (configuration.MaxDegreeOfParallelism < 2 || width * height < PipelinePixels)
            {
                DecodePixels(ref reader, residual, argb, xsize, height, image);
                return;
            }

            // The inverse transforms run on a second thread, a band behind the entropy decoding.
            unsafe
            {
                fixed (uint* r = residual)
                fixed (uint* a = argb)
                {
                    var worker = new TransformWorker(this, (nint)r, residual.Length, (nint)a, argb.Length, xsize, height);
                    _worker = worker;
                    try
                    {
                        DecodePixels(ref reader, residual, argb, xsize, height, image);
                        worker.Finish();
                    }
                    finally
                    {
                        worker.Dispose();
                        _worker = null;
                    }
                }
            }
        }

        private uint[] DecodeSubImage(ref Vp8LBitReader reader, int width, int height)
        {
            var image = ReadEntropyImage(ref reader, width, height, main: false);
            var data = new uint[width * height];
            DecodePixels(ref reader, data, default, width, height, image);
            return data;
        }

        private EntropyImage ReadEntropyImage(ref Vp8LBitReader reader, int width, int height, bool main)
        {
            var image = new EntropyImage();
            if (reader.ReadBits(1) != 0)
            {
                image.CacheBits = (int)reader.ReadBits(4);
                if (image.CacheBits is < 1 or > MaxCacheBits)
                {
                    throw new InvalidImageContentException($"A VP8L colour cache of {image.CacheBits} bits is out of range.");
                }
            }

            var groupCount = 1;
            bool[]? used = null;
            if (main && reader.ReadBits(1) != 0)
            {
                image.MetaBits = (int)reader.ReadBits(3) + 2;
                image.MetaWidth = DivRoundUp(width, image.MetaBits);
                var meta = DecodeSubImage(ref reader, image.MetaWidth, DivRoundUp(height, image.MetaBits));
                var tiles = new int[meta.Length];
                groupCount = 0;
                for (var i = 0; i < meta.Length; i++)
                {
                    var g = (int)((meta[i] >> 8) & 0xFFFF);
                    tiles[i] = g;
                    groupCount = Math.Max(groupCount, g + 1);
                }

                // Only the groups the entropy image refers to get tables; the others are parsed
                // and checked, then dropped.
                used = new bool[groupCount];
                foreach (var g in tiles)
                {
                    used[g] = true;
                }

                var remap = new int[groupCount];
                var next = 0;
                for (var g = 0; g < groupCount; g++)
                {
                    remap[g] = used[g] ? next++ : -1;
                }

                for (var i = 0; i < tiles.Length; i++)
                {
                    tiles[i] = remap[tiles[i]];
                }

                image.TileGroups = tiles;
                image.Groups = new Group[next];
            }
            else
            {
                image.Groups = new Group[1];
            }

            var greenSize = LiteralCount + LengthPrefixCount + (image.CacheBits > 0 ? 1 << image.CacheBits : 0);
            var index = 0;
            for (var g = 0; g < groupCount; g++)
            {
                if (used is not null && !used[g])
                {
                    for (var k = 0; k < 5; k++)
                    {
                        ReadCode(ref reader, k == 0 ? greenSize : k == 4 ? DistancePrefixCount : LiteralCount, build: false, out _);
                    }

                    continue;
                }

                ref var group = ref image.Groups[index++];
                group.Green = ReadCode(ref reader, greenSize, build: true, out _);
                group.Red = ReadCode(ref reader, LiteralCount, build: true, out var red);
                group.Blue = ReadCode(ref reader, LiteralCount, build: true, out var blue);
                group.Alpha = ReadCode(ref reader, LiteralCount, build: true, out var alpha);
                group.Distance = ReadCode(ref reader, DistancePrefixCount, build: true, out _);
                if (red >= 0 && blue >= 0 && alpha >= 0)
                {
                    group.TrivialLiteral = true;
                    group.LiteralArgb = ((uint)alpha << 24) | ((uint)red << 16) | (uint)blue;
                }
            }

            if (reader.Overrun)
            {
                throw new InvalidImageContentException("The VP8L bitstream ends inside its prefix codes.");
            }

            return image;
        }

        /// <summary>Reads one prefix code; returns its table offset (or 0 when not built).</summary>
        private int ReadCode(ref Vp8LBitReader reader, int alphabetSize, bool build, out int singleSymbol)
        {
            var lengths = _lengths.AsSpan(0, alphabetSize);
            lengths.Clear();
            if (reader.ReadBits(1) != 0)
            {
                // Simple code: one or two symbols.
                var count = (int)reader.ReadBits(1) + 1;
                var first8 = reader.ReadBits(1) != 0;
                var s0 = (int)reader.ReadBits(first8 ? 8 : 1);
                if (s0 >= alphabetSize)
                {
                    throw new InvalidImageContentException("A VP8L prefix code has a symbol outside its alphabet.");
                }

                lengths[s0] = 1;
                if (count == 2)
                {
                    var s1 = (int)reader.ReadBits(8);
                    if (s1 >= alphabetSize)
                    {
                        throw new InvalidImageContentException("A VP8L prefix code has a symbol outside its alphabet.");
                    }

                    lengths[s1] = 1;
                }
            }
            else
            {
                ReadCodeLengths(ref reader, lengths);
            }

            singleSymbol = -1;
            if (!build)
            {
                if (!Vp8LHuffman.IsValid(lengths))
                {
                    throw new InvalidImageContentException("A VP8L prefix code is not a valid code.");
                }

                return 0;
            }

            var offset = Vp8LHuffman.Build(_store, lengths, Vp8LHuffman.RootBits, out singleSymbol);
            if (offset < 0)
            {
                throw new InvalidImageContentException("A VP8L prefix code is not a valid code.");
            }

            return offset;
        }

        private void ReadCodeLengths(ref Vp8LBitReader reader, Span<byte> lengths)
        {
            Span<byte> codeLengthLengths = stackalloc byte[CodeLengthCodes];
            codeLengthLengths.Clear();
            var count = (int)reader.ReadBits(4) + 4;
            var order = CodeLengthOrder;
            for (var i = 0; i < count; i++)
            {
                codeLengthLengths[order[i]] = (byte)reader.ReadBits(3);
            }

            // The code-length code lives in its own scratch store, reused for every code.
            _scratch.Used = 0;
            _scratch.Singles.Clear();
            var table = Vp8LHuffman.Build(_scratch, codeLengthLengths, Vp8LHuffman.RootBits, out _);
            if (table < 0)
            {
                throw new InvalidImageContentException("A VP8L code-length code is not a valid code.");
            }

            var alphabetSize = lengths.Length;
            int maxSymbol;
            if (reader.ReadBits(1) != 0)
            {
                var lengthBits = 2 + 2 * (int)reader.ReadBits(3);
                maxSymbol = 2 + (int)reader.ReadBits(lengthBits);
                if (maxSymbol > alphabetSize)
                {
                    throw new InvalidImageContentException("A VP8L prefix code has more code lengths than symbols.");
                }
            }
            else
            {
                maxSymbol = alphabetSize;
            }

            var previous = 8;
            var symbol = 0;
            ref var codes = ref _scratch.Table[table];
            while (symbol < alphabetSize)
            {
                if (maxSymbol-- == 0)
                {
                    break;
                }

                reader.Refill();
                var code = reader.ReadSymbol(ref codes);
                if (code < 16)
                {
                    lengths[symbol++] = (byte)code;
                    if (code != 0)
                    {
                        previous = code;
                    }

                    continue;
                }

                var repeat = code switch
                {
                    16 => 3 + (int)reader.ReadBits(2),
                    17 => 3 + (int)reader.ReadBits(3),
                    _ => 11 + (int)reader.ReadBits(7),
                };

                if (symbol + repeat > alphabetSize)
                {
                    throw new InvalidImageContentException("A VP8L code-length run passes the end of the alphabet.");
                }

                lengths.Slice(symbol, repeat).Fill(code == 16 ? (byte)previous : (byte)0);
                symbol += repeat;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int ReadLengthOrDistance(ref Vp8LBitReader reader, int prefix)
        {
            if (prefix < 4)
            {
                return prefix + 1;
            }

            var extra = (prefix - 2) >> 1;
            var offset = (2 + (prefix & 1)) << extra;
            return offset + (int)reader.ReadBits(extra) + 1;
        }

        /// <summary>
        /// Decodes the entropy-coded pixels into <paramref name="data"/>. When
        /// <paramref name="output"/> is not empty, the transforms are applied to every completed
        /// band of rows from <paramref name="data"/> into it.
        /// </summary>
        private void DecodePixels(ref Vp8LBitReader reader, Span<uint> data, Span<uint> output, int width, int height, EntropyImage image)
        {
            var end = width * height;
            var cacheBits = image.CacheBits;
            var cache = cacheBits > 0 ? new uint[1 << cacheBits] : [];
            var groups = image.Groups;
            var tiles = image.TileGroups;
            var metaBits = image.MetaBits;
            var metaWidth = image.MetaWidth;
            var mask = tiles is null ? -1 : (1 << metaBits) - 1;

            ref var tables = ref MemoryMarshal.GetArrayDataReference(_store.Table);
            ref var pixels = ref MemoryMarshal.GetReference(data);
            var pos = 0;
            var col = 0;
            var row = 0;
            var lastCached = 0;
            var doneRows = 0;
            var transforms = !output.IsEmpty;
            ref var group = ref groups[0];

            while (pos < end)
            {
                if ((col & mask) == 0 && tiles is not null)
                {
                    group = ref groups[tiles[(row >> metaBits) * metaWidth + (col >> metaBits)]];
                }

                reader.Refill();
                var code = reader.ReadSymbol(ref Unsafe.Add(ref tables, group.Green));
                if (code < LiteralCount)
                {
                    uint pixel;
                    if (group.TrivialLiteral)
                    {
                        pixel = group.LiteralArgb | ((uint)code << 8);
                    }
                    else
                    {
                        var red = reader.ReadSymbol(ref Unsafe.Add(ref tables, group.Red));
                        reader.Refill();
                        var blue = reader.ReadSymbol(ref Unsafe.Add(ref tables, group.Blue));
                        var alpha = reader.ReadSymbol(ref Unsafe.Add(ref tables, group.Alpha));
                        pixel = ((uint)alpha << 24) | ((uint)red << 16) | ((uint)code << 8) | (uint)blue;
                    }

                    Unsafe.Add(ref pixels, pos++) = pixel;
                    if (++col == width)
                    {
                        col = 0;
                        row++;
                        if (row - doneRows >= BandRows || row == height)
                        {
                            Flush(ref reader, data, output, width, height, doneRows, row, transforms);
                            doneRows = row;
                        }
                    }
                }
                else if (code < LiteralCount + LengthPrefixCount)
                {
                    var length = ReadLengthOrDistance(ref reader, code - LiteralCount);
                    reader.Refill();
                    var distanceSymbol = reader.ReadSymbol(ref Unsafe.Add(ref tables, group.Distance));
                    var distance = PlaneCodeToDistance(width, ReadLengthOrDistance(ref reader, distanceSymbol));
                    if (distance > pos || length > end - pos)
                    {
                        throw new InvalidImageContentException("A VP8L backward reference points outside the image.");
                    }

                    CopyPixels(ref Unsafe.Add(ref pixels, pos), distance, length);
                    pos += length;
                    col += length;
                    if (col >= width)
                    {
                        row += col / width;
                        col %= width;
                        if (row - doneRows >= BandRows || row == height)
                        {
                            Flush(ref reader, data, output, width, height, doneRows, row, transforms);
                            doneRows = row;
                        }
                    }

                    if (tiles is not null && pos < end)
                    {
                        group = ref groups[tiles[(row >> metaBits) * metaWidth + (col >> metaBits)]];
                    }
                }
                else
                {
                    ref var c = ref MemoryMarshal.GetArrayDataReference(cache);
                    for (; lastCached < pos; lastCached++)
                    {
                        var p = Unsafe.Add(ref pixels, lastCached);
                        Unsafe.Add(ref c, CacheHash(p, cacheBits)) = p;
                    }

                    Unsafe.Add(ref pixels, pos++) = cache[code - LiteralCount - LengthPrefixCount];
                    if (++col == width)
                    {
                        col = 0;
                        row++;
                        if (row - doneRows >= BandRows || row == height)
                        {
                            Flush(ref reader, data, output, width, height, doneRows, row, transforms);
                            doneRows = row;
                        }
                    }
                }
            }

            if (reader.Overrun)
            {
                throw new InvalidImageContentException("The VP8L bitstream ends inside its pixel data.");
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void CopyPixels(ref uint dst, int distance, int length)
        {
            if (distance >= length)
            {
                MemoryMarshal.CreateReadOnlySpan(ref Unsafe.Subtract(ref dst, distance), length).CopyTo(MemoryMarshal.CreateSpan(ref dst, length));
            }
            else if (distance == 1)
            {
                MemoryMarshal.CreateSpan(ref dst, length).Fill(Unsafe.Subtract(ref dst, 1));
            }
            else
            {
                for (var i = 0; i < length; i++)
                {
                    Unsafe.Add(ref dst, i) = Unsafe.Add(ref dst, i - distance);
                }
            }
        }

        private void Flush(ref Vp8LBitReader reader, Span<uint> data, Span<uint> output, int width, int height, int y0, int y1, bool transforms)
        {
            if (reader.Overrun)
            {
                throw new InvalidImageContentException("The VP8L bitstream ends inside its pixel data.");
            }

            if (_worker is not null)
            {
                _worker.Publish(y1);
            }
            else if (transforms)
            {
                ApplyTransforms(data, output, width, y0, y1);
            }
        }

        /// <summary>Applies the inverse transforms to bands of rows as the entropy decoding publishes them.</summary>
        private sealed class TransformWorker : IDisposable
        {
            private readonly ImageDecoder _owner;
            private readonly nint _residual;
            private readonly int _residualLength;
            private readonly nint _argb;
            private readonly int _argbLength;
            private readonly int _packedWidth;
            private readonly int _height;
            private readonly SemaphoreSlim _signal = new(0);
            private readonly Task _task;
            private int _published;
            private volatile bool _stop;

            public TransformWorker(ImageDecoder owner, nint residual, int residualLength, nint argb, int argbLength, int packedWidth, int height)
            {
                _owner = owner;
                _residual = residual;
                _residualLength = residualLength;
                _argb = argb;
                _argbLength = argbLength;
                _packedWidth = packedWidth;
                _height = height;
                _task = Task.Run(Run);
            }

            public void Publish(int rows)
            {
                Volatile.Write(ref _published, rows);
                _signal.Release();
            }

            /// <summary>Waits until every published row is transformed.</summary>
            public void Finish()
            {
                try
                {
                    _task.Wait();
                }
                catch (AggregateException e) when (e.InnerExceptions.Count == 1)
                {
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(e.InnerExceptions[0]);
                }
            }

            /// <summary>Stops the worker and waits for it, so that it no longer touches the buffers.</summary>
            public void Dispose()
            {
                _stop = true;
                _signal.Release();
                try
                {
                    _task.Wait();
                }
                catch (AggregateException)
                {
                    // Already reported by Finish, or superseded by the decoder's own error.
                }

                _signal.Dispose();
            }

            private unsafe void Run()
            {
                var done = 0;
                while (done < _height)
                {
                    _signal.Wait();
                    if (_stop)
                    {
                        return;
                    }

                    var target = Volatile.Read(ref _published);
                    var residual = new ReadOnlySpan<uint>((void*)_residual, _residualLength);
                    var argb = new Span<uint>((void*)_argb, _argbLength);
                    while (done < target)
                    {
                        var end = Math.Min(target, done + BandRows);
                        _owner.ApplyTransforms(residual, argb, _packedWidth, done, end);
                        done = end;
                    }
                }
            }
        }

        /// <summary>Applies the inverse transforms, last to first, to rows [y0, y1).</summary>
        private void ApplyTransforms(ReadOnlySpan<uint> residual, Span<uint> argb, int packedWidth, int y0, int y1)
        {
            var width = _transforms[0].Width;
            for (var i = _transforms.Count - 1; i >= 0; i--)
            {
                var t = _transforms[i];
                var first = i == _transforms.Count - 1;
                var srcStride = first ? packedWidth : width;
                ReadOnlySpan<uint> source = first ? residual : argb;
                var w = t.Width;
                switch (t.Type)
                {
                    case TransformSubtractGreen:
                        for (var y = y0; y < y1; y++)
                        {
                            Vp8LTransforms.AddGreen(source.Slice(y * srcStride, w), argb.Slice(y * width, w));
                        }

                        break;
                    case TransformCrossColor:
                        for (var y = y0; y < y1; y++)
                        {
                            Vp8LTransforms.InverseCrossColor(source.Slice(y * srcStride, w), argb.Slice(y * width, w), t.Data.AsSpan((y >> t.Bits) * t.DataWidth, t.DataWidth), t.Bits);
                        }

                        break;
                    case TransformPredictor:
                    {
                        var saved = i > 0;
                        if (saved && _savedRow is null)
                        {
                            _savedRow = new uint[w];
                        }

                        for (var y = y0; y < y1; y++)
                        {
                            ReadOnlySpan<uint> above = y == 0 ? default : y == y0 && saved ? _savedRow : argb.Slice((y - 1) * width, w);
                            Vp8LTransforms.InversePredictor(source.Slice(y * srcStride, w), argb.Slice(y * width, w), above, t.Data.AsSpan((y >> t.Bits) * t.DataWidth, t.DataWidth), t.Bits);
                        }

                        if (saved)
                        {
                            argb.Slice((y1 - 1) * width, w).CopyTo(_savedRow);
                        }

                        break;
                    }

                    case TransformColorIndexing:
                    {
                        var packed = DivRoundUp(w, t.Bits);
                        for (var y = y0; y < y1; y++)
                        {
                            Vp8LTransforms.ExpandColorIndex(source.Slice(y * srcStride, packed), argb.Slice(y * width, w), w, t.Data, t.Bits);
                        }

                        break;
                    }
                }
            }
        }
    }
}
