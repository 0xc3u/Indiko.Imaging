// Placeholder: deleted when the CCITT codecs are merged.
namespace Indiko.Imaging.Compression;

/// <summary>Which CCITT scheme a TIFF Compression tag selects.</summary>
internal enum CcittScheme
{
    ModifiedHuffman,
    T4,
    T6,
}

/// <summary>Parameters of one CCITT-coded strip or tile.</summary>
internal readonly record struct CcittParameters(
    CcittScheme Scheme,
    int Width,
    bool TwoDimensional,
    bool ByteAlignedEol,
    bool LsbFirst);

/// <summary>Placeholder for the CCITT decoder.</summary>
internal static class CcittDecoder
{
    public static int Decode(ReadOnlySpan<byte> data, in CcittParameters parameters, int rows, Span<byte> output, int stride) =>
        throw new NotImplementedException("The CCITT codecs are not merged yet.");
}

/// <summary>Placeholder for the CCITT encoder.</summary>
internal static class CcittEncoder
{
    public static void Encode(ReadOnlySpan<byte> input, int stride, int rows, in CcittParameters parameters, System.Buffers.IBufferWriter<byte> output) =>
        throw new NotImplementedException("The CCITT codecs are not merged yet.");
}
