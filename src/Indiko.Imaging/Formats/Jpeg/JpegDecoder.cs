using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Indiko.Imaging.Memory;

namespace Indiko.Imaging.Formats.Jpeg;

/// <summary>
/// Decodes JPEG (ITU-T T.81): baseline and extended sequential and progressive, Huffman and
/// arithmetic coded, at 8 bits of precision into 8-bit pixels and at 12 into 16-bit pixels.
/// Entropy decoding fills coefficient buffers; the inverse transforms, upsampling and colour
/// conversion then run in parallel.
/// </summary>
internal sealed class JpegDecoder
{
    private readonly LoadOptions _options;
    private readonly ushort[][] _quant = new ushort[4][];
    private readonly HuffmanDecodeTable?[] _dc = new HuffmanDecodeTable?[4];
    private readonly HuffmanDecodeTable?[] _ac = new HuffmanDecodeTable?[4];
    private readonly JpegMetadataReader _reader;
    private ImageMetadata _metadata = new();
    private JpegComponent[] _components = [];
    private int _restartInterval;
    private int _width, _height, _precision;
    private bool _progressive;
    private int _hMax, _vMax, _mcusX, _mcusY;
    private int _adobeTransform = -1;
    private bool _jfif;
    private int _eobRun;
    private bool _arithmetic;
    private readonly byte[] _dcLower = [0, 0, 0, 0];
    private readonly byte[] _dcUpper = [1, 1, 1, 1];
    private readonly byte[] _acKx = [5, 5, 5, 5];

    private JpegDecoder(LoadOptions options)
    {
        _options = options;
        _reader = new JpegMetadataReader(options);
    }

    public static Image Decode(ReadOnlyMemory<byte> data, LoadOptions options) => new JpegDecoder(options).Run(data);

    /// <summary>
    /// Decode with the colour model given by the container rather than by markers, as TIFF does
    /// for its JPEG-compressed strips and tiles. Ignored when the component count does not fit.
    /// </summary>
    internal static Image Decode(ReadOnlyMemory<byte> data, LoadOptions options, JpegColor color) =>
        new JpegDecoder(options) { _colorOverride = color }.Run(data);

    private JpegColor? _colorOverride;

    private Image Run(ReadOnlyMemory<byte> memory)
    {
        Read(memory);
        _metadata = _reader.Finish();
        return Output();
    }

    /// <summary>
    /// Read the stream up to quantised coefficients, without the inverse transforms: what a
    /// lossless transform works on (<see cref="JpegTransform"/>).
    /// </summary>
    internal static JpegDecoder ReadCoefficients(ReadOnlyMemory<byte> data, LoadOptions options)
    {
        var decoder = new JpegDecoder(options);
        decoder.Read(data);
        return decoder;
    }

    internal JpegComponent[] Components => _components;

    internal ushort[]?[] QuantizationTables => _quant;

    internal (int Width, int Height, int Precision, int HMax, int VMax) Frame => (_width, _height, _precision, _hMax, _vMax);

    private void Read(ReadOnlyMemory<byte> memory)
    {
        var data = memory.Span;
        if (data.Length < 4 || data[0] != 0xFF || data[1] != 0xD8)
        {
            throw new InvalidImageContentException("The data does not start with a JPEG SOI marker.");
        }

        var position = 2;
        var sawScan = false;
        while (position < data.Length)
        {
            if (data[position] != 0xFF)
            {
                position++;
                continue;
            }

            var marker = data[position + 1 < data.Length ? position + 1 : position];
            position += 2;
            if (marker is 0xFF)
            {
                position--;
                continue;
            }

            if (marker is 0x00 or 0x01 || marker is >= 0xD0 and <= 0xD7)
            {
                continue;
            }

            if (marker == 0xD9)
            {
                break;
            }

            if (position + 2 > data.Length)
            {
                break;
            }

            var length = BinaryPrimitives.ReadUInt16BigEndian(data[position..]);
            if (length < 2 || position + length > data.Length)
            {
                if (sawScan && _options.Integrity != DecodeIntegrity.Strict)
                {
                    break;
                }

                throw new InvalidImageContentException($"JPEG segment 0x{marker:X2} at offset {position - 2} runs past the end.");
            }

            var body = data.Slice(position + 2, length - 2);
            var next = position + length;
            if (marker != 0xDA)
            {
                _reader.Segment(marker, body);
            }

            switch (marker)
            {
                case 0xC0 or 0xC1 or 0xC2:
                    ReadFrame(body, progressive: marker == 0xC2);
                    break;
                case 0xC3 or 0xC5 or 0xC6 or 0xC7 or 0xCB or 0xCD or 0xCE or 0xCF:
                    throw new ImageFormatNotSupportedException($"JPEG process SOF{marker - 0xC0} (lossless or hierarchical) is not supported.");
                case 0xC9 or 0xCA:
                    _arithmetic = true;
                    ReadFrame(body, progressive: marker == 0xCA);
                    break;
                case 0xCC:
                    ReadArithmeticConditioning(body);
                    break;
                case 0xC4:
                    ReadHuffman(body);
                    break;
                case 0xDB:
                    ReadQuantization(body);
                    break;
                case 0xDD:
                    if (body.Length < 2)
                    {
                        throw new InvalidImageContentException("The JPEG restart interval segment is truncated.");
                    }

                    _restartInterval = BinaryPrimitives.ReadUInt16BigEndian(body);
                    break;
                case 0xDA:
                    sawScan = true;
                    next = DecodeScan(data, body, next);
                    break;
                case 0xE0:
                    ReadJfif(body);
                    break;
                case 0xEE:
                    if (body.Length >= 12 && body.StartsWith("Adobe"u8))
                    {
                        _adobeTransform = body[11];
                    }

                    break;
            }

            position = next;
        }

        if (_components.Length == 0)
        {
            throw new InvalidImageContentException("The JPEG has no frame header.");
        }

        if (!sawScan)
        {
            throw new InvalidImageContentException("The JPEG has no scan.");
        }

        DecodePendingScans(memory);
    }

    // ---------------- segments ----------------

    private void ReadFrame(ReadOnlySpan<byte> body, bool progressive)
    {
        if (_components.Length > 0)
        {
            throw new InvalidImageContentException("The JPEG has more than one frame header.");
        }

        if (body.Length < 6)
        {
            throw new InvalidImageContentException("The JPEG frame header is truncated.");
        }

        _precision = body[0];
        _height = BinaryPrimitives.ReadUInt16BigEndian(body[1..]);
        _width = BinaryPrimitives.ReadUInt16BigEndian(body[3..]);
        var count = body[5];
        if (_precision is not (8 or 12))
        {
            throw new InvalidImageContentException($"A JPEG of the DCT processes has 8 or 12 bits of precision, not {_precision}.");
        }

        if (_width == 0 || _height == 0 || count is 0 or > 4 || body.Length < 6 + count * 3)
        {
            throw new InvalidImageContentException($"The JPEG frame header is invalid: {_width}×{_height}, {count} components.");
        }

        // The coefficients are held at full size whatever the output size, from the next lines on.
        new PixelBudget(_options).Claim(_width, _height, _precision == 12 ? PixelFormat.Rgb16 : PixelFormat.Rgb8);

        _progressive = progressive;
        _components = new JpegComponent[count];
        for (var i = 0; i < count; i++)
        {
            var c = body.Slice(6 + i * 3, 3);
            var h = c[1] >> 4;
            var v = c[1] & 15;
            if (h is 0 or > 4 || v is 0 or > 4 || c[2] > 3)
            {
                throw new InvalidImageContentException("A JPEG component has invalid sampling factors or table.");
            }

            _components[i] = new JpegComponent { Id = c[0], H = h, V = v, QuantTable = c[2] };
        }

        _hMax = _components.Max(c => c.H);
        _vMax = _components.Max(c => c.V);
        _mcusX = (_width + 8 * _hMax - 1) / (8 * _hMax);
        _mcusY = (_height + 8 * _vMax - 1) / (8 * _vMax);
        foreach (var c in _components)
        {
            c.BlocksPerLine = _mcusX * c.H;
            c.BlocksPerColumn = _mcusY * c.V;
            c.Width = (_width * c.H + _hMax - 1) / _hMax;
            c.Height = (_height * c.V + _vMax - 1) / _vMax;
            var count64 = (long)c.BlocksPerLine * c.BlocksPerColumn * 64;
            if (count64 > Array.MaxLength)
            {
                throw new InvalidImageContentException("The JPEG is too large.");
            }

            c.Coefficients = new short[count64];
        }
    }

    /// <summary>DAC: conditioning bounds for DC statistics, K for AC (T.81 B.2.4.3).</summary>
    private void ReadArithmeticConditioning(ReadOnlySpan<byte> body)
    {
        for (var i = 0; i + 1 < body.Length; i += 2)
        {
            var cls = body[i] >> 4;
            var id = body[i] & 3;
            var value = body[i + 1];
            if (cls == 0)
            {
                _dcLower[id] = (byte)(value & 15);
                _dcUpper[id] = (byte)(value >> 4);
            }
            else
            {
                _acKx[id] = value;
            }
        }
    }

    private void ReadQuantization(ReadOnlySpan<byte> body)
    {
        while (body.Length > 0)
        {
            var precision = body[0] >> 4;
            var id = body[0] & 3;
            var size = precision == 0 ? 64 : 128;
            if (body.Length < 1 + size)
            {
                throw new InvalidImageContentException("A JPEG quantisation table is truncated.");
            }

            var table = new ushort[64];
            for (var k = 0; k < 64; k++)
            {
                var value = precision == 0 ? body[1 + k] : BinaryPrimitives.ReadUInt16BigEndian(body[(1 + k * 2)..]);
                table[JpegConstants.NaturalOrder[k]] = value;
            }

            _quant[id] = table;
            body = body[(1 + size)..];
        }
    }

    private void ReadHuffman(ReadOnlySpan<byte> body)
    {
        while (body.Length >= 17)
        {
            var cls = body[0] >> 4;
            var id = body[0] & 3;
            var counts = body.Slice(1, 16);
            var total = 0;
            foreach (var n in counts)
            {
                total += n;
            }

            if (total > 256 || body.Length < 17 + total)
            {
                throw new InvalidImageContentException("A JPEG Huffman table is invalid.");
            }

            var table = new HuffmanDecodeTable(counts, body.Slice(17, total));
            if (cls == 0)
            {
                _dc[id] = table;
            }
            else
            {
                _ac[id] = table;
            }

            body = body[(17 + total)..];
        }
    }

    private void ReadJfif(ReadOnlySpan<byte> body)
    {
        if (body.Length < 12 || !body.StartsWith("JFIF\0"u8))
        {
            return;
        }

        _jfif = true;
    }

    // ---------------- scans ----------------

    private int DecodeScan(ReadOnlySpan<byte> data, ReadOnlySpan<byte> header, int start)
    {
        if (_components.Length == 0)
        {
            throw new InvalidImageContentException("A JPEG scan comes before the frame header.");
        }

        var count = header.Length > 0 ? header[0] : 0;
        if (count is 0 or > 4 || header.Length < 4 + count * 2)
        {
            throw new InvalidImageContentException("A JPEG scan header is invalid.");
        }

        var scan = new JpegComponent[count];
        for (var i = 0; i < count; i++)
        {
            var id = header[1 + i * 2];
            var tables = header[2 + i * 2];
            if (tables >> 4 > 3 || (tables & 15) > 3)
            {
                throw new InvalidImageContentException("A JPEG scan refers to a Huffman table that cannot exist.");
            }

            var component = Array.Find(_components, c => c.Id == id)
                ?? throw new InvalidImageContentException($"A JPEG scan refers to unknown component {id}.");
            component.DcTable = _dc[tables >> 4];
            component.AcTable = _ac[tables & 15];
            component.DcTableId = tables >> 4;
            component.AcTableId = tables & 15;
            component.DcPredictor = 0;
            scan[i] = component;
        }

        var ss = header[1 + count * 2];
        var se = header[2 + count * 2];
        var ah = header[3 + count * 2] >> 4;
        var al = header[3 + count * 2] & 15;
        _eobRun = 0;

        if (!_progressive)
        {
            // Fixed for the sequential processes; what a file writes there is ignored.
            (ss, se, ah, al) = (0, 63, 0, 0);
        }
        else if (se > 63 || ss > se || (ss == 0 && se != 0) || ah > 13 || al > 13)
        {
            // T.81 G.1.1.1.1: a band within the 64 coefficients, the DC alone or AC alone.
            if (_options.Integrity != DecodeIntegrity.TolerateImageData)
            {
                throw new InvalidImageContentException($"A progressive JPEG scan has an invalid band: Ss {ss}, Se {se}, Ah {ah}, Al {al}.");
            }

            return NextMarker(data, start);
        }

        if (_arithmetic)
        {
            return DecodeArithmeticScan(data, scan, ss, se, ah, al, start);
        }

        var reader = new JpegBitReader(data, start);
        try
        {
            if (count == 1)
            {
                DecodeNonInterleaved(ref reader, scan[0], ss, se, ah, al);
            }
            else
            {
                DecodeInterleaved(ref reader, scan, ss, se, ah, al);
            }
        }
        catch (IndexOutOfRangeException e)
        {
            // Corrupt entropy data that runs off a table: keep what was decoded, if allowed.
            if (_options.Integrity != DecodeIntegrity.TolerateImageData)
            {
                throw new InvalidImageContentException("The JPEG entropy-coded data is damaged.", e);
            }
        }

        // Continue at the marker that ended the scan.
        var position = reader.Position;
        while (position + 1 < data.Length && !(data[position] == 0xFF && data[position + 1] is not (0x00 or (>= 0xD0 and <= 0xD7))))
        {
            position++;
        }

        return position;
    }

    private void DecodeInterleaved(ref JpegBitReader reader, JpegComponent[] scan, int ss, int se, int ah, int al)
    {
        var restart = _restartInterval;
        var todo = restart;
        for (var my = 0; my < _mcusY; my++)
        {
            for (var mx = 0; mx < _mcusX; mx++)
            {
                if (restart > 0 && todo-- == 0)
                {
                    reader.Restart();
                    foreach (var c in scan)
                    {
                        c.DcPredictor = 0;
                    }

                    _eobRun = 0;
                    todo = restart - 1;
                }

                foreach (var c in scan)
                {
                    for (var v = 0; v < c.V; v++)
                    {
                        for (var h = 0; h < c.H; h++)
                        {
                            var block = c.Coefficients.AsSpan(((my * c.V + v) * c.BlocksPerLine + mx * c.H + h) * 64, 64);
                            DecodeBlock(ref reader, c, block, ss, se, ah, al);
                        }
                    }
                }
            }
        }
    }

    private void DecodeNonInterleaved(ref JpegBitReader reader, JpegComponent c, int ss, int se, int ah, int al)
    {
        // A single-component scan covers only the blocks that hold component samples, not the MCU padding.
        var columns = (c.Width + 7) / 8;
        var rows = (c.Height + 7) / 8;
        var restart = _restartInterval;
        var todo = restart;
        for (var by = 0; by < rows; by++)
        {
            for (var bx = 0; bx < columns; bx++)
            {
                if (restart > 0 && todo-- == 0)
                {
                    reader.Restart();
                    c.DcPredictor = 0;
                    _eobRun = 0;
                    todo = restart - 1;
                }

                DecodeBlock(ref reader, c, c.Coefficients.AsSpan((by * c.BlocksPerLine + bx) * 64, 64), ss, se, ah, al);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void DecodeBlock(ref JpegBitReader reader, JpegComponent c, Span<short> block, int ss, int se, int ah, int al)
    {
        if (!_progressive)
        {
            DecodeSequential(ref reader, c, block);
        }
        else if (ss == 0)
        {
            if (ah == 0)
            {
                var t = reader.Decode(c.DcTable ?? throw MissingTable());
                c.DcPredictor += reader.ReceiveExtend(t);
                block[0] = (short)(c.DcPredictor << al);
            }
            else if (reader.ReadBit() != 0)
            {
                block[0] |= (short)(1 << al);
            }
        }
        else if (ah == 0)
        {
            DecodeAcFirst(ref reader, c, block, ss, se, al);
        }
        else
        {
            DecodeAcRefine(ref reader, c, block, ss, se, al);
        }
    }

    private static InvalidImageContentException MissingTable() => new("A JPEG scan uses a Huffman table that was never defined.");

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void DecodeSequential(ref JpegBitReader reader, JpegComponent c, Span<short> block)
    {
        var dc = c.DcTable ?? throw MissingTable();
        var ac = c.AcTable ?? throw MissingTable();
        ref var b = ref MemoryMarshal.GetReference(block);
        ref var natural = ref MemoryMarshal.GetArrayDataReference(JpegConstants.NaturalOrder);

        var t = reader.Decode(dc);
        c.DcPredictor += reader.ReceiveExtend(t);
        b = (short)c.DcPredictor;

        for (var k = 1; k < 64; k++)
        {
            int r, s, value;
            var fast = reader.DecodeFastAc(ac);
            if (fast != 0)
            {
                r = (fast >> 8) & 15;
                s = (fast >> 12) & 15;
                value = fast >> 16;
            }
            else
            {
                var rs = reader.Decode(ac);
                r = rs >> 4;
                s = rs & 15;
                value = s != 0 ? reader.ReceiveExtend(s) : 0;
            }

            if (s != 0)
            {
                k += r;
                Unsafe.Add(ref b, Unsafe.Add(ref natural, k & 0x7F)) = (short)value;
            }
            else if (r == 15)
            {
                k += 15;
            }
            else
            {
                break;
            }
        }
    }

    private void DecodeAcFirst(ref JpegBitReader reader, JpegComponent c, Span<short> block, int ss, int se, int al)
    {
        if (_eobRun > 0)
        {
            _eobRun--;
            return;
        }

        var ac = c.AcTable ?? throw MissingTable();
        for (var k = ss; k <= se; k++)
        {
            var rs = reader.Decode(ac);
            var r = rs >> 4;
            var s = rs & 15;
            if (s != 0)
            {
                k += r;
                if (k > 63)
                {
                    break;
                }

                block[JpegConstants.NaturalOrder[k]] = (short)(reader.ReceiveExtend(s) * (1 << al));
            }
            else if (r < 15)
            {
                _eobRun = (1 << r) - 1;
                if (r > 0)
                {
                    _eobRun += reader.ReadBits(r);
                }

                break;
            }
            else
            {
                k += 15;
            }
        }
    }

    /// <summary>Successive-approximation refinement of AC coefficients (T.81 G.1.2.3).</summary>
    private void DecodeAcRefine(ref JpegBitReader reader, JpegComponent c, Span<short> block, int ss, int se, int al)
    {
        var p1 = 1 << al;
        var m1 = -1 << al;
        var k = ss;
        var ac = c.AcTable ?? throw MissingTable();

        if (_eobRun == 0)
        {
            for (; k <= se; k++)
            {
                var rs = reader.Decode(ac);
                var r = rs >> 4;
                var s = rs & 15;
                var value = 0;
                if (s != 0)
                {
                    value = reader.ReadBit() != 0 ? p1 : m1;
                }
                else if (r != 15)
                {
                    _eobRun = 1 << r;
                    if (r > 0)
                    {
                        _eobRun += reader.ReadBits(r);
                    }

                    break;
                }

                // Skip r zero coefficients, refining every non-zero one passed on the way.
                while (k <= se)
                {
                    ref var coefficient = ref block[JpegConstants.NaturalOrder[k]];
                    if (coefficient != 0)
                    {
                        Refine(ref reader, ref coefficient, p1, m1);
                    }
                    else
                    {
                        if (r == 0)
                        {
                            break;
                        }

                        r--;
                    }

                    k++;
                }

                if (value != 0 && k <= se)
                {
                    block[JpegConstants.NaturalOrder[k]] = (short)value;
                }
            }
        }

        if (_eobRun > 0)
        {
            for (; k <= se; k++)
            {
                ref var coefficient = ref block[JpegConstants.NaturalOrder[k]];
                if (coefficient != 0)
                {
                    Refine(ref reader, ref coefficient, p1, m1);
                }
            }

            _eobRun--;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Refine(ref JpegBitReader reader, ref short coefficient, int p1, int m1)
    {
        if (reader.ReadBit() != 0 && (coefficient & p1) == 0)
        {
            coefficient += (short)(coefficient >= 0 ? p1 : m1);
        }
    }

    // ---------------- arithmetic coding (T.81 F.2.4 and G.2) ----------------

    /// <summary>Progressive arithmetic scans waiting to be decoded, in file order.</summary>
    private List<ArithmeticScan>? _pendingScans;

    private const long ParallelScanPixels = 1 << 20;

    private int DecodeArithmeticScan(ReadOnlySpan<byte> data, JpegComponent[] scan, int ss, int se, int ah, int al, int start)
    {
        var job = new ArithmeticScan(this, scan, ss, se, ah, al, start);

        // Scans of a progressive image are independent unless they share a component and a band
        // of coefficients. Large images collect them and decode them in parallel at the end; the
        // end of each scan is found by looking for the next marker, without decoding.
        if (_progressive && _options.Configuration.MaxDegreeOfParallelism > 1 && (long)_width * _height >= ParallelScanPixels)
        {
            (_pendingScans ??= []).Add(job);
            return NextMarker(data, start);
        }

        return NextMarker(data, job.Decode(data));
    }

    /// <summary>The position of the first marker at or after <paramref name="position"/> that ends entropy-coded data.</summary>
    private static int NextMarker(ReadOnlySpan<byte> data, int position)
    {
        while (position + 1 < data.Length)
        {
            var found = data[position..^1].IndexOf((byte)0xFF);
            if (found < 0)
            {
                return data.Length - 1;
            }

            position += found;
            if (data[position + 1] is not (0x00 or (>= 0xD0 and <= 0xD7)))
            {
                return position;
            }

            position++;
        }

        return position;
    }

    /// <summary>
    /// Decode the collected scans, each as soon as every earlier scan it overlaps with is done.
    /// An error is reported as the first failing scan in file order would have reported it.
    /// </summary>
    private void DecodePendingScans(ReadOnlyMemory<byte> data)
    {
        if (_pendingScans is not { Count: > 0 } jobs)
        {
            return;
        }

        _pendingScans = null;
        var scheduler = new ConcurrentExclusiveSchedulerPair(TaskScheduler.Default, _options.Configuration.MaxDegreeOfParallelism).ConcurrentScheduler;
        var factory = new TaskFactory(CancellationToken.None, TaskCreationOptions.None, TaskContinuationOptions.None, scheduler);
        var tasks = new Task[jobs.Count];
        for (var j = 0; j < jobs.Count; j++)
        {
            var job = jobs[j];
            var before = new List<Task>();
            for (var i = 0; i < j; i++)
            {
                if (jobs[i].Overlaps(job))
                {
                    before.Add(tasks[i]);
                }
            }

            tasks[j] = before.Count == 0
                ? factory.StartNew(() => job.Decode(data.Span))
                : factory.ContinueWhenAll([.. before], _ => job.Decode(data.Span));
        }

        try
        {
            Task.WaitAll(tasks);
        }
        catch (AggregateException)
        {
            // Reported below, in file order.
        }

        foreach (var task in tasks)
        {
            if (task.Exception?.InnerException is { } error)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(error);
            }
        }
    }

    /// <summary>
    /// One arithmetic-coded scan with everything it depends on captured when its header was read:
    /// table selectors, conditioning, restart interval and its own statistics, so that scans can
    /// be decoded in any order their coefficients allow.
    /// </summary>
    private sealed class ArithmeticScan
    {
        private readonly JpegComponent[] _scan;
        private readonly int[] _dcId;
        private readonly int[] _acId;
        private readonly int[] _predictor;
        private readonly int[] _context;
        private readonly int _ss, _se, _ah, _al, _start, _restart, _mcusX, _mcusY;
        private readonly bool _progressive;
        private readonly byte[] _dcLower, _dcUpper, _acKx;
        private readonly byte[][] _dcStats = [new byte[64], new byte[64], new byte[64], new byte[64]];
        private readonly byte[][] _acStats = [new byte[256], new byte[256], new byte[256], new byte[256]];
        private byte _fixedBin;

        public ArithmeticScan(JpegDecoder decoder, JpegComponent[] scan, int ss, int se, int ah, int al, int start)
        {
            _scan = scan;
            _dcId = [.. scan.Select(c => c.DcTableId)];
            _acId = [.. scan.Select(c => c.AcTableId)];
            _predictor = new int[scan.Length];
            _context = new int[scan.Length];
            (_ss, _se, _ah, _al, _start) = (ss, se, ah, al, start);
            _restart = decoder._restartInterval;
            (_mcusX, _mcusY) = (decoder._mcusX, decoder._mcusY);
            _progressive = decoder._progressive;
            _dcLower = [.. decoder._dcLower];
            _dcUpper = [.. decoder._dcUpper];
            _acKx = [.. decoder._acKx];
        }

        /// <summary>Whether the two scans touch a coefficient in common.</summary>
        public bool Overlaps(ArithmeticScan other) =>
            _ss <= other._se && other._ss <= _se && _scan.Any(c => Array.IndexOf(other._scan, c) >= 0);

        private void ResetStatistics()
        {
            foreach (var stats in _dcStats)
            {
                Array.Clear(stats);
            }

            foreach (var stats in _acStats)
            {
                Array.Clear(stats);
            }

            Array.Clear(_predictor);
            Array.Clear(_context);
            _fixedBin = 113; // the non-adapting state: Qe 0x5A1D, probability one half
        }

        /// <summary>Decode the scan; returns where the coded data stopped.</summary>
        public int Decode(ReadOnlySpan<byte> data)
        {
            var reader = new JpegArithmeticReader(data, _start);
            ResetStatistics();
            var restart = _restart;
            var todo = restart;

            if (_scan.Length == 1)
            {
                var c = _scan[0];
                var columns = (c.Width + 7) / 8;
                var rows = (c.Height + 7) / 8;
                for (var by = 0; by < rows; by++)
                {
                    for (var bx = 0; bx < columns; bx++)
                    {
                        if (restart > 0 && todo-- == 0)
                        {
                            reader.Restart();
                            ResetStatistics();
                            todo = restart - 1;
                        }

                        Block(ref reader, 0, c.Coefficients.AsSpan((by * c.BlocksPerLine + bx) * 64, 64));
                    }
                }
            }
            else
            {
                for (var my = 0; my < _mcusY; my++)
                {
                    for (var mx = 0; mx < _mcusX; mx++)
                    {
                        if (restart > 0 && todo-- == 0)
                        {
                            reader.Restart();
                            ResetStatistics();
                            todo = restart - 1;
                        }

                        for (var i = 0; i < _scan.Length; i++)
                        {
                            var c = _scan[i];
                            for (var v = 0; v < c.V; v++)
                            {
                                for (var h = 0; h < c.H; h++)
                                {
                                    Block(ref reader, i, c.Coefficients.AsSpan(((my * c.V + v) * c.BlocksPerLine + mx * c.H + h) * 64, 64));
                                }
                            }
                        }
                    }
                }
            }

            return reader.Position;
        }

        private void Block(ref JpegArithmeticReader reader, int i, Span<short> block)
        {
            if (_ss == 0 && _ah == 0)
            {
                block[0] = (short)(Dc(ref reader, i) << _al);
            }
            else if (_ss == 0)
            {
                if (reader.Decode(ref _fixedBin) != 0)
                {
                    block[0] |= (short)(1 << _al);
                }
            }

            if (!_progressive)
            {
                Ac(ref reader, _acId[i], block, 1, 63, 0);
            }
            else if (_ss > 0 && _ah == 0)
            {
                Ac(ref reader, _acId[i], block, _ss, _se, _al);
            }
            else if (_ss > 0)
            {
                AcRefine(ref reader, _acId[i], block, _ss, _se, _al);
            }
        }

        /// <summary>A DC difference (F.1.4.4.1, decoded per F.2.4.1), added to the predictor.</summary>
        private int Dc(ref JpegArithmeticReader reader, int i)
        {
            var table = _dcId[i];
            var stats = _dcStats[table];
            var s = _context[i];
            if (reader.Decode(ref stats[s]) == 0)
            {
                _context[i] = 0;
                return _predictor[i];
            }

            var sign = reader.Decode(ref stats[s + 1]);
            s += 2 + sign;
            var m = reader.Decode(ref stats[s]);
            if (m != 0)
            {
                s = 20;
                while (reader.Decode(ref stats[s]) != 0)
                {
                    if ((m <<= 1) == 0x8000)
                    {
                        throw new InvalidImageContentException("Corrupt arithmetic-coded JPEG data.");
                    }

                    s++;
                }
            }

            // Conditioning category for the next difference (F.1.4.4.1.2).
            var lower = (1 << _dcLower[table]) >> 1;
            var upper = (1 << _dcUpper[table]) >> 1;
            _context[i] = m < lower ? 0 : m > upper ? 12 + sign * 4 : 4 + sign * 4;

            var v = m;
            s += 14;
            while ((m >>= 1) != 0)
            {
                if (reader.Decode(ref stats[s]) != 0)
                {
                    v |= m;
                }
            }

            v++;
            if (sign != 0)
            {
                v = -v;
            }

            _predictor[i] = (short)(_predictor[i] + v);
            return _predictor[i];
        }

        /// <summary>AC coefficients Ss..Se (F.2.4.2 and G.2.2 for first progressive scans).</summary>
        private void Ac(ref JpegArithmeticReader reader, int table, Span<short> block, int ss, int se, int al)
        {
            var stats = _acStats[table];
            var kx = _acKx[table];
            for (var k = ss; k <= se; k++)
            {
                var s = 3 * (k - 1);
                if (reader.Decode(ref stats[s]) != 0)
                {
                    break; // end of block
                }

                while (reader.Decode(ref stats[s + 1]) == 0)
                {
                    s += 3;
                    if (++k > se)
                    {
                        throw new InvalidImageContentException("Corrupt arithmetic-coded JPEG data.");
                    }
                }

                var sign = reader.Decode(ref _fixedBin);
                s += 2;
                var m = reader.Decode(ref stats[s]);
                if (m != 0 && reader.Decode(ref stats[s]) != 0)
                {
                    m <<= 1;
                    s = k <= kx ? 189 : 217;
                    while (reader.Decode(ref stats[s]) != 0)
                    {
                        if ((m <<= 1) == 0x8000)
                        {
                            throw new InvalidImageContentException("Corrupt arithmetic-coded JPEG data.");
                        }

                        s++;
                    }
                }

                var v = m;
                s += 14;
                while ((m >>= 1) != 0)
                {
                    if (reader.Decode(ref stats[s]) != 0)
                    {
                        v |= m;
                    }
                }

                v++;
                if (sign != 0)
                {
                    v = -v;
                }

                block[JpegConstants.NaturalOrder[k]] = (short)(v * (1 << al));
            }
        }

        /// <summary>Successive-approximation refinement of AC coefficients (G.2.3).</summary>
        private void AcRefine(ref JpegArithmeticReader reader, int table, Span<short> block, int ss, int se, int al)
        {
            var stats = _acStats[table];
            var p1 = 1 << al;
            var m1 = -1 << al;

            // The end of block of the previous stage.
            var kex = se;
            while (kex > 0 && block[JpegConstants.NaturalOrder[kex]] == 0)
            {
                kex--;
            }

            for (var k = ss; k <= se; k++)
            {
                var s = 3 * (k - 1);
                if (k > kex && reader.Decode(ref stats[s]) != 0)
                {
                    break;
                }

                while (true)
                {
                    ref var coefficient = ref block[JpegConstants.NaturalOrder[k]];
                    if (coefficient != 0)
                    {
                        if (reader.Decode(ref stats[s + 2]) != 0)
                        {
                            coefficient += (short)(coefficient < 0 ? m1 : p1);
                        }

                        break;
                    }

                    if (reader.Decode(ref stats[s + 1]) != 0)
                    {
                        coefficient = (short)(reader.Decode(ref _fixedBin) != 0 ? m1 : p1);
                        break;
                    }

                    s += 3;
                    if (++k > se)
                    {
                        throw new InvalidImageContentException("Corrupt arithmetic-coded JPEG data.");
                    }
                }
            }
        }
    }

    // ---------------- output ----------------

    private Image Output()
    {
        var configuration = _options.Configuration;
        var scale = ChooseScale();
        var k = 8 / scale;
        var outWidth = (_width + scale - 1) / scale;
        var outHeight = (_height + scale - 1) / scale;

        // Inverse transforms into one plane per component, in parallel by block row: bytes, or
        // 16-bit values for 12-bit precision.
        var deep = _precision == 12;
        var planes = deep ? null : new byte[_components.Length][];
        var widePlanes = deep ? new ushort[_components.Length][] : null;
        var work = new List<(int Component, int Row)>();
        for (var i = 0; i < _components.Length; i++)
        {
            var c = _components[i];
            if (_quant[c.QuantTable] is null)
            {
                throw new InvalidImageContentException($"JPEG quantisation table {c.QuantTable} is not defined.");
            }

            c.PlaneStride = c.BlocksPerLine * k;
            if (deep)
            {
                widePlanes![i] = GC.AllocateUninitializedArray<ushort>(c.PlaneStride * c.BlocksPerColumn * k);
            }
            else
            {
                planes![i] = GC.AllocateUninitializedArray<byte>(c.PlaneStride * c.BlocksPerColumn * k);
            }

            for (var row = 0; row < c.BlocksPerColumn; row++)
            {
                work.Add((i, row));
            }
        }

        var tables = _components.Select(c => k == 8 ? JpegIdct.PrepareFull(_quant[c.QuantTable]) : JpegIdct.PreparePlain(_quant[c.QuantTable])).ToArray();
        Parallel.For(0, work.Count, new ParallelOptions { MaxDegreeOfParallelism = configuration.MaxDegreeOfParallelism }, w =>
        {
            var (ci, row) = work[w];
            var c = _components[ci];
            var table = tables[ci];
            if (deep)
            {
                var wide = widePlanes![ci].AsSpan();
                for (var col = 0; col < c.BlocksPerLine; col++)
                {
                    var coefficients = c.Coefficients.AsSpan((row * c.BlocksPerLine + col) * 64, 64);
                    var output = wide[(row * k * c.PlaneStride + col * k)..];
                    if (k == 8)
                    {
                        JpegIdct.Full12(coefficients, table, output, c.PlaneStride);
                    }
                    else
                    {
                        JpegIdct.Reduced12(k, coefficients, table, output, c.PlaneStride);
                    }
                }

                return;
            }

            var plane = planes![ci].AsSpan();
            for (var col = 0; col < c.BlocksPerLine; col++)
            {
                var coefficients = c.Coefficients.AsSpan((row * c.BlocksPerLine + col) * 64, 64);
                var output = plane[(row * k * c.PlaneStride + col * k)..];
                if (k == 8)
                {
                    JpegIdct.Full(coefficients, table, output, c.PlaneStride);
                }
                else
                {
                    JpegIdct.Reduced(k, coefficients, table, output, c.PlaneStride);
                }
            }
        });

        foreach (var c in _components)
        {
            c.Coefficients = []; // release early: the planes have it all now
        }

        var color = ColorSpace();
        var format = (color == JpegColor.Gray, deep) switch
        {
            (true, false) => PixelFormat.Gray8,
            (true, true) => PixelFormat.Gray16,
            (false, false) => PixelFormat.Rgb8,
            (false, true) => PixelFormat.Rgb16,
        };
        var pixels = PixelBuffer.Allocate(configuration.Allocator, outWidth, outHeight, format, clear: false, configuration.PreferContiguousBuffers);
        // CMYK with an embedded CMYK profile goes through the profile when sRGB is asked for.
        var cmykProfile = color is JpegColor.Cmyk or JpegColor.Ycck ? Icc.IccDecodeHandling.CmykToSrgb(_metadata.Icc, _options) : null;
        if (deep)
        {
            var wideConverter = new JpegColorConverter12(_components, widePlanes!, scale, outWidth, _hMax, _vMax, color, InvertedCmyk) { CmykTransform = cmykProfile };
            new Processing.PassContext(configuration).ForBands(outHeight, outWidth * 12L, (from, to) =>
            {
                var scratch = wideConverter.CreateScratch();
                for (var y = from; y < to; y++)
                {
                    wideConverter.Row(y, MemoryMarshal.Cast<byte, ushort>(pixels.GetRow(y)), scratch);
                }
            });
        }
        else
        {
            var converter = new JpegColorConverter(_components, planes!, scale, outWidth, _hMax, _vMax, color, InvertedCmyk) { CmykTransform = cmykProfile };
            new Processing.PassContext(configuration).ForBands(outHeight, outWidth * 6L, (from, to) =>
            {
                var scratch = converter.CreateScratch();
                for (var y = from; y < to; y++)
                {
                    converter.Row(y, outHeight, pixels.GetRow(y), scratch);
                }
            });
        }

        if (cmykProfile is not null)
        {
            _metadata.Icc = null;
        }

        var image = new Image(configuration, [new ImageFrame(pixels)], _metadata);
        if (_options.TargetSize is { } target && (outWidth > target.Width || outHeight > target.Height))
        {
            image.Apply(p => p.Resize(new Processing.ResizeOptions { Size = target, Mode = Processing.FitMode.Max }));
        }

        return image;
    }

    /// <summary>The largest reduction (1, 2, 4, 8) whose result still covers the target size.</summary>
    private int ChooseScale()
    {
        if (_options.TargetSize is not { } target || target.Width <= 0 || target.Height <= 0)
        {
            return 1;
        }

        foreach (var scale in new[] { 8, 4, 2 })
        {
            var w = (_width + scale - 1) / scale;
            var h = (_height + scale - 1) / scale;
            if (w >= target.Width && h >= target.Height)
            {
                return scale;
            }
        }

        return 1;
    }

    private JpegColor ColorSpace()
    {
        if (_colorOverride is { } forced && _components.Length == forced switch
        {
            JpegColor.Gray => 1,
            JpegColor.YCbCr or JpegColor.Rgb => 3,
            _ => 4,
        })
        {
            return forced;
        }

        switch (_components.Length)
        {
            case 1:
                return JpegColor.Gray;
            case 3:
                // Adobe transform 0 means RGB; so do component ids 'R', 'G', 'B' without JFIF.
                if (_adobeTransform == 0 || (!_jfif && _adobeTransform < 0 && _components[0].Id == 'R' && _components[1].Id == 'G' && _components[2].Id == 'B'))
                {
                    return JpegColor.Rgb;
                }

                return JpegColor.YCbCr;
            case 4:
                return _adobeTransform == 2 ? JpegColor.Ycck : JpegColor.Cmyk;
            default:
                throw new ImageFormatNotSupportedException($"A JPEG with {_components.Length} components is not supported.");
        }
    }

    /// <summary>Whether CMYK samples are stored inverted, as Adobe applications write them.</summary>
    internal bool InvertedCmyk => _adobeTransform >= 0;
}

/// <summary>One colour component of a frame.</summary>
internal sealed class JpegComponent
{
    public int Id;
    public int H, V, QuantTable;
    public int BlocksPerLine, BlocksPerColumn;
    public int Width, Height;
    public int PlaneStride;
    public short[] Coefficients = [];
    public HuffmanDecodeTable? DcTable, AcTable;
    public int DcTableId, AcTableId;
    public int DcPredictor;
}

/// <summary>How the components map to colour.</summary>
internal enum JpegColor
{
    Gray,
    YCbCr,
    Rgb,
    Cmyk,
    Ycck,
}
