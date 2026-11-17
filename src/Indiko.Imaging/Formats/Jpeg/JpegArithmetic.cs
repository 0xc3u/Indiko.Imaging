using System.Runtime.CompilerServices;

namespace Indiko.Imaging.Formats.Jpeg;

/// <summary>
/// The QM arithmetic decoder of ITU-T T.81 Annex D, with the probability estimation state
/// machine of Table D.3. A statistics bin is one byte: the MPS sense in bit 7, the state index
/// in bits 0-6.
/// </summary>
internal ref struct JpegArithmeticReader
{
    /// <summary>
    /// T.81 Table D.3: Qe, Next_Index_LPS, Next_Index_MPS, Switch_MPS for indices 0..112, and
    /// state 113, which never adapts: the fixed probability of one half that sign decisions use.
    /// </summary>
    private static readonly (int Qe, byte NextLps, byte NextMps, byte Switch)[] States =
    [
        (0x5A1D, 1, 1, 1), (0x2586, 14, 2, 0), (0x1114, 16, 3, 0), (0x080B, 18, 4, 0),
        (0x03D8, 20, 5, 0), (0x01DA, 23, 6, 0), (0x00E5, 25, 7, 0), (0x006F, 28, 8, 0),
        (0x0036, 30, 9, 0), (0x001A, 33, 10, 0), (0x000D, 35, 11, 0), (0x0006, 9, 12, 0),
        (0x0003, 10, 13, 0), (0x0001, 12, 13, 0), (0x5A7F, 15, 15, 1), (0x3F25, 36, 16, 0),
        (0x2CF2, 38, 17, 0), (0x207C, 39, 18, 0), (0x17B9, 40, 19, 0), (0x1182, 42, 20, 0),
        (0x0CEF, 43, 21, 0), (0x09A1, 45, 22, 0), (0x072F, 46, 23, 0), (0x055C, 48, 24, 0),
        (0x0406, 49, 25, 0), (0x0303, 51, 26, 0), (0x0240, 52, 27, 0), (0x01B1, 54, 28, 0),
        (0x0144, 56, 29, 0), (0x00F5, 57, 30, 0), (0x00B7, 59, 31, 0), (0x008A, 60, 32, 0),
        (0x0068, 62, 33, 0), (0x004E, 63, 34, 0), (0x003B, 32, 35, 0), (0x002C, 33, 9, 0),
        (0x5AE1, 37, 37, 1), (0x484C, 64, 38, 0), (0x3A0D, 65, 39, 0), (0x2EF1, 67, 40, 0),
        (0x261F, 68, 41, 0), (0x1F33, 69, 42, 0), (0x19A8, 70, 43, 0), (0x1518, 72, 44, 0),
        (0x1177, 73, 45, 0), (0x0E74, 74, 46, 0), (0x0BFB, 75, 47, 0), (0x09F8, 77, 48, 0),
        (0x0861, 78, 49, 0), (0x0706, 79, 50, 0), (0x05CD, 48, 51, 0), (0x04DE, 50, 52, 0),
        (0x040F, 50, 53, 0), (0x0363, 51, 54, 0), (0x02D4, 52, 55, 0), (0x025C, 53, 56, 0),
        (0x01F8, 54, 57, 0), (0x01A4, 55, 58, 0), (0x0160, 56, 59, 0), (0x0125, 57, 60, 0),
        (0x00F6, 58, 61, 0), (0x00CB, 59, 62, 0), (0x00AB, 61, 63, 0), (0x008F, 61, 32, 0),
        (0x5B12, 65, 65, 1), (0x4D04, 80, 66, 0), (0x412C, 81, 67, 0), (0x37D8, 82, 68, 0),
        (0x2FE8, 83, 69, 0), (0x293C, 84, 70, 0), (0x2379, 86, 71, 0), (0x1EDF, 87, 72, 0),
        (0x1AA9, 87, 73, 0), (0x174E, 72, 74, 0), (0x1424, 72, 75, 0), (0x119C, 74, 76, 0),
        (0x0F6B, 74, 77, 0), (0x0D51, 75, 78, 0), (0x0BB6, 77, 79, 0), (0x0A40, 77, 48, 0),
        (0x5832, 80, 81, 1), (0x4D1C, 88, 82, 0), (0x438E, 89, 83, 0), (0x3BDD, 90, 84, 0),
        (0x34EE, 91, 85, 0), (0x2EAE, 92, 86, 0), (0x299A, 93, 87, 0), (0x2516, 86, 71, 0),
        (0x5570, 88, 89, 1), (0x4CA9, 95, 90, 0), (0x44D9, 96, 91, 0), (0x3E22, 97, 92, 0),
        (0x3824, 99, 93, 0), (0x32B4, 99, 94, 0), (0x2E17, 93, 86, 0), (0x56A8, 95, 96, 1),
        (0x4F46, 101, 97, 0), (0x47E5, 102, 98, 0), (0x41CF, 103, 99, 0), (0x3C3D, 104, 100, 0),
        (0x375E, 99, 93, 0), (0x5231, 105, 102, 0), (0x4C0F, 106, 103, 0), (0x4639, 107, 104, 0),
        (0x415E, 103, 99, 0), (0x5627, 105, 106, 1), (0x50E7, 108, 107, 0), (0x4B85, 109, 103, 0),
        (0x5597, 110, 109, 0), (0x504F, 111, 107, 0), (0x5A10, 110, 111, 1), (0x5522, 112, 109, 0),
        (0x59EB, 112, 111, 1),
        (0x5A1D, 113, 113, 0),
    ];

    /// <summary>
    /// <see cref="States"/> by whole statistics bin (MPS sense included): Qe, and the bin after an
    /// MPS and after an LPS, with the sense already switched where Table D.3 says so. Bins that no
    /// transition produces behave as state 113.
    /// </summary>
    /// <remarks>Declared after <see cref="States"/>, so initialised after it.</remarks>
    private static readonly int[] QeByBin = BuildTransitions().Qe;

    private static readonly byte[] AfterMps = BuildTransitions().AfterMps;

    private static readonly byte[] AfterLps = BuildTransitions().AfterLps;

    private static (int[] Qe, byte[] AfterMps, byte[] AfterLps) BuildTransitions()
    {
        var qeByBin = new int[256];
        var afterMps = new byte[256];
        var afterLps = new byte[256];
        for (var bin = 0; bin < 256; bin++)
        {
            var sense = bin & 0x80;
            var (qe, nextLps, nextMps, switchMps) = States[Math.Min(bin & 0x7F, States.Length - 1)];
            qeByBin[bin] = qe;
            afterMps[bin] = (byte)(sense | nextMps);
            afterLps[bin] = (byte)((sense ^ (switchMps << 7)) | nextLps);
        }

        return (qeByBin, afterMps, afterLps);
    }

    private readonly ReadOnlySpan<byte> _data;
    private int _position;
    private uint _c;
    private uint _a;
    private int _ct;

    public JpegArithmeticReader(ReadOnlySpan<byte> data, int position)
    {
        _data = data;
        _position = position;
        Marker = 0;
        _c = 0;
        _a = 0;
        _ct = -16; // two bytes must be read before decoding starts (D.2.1, Initdec)
    }

    /// <summary>The marker that stopped the data, or 0.</summary>
    public byte Marker { get; private set; }

    public readonly int Position => _position;

    /// <summary>Decode one binary decision with statistics bin <paramref name="bin"/> (D.2.2, Decode(S)).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Decode(ref byte bin)
    {
        // Renormalise and read data (D.2.6), counting down the bits left in C.
        while (_a < 0x8000)
        {
            if (--_ct < 0)
            {
                _c = (_c << 8) | NextByte();
                if ((_ct += 8) < 0 && ++_ct == 0)
                {
                    // The two initial bytes are in: set A so it becomes 0x10000 below.
                    _a = 0x8000;
                }
            }

            _a <<= 1;
        }

        var state = bin;
        var qe = (uint)QeByBin[state];
        var temp = _a - qe;
        _a = temp;
        temp <<= _ct;
        var mps = state >> 7;
        if (_c >= temp)
        {
            // Lower part of the interval: an LPS unless a conditional exchange makes it the MPS (D.2.4).
            _c -= temp;
            if (_a < qe)
            {
                _a = qe;
                bin = AfterMps[state];
                return mps;
            }

            _a = qe;
            bin = AfterLps[state];
            return mps ^ 1;
        }

        if (_a < 0x8000)
        {
            // Renormalisation after an MPS, with the conditional exchange (D.2.5).
            if (_a < qe)
            {
                bin = AfterLps[state];
                return mps ^ 1;
            }

            bin = AfterMps[state];
        }

        return mps;
    }

    private uint NextByte()
    {
        if (Marker != 0 || _position >= _data.Length)
        {
            return 0;
        }

        var b = _data[_position++];
        if (b != 0xFF)
        {
            return b;
        }

        while (_position < _data.Length && _data[_position] == 0xFF)
        {
            _position++;
        }

        if (_position < _data.Length && _data[_position] == 0)
        {
            _position++;
            return 0xFF; // stuffed byte
        }

        // A marker: the coded data ends; zeros from here (D.2.6).
        Marker = _position < _data.Length ? _data[_position] : (byte)0xD9;
        _position--;
        while (_position > 0 && _data[_position] == 0xFF && _data[_position - 1] == 0xFF)
        {
            _position--;
        }

        return 0;
    }

    /// <summary>Start a new interval: reset the coder and consume the restart marker.</summary>
    public void Restart()
    {
        if (Marker is >= 0xD0 and <= 0xD7)
        {
            _position += 2;
        }
        else
        {
            while (_position + 1 < _data.Length && !(_data[_position] == 0xFF && _data[_position + 1] is >= 0xD0 and <= 0xD7))
            {
                _position++;
            }

            _position = Math.Min(_data.Length, _position + 2);
        }

        Marker = 0;
        _c = 0;
        _a = 0;
        _ct = -16;
    }
}
