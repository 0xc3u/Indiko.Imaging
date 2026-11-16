namespace Indiko.Imaging.Processing.Convolution;

/// <summary>A neighbourhood operation recorded by the builder; it brings its own pass.</summary>
internal sealed class NeighbourhoodStep(string name, Func<Pass> build) : PassStep
{
    internal override Pass Build() => build();

    /// <inheritdoc/>
    public override string ToString() => name;
}
