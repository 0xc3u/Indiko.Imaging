namespace Indiko.Imaging;

/// <summary>A position in pixels; X to the right, Y downwards, from the top-left corner.</summary>
public readonly record struct Point(int X, int Y)
{
    /// <summary>The origin.</summary>
    public static Point Empty => default;

    /// <inheritdoc/>
    public override string ToString() => $"({X}, {Y})";
}

/// <summary>An axis-aligned rectangle in pixels.</summary>
public readonly record struct Rectangle(int X, int Y, int Width, int Height)
{
    /// <summary>The right edge, exclusive.</summary>
    public int Right => X + Width;

    /// <summary>The bottom edge, exclusive.</summary>
    public int Bottom => Y + Height;
}

/// <summary>
/// The orientation values of TIFF 6.0 and EXIF (CIPA DC-008) tag 0x0112: where the first stored
/// row and column lie in the picture as it is meant to be seen.
/// </summary>
public enum ExifOrientation
{
    /// <summary>No value, or a value outside 1..8: treated as <see cref="TopLeft"/>.</summary>
    Unknown = 0,

    /// <summary>1: stored as seen.</summary>
    TopLeft = 1,

    /// <summary>2: mirrored left to right; shown by flipping horizontally.</summary>
    TopRight = 2,

    /// <summary>3: upside down; shown by a half turn.</summary>
    BottomRight = 3,

    /// <summary>4: mirrored top to bottom; shown by flipping vertically.</summary>
    BottomLeft = 4,

    /// <summary>5: transposed; shown by a quarter turn clockwise, then a horizontal flip.</summary>
    LeftTop = 5,

    /// <summary>6: shown by a quarter turn clockwise.</summary>
    RightTop = 6,

    /// <summary>7: transposed across the other diagonal; shown by a quarter turn clockwise, then a vertical flip.</summary>
    RightBottom = 7,

    /// <summary>8: shown by a quarter turn anticlockwise.</summary>
    LeftBottom = 8,
}
