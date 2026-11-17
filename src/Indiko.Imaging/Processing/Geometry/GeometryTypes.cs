namespace Indiko.Imaging.Processing;

/// <summary>The axis a picture is mirrored across.</summary>
public enum FlipAxis
{
    /// <summary>No mirroring.</summary>
    None,

    /// <summary>Left and right change places: each row is reversed.</summary>
    Horizontal,

    /// <summary>Top and bottom change places: the order of rows is reversed.</summary>
    Vertical,
}

/// <summary>A rotation by a whole number of quarter turns, clockwise as seen on screen.</summary>
public enum RotateMode
{
    /// <summary>No rotation.</summary>
    None,

    /// <summary>A quarter turn clockwise: the top row becomes the right column.</summary>
    Rotate90,

    /// <summary>A half turn.</summary>
    Rotate180,

    /// <summary>Three quarter turns clockwise (a quarter turn anticlockwise): the top row becomes the left column.</summary>
    Rotate270,
}

/// <summary>The side of the picture a taper shortens.</summary>
public enum TaperSide
{
    /// <summary>The left edge.</summary>
    Left,

    /// <summary>The right edge.</summary>
    Right,

    /// <summary>The top edge.</summary>
    Top,

    /// <summary>The bottom edge.</summary>
    Bottom,
}

/// <summary>Which corners of the tapered side move.</summary>
public enum TaperCorner
{
    /// <summary>
    /// The left corner of a top or bottom side, or the top corner of a left or right side; the
    /// other corner stays.
    /// </summary>
    LeftOrTop,

    /// <summary>
    /// The right corner of a top or bottom side, or the bottom corner of a left or right side; the
    /// other corner stays.
    /// </summary>
    RightOrBottom,

    /// <summary>Both corners move towards the middle of the side by half the fraction each.</summary>
    Both,
}

