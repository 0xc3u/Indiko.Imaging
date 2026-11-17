namespace Indiko.Imaging.Processing;

/// <summary>Geometry: crop, pad, quarter turns and flips, rotation by any angle, skew, and affine and projective transforms.</summary>
/// <remarks>
/// Crops, pads, flips and quarter turns copy whole pixels and never resample, in every storage.
/// Every other transform maps each destination pixel back into the source and reconstructs it
/// with the chosen filter (bicubic unless told otherwise) in premultiplied alpha; the result
/// keeps the source's storage. Unless a target size is given, the canvas grows to hold the
/// whole transformed picture, and the area the picture does not cover takes the background
/// colour (transparent black by default).
/// </remarks>
public sealed partial class ProcessingBuilder
{
    /// <summary>Keep only <paramref name="rectangle"/>, which must lie inside the image.</summary>
    public ProcessingBuilder Crop(Rectangle rectangle)
    {
        if (rectangle.Width <= 0 || rectangle.Height <= 0 || rectangle.X < 0 || rectangle.Y < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(rectangle), rectangle, "The crop rectangle must have a positive size and start inside the image.");
        }

        return Add(new CropStep(rectangle));
    }

    /// <summary>
    /// Place the picture on a canvas of <paramref name="width"/> × <paramref name="height"/>,
    /// filled with <paramref name="color"/>, at <paramref name="anchor"/>. A canvas smaller than
    /// the picture in a dimension cuts it at the anchor.
    /// </summary>
    public ProcessingBuilder Pad(int width, int height, RgbaF color = default, Anchor anchor = Anchor.Center)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        return Add(new PadStep(new Size(width, height), color, anchor));
    }

    /// <summary>Mirror the picture across <paramref name="axis"/>.</summary>
    public ProcessingBuilder Flip(FlipAxis axis) => Orient(Dihedral.From(axis));

    /// <summary>Turn the picture by whole quarter turns, clockwise. Exact: pixels are moved, not resampled.</summary>
    public ProcessingBuilder Rotate(RotateMode mode) => Orient(Dihedral.From(mode));

    /// <summary>Turn the picture by whole quarter turns, clockwise, then mirror it across <paramref name="flip"/>.</summary>
    public ProcessingBuilder RotateFlip(RotateMode rotate, FlipAxis flip) =>
        Orient(Dihedral.From(rotate).Then(Dihedral.From(flip)));

    /// <summary>
    /// Show a picture stored with the given EXIF orientation as it is meant to be seen: the
    /// quarter turn and flip that orientation calls for. See <see cref="Image.AutoOrient"/> to read
    /// the orientation from the image's own metadata.
    /// </summary>
    public ProcessingBuilder Orient(ExifOrientation orientation) => Orient(Dihedral.From(orientation));

    /// <summary>
    /// Rotate clockwise by <paramref name="degrees"/>. Whole quarter turns take the exact path;
    /// any other angle resamples with <paramref name="resampler"/> (bicubic by default) onto a canvas
    /// just large enough to hold the whole rotated picture, filled with <paramref name="background"/>.
    /// </summary>
    public ProcessingBuilder Rotate(float degrees, Resampler? resampler = null, RgbaF background = default)
    {
        if (!float.IsFinite(degrees))
        {
            throw new ArgumentOutOfRangeException(nameof(degrees), degrees, "The angle must be finite.");
        }

        var turn = degrees % 360;
        if (turn % 90 == 0)
        {
            var quarters = ((int)(turn / 90) % 4 + 4) % 4;
            return Rotate((RotateMode)quarters);
        }

        var radians = AffineTransformBuilder.ToRadians(degrees);
        return Add(new TransformStep(
            $"Rotate({degrees})",
            size => Homography.Rotation(radians, size.Width / 2.0, size.Height / 2.0),
            null,
            resampler ?? Resampler.Bicubic,
            background));
    }

    /// <summary>
    /// Shear the picture: columns lean by <paramref name="degreesX"/> from the vertical and rows by
    /// <paramref name="degreesY"/> from the horizontal (see
    /// <see cref="AffineTransformBuilder.AppendSkewDegrees(float, float)"/>). The canvas grows to
    /// hold the whole result.
    /// </summary>
    public ProcessingBuilder Skew(float degreesX, float degreesY, Resampler? resampler = null, RgbaF background = default)
    {
        if (!float.IsFinite(degreesX) || !float.IsFinite(degreesY) || Math.Abs(degreesX) >= 90 || Math.Abs(degreesY) >= 90)
        {
            throw new ArgumentOutOfRangeException(nameof(degreesX), "Skew angles must lie strictly between -90 and 90 degrees.");
        }

        var ax = AffineTransformBuilder.ToRadians(degreesX);
        var ay = AffineTransformBuilder.ToRadians(degreesY);
        return Add(new TransformStep(
            $"Skew({degreesX}, {degreesY})",
            size => Homography.Skew(ax, ay, size.Width / 2.0, size.Height / 2.0),
            null,
            resampler ?? Resampler.Bicubic,
            background));
    }

    /// <summary>
    /// Map the picture through an affine transform onto a canvas just large enough to hold all of
    /// it. The builder is read now; later changes to it do not affect this step.
    /// </summary>
    public ProcessingBuilder Transform(AffineTransformBuilder transform, Resampler? resampler = null, RgbaF background = default)
    {
        ArgumentNullException.ThrowIfNull(transform);
        return Add(new TransformStep("Transform(affine)", transform.Snapshot(), null, resampler ?? Resampler.Bicubic, background));
    }

    /// <summary>
    /// Map the picture through an affine transform straight onto a canvas of
    /// <paramref name="targetSize"/>: destination coordinates are those the transform produces.
    /// </summary>
    public ProcessingBuilder Transform(AffineTransformBuilder transform, Size targetSize, Resampler? resampler = null, RgbaF background = default)
    {
        ArgumentNullException.ThrowIfNull(transform);
        CheckSize(targetSize);
        return Add(new TransformStep("Transform(affine)", transform.Snapshot(), targetSize, resampler ?? Resampler.Bicubic, background));
    }

    /// <summary>
    /// Map the picture through a projective transform onto a canvas just large enough to hold all
    /// of it. The builder is read now; later changes to it do not affect this step.
    /// </summary>
    /// <exception cref="InvalidOperationException">When run: the transform sends part of the picture to infinity.</exception>
    public ProcessingBuilder Transform(ProjectiveTransformBuilder transform, Resampler? resampler = null, RgbaF background = default)
    {
        ArgumentNullException.ThrowIfNull(transform);
        return Add(new TransformStep("Transform(projective)", transform.Snapshot(), null, resampler ?? Resampler.Bicubic, background));
    }

    /// <summary>
    /// Map the picture through a projective transform straight onto a canvas of
    /// <paramref name="targetSize"/>: destination coordinates are those the transform produces.
    /// </summary>
    public ProcessingBuilder Transform(ProjectiveTransformBuilder transform, Size targetSize, Resampler? resampler = null, RgbaF background = default)
    {
        ArgumentNullException.ThrowIfNull(transform);
        CheckSize(targetSize);
        return Add(new TransformStep("Transform(projective)", transform.Snapshot(), targetSize, resampler ?? Resampler.Bicubic, background));
    }

    /// <summary>
    /// Crop to the bounding box of the picture's detail: every pixel whose Sobel edge strength on
    /// luma exceeds <paramref name="threshold"/>, where 1 is a sharp step from black to white. A
    /// picture without such a pixel is left as it is.
    /// </summary>
    /// <param name="threshold">0..1; lower keeps fainter detail.</param>
    public ProcessingBuilder EntropyCrop(float threshold = 0.5f)
    {
        if (!(threshold >= 0 && threshold <= 1))
        {
            throw new ArgumentOutOfRangeException(nameof(threshold), threshold, "The threshold must lie in 0..1.");
        }

        return Add(new EntropyCropStep(threshold));
    }

    /// <summary>A quarter turn or flip; merges with an orientation step just before it.</summary>
    private ProcessingBuilder Orient(Dihedral transform)
    {
        if (_steps.Count > 0 && _steps[^1] is OrientStep previous)
        {
            _steps[^1] = new OrientStep(previous.Transform.Then(transform));
            return this;
        }

        return Add(new OrientStep(transform));
    }

    private static void CheckSize(Size size)
    {
        if (size.Width <= 0 || size.Height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(size), size, "The target size must be positive.");
        }
    }
}
