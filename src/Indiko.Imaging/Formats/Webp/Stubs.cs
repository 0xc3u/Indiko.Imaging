// Placeholder: deleted when the lossless and lossy encoder branches are merged.

#pragma warning disable IDE0060 // Unused parameters: these are signatures only.
#pragma warning disable CA1822

namespace Indiko.Imaging.Formats.Webp.Lossless
{
    /// <summary>Options for the lossless encoder.</summary>
    internal readonly record struct Vp8LEncodeOptions(
        int Method,
        int Quality,
        int NearLossless,
        bool Exact);

    /// <summary>Placeholder for the VP8L decoder.</summary>
    internal static class Vp8LDecoder
    {
        public static (int Width, int Height, bool AlphaHint) ReadHeader(ReadOnlySpan<byte> data) =>
            throw new NotImplementedException("The lossless WebP decoder is not merged yet.");

        public static void Decode(ReadOnlySpan<byte> data, int width, int height, bool headerless, Span<uint> argb, ImagingConfiguration configuration) =>
            throw new NotImplementedException("The lossless WebP decoder is not merged yet.");
    }

    /// <summary>Placeholder for the VP8L encoder.</summary>
    internal static class Vp8LEncoder
    {
        public static byte[] Encode(ReadOnlySpan<uint> argb, int width, int height, int stride, in Vp8LEncodeOptions options, bool headerless, ImagingConfiguration configuration) =>
            throw new NotImplementedException("The lossless WebP encoder is not merged yet.");
    }
}

namespace Indiko.Imaging.Formats.Webp.Lossy
{
    /// <summary>Options for the lossy encoder.</summary>
    internal readonly record struct Vp8EncodeOptions(
        float Quality,
        int Method,
        int EntropyPasses,
        int SnsStrength,
        int FilterStrength,
        int FilterSharpness,
        int Segments);

    /// <summary>Placeholder for the VP8 encoder.</summary>
    internal static class Vp8Encoder
    {
        public static byte[] Encode(ReadOnlySpan<byte> rgba, int width, int height, int stride, in Vp8EncodeOptions options, ImagingConfiguration configuration) =>
            throw new NotImplementedException("The lossy WebP encoder is not merged yet.");
    }
}
