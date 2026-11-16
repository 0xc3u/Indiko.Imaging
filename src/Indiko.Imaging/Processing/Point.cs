namespace Indiko.Imaging.Processing;

/// <summary>A position in pixels; X to the right, Y downwards, from the top-left corner.</summary>
public readonly record struct Point(int X, int Y)
{
    /// <summary>The origin.</summary>
    public static Point Empty => default;

    /// <inheritdoc/>
    public override string ToString() => $"({X}, {Y})";
}
