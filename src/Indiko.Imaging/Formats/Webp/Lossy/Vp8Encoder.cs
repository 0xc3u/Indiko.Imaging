namespace Indiko.Imaging.Formats.Webp.Lossy;

/// <summary>Options for the lossy encoder.</summary>
/// <param name="Quality">0 … 100: maps to the base quantiser; larger keeps more detail.</param>
/// <param name="Method">0 … 6: speed against compression. 0–1 choose modes by prediction error,
/// 2–3 by rate and distortion among a preselection of subblock modes, 4 and above try every mode.</param>
/// <param name="EntropyPasses">1 … 10: passes of mode decision, each with the token probabilities the previous one measured.</param>
/// <param name="SnsStrength">0 … 100: spatial noise shaping; how much busier areas get a coarser quantiser than flat ones.</param>
/// <param name="FilterStrength">0 … 100: loop-filter strength (0 = off).</param>
/// <param name="FilterSharpness">0 … 7: loop-filter sharpness.</param>
/// <param name="Segments">1 … 4: segments, each with its own quantiser and filter level.</param>
internal readonly record struct Vp8EncodeOptions(
    float Quality,
    int Method,
    int EntropyPasses,
    int SnsStrength,
    int FilterStrength,
    int FilterSharpness,
    int Segments);

/// <summary>
/// The VP8 lossy encoder (RFC 6386): key frames only, as WebP stills use them. Produces the
/// bitstream without RIFF framing.
/// </summary>
internal static class Vp8Encoder
{
    /// <summary>
    /// Encodes RGBA8 rows (row r at r × stride bytes; alpha ignored — the container codes alpha
    /// separately) to a complete VP8 key-frame bitstream: the 10-byte frame tag/start code/size
    /// header and the partitions, without RIFF framing. The RGB→YUV 4:2:0 conversion is the
    /// encoder's job.
    /// </summary>
    public static byte[] Encode(ReadOnlySpan<byte> rgba, int width, int height, int stride, in Vp8EncodeOptions options, ImagingConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        Validate(rgba, width, height, stride, options);
        var frame = new Vp8EncFrame(width, height, options, configuration);
        frame.Import(rgba, stride, configuration);
        return frame.Encode();
    }

    /// <summary>As <see cref="Encode"/>, and hands back the encoder's own reconstruction (Y, U, V planes padded to whole macroblocks, before loop filtering).</summary>
    internal static byte[] EncodeWithReconstruction(ReadOnlySpan<byte> rgba, int width, int height, int stride, in Vp8EncodeOptions options, ImagingConfiguration configuration, out byte[] reconstruction)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        Validate(rgba, width, height, stride, options);
        var frame = new Vp8EncFrame(width, height, options, configuration);
        var mbw = (width + 15) >> 4;
        var mbh = (height + 15) >> 4;
        reconstruction = new byte[mbw * mbh * 256 * 3 / 2];
        frame.Reconstruction = reconstruction;
        frame.Import(rgba, stride, configuration);
        return frame.Encode();
    }

    internal static void Validate(ReadOnlySpan<byte> rgba, int width, int height, int stride, in Vp8EncodeOptions options)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(width, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(width, 16383);
        ArgumentOutOfRangeException.ThrowIfLessThan(height, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(height, 16383);
        ArgumentOutOfRangeException.ThrowIfLessThan(stride, width * 4);
        if ((long)stride * (height - 1) + width * 4L > rgba.Length)
        {
            throw new ArgumentException("The pixel buffer is smaller than the image.", nameof(rgba));
        }

        if (!(options.Quality is >= 0f and <= 100f))
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.Quality, "Quality must be between 0 and 100.");
        }

        Check(options.Method, 0, 6, "Method", options);
        Check(options.EntropyPasses, 1, 10, "EntropyPasses", options);
        Check(options.SnsStrength, 0, 100, "SnsStrength", options);
        Check(options.FilterStrength, 0, 100, "FilterStrength", options);
        Check(options.FilterSharpness, 0, 7, "FilterSharpness", options);
        Check(options.Segments, 1, 4, "Segments", options);
    }

    private static void Check(int value, int min, int max, string name, in Vp8EncodeOptions options)
    {
        if (value < min || value > max)
        {
            throw new ArgumentOutOfRangeException(nameof(options), value, $"{name} must be between {min} and {max}.");
        }
    }
}
