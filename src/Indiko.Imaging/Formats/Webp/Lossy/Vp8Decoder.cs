// Portions of this file are derived from the reference decoder in RFC 6386 ("VP8 Data Format and
// Decoding Guide", sections 9, 13, 19 and dixie.c, modemv.c, tokens.c in section 20), Revised BSD
// licence (IETF Trust). See NOTICE.

using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using Indiko.Imaging.Memory;

namespace Indiko.Imaging.Formats.Webp.Lossy;

/// <summary>
/// Decodes a VP8 key frame (RFC 6386) as WebP stores it: one intra-coded frame, YUV 4:2:0, turned
/// into RGB with bilinear ("fancy") chroma upsampling.
/// </summary>
/// <remarks>
/// Decoding is a pipeline of stages over macroblock rows, each on its own thread for large frames:
/// the macroblock headers (first partition), the coefficients (token partitions), reconstruction
/// (prediction plus inverse transforms), the loop filter, and colour conversion. Reconstruction
/// keeps its own copy of the unfiltered pixels it predicts from, so the loop filter can follow a
/// row behind it, and colour conversion a row behind the filter.
/// </remarks>
internal sealed partial class Vp8Decoder
{
    /// <summary>Coefficients per macroblock as stored between parsing and reconstruction: 16 Y, 4 U, 4 V blocks.</summary>
    private const int CoefficientsPerMb = 24 * 16;

    /// <summary>Rows of parsed macroblocks buffered between parsing and reconstruction.</summary>
    private const int Slots = 8;

    private readonly byte[] _data;
    private readonly int _frameStart;
    private readonly int _frameLength;
    private readonly DecodeIntegrity _integrity;

    private int _width;
    private int _height;
    private int _mbCols;
    private int _mbRows;

    // Segmentation (section 9.3).
    private bool _segmentation;
    private bool _updateMap;
    private bool _segmentAbsolute;
    private readonly int[] _segmentQuant = new int[4];
    private readonly int[] _segmentFilter = new int[4];
    private readonly byte[] _segmentProbabilities = [255, 255, 255];

    // Loop filter (section 9.4).
    private bool _simpleFilter;
    private int _filterLevel;
    private int _sharpness;
    private bool _filterDeltas;
    private readonly int[] _refDelta = new int[4];
    private readonly int[] _modeDelta = new int[4];

    // Partitions (section 9.5).
    private Vp8DecBoolReader _modes;
    private Vp8DecBoolReader[] _partitions = [];

    // Quantisers (section 9.6), per segment: Y1 DC, Y1 AC, Y2 DC, Y2 AC, UV DC, UV AC.
    private readonly short[] _dequant = new short[4 * 6];

    private readonly byte[] _probabilities = new byte[4 * 8 * 3 * 11];
    private bool _skipEnabled;
    private int _skipProbability;

    // Parsing contexts.
    private byte[] _aboveModes = [];
    private byte[] _aboveNonZero = [];

    /// <summary>Per macroblock, for the loop filter: limit, interior limit, high-variance threshold, inner edges (0/1).</summary>
    private byte[] _filterInfo = [];

    private Vp8Decoder(byte[] data, int start, int length, DecodeIntegrity integrity)
    {
        _data = data;
        _frameStart = start;
        _frameLength = length;
        _integrity = integrity;
    }

    /// <summary>One row of parsed macroblocks.</summary>
    private sealed class RowSlot
    {
        public RowSlot(int mbCols)
        {
            Coefficients = new short[mbCols * CoefficientsPerMb];
            YModes = new byte[mbCols];
            UvModes = new byte[mbCols];
            SubModes = new byte[mbCols * 16];
            NonZero = new uint[mbCols];
            Ac = new uint[mbCols];
            Segments = new byte[mbCols];
            Skips = new bool[mbCols];
        }

        public readonly byte[] Segments;
        public readonly bool[] Skips;

        public readonly short[] Coefficients;
        public readonly byte[] YModes;
        public readonly byte[] UvModes;
        public readonly byte[] SubModes;

        /// <summary>Bit b: block b has any coefficient (after the Y2 transform).</summary>
        public readonly uint[] NonZero;

        /// <summary>Bit b: block b has a coefficient other than DC.</summary>
        public readonly uint[] Ac;
    }

    /// <summary>Reads the width and height of a VP8 key frame without decoding it.</summary>
    public static (int Width, int Height) ReadSize(ReadOnlySpan<byte> frame)
    {
        if (frame.Length < 10)
        {
            throw new InvalidImageContentException("The VP8 frame is too short.");
        }

        if ((frame[0] & 1) != 0)
        {
            throw new InvalidImageContentException("The VP8 frame is not a key frame.");
        }

        if (frame[3] != 0x9D || frame[4] != 0x01 || frame[5] != 0x2A)
        {
            throw new InvalidImageContentException("The VP8 frame has no start code.");
        }

        var width = BinaryPrimitives.ReadUInt16LittleEndian(frame[6..]) & 0x3FFF;
        var height = BinaryPrimitives.ReadUInt16LittleEndian(frame[8..]) & 0x3FFF;
        if (width == 0 || height == 0)
        {
            throw new InvalidImageContentException("The VP8 frame is empty.");
        }

        return (width, height);
    }

    /// <summary>
    /// Decode a VP8 key frame into <paramref name="destination"/> (<see cref="PixelFormat.Rgb8"/> or
    /// <see cref="PixelFormat.Rgba8"/>, at least the frame's size), its top-left corner at the
    /// origin. With an alpha plane (<paramref name="alpha"/>, one byte per pixel, rows of the
    /// frame's width), an Rgba8 destination takes its alpha from it; otherwise alpha is opaque.
    /// </summary>
    public static void Decode(byte[] data, int start, int length, PixelBuffer destination, byte[]? alpha, DecodeIntegrity integrity, int threads)
    {
        var decoder = new Vp8Decoder(data, start, length, integrity);
        decoder.ParseHeader();
        decoder.Run(destination, alpha, threads);
    }

    private void ParseHeader()
    {
        var frame = _data.AsSpan(_frameStart, _frameLength);
        (_width, _height) = ReadSize(frame);
        var tag = frame[0] | (frame[1] << 8) | (frame[2] << 16);
        if (((tag >> 1) & 7) > 3)
        {
            throw new ImageFormatNotSupportedException($"VP8 version {(tag >> 1) & 7} is not supported.");
        }

        var firstPartition = (tag >> 5) & 0x7FFFF;
        var tolerate = _integrity == DecodeIntegrity.TolerateImageData;
        var available = _frameLength - 10;
        if (firstPartition > available)
        {
            if (!tolerate)
            {
                throw new InvalidImageContentException("The VP8 frame ends inside its first partition.");
            }

            firstPartition = available;
        }

        _mbCols = (_width + 15) >> 4;
        _mbRows = (_height + 15) >> 4;
        _modes = new Vp8DecBoolReader(_data, _frameStart + 10, firstPartition);
        ref var br = ref _modes;

        // Colour space and clamping type: both have one meaning in practice; the pixels are always clamped.
        br.GetLiteral(2);

        // Segmentation.
        _segmentation = br.GetBit() != 0;
        if (_segmentation)
        {
            _updateMap = br.GetBit() != 0;
            var updateData = br.GetBit() != 0;
            if (updateData)
            {
                _segmentAbsolute = br.GetBit() != 0;
                for (var i = 0; i < 4; i++)
                {
                    _segmentQuant[i] = br.GetOptionalSigned(7);
                }

                for (var i = 0; i < 4; i++)
                {
                    _segmentFilter[i] = br.GetOptionalSigned(6);
                }
            }

            if (_updateMap)
            {
                for (var i = 0; i < 3; i++)
                {
                    _segmentProbabilities[i] = br.GetBit() != 0 ? (byte)br.GetLiteral(8) : (byte)255;
                }
            }
        }

        // Loop filter.
        _simpleFilter = br.GetBit() != 0;
        _filterLevel = br.GetLiteral(6);
        _sharpness = br.GetLiteral(3);
        _filterDeltas = br.GetBit() != 0;
        if (_filterDeltas && br.GetBit() != 0)
        {
            for (var i = 0; i < 4; i++)
            {
                _refDelta[i] = br.GetOptionalSigned(6);
            }

            for (var i = 0; i < 4; i++)
            {
                _modeDelta[i] = br.GetOptionalSigned(6);
            }
        }

        // Token partitions.
        var count = 1 << br.GetLiteral(2);
        var sizesStart = _frameStart + 10 + firstPartition;
        var frameEnd = _frameStart + _frameLength;
        var dataStart = sizesStart + 3 * (count - 1);
        if (dataStart > frameEnd)
        {
            if (!tolerate)
            {
                throw new InvalidImageContentException("The VP8 frame ends inside its partition table.");
            }

            dataStart = frameEnd;
        }

        _partitions = new Vp8DecBoolReader[count];
        var offset = dataStart;
        for (var i = 0; i < count; i++)
        {
            int size;
            if (i < count - 1)
            {
                var at = sizesStart + 3 * i;
                size = at + 3 <= frameEnd ? _data[at] | (_data[at + 1] << 8) | (_data[at + 2] << 16) : 0;
            }
            else
            {
                size = frameEnd - offset;
            }

            if (offset + size > frameEnd)
            {
                if (!tolerate)
                {
                    throw new InvalidImageContentException($"VP8 partition {i} runs past the end of the frame.");
                }

                size = frameEnd - offset;
            }

            _partitions[i] = new Vp8DecBoolReader(_data, offset, size);
            offset += size;
        }

        // Quantisers.
        var q = br.GetLiteral(7);
        var y1Dc = br.GetOptionalSigned(4);
        var y2Dc = br.GetOptionalSigned(4);
        var y2Ac = br.GetOptionalSigned(4);
        var uvDc = br.GetOptionalSigned(4);
        var uvAc = br.GetOptionalSigned(4);
        for (var s = 0; s < 4; s++)
        {
            var qs = q;
            if (_segmentation)
            {
                qs = _segmentAbsolute ? _segmentQuant[s] : q + _segmentQuant[s];
            }

            var d = _dequant.AsSpan(s * 6, 6);
            d[0] = Dc(qs + y1Dc);
            d[1] = Ac(qs);
            d[2] = (short)(Dc(qs + y2Dc) * 2);
            d[3] = (short)Math.Max(8, Ac(qs + y2Ac) * 155 / 100);
            d[4] = Math.Min((short)132, Dc(qs + uvDc));
            d[5] = Ac(qs + uvAc);
        }

        // Refresh entropy probabilities: a single frame has nothing to refresh.
        br.GetBit();

        Vp8DecTables.DefaultCoefficientProbabilities.CopyTo(_probabilities);
        var update = Vp8DecTables.CoefficientUpdateProbabilities;
        for (var i = 0; i < _probabilities.Length; i++)
        {
            if (br.GetBit(update[i]) != 0)
            {
                _probabilities[i] = (byte)br.GetLiteral(8);
            }
        }

        _skipEnabled = br.GetBit() != 0;
        _skipProbability = _skipEnabled ? br.GetLiteral(8) : 0;
    }

    private static short Dc(int q) => (short)Vp8DecTables.DcQuantizer[Math.Clamp(q, 0, 127)];

    private static short Ac(int q) => (short)Vp8DecTables.AcQuantizer[Math.Clamp(q, 0, 127)];

    /// <summary>Loop filter parameters of one segment and mode class (section 15.4, key frames).</summary>
    private void ComputeFilterTable(Span<byte> table)
    {
        // table[(segment * 2 + bpred) * 4 + k]: limit, interior limit, hev threshold, unused.
        for (var segment = 0; segment < 4; segment++)
        {
            for (var bpred = 0; bpred < 2; bpred++)
            {
                var level = _filterLevel;
                if (_segmentation)
                {
                    level = _segmentAbsolute ? _segmentFilter[segment] : level + _segmentFilter[segment];
                }

                level = Math.Clamp(level, 0, 63);
                if (_filterDeltas)
                {
                    level += _refDelta[0];
                    if (bpred != 0)
                    {
                        level += _modeDelta[0];
                    }
                }

                level = Math.Clamp(level, 0, 63);
                var interior = level;
                if (_sharpness != 0)
                {
                    interior >>= _sharpness > 4 ? 2 : 1;
                    interior = Math.Min(interior, 9 - _sharpness);
                }

                interior = Math.Max(interior, 1);
                var hev = level >= 40 ? 2 : level >= 15 ? 1 : 0;
                var at = (segment * 2 + bpred) * 4;
                table[at] = (byte)level;
                table[at + 1] = (byte)interior;
                table[at + 2] = (byte)hev;
            }
        }
    }

    // ---------------------------------------------------------------------------------------------
    // Parsing

    /// <summary>
    /// The macroblock headers of one row from the first partition (section 19.3): segment, skip
    /// flag, luma mode (with its subblock modes) and chroma mode.
    /// </summary>
    private void ParseModes(RowSlot slot)
    {
        ref var br = ref _modes;
        Span<byte> leftModes = stackalloc byte[4];
        leftModes.Clear();
        var yTree = Vp8DecTables.KeyFrameYModeTree;
        var yProbabilities = Vp8DecTables.KeyFrameYModeProbabilities;
        var subTree = Vp8DecTables.SubblockModeTree;
        var subProbabilities = Vp8DecTables.KeyFrameSubblockModeProbabilities;
        var uvTree = Vp8DecTables.UvModeTree;
        var uvProbabilities = Vp8DecTables.KeyFrameUvModeProbabilities;

        for (var col = 0; col < _mbCols; col++)
        {
            var segment = 0;
            if (_updateMap)
            {
                segment = br.GetBit(_segmentProbabilities[0]) != 0
                    ? 2 + br.GetBit(_segmentProbabilities[2])
                    : br.GetBit(_segmentProbabilities[1]);
            }

            var skip = _skipEnabled && br.GetBit(_skipProbability) != 0;
            var yMode = br.ReadTree(yTree, yProbabilities);
            var above = _aboveModes.AsSpan(col * 4, 4);
            var sub = slot.SubModes.AsSpan(col * 16, 16);
            if (yMode == Vp8DecTables.BPred)
            {
                for (var b = 0; b < 16; b++)
                {
                    var a = b < 4 ? above[b] : sub[b - 4];
                    var l = (b & 3) == 0 ? leftModes[b >> 2] : sub[b - 1];
                    sub[b] = (byte)br.ReadTree(subTree, subProbabilities.Slice((a * 10 + l) * 9, 9));
                }

                sub[12..16].CopyTo(above);
                leftModes[0] = sub[3];
                leftModes[1] = sub[7];
                leftModes[2] = sub[11];
                leftModes[3] = sub[15];
            }
            else
            {
                var implied = yMode switch
                {
                    Vp8DecTables.VPred => Vp8DecTables.BVe,
                    Vp8DecTables.HPred => Vp8DecTables.BHe,
                    Vp8DecTables.TmPred => Vp8DecTables.BTm,
                    _ => Vp8DecTables.BDc,
                };
                above.Fill((byte)implied);
                leftModes.Fill((byte)implied);
            }

            slot.YModes[col] = (byte)yMode;
            slot.UvModes[col] = (byte)br.ReadTree(uvTree, uvProbabilities);
            slot.Segments[col] = (byte)segment;
            slot.Skips[col] = skip;
        }
    }

    /// <summary>The coefficients of one row from its token partition (section 13), and the loop filter's view of each macroblock.</summary>
    private void ParseTokens(int row, RowSlot slot, ReadOnlySpan<byte> filterTable)
    {
        ref var tokens = ref _partitions[row & (_partitions.Length - 1)];
        Span<byte> leftNz = stackalloc byte[9];
        leftNz.Clear();

        // Reconstruction clears every block it uses, so the slot comes back zeroed.
        var coefficients = slot.Coefficients.AsSpan();
        for (var col = 0; col < _mbCols; col++)
        {
            var yMode = slot.YModes[col];
            var segment = slot.Segments[col];
            var aboveNz = _aboveNonZero.AsSpan(col * 9, 9);
            uint nonZero = 0, ac = 0;
            if (slot.Skips[col])
            {
                aboveNz[..8].Clear();
                leftNz[..8].Clear();
                if (yMode != Vp8DecTables.BPred)
                {
                    aboveNz[8] = 0;
                    leftNz[8] = 0;
                }
            }
            else
            {
                ParseCoefficients(ref tokens, coefficients.Slice(col * CoefficientsPerMb, CoefficientsPerMb), yMode != Vp8DecTables.BPred, _dequant.AsSpan(segment * 6, 6), aboveNz, leftNz, out nonZero, out ac);
            }

            slot.NonZero[col] = nonZero;
            slot.Ac[col] = ac;

            var f = filterTable.Slice((segment * 2 + (yMode == Vp8DecTables.BPred ? 1 : 0)) * 4, 4);
            var info = _filterInfo.AsSpan((row * _mbCols + col) * 4, 4);
            info[0] = f[0];
            info[1] = f[1];
            info[2] = f[2];
            info[3] = (byte)(nonZero != 0 || yMode == Vp8DecTables.BPred ? 1 : 0);
        }
    }

    /// <summary>Band offsets into one block type's probabilities, by coefficient position.</summary>
    private static ReadOnlySpan<short> BandOffsets => [0, 33, 66, 99, 198, 132, 165, 198, 198, 198, 198, 198, 198, 198, 198, 231, 0];

    /// <summary>Which entry of the above and left non-zero contexts each block uses: 16 Y, 4 U, 4 V, Y2.</summary>
    private static ReadOnlySpan<byte> AboveContext => [0, 1, 2, 3, 0, 1, 2, 3, 0, 1, 2, 3, 0, 1, 2, 3, 4, 5, 4, 5, 6, 7, 6, 7, 8];

    private static ReadOnlySpan<byte> LeftContext => [0, 0, 0, 0, 1, 1, 1, 1, 2, 2, 2, 2, 3, 3, 3, 3, 4, 4, 5, 5, 6, 6, 7, 7, 8];

    /// <summary>
    /// The coefficients of one macroblock (section 13), dequantised; the Y2 block, if any, is
    /// inverse-transformed into the DC of the 16 luma blocks. The entropy decoder's state lives in
    /// locals for the whole macroblock.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private unsafe void ParseCoefficients(ref Vp8DecBoolReader reader, Span<short> mb, bool hasY2, ReadOnlySpan<short> dq, Span<byte> above, Span<byte> left, out uint nonZero, out uint ac)
    {
        var value = reader.Value;
        var bits = reader.Bits;
        var range = reader.Range;
        var position = reader.Position;
        var data = reader.Data;
        var end = reader.End;
        uint nz = 0, acs = 0;
        short* y2 = stackalloc short[16];
        new Span<short>(y2, 16).Clear();

        fixed (byte* probabilityBase = _probabilities, aboveNz = above, leftNz = left)
        fixed (short* bands = BandOffsets, output = mb, dequant = dq)
        fixed (byte* zigzag = Vp8DecTables.Zigzag, aboveIndex = AboveContext, leftIndex = LeftContext)
        {
            // Y2 first (block 24), then Y, U, V.
            var count = hasY2 ? 25 : 24;
            for (var n = 0; n < count; n++)
            {
                var i = hasY2 ? (n == 0 ? 24 : n - 1) : n;
                int type, first;
                short dcq, acq;
                short* block;
                if (i == 24)
                {
                    type = 1;
                    first = 0;
                    dcq = dequant[2];
                    acq = dequant[3];
                    block = y2;
                }
                else if (i < 16)
                {
                    type = hasY2 ? 0 : 3;
                    first = hasY2 ? 1 : 0;
                    dcq = dequant[0];
                    acq = dequant[1];
                    block = output + i * 16;
                }
                else
                {
                    type = 2;
                    first = 0;
                    dcq = dequant[4];
                    acq = dequant[5];
                    block = output + i * 16;
                }

                var a = aboveIndex[i];
                var l = leftIndex[i];
                var typeProbabilities = probabilityBase + type * 264;
                var c = first;
                var p = typeProbabilities + bands[c] + (aboveNz[a] + leftNz[l]) * 11;
                while (true)
                {
                    if (Vp8DecBoolReader.Bit(ref value, ref bits, ref range, ref position, data, end, p[0]) == 0)
                    {
                        break; // end of block
                    }

                    var ranOut = false;
                    while (Vp8DecBoolReader.Bit(ref value, ref bits, ref range, ref position, data, end, p[1]) == 0)
                    {
                        // A zero; the next token cannot be the end of the block.
                        if (c == 15)
                        {
                            ranOut = true;
                            break;
                        }

                        c++;
                        p = typeProbabilities + bands[c];
                    }

                    if (ranOut)
                    {
                        c = 16;
                        break;
                    }

                    int v;
                    int next;
                    if (Vp8DecBoolReader.Bit(ref value, ref bits, ref range, ref position, data, end, p[2]) == 0)
                    {
                        v = 1;
                        next = 11;
                    }
                    else
                    {
                        next = 22;
                        if (Vp8DecBoolReader.Bit(ref value, ref bits, ref range, ref position, data, end, p[3]) == 0)
                        {
                            v = Vp8DecBoolReader.Bit(ref value, ref bits, ref range, ref position, data, end, p[4]) == 0
                                ? 2
                                : 3 + Vp8DecBoolReader.Bit(ref value, ref bits, ref range, ref position, data, end, p[5]);
                        }
                        else
                        {
                            (v, value, bits, range, position) = ReadLarge(value, bits, range, position, data, end, p);
                        }
                    }

                    v = Vp8DecBoolReader.Sign(ref value, ref bits, ref range, ref position, data, end, v);
                    block[zigzag[c]] = (short)(v * (c > 0 ? acq : dcq));
                    if (c == 15)
                    {
                        c = 16;
                        break;
                    }

                    c++;
                    p = typeProbabilities + bands[c] + next;
                }

                var any = c > first;
                aboveNz[a] = leftNz[l] = (byte)(any ? 1 : 0);
                if (i == 24)
                {
                    if (any)
                    {
                        // Coded coefficients, even if they transform to nothing: the loop filter counts them.
                        nz = 1u << 31;
                        Vp8DecTransforms.InverseWalsh(new ReadOnlySpan<short>(y2, 16), mb);
                        for (var b = 0; b < 16; b++)
                        {
                            if (output[b * 16] != 0)
                            {
                                nz |= 1u << b;
                            }
                        }
                    }
                }
                else if (any)
                {
                    nz |= 1u << i;
                    if (c > 1)
                    {
                        acs |= 1u << i;
                    }
                }
            }
        }

        reader.Value = value;
        reader.Bits = bits;
        reader.Range = range;
        reader.Position = position;
        nonZero = nz;
        ac = acs;
    }

    /// <summary>Tokens of value 5 and more: categories 1 to 6, a base value plus extra bits (rarer, so not inlined).</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static unsafe (int V, ulong Value, int Bits, uint Range, int Position) ReadLarge(ulong value, int bits, uint range, int position, byte[] data, int end, byte* p)
    {
        int v;
        if (Vp8DecBoolReader.Bit(ref value, ref bits, ref range, ref position, data, end, p[6]) == 0)
        {
            if (Vp8DecBoolReader.Bit(ref value, ref bits, ref range, ref position, data, end, p[7]) == 0)
            {
                v = 5 + Vp8DecBoolReader.Bit(ref value, ref bits, ref range, ref position, data, end, 159);
            }
            else
            {
                v = 7 + 2 * Vp8DecBoolReader.Bit(ref value, ref bits, ref range, ref position, data, end, 165);
                v += Vp8DecBoolReader.Bit(ref value, ref bits, ref range, ref position, data, end, 145);
            }

            return (v, value, bits, range, position);
        }

        ReadOnlySpan<byte> extra;
        if (Vp8DecBoolReader.Bit(ref value, ref bits, ref range, ref position, data, end, p[8]) == 0)
        {
            if (Vp8DecBoolReader.Bit(ref value, ref bits, ref range, ref position, data, end, p[9]) == 0)
            {
                extra = Vp8DecTables.Cat3;
                v = 11;
            }
            else
            {
                extra = Vp8DecTables.Cat4;
                v = 19;
            }
        }
        else if (Vp8DecBoolReader.Bit(ref value, ref bits, ref range, ref position, data, end, p[10]) == 0)
        {
            extra = Vp8DecTables.Cat5;
            v = 35;
        }
        else
        {
            extra = Vp8DecTables.Cat6;
            v = 67;
        }

        var extraBits = 0;
        foreach (var probability in extra)
        {
            extraBits = (extraBits << 1) | Vp8DecBoolReader.Bit(ref value, ref bits, ref range, ref position, data, end, probability);
        }

        return (v + extraBits, value, bits, range, position);
    }

    // ---------------------------------------------------------------------------------------------
    // The pipeline

    private void Run(PixelBuffer destination, byte[]? alpha, int threads)
    {
        _aboveModes = new byte[_mbCols * 4];
        _aboveNonZero = new byte[_mbCols * 9];
        _filterInfo = new byte[_mbCols * _mbRows * 4];
        Span<byte> filterTable = stackalloc byte[32];
        ComputeFilterTable(filterTable);
        var table = filterTable.ToArray();

        var planes = new Planes(_mbCols, _mbRows);
        try
        {
            var recon = new Reconstructor(_mbCols, planes);
            var slots = new RowSlot[Math.Min(Slots, _mbRows)];
            for (var i = 0; i < slots.Length; i++)
            {
                slots[i] = new RowSlot(_mbCols);
            }

            // As the reference decoder: a frame level of 0 turns the filter off, whatever the segments say.
            var filter = _filterLevel != 0;
            if (threads <= 1 || _mbRows < 4)
            {
                for (var row = 0; row < _mbRows; row++)
                {
                    var slot = slots[row % slots.Length];
                    ParseModes(slot);
                    ParseTokens(row, slot, table);
                    recon.ReconstructRow(row, slot.YModes, slot.UvModes, slot.SubModes, slot.Coefficients, slot.NonZero, slot.Ac);
                    if (filter)
                    {
                        FilterRow(planes, row);
                    }

                    if (row > 0)
                    {
                        ConvertRow(planes, row - 1, destination, alpha);
                    }
                }

                ConvertRow(planes, _mbRows - 1, destination, alpha);
            }
            else
            {
                RunPipelined(planes, recon, slots, table, filter, destination, alpha);
            }

            CheckOverrun();
        }
        finally
        {
            planes.Dispose();
        }
    }

    private void CheckOverrun()
    {
        if (_integrity == DecodeIntegrity.TolerateImageData)
        {
            return;
        }

        // A partition read well past its end was cut short; a valid one never needs more than a
        // couple of bytes of look-ahead.
        foreach (var partition in _partitions)
        {
            if (partition.Overrun > 8)
            {
                throw new InvalidImageContentException("The VP8 frame's coefficient data is truncated.");
            }
        }

        if (_modes.Overrun > 8)
        {
            throw new InvalidImageContentException("The VP8 frame's first partition is truncated.");
        }
    }

    private void RunPipelined(Planes planes, Reconstructor recon, RowSlot[] slots, byte[] table, bool filter, PixelBuffer destination, byte[]? alpha)
    {
        var rows = _mbRows;
        var progress = new int[6 * 16]; // coefficients parsed, reconstructed, filtered, (unused), failed, headers parsed; a cache line apart

        bool WaitFor(int stage, int target)
        {
            var spin = default(SpinWait);
            while (Volatile.Read(ref progress[stage * 16]) < target)
            {
                if (Volatile.Read(ref progress[64]) != 0)
                {
                    return false;
                }

                spin.SpinOnce(-1);
            }

            return true;
        }

        void Fail() => Volatile.Write(ref progress[64], 1);

        // Stage 0a: macroblock headers. Waits for reconstruction to free the slot it reuses.
        var modes = Task.Run(() =>
        {
            try
            {
                for (var row = 0; row < rows; row++)
                {
                    if (row >= slots.Length && !WaitFor(1, row - slots.Length + 1))
                    {
                        return;
                    }

                    ParseModes(slots[row % slots.Length]);
                    Volatile.Write(ref progress[64 + 16], row + 1);
                }
            }
            catch
            {
                Fail();
                throw;
            }
        });

        // Stage 0b: coefficients, behind the headers of the same row.
        var parse = Task.Run(() =>
        {
            try
            {
                for (var row = 0; row < rows; row++)
                {
                    if (!WaitFor(5, row + 1))
                    {
                        return;
                    }

                    ParseTokens(row, slots[row % slots.Length], table);
                    Volatile.Write(ref progress[0], row + 1);
                }
            }
            catch
            {
                Fail();
                throw;
            }
        });

        // Stage 1: reconstruct.
        var reconstruct = Task.Run(() =>
        {
            try
            {
                for (var row = 0; row < rows; row++)
                {
                    if (!WaitFor(0, row + 1))
                    {
                        return;
                    }

                    var slot = slots[row % slots.Length];
                    recon.ReconstructRow(row, slot.YModes, slot.UvModes, slot.SubModes, slot.Coefficients, slot.NonZero, slot.Ac);
                    Volatile.Write(ref progress[16], row + 1);
                }
            }
            catch
            {
                Fail();
                throw;
            }
        });

        // Stage 2: loop filter, a row behind reconstruction.
        var filtering = Task.Run(() =>
        {
            try
            {
                for (var row = 0; row < rows; row++)
                {
                    if (!WaitFor(1, row + 1))
                    {
                        return;
                    }

                    if (filter)
                    {
                        FilterRow(planes, row);
                    }

                    Volatile.Write(ref progress[32], row + 1);
                }
            }
            catch
            {
                Fail();
                throw;
            }
        });

        // Stage 3 (this thread): colour conversion, once the filter has finished the row below.
        try
        {
            for (var row = 0; row < rows; row++)
            {
                if (!WaitFor(2, Math.Min(rows, row + 2)))
                {
                    break;
                }

                ConvertRow(planes, row, destination, alpha);
            }
        }
        catch
        {
            Fail();
            throw;
        }
        finally
        {
            try
            {
                Task.WaitAll(modes, parse, reconstruct, filtering);
            }
            catch (AggregateException e) when (e.InnerExceptions.Count > 0)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e.InnerExceptions[0]).Throw();
            }
        }
    }

    /// <summary>The decoded Y, U and V planes, a whole number of macroblocks in size.</summary>
    internal sealed class Planes : IDisposable
    {
        public Planes(int mbCols, int mbRows)
        {
            YStride = mbCols * 16;
            UvStride = mbCols * 8;
            Height = mbRows * 16;
            Y = ArrayPool<byte>.Shared.Rent(YStride * Height);
            U = ArrayPool<byte>.Shared.Rent(UvStride * mbRows * 8);
            V = ArrayPool<byte>.Shared.Rent(UvStride * mbRows * 8);
        }

        public byte[] Y { get; private set; }

        public byte[] U { get; private set; }

        public byte[] V { get; private set; }

        public int YStride { get; }

        public int UvStride { get; }

        public int Height { get; }

        public void Dispose()
        {
            ArrayPool<byte>.Shared.Return(Y);
            ArrayPool<byte>.Shared.Return(U);
            ArrayPool<byte>.Shared.Return(V);
            Y = U = V = [];
        }
    }
}
