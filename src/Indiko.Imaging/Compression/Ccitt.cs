namespace Indiko.Imaging.Compression;

/// <summary>Which CCITT scheme a TIFF Compression tag selects.</summary>
internal enum CcittScheme
{
    /// <summary>Compression 2: modified Huffman runs, no EOLs, each row starts on a byte boundary (TIFF 6.0 Section 10).</summary>
    ModifiedHuffman,

    /// <summary>Compression 3: ITU-T T.4, one- or two-dimensional, rows introduced by EOL.</summary>
    T4,

    /// <summary>Compression 4: ITU-T T.6, two-dimensional against an imaginary white first reference row.</summary>
    T6,
}

/// <summary>Parameters of one CCITT-coded strip or tile.</summary>
/// <param name="Scheme">The coding scheme.</param>
/// <param name="Width">Pixels per row.</param>
/// <param name="TwoDimensional">T4Options bit 0 (T.4 only).</param>
/// <param name="ByteAlignedEol">T4Options bit 2 (T.4 only): fill bits before each EOL so that it ends on a byte boundary.</param>
/// <param name="LsbFirst">FillOrder 2: bits within each input byte are reversed.</param>
internal readonly record struct CcittParameters(
    CcittScheme Scheme,
    int Width,
    bool TwoDimensional,
    bool ByteAlignedEol,
    bool LsbFirst);

/// <summary>
/// The code tables of ITU-T T.4 (07/2003), transcribed from the Recommendation:
/// Table 2 (terminating codes), Table 3a (make-up codes), Table 3b (extended make-up codes)
/// and Table 4 (two-dimensional mode codes). T.6 (11/1988) uses the same tables.
/// </summary>
internal static class CcittCodes
{
    /// <summary>The EOL code word: eleven zeros and a one.</summary>
    public const string EndOfLine = "000000000001";

    /// <summary>T.4 Table 2, white terminating codes for run lengths 0 to 63.</summary>
    public static readonly string[] WhiteTerminating =
    [
        "00110101", "000111", "0111", "1000", "1011", "1100", "1110", "1111",
        "10011", "10100", "00111", "01000", "001000", "000011", "110100", "110101",
        "101010", "101011", "0100111", "0001100", "0001000", "0010111", "0000011", "0000100",
        "0101000", "0101011", "0010011", "0100100", "0011000", "00000010", "00000011", "00011010",
        "00011011", "00010010", "00010011", "00010100", "00010101", "00010110", "00010111", "00101000",
        "00101001", "00101010", "00101011", "00101100", "00101101", "00000100", "00000101", "00001010",
        "00001011", "01010010", "01010011", "01010100", "01010101", "00100100", "00100101", "01011000",
        "01011001", "01011010", "01011011", "01001010", "01001011", "00110010", "00110011", "00110100",
    ];

    /// <summary>T.4 Table 2, black terminating codes for run lengths 0 to 63.</summary>
    public static readonly string[] BlackTerminating =
    [
        "0000110111", "010", "11", "10", "011", "0011", "0010", "00011",
        "000101", "000100", "0000100", "0000101", "0000111", "00000100", "00000111", "000011000",
        "0000010111", "0000011000", "0000001000", "00001100111", "00001101000", "00001101100", "00000110111", "00000101000",
        "00000010111", "00000011000", "000011001010", "000011001011", "000011001100", "000011001101", "000001101000", "000001101001",
        "000001101010", "000001101011", "000011010010", "000011010011", "000011010100", "000011010101", "000011010110", "000011010111",
        "000001101100", "000001101101", "000011011010", "000011011011", "000001010100", "000001010101", "000001010110", "000001010111",
        "000001100100", "000001100101", "000001010010", "000001010011", "000000100100", "000000110111", "000000111000", "000000100111",
        "000000101000", "000001011000", "000001011001", "000000101011", "000000101100", "000001011010", "000001100110", "000001100111",
    ];

    /// <summary>T.4 Table 3a, white make-up codes for run lengths 64, 128, ..., 1728.</summary>
    public static readonly string[] WhiteMakeup =
    [
        "11011", "10010", "010111", "0110111", "00110110", "00110111", "01100100", "01100101",
        "01101000", "01100111", "011001100", "011001101", "011010010", "011010011", "011010100", "011010101",
        "011010110", "011010111", "011011000", "011011001", "011011010", "011011011", "010011000", "010011001",
        "010011010", "011000", "010011011",
    ];

    /// <summary>T.4 Table 3a, black make-up codes for run lengths 64, 128, ..., 1728.</summary>
    public static readonly string[] BlackMakeup =
    [
        "0000001111", "000011001000", "000011001001", "000001011011", "000000110011", "000000110100", "000000110101", "0000001101100",
        "0000001101101", "0000001001010", "0000001001011", "0000001001100", "0000001001101", "0000001110010", "0000001110011", "0000001110100",
        "0000001110101", "0000001110110", "0000001110111", "0000001010010", "0000001010011", "0000001010100", "0000001010101", "0000001011010",
        "0000001011011", "0000001100100", "0000001100101",
    ];

    /// <summary>T.4 Table 3b, extended make-up codes for run lengths 1792, 1856, ..., 2560, shared by both colours.</summary>
    public static readonly string[] ExtendedMakeup =
    [
        "00000001000", "00000001100", "00000001101", "000000010010", "000000010011", "000000010100", "000000010101",
        "000000010110", "000000010111", "000000011100", "000000011101", "000000011110", "000000011111",
    ];

    /// <summary>Two-dimensional modes, in the order of <see cref="ModeCodes"/>.</summary>
    public enum Mode : byte
    {
        Pass,
        Horizontal,
        Vertical0,
        VerticalRight1,
        VerticalRight2,
        VerticalRight3,
        VerticalLeft1,
        VerticalLeft2,
        VerticalLeft3,
        Extension,
    }

    /// <summary>T.4 Table 4, the mode codes. The extension code is followed by three bits that name the extension.</summary>
    public static readonly string[] ModeCodes =
    [
        "0001", "001", "1", "011", "000011", "0000011", "010", "000010", "0000010", "0000001",
    ];

    /// <summary>The code for a run length of the given colour: make-up codes for multiples of 64 up to 2560, terminating codes below 64.</summary>
    public static string RunCode(bool black, int run)
    {
        if (run < 64)
        {
            return (black ? BlackTerminating : WhiteTerminating)[run];
        }

        var index = run / 64 - 1;
        return index < 27 ? (black ? BlackMakeup : WhiteMakeup)[index] : ExtendedMakeup[index - 27];
    }

    /// <summary>Parses a code word written as a string of 0s and 1s.</summary>
    public static (int Bits, int Length) Parse(string code)
    {
        var bits = 0;
        foreach (var c in code)
        {
            bits = (bits << 1) | (c - '0');
        }

        return (bits, code.Length);
    }
}
