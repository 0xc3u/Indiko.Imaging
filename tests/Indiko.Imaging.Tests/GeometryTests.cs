using System.Buffers.Binary;
using System.Numerics;
using Indiko.Imaging.Processing;

namespace Indiko.Imaging.Tests;

/// <summary>Geometry moves pixels where it says, exactly where it promises exactness.</summary>
public sealed class GeometryTests
{
    // ---------------- helpers ----------------

    public static TheoryData<ColorModel, ComponentType, bool> EveryStorage()
    {
        var data = new TheoryData<ColorModel, ComponentType, bool>();
        foreach (var model in Enum.GetValues<ColorModel>())
        {
            foreach (var component in Enum.GetValues<ComponentType>())
            {
                data.Add(model, component, false);
                if (model is ColorModel.Rgba or ColorModel.GrayAlpha)
                {
                    data.Add(model, component, true);
                }
            }
        }

        return data;
    }

    /// <summary>Every byte random: the exact paths must carry any bit pattern, NaNs included.</summary>
    private static Image Noise(int width, int height, PixelFormat format, int seed = 1)
    {
        var image = Image.Create(width, height, format);
        var random = new Random(seed);
        for (var y = 0; y < height; y++)
        {
            random.NextBytes(image.Frames.Root.GetRow(y));
        }

        return image;
    }

    /// <summary>Opaque 8-bit RGBA noise.</summary>
    private static Image OpaqueNoise(int width, int height, int seed = 1)
    {
        var image = Noise(width, height, PixelFormat.Rgba8, seed);
        for (var y = 0; y < height; y++)
        {
            var row = image.Frames.Root.GetRow(y);
            for (var x = 3; x < row.Length; x += 4)
            {
                row[x] = 255;
            }
        }

        return image;
    }

    private static Image Gray(int width, int height, Func<int, int, byte> value)
    {
        var bytes = new byte[width * height];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                bytes[y * width + x] = value(x, y);
            }
        }

        return Image.FromPixels(bytes, width, height, ExchangeFormat.Gray8);
    }

    private static byte[] Bytes(Image image)
    {
        var frame = image.Frames.Root;
        var rowBytes = frame.Width * frame.Format.BytesPerPixel;
        var all = new byte[rowBytes * frame.Height];
        for (var y = 0; y < frame.Height; y++)
        {
            frame.GetRow(y).CopyTo(all.AsSpan(y * rowBytes));
        }

        return all;
    }

    private static byte[] Rgba(Image image)
    {
        var bytes = new byte[image.Width * image.Height * 4];
        image.CopyPixels(bytes, ExchangeFormat.Rgba8);
        return bytes;
    }

    private static byte[] Pixel(Image image, int x, int y)
    {
        var bpp = image.Format.BytesPerPixel;
        return image.Frames.Root.GetRow(y).Slice(x * bpp, bpp).ToArray();
    }

    private static void AssertClose(byte[] expected, byte[] actual, int tolerance)
    {
        Assert.Equal(expected.Length, actual.Length);
        for (var i = 0; i < expected.Length; i++)
        {
            if (Math.Abs(expected[i] - actual[i]) > tolerance)
            {
                Assert.Fail($"Byte {i} (pixel {i / 4}, channel {i % 4}): expected {expected[i]}, got {actual[i]}.");
            }
        }
    }

    // ---------------- quarter turns and flips ----------------

    [Theory]
    [MemberData(nameof(EveryStorage))]
    public void FourQuarterTurnsReturnTheSameBytes(ColorModel model, ComponentType component, bool premultiplied)
    {
        var format = new PixelFormat(model, component, premultiplied);
        foreach (var (w, h) in new[] { (7, 5), (131, 70) })
        {
            using var original = Noise(w, h, format);
            var current = original.Clone();
            for (var i = 0; i < 4; i++)
            {
                var next = current.Derive(p => p.Rotate(RotateMode.Rotate90));
                Assert.Equal(i % 2 == 0 ? new Size(h, w) : new Size(w, h), next.Size);
                Assert.Equal(format, next.Format);
                current.Dispose();
                current = next;
            }

            Assert.Equal(Bytes(original), Bytes(current));
            current.Dispose();
        }
    }

    [Theory]
    [MemberData(nameof(EveryStorage))]
    public void FlippingTwiceIsTheIdentityInPlaceAndCopied(ColorModel model, ComponentType component, bool premultiplied)
    {
        var format = new PixelFormat(model, component, premultiplied);
        using var original = Noise(67, 33, format);
        foreach (var axis in new[] { FlipAxis.Horizontal, FlipAxis.Vertical })
        {
            using var once = original.Derive(p => p.Flip(axis));
            Assert.NotEqual(Bytes(original), Bytes(once));
            using var twice = once.Derive(p => p.Flip(axis));
            Assert.Equal(Bytes(original), Bytes(twice));

            using var inPlace = original.Clone();
            inPlace.Apply(p => p.Flip(axis));
            Assert.Equal(Bytes(once), Bytes(inPlace));
            inPlace.Apply(p => p.Flip(axis));
            Assert.Equal(Bytes(original), Bytes(inPlace));
        }

        // A half turn in place swaps rows and reverses them.
        using var half = original.Clone();
        half.Apply(p => p.Rotate(RotateMode.Rotate180));
        using var halfCopy = original.Derive(p => p.Flip(FlipAxis.Horizontal)).Derive(p => p.Flip(FlipAxis.Vertical));
        Assert.Equal(Bytes(halfCopy), Bytes(half));
    }

    [Fact]
    public void LargePicturesStreamTheirOutputAndStayExact()
    {
        // Over 32 MB: written with streaming stores, and held in more than one segment.
        using var original = Noise(3000, 2900, PixelFormat.Rgba8, seed: 3);
        using var probe = original.Derive(p => p.Flip(FlipAxis.Horizontal));
        // Streaming stores exist on x86 only (SSE2); elsewhere the copy is a plain one.
        Assert.Equal(System.Runtime.Intrinsics.X86.Sse2.IsSupported, PixelCopy.ShouldStream(probe.Frames.Root.Pixels));
        Assert.True(probe.Frames.Root.Pixels.SegmentCount > 1);

        using var r90 = original.Derive(p => p.Rotate(RotateMode.Rotate90));
        using var r180 = r90.Derive(p => p.Rotate(RotateMode.Rotate90));
        using var r270 = r180.Derive(p => p.Rotate(RotateMode.Rotate90));
        using var r360 = r270.Derive(p => p.Rotate(RotateMode.Rotate90));
        Assert.Equal(Bytes(original), Bytes(r360));

        using var back = probe.Derive(p => p.Flip(FlipAxis.Horizontal));
        Assert.Equal(Bytes(original), Bytes(back));

        using var half = original.Derive(p => p.Rotate(RotateMode.Rotate180));
        using var halfBack = half.Derive(p => p.Flip(FlipAxis.Vertical)).Derive(p => p.Flip(FlipAxis.Horizontal));
        Assert.Equal(Bytes(original), Bytes(halfBack));
    }

    [Fact]
    public void EightBitStoragesResampleLikeTheirRgbaEquivalent()
    {
        // Rgb8 is sampled through an 8-bit RGBA copy; it must agree with Rgba8 sampled in place.
        using var rgba = OpaqueNoise(50, 40, seed: 5);
        using var rgb = rgba.ConvertTo(PixelFormat.Rgb8);
        using var a = rgba.Derive(p => p.Rotate(31, background: new RgbaF(0, 0, 0, 1)));
        using var b = rgb.Derive(p => p.Rotate(31, background: new RgbaF(0, 0, 0, 1)));
        Assert.Equal(PixelFormat.Rgb8, b.Format);
        Assert.Equal(Rgba(a), Rgba(b));
    }

    [Fact]
    public void QuarterTurnsAndFlipsPutPixelsWhereExpected()
    {
        // 3 × 2:  0 1 2
        //         3 4 5
        using var image = Gray(3, 2, (x, y) => (byte)(y * 3 + x));

        using var r90 = image.Derive(p => p.Rotate(RotateMode.Rotate90));
        Assert.Equal(new Size(2, 3), r90.Size);
        Assert.Equal([3, 0, 4, 1, 5, 2], Bytes(r90));

        using var r180 = image.Derive(p => p.Rotate(RotateMode.Rotate180));
        Assert.Equal([5, 4, 3, 2, 1, 0], Bytes(r180));

        using var r270 = image.Derive(p => p.Rotate(RotateMode.Rotate270));
        Assert.Equal([2, 5, 1, 4, 0, 3], Bytes(r270));

        using var h = image.Derive(p => p.Flip(FlipAxis.Horizontal));
        Assert.Equal([2, 1, 0, 5, 4, 3], Bytes(h));

        using var v = image.Derive(p => p.Flip(FlipAxis.Vertical));
        Assert.Equal([3, 4, 5, 0, 1, 2], Bytes(v));

        // Rotate first, then flip: a quarter turn then a mirror is the transpose.
        using var transpose = image.Derive(p => p.RotateFlip(RotateMode.Rotate90, FlipAxis.Horizontal));
        Assert.Equal([0, 3, 1, 4, 2, 5], Bytes(transpose));
    }

    [Fact]
    public void ConsecutiveQuarterTurnsAndFlipsMergeIntoOneStep()
    {
        using var image = Gray(3, 2, (x, y) => (byte)(y * 3 + x));
        var steps = 0;
        using var result = image.Derive(p =>
        {
            p.Rotate(RotateMode.Rotate90).Flip(FlipAxis.Vertical).Rotate(RotateMode.Rotate90).Flip(FlipAxis.Vertical);
            steps = p.Steps.Count;
        });

        Assert.Equal(1, steps);

        // A quarter turn, a vertical flip, a quarter turn and a vertical flip is the identity.
        Assert.Equal(Bytes(image), Bytes(result));
    }

    [Theory]
    [InlineData(90f, RotateMode.Rotate90)]
    [InlineData(-90f, RotateMode.Rotate270)]
    [InlineData(180f, RotateMode.Rotate180)]
    [InlineData(450f, RotateMode.Rotate90)]
    [InlineData(-360f, RotateMode.None)]
    public void WholeQuarterAnglesTakeTheExactPath(float degrees, RotateMode mode)
    {
        using var image = Noise(19, 11, PixelFormat.RgbaF32);
        using var exact = image.Derive(p => p.Rotate(mode));
        using var byAngle = image.Derive(p => p.Rotate(degrees));
        Assert.Equal(Bytes(exact), Bytes(byAngle));
    }

    [Fact]
    public void AQuarterTurnThroughTheGeneralTransformEqualsTheExactOne()
    {
        using var image = OpaqueNoise(23, 14);
        using var exact = image.Derive(p => p.Rotate(RotateMode.Rotate90));

        // Detected as whole-pixel and copied.
        using var affine = image.Derive(p => p.Transform(new AffineTransformBuilder().AppendRotationDegrees(90)));
        Assert.Equal(Bytes(exact), Bytes(affine));

        // A hair off a quarter turn: through the filter, every tap a whisker from a pixel centre.
        using var filtered = image.Derive(p => p.Rotate(90.00001f));
        Assert.Equal(exact.Size, filtered.Size);
        AssertClose(Rgba(exact), Rgba(filtered), 1);
    }

    // ---------------- crop and pad ----------------

    [Theory]
    [MemberData(nameof(EveryStorage))]
    public void CropCopiesTheRectangle(ColorModel model, ComponentType component, bool premultiplied)
    {
        var format = new PixelFormat(model, component, premultiplied);
        using var image = Noise(40, 30, format);
        var rect = new Rectangle(7, 5, 20, 13);
        using var cropped = image.Derive(p => p.Crop(rect));
        Assert.Equal(new Size(20, 13), cropped.Size);
        for (var y = 0; y < rect.Height; y++)
        {
            for (var x = 0; x < rect.Width; x++)
            {
                Assert.Equal(Pixel(image, rect.X + x, rect.Y + y), Pixel(cropped, x, y));
            }
        }
    }

    [Fact]
    public void CropOutsideTheImageFails()
    {
        using var image = Noise(10, 10, PixelFormat.Rgba8);
        Assert.Throws<InvalidOperationException>(() => image.Derive(p => p.Crop(new Rectangle(5, 5, 6, 2))));
        Assert.Throws<ArgumentOutOfRangeException>(() => image.Derive(p => p.Crop(new Rectangle(0, 0, 0, 2))));
    }

    [Fact]
    public void CropInPlaceChangesTheSize()
    {
        using var image = Gray(5, 4, (x, y) => (byte)(y * 5 + x));
        image.Apply(p => p.Crop(new Rectangle(1, 2, 3, 2)));
        Assert.Equal(new Size(3, 2), image.Size);
        Assert.Equal([11, 12, 13, 16, 17, 18], Bytes(image));
    }

    [Theory]
    [InlineData(Anchor.TopLeft, 0, 0)]
    [InlineData(Anchor.Center, 3, 2)]
    [InlineData(Anchor.BottomRight, 6, 4)]
    [InlineData(Anchor.Right, 6, 2)]
    [InlineData(Anchor.Bottom, 3, 4)]
    public void PadPlacesThePictureAtTheAnchor(Anchor anchor, int left, int top)
    {
        using var image = Noise(4, 3, PixelFormat.Rgba16);
        var fill = new RgbaF(1, 0, 0, 1);
        using var padded = image.Derive(p => p.Pad(10, 7, fill, anchor));
        Assert.Equal(new Size(10, 7), padded.Size);
        using var red = Image.Create(1, 1, PixelFormat.Rgba16, fill);
        var redPixel = Pixel(red, 0, 0);
        for (var y = 0; y < 7; y++)
        {
            for (var x = 0; x < 10; x++)
            {
                var inside = x >= left && x < left + 4 && y >= top && y < top + 3;
                Assert.Equal(inside ? Pixel(image, x - left, y - top) : redPixel, Pixel(padded, x, y));
            }
        }
    }

    [Fact]
    public void PadSmallerThanThePictureCutsItAtTheAnchor()
    {
        using var image = Gray(5, 3, (x, y) => (byte)(y * 5 + x));
        using var padded = image.Derive(p => p.Pad(3, 5, new RgbaF(1, 1, 1, 1), Anchor.Center));
        Assert.Equal(
            [255, 255, 255, 1, 2, 3, 6, 7, 8, 11, 12, 13, 255, 255, 255],
            Bytes(padded));
    }

    // ---------------- resampled transforms ----------------

    public static TheoryData<string> ResampledTransforms() => ["rotate", "skew", "affine", "minify", "projective"];

    private static void Describe(ProcessingBuilder p, string kind, RgbaF background) => _ = kind switch
    {
        "rotate" => p.Rotate(37, background: background),
        "skew" => p.Skew(12, 5, background: background),
        "affine" => p.Transform(new AffineTransformBuilder().AppendScale(1.7f, 0.8f).AppendRotationDegrees(-20).AppendSkewDegrees(10, 0), background: background),
        "minify" => p.Transform(new AffineTransformBuilder().AppendScale(0.3f).AppendRotationDegrees(15), Resampler.Lanczos3, background),
        _ => p.Transform(new ProjectiveTransformBuilder().AppendTaper(TaperSide.Right, TaperCorner.Both, 0.5f), background: background),
    };

    [Theory]
    [MemberData(nameof(ResampledTransforms))]
    public void AConstantPictureStaysConstant(string kind)
    {
        var color = new RgbaF(0.2f, 0.6f, 0.9f, 1);
        foreach (var format in new[] { PixelFormat.Rgba8, PixelFormat.Rgb16, PixelFormat.RgbaF32, PixelFormat.GrayAlpha8 })
        {
            using var image = Image.Create(60, 40, format, color);
            using var result = image.Derive(p => Describe(p, kind, color));
            Assert.Equal(format, result.Format);
            var expected = Rgba(image)[..4];
            var actual = Rgba(result);
            for (var i = 0; i < actual.Length; i++)
            {
                Assert.InRange(actual[i], expected[i % 4] - 1, expected[i % 4] + 1);
            }
        }
    }

    [Theory]
    [MemberData(nameof(ResampledTransforms))]
    public void TheMiddleOfAConstantPictureIgnoresTheBackground(string kind)
    {
        using var image = Image.Create(60, 40, PixelFormat.Rgba8, new RgbaF(0.2f, 0.6f, 0.9f, 1));
        using var result = image.Derive(p => Describe(p, kind, default));
        var rgba = Rgba(result);
        var centre = ((result.Height / 2 * result.Width) + result.Width / 2) * 4;
        AssertClose(Rgba(image)[..4], rgba[centre..(centre + 4)], 1);

        // The top-right corner of the canvas lies outside the picture: transparent, or nearly so
        // where a widened reduction filter reaches it.
        Assert.InRange(rgba[(result.Width - 1) * 4 + 3], 0, kind == "minify" ? 127 : 0);
    }

    [Fact]
    public void RotationGrowsTheCanvasToHoldTheWholePicture()
    {
        using var image = OpaqueNoise(200, 150);
        using var rotated = image.Derive(p => p.Rotate(37));
        var radians = 37 * Math.PI / 180;
        var width = 200 * Math.Cos(radians) + 150 * Math.Sin(radians);
        var height = 200 * Math.Sin(radians) + 150 * Math.Cos(radians);
        Assert.InRange(rotated.Width, Math.Floor(width), Math.Ceiling(width) + 1);
        Assert.InRange(rotated.Height, Math.Floor(height), Math.Ceiling(height) + 1);
    }

    [Theory]
    [InlineData("Bicubic")]
    [InlineData("Lanczos3")]
    [InlineData("Triangle")]
    [InlineData("NearestNeighbor")]
    public void AnIdentityTransformReturnsTheSamePixels(string filterName)
    {
        var filter = Resampler.All.Single(f => f.Name == filterName);
        using var image = OpaqueNoise(31, 17);
        using var affine = image.Derive(p => p.Transform(new AffineTransformBuilder(), filter));
        Assert.Equal(Bytes(image), Bytes(affine));

        // A whole-pixel shift is cut away again by the canvas fitted to the picture.
        using var shifted = image.Derive(p => p.Transform(new AffineTransformBuilder().AppendTranslation(3, -2), filter));
        Assert.Equal(Bytes(image), Bytes(shifted));

        using var projective = image.Derive(p => p.Transform(new ProjectiveTransformBuilder(), filter));
        Assert.Equal(Bytes(image), Bytes(projective));

        using var noTaper = image.Derive(p => p.Transform(new ProjectiveTransformBuilder().AppendTaper(TaperSide.Top, TaperCorner.Both, 0), filter));
        Assert.Equal(Bytes(image), Bytes(noTaper));
    }

    [Fact]
    public void AnExplicitTargetSizeKeepsTheTransformsOwnCoordinates()
    {
        using var image = Gray(4, 4, (x, y) => (byte)(10 + y * 4 + x));
        using var moved = image.Derive(p => p.Transform(new AffineTransformBuilder().AppendTranslation(2, 1), new Size(6, 5), background: new RgbaF(0, 0, 0, 1)));
        Assert.Equal(new Size(6, 5), moved.Size);
        var bytes = Bytes(moved);
        Assert.Equal(0, bytes[0]);
        Assert.Equal(10, bytes[1 * 6 + 2]);
        Assert.Equal(25, bytes[4 * 6 + 5]);
    }

    [Fact]
    public void NearestNeighbourOnlyEverCopiesSourceColours()
    {
        using var image = OpaqueNoise(40, 30);
        var colours = new HashSet<uint>();
        var source = Bytes(image);
        for (var i = 0; i < source.Length; i += 4)
        {
            colours.Add(BitConverter.ToUInt32(source, i));
        }

        colours.Add(0);
        using var rotated = image.Derive(p => p.Rotate(37, Resampler.NearestNeighbor));
        var result = Bytes(rotated);
        for (var i = 0; i < result.Length; i += 4)
        {
            Assert.Contains(BitConverter.ToUInt32(result, i), colours);
        }
    }

    [Fact]
    public void ReducingWidensTheFilterSoFineDetailAveragesOut()
    {
        // A one-pixel checkerboard reduced by four must come out as even grey, not aliased.
        using var board = Gray(64, 64, (x, y) => (byte)(((x + y) & 1) * 255));
        using var reduced = board.Derive(p => p.Transform(new AffineTransformBuilder().AppendScale(0.25f).AppendRotationDegrees(10)));
        var bytes = Bytes(reduced);
        var middle = bytes[(reduced.Height / 2) * reduced.Width + reduced.Width / 2];
        Assert.InRange(middle, 118, 137);
    }

    [Fact]
    public void ARotationAndItsInverseRoughlyRestoreThePicture()
    {
        // A smooth picture: bicubic reconstruction should come back within a few levels.
        using var image = Gray(80, 60, (x, y) => (byte)(128 + 100 * Math.Sin(x / 9.0) * Math.Cos(y / 7.0)));
        // About the centre, onto a canvas of the same size, there and back.
        var size = new Size(80, 60);
        using var back = image.Derive(p => p
            .Transform(new AffineTransformBuilder().AppendRotationDegrees(23), size)
            .Transform(new AffineTransformBuilder().AppendRotationDegrees(-23), size));
        var a = Bytes(image);
        var b = Bytes(back);
        for (var y = 20; y < 40; y++)
        {
            for (var x = 25; x < 55; x++)
            {
                Assert.InRange(b[y * 80 + x], a[y * 80 + x] - 4, a[y * 80 + x] + 4);
            }
        }
    }

    [Fact]
    public void ATransformThatReachesInfinityFails()
    {
        // w = 1 - x / 50 vanishes inside a 100-pixel-wide picture.
        var horizon = new Matrix4x4(1, 0, 0, -0.02f, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1);
        using var image = OpaqueNoise(100, 20);
        Assert.Throws<InvalidOperationException>(() => image.Derive(p => p.Transform(new ProjectiveTransformBuilder().AppendMatrix(horizon))));
    }

    // ---------------- transform builders ----------------

    private static Vector2 Project(Matrix4x4 m, float x, float y)
    {
        var v = Vector4.Transform(new Vector4(x, y, 0, 1), m);
        return new Vector2(v.X / v.W, v.Y / v.W);
    }

    private static void AssertPoint(Vector2 expected, Vector2 actual)
    {
        Assert.InRange(actual.X, expected.X - 1e-3f, expected.X + 1e-3f);
        Assert.InRange(actual.Y, expected.Y - 1e-3f, expected.Y + 1e-3f);
    }

    [Theory]
    [InlineData(TaperSide.Right, TaperCorner.Both, 100, 20, 100, 60, 0, 0, 0, 80)]
    [InlineData(TaperSide.Right, TaperCorner.LeftOrTop, 100, 40, 100, 80, 0, 0, 0, 80)]
    [InlineData(TaperSide.Right, TaperCorner.RightOrBottom, 100, 0, 100, 40, 0, 0, 0, 80)]
    [InlineData(TaperSide.Left, TaperCorner.Both, 100, 0, 100, 80, 0, 20, 0, 60)]
    [InlineData(TaperSide.Top, TaperCorner.Both, 75, 0, 100, 80, 25, 0, 0, 80)]
    [InlineData(TaperSide.Top, TaperCorner.LeftOrTop, 100, 0, 100, 80, 50, 0, 0, 80)]
    [InlineData(TaperSide.Bottom, TaperCorner.RightOrBottom, 100, 0, 50, 80, 0, 0, 0, 80)]
    public void TaperMovesTheCornersOfOneSide(
        TaperSide side, TaperCorner corner,
        float trX, float trY, float brX, float brY, float tlX, float tlY, float blX, float blY)
    {
        var m = new ProjectiveTransformBuilder().AppendTaper(side, corner, 0.5f).BuildMatrix(new Size(100, 80));
        AssertPoint(new Vector2(tlX, tlY), Project(m, 0, 0));
        AssertPoint(new Vector2(trX, trY), Project(m, 100, 0));
        AssertPoint(new Vector2(brX, brY), Project(m, 100, 80));
        AssertPoint(new Vector2(blX, blY), Project(m, 0, 80));
    }

    [Fact]
    public void AffineStepsComposeInOrder()
    {
        var m = new AffineTransformBuilder()
            .AppendTranslation(10, 0)
            .AppendRotationDegrees(90, Vector2.Zero)
            .AppendScale(2, 3, Vector2.Zero)
            .BuildMatrix(new Size(10, 10));

        // (1, 0) → (11, 0) → rotated clockwise on screen to (0, 11) → scaled to (0, 33).
        AssertPoint(new Vector2(0, 33), Vector2.Transform(new Vector2(1, 0), m));
    }

    [Fact]
    public void RotationWithoutACentreTurnsAboutTheImageCentre()
    {
        var m = new AffineTransformBuilder().AppendRotationDegrees(33).BuildMatrix(new Size(40, 20));
        AssertPoint(new Vector2(20, 10), Vector2.Transform(new Vector2(20, 10), m));
    }

    [Fact]
    public void ARecordedTransformDoesNotSeeLaterChangesToItsBuilder()
    {
        using var image = OpaqueNoise(12, 9);
        var builder = new AffineTransformBuilder();
        using var result = image.Derive(p =>
        {
            p.Transform(builder);
            builder.AppendRotationDegrees(30);
        });
        Assert.Equal(Bytes(image), Bytes(result));
    }

    [Fact]
    public void ProjectiveMatricesComposeLikeTheirAffineEquivalents()
    {
        var affine = Matrix3x2.CreateScale(2, 3) * Matrix3x2.CreateTranslation(5, 7);
        var m = new ProjectiveTransformBuilder().AppendMatrix(affine).BuildMatrix(new Size(10, 10));
        AssertPoint(Vector2.Transform(new Vector2(4, 6), affine), Project(m, 4, 6));
    }

    // ---------------- entropy crop ----------------

    [Theory]
    [InlineData(ColorModel.Rgba, ComponentType.U8)]
    [InlineData(ColorModel.Rgb, ComponentType.U16)]
    [InlineData(ColorModel.Gray, ComponentType.F32)]
    public void EntropyCropFindsADrawnRectangle(ColorModel model, ComponentType component)
    {
        var format = new PixelFormat(model, component);
        using var image = Image.Create(120, 90, format, new RgbaF(0.3f, 0.3f, 0.3f, 1));
        using var patch = Image.Create(25, 15, format, new RgbaF(0.95f, 0.95f, 0.95f, 1));
        var bpp = format.BytesPerPixel;
        for (var y = 0; y < 15; y++)
        {
            patch.Frames.Root.GetRow(y).CopyTo(image.Frames.Root.GetRow(20 + y)[(30 * bpp)..]);
        }

        using var cropped = image.Derive(p => p.EntropyCrop());

        // The Sobel response covers the pixel on each side of every edge.
        using var expected = image.Derive(p => p.Crop(new Rectangle(29, 19, 27, 17)));
        Assert.Equal(expected.Size, cropped.Size);
        Assert.Equal(Bytes(expected), Bytes(cropped));
    }

    [Fact]
    public void EntropyCropLeavesAFlatOrFaintPictureAlone()
    {
        using var flat = Image.Create(50, 40, PixelFormat.Rgba8, new RgbaF(0.5f, 0.5f, 0.5f, 1));
        using var same = flat.Derive(p => p.EntropyCrop());
        Assert.Equal(flat.Size, same.Size);

        // A faint gradient never reaches half of a full step.
        using var faint = Gray(50, 40, (x, _) => (byte)(100 + x));
        using var kept = faint.Derive(p => p.EntropyCrop(0.5f));
        Assert.Equal(faint.Size, kept.Size);
        using var low = faint.Derive(p => p.EntropyCrop(0f));
        Assert.Equal(faint.Size, low.Size);
    }

    [Fact]
    public void EntropyCropThresholdDecidesWhatCounts()
    {
        // A strong square and a faint one: a low threshold keeps both, a high one only the strong.
        using var image = Gray(100, 100, (x, y) =>
            x is >= 10 and < 20 && y is >= 10 and < 20 ? (byte)255
            : x is >= 70 and < 80 && y is >= 70 and < 80 ? (byte)60
            : (byte)0);
        using var high = image.Derive(p => p.EntropyCrop(0.5f));
        Assert.Equal(new Size(12, 12), high.Size);
        using var low = image.Derive(p => p.EntropyCrop(0.1f));
        Assert.Equal(new Size(72, 72), low.Size);
    }

    // ---------------- EXIF orientation ----------------

    private static byte[] Exif(bool bigEndian, int orientation, bool asLong = false, bool withPrefix = false)
    {
        var data = new byte[8 + 2 + 2 * 12 + 4];
        void U16(int at, int v)
        {
            if (bigEndian)
            {
                BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(at), (ushort)v);
            }
            else
            {
                BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(at), (ushort)v);
            }
        }

        void U32(int at, int v)
        {
            if (bigEndian)
            {
                BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(at), (uint)v);
            }
            else
            {
                BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(at), (uint)v);
            }
        }

        data[0] = data[1] = (byte)(bigEndian ? 'M' : 'I');
        U16(2, 42);
        U32(4, 8);
        U16(8, 2);

        // An unrelated entry first: ImageWidth, SHORT.
        U16(10, 0x0100);
        U16(12, 3);
        U32(14, 1);
        U16(18, 77);

        U16(22, 0x0112);
        U16(24, asLong ? 4 : 3);
        U32(26, 1);
        if (asLong)
        {
            U32(30, orientation);
        }
        else
        {
            U16(30, orientation);
        }

        U32(34, 0);
        return withPrefix ? [.. "Exif\0\0"u8, .. data] : data;
    }

    /// <summary>
    /// The stored pixel at (x, y) for a picture meant to be seen as <paramref name="visual"/>,
    /// straight from the meaning of each value in TIFF 6.0: where row 0 and column 0 lie visually.
    /// </summary>
    private static byte Stored(int orientation, Func<int, int, byte> visual, int vw, int vh, int x, int y) => orientation switch
    {
        1 => visual(x, y),
        2 => visual(vw - 1 - x, y),             // row 0 top, column 0 right
        3 => visual(vw - 1 - x, vh - 1 - y),    // row 0 bottom, column 0 right
        4 => visual(x, vh - 1 - y),             // row 0 bottom, column 0 left
        5 => visual(y, x),                      // row 0 left, column 0 top
        6 => visual(vw - 1 - y, x),             // row 0 right, column 0 top
        7 => visual(vw - 1 - y, vh - 1 - x),    // row 0 right, column 0 bottom
        _ => visual(y, vh - 1 - x),             // row 0 left, column 0 bottom
    };

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    public void AutoOrientShowsEveryOrientationUprightAndResetsTheTag(int orientation)
    {
        const int vw = 4, vh = 3;
        Func<int, int, byte> visual = (x, y) => (byte)(1 + y * vw + x);
        var transposed = orientation >= 5;
        var (sw, sh) = transposed ? (vh, vw) : (vw, vh);
        using var upright = Gray(vw, vh, visual);

        foreach (var (bigEndian, asLong, prefix) in new[] { (false, false, false), (true, false, false), (true, true, true), (false, true, false) })
        {
            using var image = Gray(sw, sh, (x, y) => Stored(orientation, visual, vw, vh, x, y));
            image.Metadata.Exif = Exif(bigEndian, orientation, asLong, prefix);
            var original = image.Metadata.Exif;
            Assert.Equal((ExifOrientation)orientation, image.ExifOrientation);

            Assert.Equal((ExifOrientation)orientation, image.AutoOrient());

            Assert.Equal(upright.Size, image.Size);
            Assert.Equal(Bytes(upright), Bytes(image));
            Assert.Equal(ExifOrientation.TopLeft, image.ExifOrientation);
            if (orientation != 1)
            {
                // The tag was rewritten in a copy; nothing else changed.
                Assert.NotSame(original, image.Metadata.Exif);
                Assert.Equal(original.Length, image.Metadata.Exif!.Length);
                Assert.Equal(1, original.Zip(image.Metadata.Exif).Count(pair => pair.First != pair.Second));
            }
        }
    }

    [Fact]
    public void AnOrientationIsReadFromADirectoryThatDeclaresMoreEntriesThanItHolds()
    {
        var exif = Exif(false, 6);
        exif[8] = 9; // nine declared, two present
        using var image = Gray(3, 2, (x, y) => (byte)(y * 3 + x));
        image.Metadata.Exif = exif;
        Assert.Equal((ExifOrientation)6, image.ExifOrientation);
        Assert.Equal((ExifOrientation)6, image.AutoOrient());
        Assert.Equal(ExifOrientation.TopLeft, image.ExifOrientation);
        Assert.Equal(new Size(2, 3), image.Size);
    }

    [Fact]
    public void MalformedExifNeverThrowsAndChangesNothing()
    {
        List<byte[]?> cases =
        [
            null,
            [],
            [(byte)'I', (byte)'I'],
            [.. "II*\0"u8],
            [.. "MM\0*"u8, 0xFF, 0xFF, 0xFF, 0xFF],
            [.. "XX*\0"u8, 8, 0, 0, 0, 0, 0],
            [.. "II+\0"u8, 8, 0, 0, 0, 0, 0],
        ];

        // Truncations and corruptions of a valid block.
        var valid = Exif(false, 6);
        for (var length = 0; length < valid.Length; length++)
        {
            cases.Add(valid[..length]);
        }

        var badCount = (byte[])valid.Clone();
        badCount[8] = 0xFF;
        badCount[9] = 0xFF;
        cases.Add(badCount);
        var badValue = Exif(false, 9);
        cases.Add(badValue);
        var zeroValue = Exif(true, 0);
        cases.Add(zeroValue);
        var badType = (byte[])valid.Clone();
        badType[24] = 7;
        cases.Add(badType);
        var random = new Random(7);
        for (var i = 0; i < 2000; i++)
        {
            var bytes = new byte[random.Next(0, 64)];
            random.NextBytes(bytes);
            if (bytes.Length >= 4 && random.Next(2) == 0)
            {
                bytes[0] = bytes[1] = (byte)(random.Next(2) == 0 ? 'I' : 'M');
                bytes[2] = bytes[0] == 'I' ? (byte)42 : (byte)0;
                bytes[3] = bytes[0] == 'I' ? (byte)0 : (byte)42;
            }

            cases.Add(bytes);
        }

        foreach (var exif in cases)
        {
            using var image = Gray(3, 2, (x, y) => (byte)(y * 3 + x));
            image.Metadata.Exif = exif;
            var before = Bytes(image);
            var orientation = image.AutoOrient();
            if (orientation == ExifOrientation.Unknown)
            {
                Assert.Equal(before, Bytes(image));
                Assert.Same(exif, image.Metadata.Exif);
            }
        }
    }

    [Fact]
    public void OrientAsAStepMatchesAutoOrient()
    {
        using var image = Noise(9, 6, PixelFormat.Rgb8);
        image.Metadata.Exif = Exif(true, 7);
        using var derived = image.Derive(p => p.Orient(image.ExifOrientation));
        image.AutoOrient();
        Assert.Equal(Bytes(image), Bytes(derived));
    }
}
