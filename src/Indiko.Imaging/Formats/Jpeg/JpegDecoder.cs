using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Indiko.Imaging.Memory;

namespace Indiko.Imaging.Formats.Jpeg;

/// <summary>
/// Decodes JPEG (ITU-T T.81): baseline and extended sequential Huffman, and progressive.
/// Entropy decoding fills coefficient buffers; the inverse transforms, upsampling and colour
/// conversion then run in parallel.
/// </summary>
internal sealed class JpegDecoder
{
    private readonly LoadOptions _options;
    private readonly ushort[][] _quant = new ushort[4][];
    private readonly HuffmanDecodeTable?[] _dc = new HuffmanDecodeTable?[4];
    private readonly HuffmanDecodeTable?[] _ac = new HuffmanDecodeTable?[4];
    private readonly ImageMetadata _metadata = new();
    private SortedDictionary<int, byte[]>? _icc;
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
    private readonly byte[][] _dcStats = [new byte[64], new byte[64], new byte[64], new byte[64]];
    private readonly byte[][] _acStats = [new byte[256], new byte[256], new byte[256], new byte[256]];

    private JpegDecoder(LoadOptions options)
    {
        _options = options;
    }

    public static Image Decode(ReadOnlyMemory<byte> data, LoadOptions options) => new JpegDecoder(options).Run(data.Span);

    /// <summary>
    /// Decode with the colour model given by the container rather than by markers, as TIFF does
    /// for its JPEG-compressed strips and tiles. Ignored when the component count does not fit.
    /// </summary>
    internal static Image Decode(ReadOnlyMemory<byte> data, LoadOptions options, JpegColor color) =>
        new JpegDecoder(options) { _colorOverride = color }.Run(data.Span);

    private JpegColor? _colorOverride;

    private Image Run(ReadOnlySpan<byte> data)
    {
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
                    _restartInterval = BinaryPrimitives.ReadUInt16BigEndian(body);
                    break;
                case 0xDA:
                    sawScan = true;
                    next = DecodeScan(data, body, next);
                    break;
                case 0xE0:
                    ReadJfif(body);
                    break;
                case 0xE1 or 0xE2 or 0xED when !_options.SkipMetadata:
                    ReadMetadata(marker, body);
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

        if (_icc is not null)
        {
            _metadata.Icc = _icc.Values.SelectMany(b => b).ToArray();
        }

        return Output();
    }

    // ---------------- segments ----------------

    private void ReadFrame(ReadOnlySpan<byte> body, bool progressive)
    {
        if (_components.Length > 0)
        {
            throw new InvalidImageContentException("The JPEG has more than one frame header.");
        }

        _precision = body[0];
        _height = BinaryPrimitives.ReadUInt16BigEndian(body[1..]);
        _width = BinaryPrimitives.ReadUInt16BigEndian(body[3..]);
        var count = body[5];
        if (_precision != 8)
        {
            throw new ImageFormatNotSupportedException($"{_precision}-bit JPEG is not supported yet.");
        }

        if (_width == 0 || _height == 0 || count is 0 or > 4 || body.Length < 6 + count * 3)
        {
            throw new InvalidImageContentException($"The JPEG frame header is invalid: {_width}×{_height}, {count} components.");
        }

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
        var x = BinaryPrimitives.ReadUInt16BigEndian(body[8..]);
        var y = BinaryPrimitives.ReadUInt16BigEndian(body[10..]);
        if (x > 0 && y > 0)
        {
            _metadata.Resolution = new Resolution(x, y, body[7] switch
            {
                1 => ResolutionUnit.PerInch,
                2 => ResolutionUnit.PerCentimeter,
                _ => ResolutionUnit.AspectRatio,
            });
        }
    }

    private static readonly byte[] XmpId = "http://ns.adobe.com/xap/1.0/\0"u8.ToArray();

    private void ReadMetadata(byte marker, ReadOnlySpan<byte> body)
    {
        if (body.Length > _options.MaxAncillaryBytes)
        {
            return;
        }

        if (marker == 0xE1 && body.StartsWith("Exif\0\0"u8))
        {
            _metadata.Exif = body[6..].ToArray();
        }
        else if (marker == 0xE1 && body.StartsWith(XmpId))
        {
            _metadata.Xmp = body[XmpId.Length..].ToArray();
        }
        else if (marker == 0xE2 && body.Length >= 14 && body.StartsWith("ICC_PROFILE\0"u8))
        {
            (_icc ??= [])[body[12]] = body[14..].ToArray();
        }
        else if (marker == 0xED && body.StartsWith("Photoshop 3.0\0"u8))
        {
            var p = 14;
            while (p + 12 <= body.Length && body.Slice(p, 4).SequenceEqual("8BIM"u8))
            {
                var id = (body[p + 4] << 8) | body[p + 5];
                var q = p + 6 + ((body[p + 6] + 2) & ~1);
                if (q + 4 > body.Length)
                {
                    return;
                }

                var size = (int)BinaryPrimitives.ReadUInt32BigEndian(body[q..]);
                q += 4;
                if (size < 0 || q + size > body.Length)
                {
                    return;
                }

                if (id == 0x0404)
                {
                    _metadata.Iptc = body.Slice(q, size).ToArray();
                    return;
                }

                p = q + ((size + 1) & ~1);
            }
        }
    }

    // ---------------- scans ----------------

    private int DecodeScan(ReadOnlySpan<byte> data, ReadOnlySpan<byte> header, int start)
    {
        if (_components.Length == 0)
        {
            throw new InvalidImageContentException("A JPEG scan comes before the frame header.");
        }

        var count = header[0];
        if (count is 0 or > 4 || header.Length < 4 + count * 2)
        {
            throw new InvalidImageContentException("A JPEG scan header is invalid.");
        }

        var scan = new JpegComponent[count];
        for (var i = 0; i < count; i++)
        {
            var id = header[1 + i * 2];
            var tables = header[2 + i * 2];
            var component = Array.Find(_components, c => c.Id == id)
                ?? throw new InvalidImageContentException($"A JPEG scan refers to unknown component {id}.");
            component.DcTable = _dc[tables >> 4];
            component.AcTable = _ac[tables & 15];
            component.DcTableId = tables >> 4;
            component.AcTableId = tables & 15;
            component.DcPredictor = 0;
            component.DcContext = 0;
            scan[i] = component;
        }

        var ss = header[1 + count * 2];
        var se = header[2 + count * 2];
        var ah = header[3 + count * 2] >> 4;
        var al = header[3 + count * 2] & 15;
        _eobRun = 0;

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
        catch (IndexOutOfRangeException) when (_options.Integrity == DecodeIntegrity.TolerateImageData)
        {
            // Corrupt entropy data that runs off a table: keep what was decoded.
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

    private byte _fixedBin;

    private void ResetStatistics(JpegComponent[] scan)
    {
        foreach (var stats in _dcStats)
        {
            Array.Clear(stats);
        }

        foreach (var stats in _acStats)
        {
            Array.Clear(stats);
        }

        foreach (var c in scan)
        {
            c.DcPredictor = 0;
            c.DcContext = 0;
        }

        _fixedBin = 113; // the non-adapting state: Qe 0x5A1D, probability one half
    }

    private int DecodeArithmeticScan(ReadOnlySpan<byte> data, JpegComponent[] scan, int ss, int se, int ah, int al, int start)
    {
        var reader = new JpegArithmeticReader(data, start);
        ResetStatistics(scan);
        var restart = _restartInterval;
        var todo = restart;

        void Interval(ref JpegArithmeticReader r)
        {
            r.Restart();
            ResetStatistics(scan);
        }

        if (scan.Length == 1)
        {
            var c = scan[0];
            var columns = (c.Width + 7) / 8;
            var rows = (c.Height + 7) / 8;
            for (var by = 0; by < rows; by++)
            {
                for (var bx = 0; bx < columns; bx++)
                {
                    if (restart > 0 && todo-- == 0)
                    {
                        Interval(ref reader);
                        todo = restart - 1;
                    }

                    ArithmeticBlock(ref reader, c, c.Coefficients.AsSpan((by * c.BlocksPerLine + bx) * 64, 64), ss, se, ah, al);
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
                        Interval(ref reader);
                        todo = restart - 1;
                    }

                    foreach (var c in scan)
                    {
                        for (var v = 0; v < c.V; v++)
                        {
                            for (var h = 0; h < c.H; h++)
                            {
                                var block = c.Coefficients.AsSpan(((my * c.V + v) * c.BlocksPerLine + mx * c.H + h) * 64, 64);
                                ArithmeticBlock(ref reader, c, block, ss, se, ah, al);
                            }
                        }
                    }
                }
            }
        }

        var position = reader.Position;
        while (position + 1 < data.Length && !(data[position] == 0xFF && data[position + 1] is not (0x00 or (>= 0xD0 and <= 0xD7))))
        {
            position++;
        }

        return position;
    }

    private void ArithmeticBlock(ref JpegArithmeticReader reader, JpegComponent c, Span<short> block, int ss, int se, int ah, int al)
    {
        if (ss == 0 && ah == 0)
        {
            block[0] = (short)(ArithmeticDc(ref reader, c) << al);
        }
        else if (ss == 0)
        {
            if (reader.Decode(ref _fixedBin) != 0)
            {
                block[0] |= (short)(1 << al);
            }
        }

        if (!_progressive)
        {
            ArithmeticAc(ref reader, c, block, 1, 63, 0);
        }
        else if (ss > 0 && ah == 0)
        {
            ArithmeticAc(ref reader, c, block, ss, se, al);
        }
        else if (ss > 0)
        {
            ArithmeticAcRefine(ref reader, c, block, ss, se, al);
        }
    }

    /// <summary>A DC difference (F.1.4.4.1, decoded per F.2.4.1), added to the predictor.</summary>
    private int ArithmeticDc(ref JpegArithmeticReader reader, JpegComponent c)
    {
        var stats = _dcStats[c.DcTableId];
        var s = c.DcContext;
        if (reader.Decode(ref stats[s]) == 0)
        {
            c.DcContext = 0;
            return c.DcPredictor;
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
        var lower = (1 << _dcLower[c.DcTableId]) >> 1;
        var upper = (1 << _dcUpper[c.DcTableId]) >> 1;
        c.DcContext = m < lower ? 0 : m > upper ? 12 + sign * 4 : 4 + sign * 4;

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

        c.DcPredictor = (short)(c.DcPredictor + v);
        return c.DcPredictor;
    }

    /// <summary>AC coefficients Ss..Se (F.2.4.2 and G.2.2 for first progressive scans).</summary>
    private void ArithmeticAc(ref JpegArithmeticReader reader, JpegComponent c, Span<short> block, int ss, int se, int al)
    {
        var stats = _acStats[c.AcTableId];
        var kx = _acKx[c.AcTableId];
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
    private void ArithmeticAcRefine(ref JpegArithmeticReader reader, JpegComponent c, Span<short> block, int ss, int se, int al)
    {
        var stats = _acStats[c.AcTableId];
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

    // ---------------- output ----------------

    private Image Output()
    {
        var configuration = _options.Configuration;
        var scale = ChooseScale();
        var k = 8 / scale;
        var outWidth = (_width + scale - 1) / scale;
        var outHeight = (_height + scale - 1) / scale;

        // Inverse transforms into one plane per component, in parallel by block row.
        var planes = new byte[_components.Length][];
        var work = new List<(int Component, int Row)>();
        for (var i = 0; i < _components.Length; i++)
        {
            var c = _components[i];
            if (_quant[c.QuantTable] is null)
            {
                throw new InvalidImageContentException($"JPEG quantisation table {c.QuantTable} is not defined.");
            }

            c.PlaneStride = c.BlocksPerLine * k;
            planes[i] = GC.AllocateUninitializedArray<byte>(c.PlaneStride * c.BlocksPerColumn * k);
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
            var plane = planes[ci].AsSpan();
            var table = tables[ci];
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
        var format = color == JpegColor.Gray ? PixelFormat.Gray8 : PixelFormat.Rgb8;
        var pixels = PixelBuffer.Allocate(configuration.Allocator, outWidth, outHeight, format, clear: false, configuration.PreferContiguousBuffers);
        // CMYK with an embedded CMYK profile goes through the profile when sRGB is asked for.
        var cmykProfile = color is JpegColor.Cmyk or JpegColor.Ycck ? Icc.IccDecodeHandling.CmykToSrgb(_metadata.Icc, _options) : null;
        var converter = new JpegColorConverter(_components, planes, scale, outWidth, _hMax, _vMax, color, InvertedCmyk) { CmykTransform = cmykProfile };
        new Processing.PassContext(configuration).ForBands(outHeight, outWidth * 6L, (from, to) =>
        {
            var scratch = converter.CreateScratch();
            for (var y = from; y < to; y++)
            {
                converter.Row(y, outHeight, pixels.GetRow(y), scratch);
            }
        });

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
    public int DcContext;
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
