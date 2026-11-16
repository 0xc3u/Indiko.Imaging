namespace Indiko.Imaging.Processing.Convolution;

/// <summary>
/// What a neighbourhood operation reads where its window reaches past the edge of the image.
/// </summary>
/// <remarks>
/// For a row <c>a b c d</c>, the pixels to the left of <c>a</c> read as:
/// <list type="bullet">
/// <item><see cref="Clamp"/>: <c>a a a | a b c d</c>.</item>
/// <item><see cref="Repeat"/>: <c>b c d | a b c d</c> (the image tiles, also called wrap).</item>
/// <item><see cref="Mirror"/>: <c>d c b | a b c d</c> (reflected about the edge pixel, which is not repeated).</item>
/// </list>
/// The border always belongs to the whole image: an operation restricted to an area still reads
/// real pixels outside the area.
/// </remarks>
public enum BorderMode
{
    /// <summary>The edge pixel repeats outwards.</summary>
    Clamp,

    /// <summary>The image repeats: reading past the right edge continues at the left edge.</summary>
    Repeat,

    /// <summary>The image is reflected about its edge pixel, without repeating it.</summary>
    Mirror,
}
