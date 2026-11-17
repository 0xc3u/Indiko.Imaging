namespace Indiko.Imaging;

/// <summary>
/// A pixel layout for bringing pixels into an image or copying them out: the integer and float
/// storages of <see cref="PixelFormat"/> in RGB(A), grey and alpha, the other common channel
/// orders, and packed, signed and two-channel layouts. <see cref="ExchangeFormatExtensions"/>
/// describes each one.
/// </summary>
/// <remarks>
/// <para>Names give the channels in memory order, then the bits per channel.</para>
/// <para>
/// Multi-byte values are in the machine's byte order; the words of the packed layouts
/// (<see cref="Bgr565"/>, <see cref="Bgra4444"/>, <see cref="Bgra5551"/>,
/// <see cref="Rgba1010102"/>) are little-endian.
/// </para>
/// <para>
/// Signed and two-channel layouts map onto storage as follows. Signed normalised values
/// (-1..1) become (v + 1) / 2; the most negative code (-128, -32768) reads as -1, like the one
/// after it. Signed integers become (v + 128) / 255 or (v + 32768) / 65535. Two-channel layouts
/// fill red and green, set blue to 0 and alpha to 1.
/// </para>
/// <para>
/// Writing to an integer layout clamps to its range and rounds half up; writing to a float
/// layout neither clamps nor rounds.
/// </para>
/// </remarks>
public enum ExchangeFormat
{
    // ---- storages: identical to a PixelFormat ----

    /// <summary>8-bit alpha.</summary>
    Alpha8,

    /// <summary>8-bit grey.</summary>
    Gray8,

    /// <summary>16-bit grey, native byte order.</summary>
    Gray16,

    /// <summary>8-bit grey, alpha.</summary>
    GrayAlpha8,

    /// <summary>8-bit grey, alpha, premultiplied.</summary>
    GrayAlpha8Premultiplied,

    /// <summary>16-bit grey, alpha.</summary>
    GrayAlpha16,

    /// <summary>8-bit red, green, blue.</summary>
    Rgb8,

    /// <summary>16-bit red, green, blue.</summary>
    Rgb16,

    /// <summary>Float red, green, blue.</summary>
    RgbF32,

    /// <summary>8-bit red, green, blue, alpha.</summary>
    Rgba8,

    /// <summary>8-bit red, green, blue, alpha, premultiplied.</summary>
    Rgba8Premultiplied,

    /// <summary>16-bit red, green, blue, alpha.</summary>
    Rgba16,

    /// <summary>16-bit red, green, blue, alpha, premultiplied.</summary>
    Rgba16Premultiplied,

    /// <summary>Half-float red, green, blue, alpha.</summary>
    RgbaF16,

    /// <summary>Half-float red, green, blue, alpha, premultiplied.</summary>
    RgbaF16Premultiplied,

    /// <summary>Float red, green, blue, alpha.</summary>
    RgbaF32,

    /// <summary>Float red, green, blue, alpha, premultiplied.</summary>
    RgbaF32Premultiplied,

    // ---- other channel orders ----

    /// <summary>8-bit blue, green, red.</summary>
    Bgr8,

    /// <summary>8-bit blue, green, red, alpha.</summary>
    Bgra8,

    /// <summary>8-bit blue, green, red, alpha, premultiplied.</summary>
    Bgra8Premultiplied,

    /// <summary>8-bit alpha, red, green, blue.</summary>
    Argb8,

    /// <summary>8-bit alpha, red, green, blue, premultiplied.</summary>
    Argb8Premultiplied,

    /// <summary>8-bit alpha, blue, green, red.</summary>
    Abgr8,

    /// <summary>8-bit alpha, blue, green, red, premultiplied.</summary>
    Abgr8Premultiplied,

    // ---- packed ----

    /// <summary>16-bit word: blue in bits 0-4, green 5-10, red 11-15.</summary>
    Bgr565,

    /// <summary>16-bit word: blue in bits 0-3, green 4-7, red 8-11, alpha 12-15.</summary>
    Bgra4444,

    /// <summary>16-bit word: blue in bits 0-4, green 5-9, red 10-14, alpha bit 15.</summary>
    Bgra5551,

    /// <summary>32-bit word: red in bits 0-9, green 10-19, blue 20-29, alpha 30-31.</summary>
    Rgba1010102,

    // ---- signed and two-channel ----

    /// <summary>Two signed bytes (-128..127).</summary>
    SByte2,

    /// <summary>Four signed bytes (-128..127).</summary>
    SByte4,

    /// <summary>Two signed normalised bytes (-1..1).</summary>
    NormalizedByte2,

    /// <summary>Four signed normalised bytes (-1..1).</summary>
    NormalizedByte4,

    /// <summary>Two signed normalised 16-bit values (-1..1).</summary>
    NormalizedShort2,

    /// <summary>Four signed normalised 16-bit values (-1..1).</summary>
    NormalizedShort4,

    /// <summary>Two signed 16-bit integers.</summary>
    Short2,

    /// <summary>Four signed 16-bit integers.</summary>
    Short4,

    /// <summary>Two unsigned 16-bit values: red, green.</summary>
    Rg16,

    /// <summary>One half float, as red.</summary>
    HalfSingle,

    /// <summary>Two half floats: red, green.</summary>
    Half2,
}
