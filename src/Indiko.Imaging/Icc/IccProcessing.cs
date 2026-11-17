using Indiko.Imaging.Icc;
using Indiko.Imaging.Memory;

namespace Indiko.Imaging.Processing;

/// <content>Colour profile conversion as a processing step.</content>
public sealed partial class ProcessingBuilder
{
    /// <summary>
    /// Convert colours through an ICC transform. The transform's channels must fit the storage
    /// (three for RGB, one for grey). The embedded profile is not changed; use
    /// <see cref="Image.ConvertColorProfile"/> to convert and re-tag in one go.
    /// </summary>
    public ProcessingBuilder ColorTransform(IccTransform transform)
    {
        ArgumentNullException.ThrowIfNull(transform);
        return Add(new IccTransformStep(transform));
    }
}

/// <summary>A step converting colours through an <see cref="IccTransform"/>.</summary>
internal sealed class IccTransformStep(IccTransform transform) : PassStep
{
    internal override Pass Build() => new IccPass(transform);

    /// <inheritdoc/>
    public override string ToString() => $"ColorTransform({transform})";
}

internal sealed class IccPass(IccTransform transform) : Pass
{
    public override PixelBuffer Run(PassContext context, PixelBuffer source, bool mayModify)
    {
        var target = mayModify ? source : source.Clone(context.Configuration.Allocator);
        transform.Apply(target, context.Configuration);
        return target;
    }
}
