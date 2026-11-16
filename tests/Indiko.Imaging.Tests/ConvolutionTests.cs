using System.Runtime.InteropServices;
using Indiko.Imaging.Processing;
using Indiko.Imaging.Processing.Convolution;

namespace Indiko.Imaging.Tests;

/// <summary>Convolution, blurs, edge detection and the neighbourhood effects, pinned to their definitions.</summary>
public sealed class ConvolutionTests
{
    // ---------------- helpers ----------------

    private static Image Bytes(byte[] rgba, int width, int height, PixelFormat? format = null)
    {
        var image = Image.FromPixels(rgba, width, height, ExchangeFormat.Rgba8);
        if (format is not { } f || f == PixelFormat.Rgba8)
        {
            return image;
        }

        using (image)
        {
            return image.ConvertTo(f);
        }
    }

    private static Image Floats(float[] rgba, int width, int height) =>
        Image.FromPixels(MemoryMarshal.AsBytes(rgba.AsSpan()), width, height, ExchangeFormat.RgbaF32);

    private static byte[] Rgba(Image image)
    {
        var bytes = new byte[image.Width * image.Height * 4];
        image.CopyPixels(bytes, ExchangeFormat.Rgba8);
        return bytes;
    }

    private static float[] RgbaF(Image image)
    {
        var floats = new float[image.Width * image.Height * 4];
        image.CopyPixels(MemoryMarshal.AsBytes(floats.AsSpan()), ExchangeFormat.RgbaF32);
        return floats;
    }

    private static byte[] RandomBytes(int width, int height, int seed, bool opaque = true)
    {
        var bytes = new byte[width * height * 4];
        new Random(seed).NextBytes(bytes);
        if (opaque)
        {
            for (var i = 3; i < bytes.Length; i += 4)
            {
                bytes[i] = 255;
            }
        }

        return bytes;
    }

    private static float[] RandomFloats(int width, int height, int seed)
    {
        var random = new Random(seed);
        var floats = new float[width * height * 4];
        for (var i = 0; i < floats.Length; i++)
        {
            floats[i] = i % 4 == 3 ? 1 : random.NextSingle();
        }

        return floats;
    }

    private static byte[] Constant(int width, int height, byte r, byte g, byte b, byte a)
    {
        var bytes = new byte[width * height * 4];
        for (var i = 0; i < bytes.Length; i += 4)
        {
            bytes[i] = r;
            bytes[i + 1] = g;
            bytes[i + 2] = b;
            bytes[i + 3] = a;
        }

        return bytes;
    }

    private static int Clamp(int i, int n) => Math.Clamp(i, 0, n - 1);

    private static void AllClose(float[] expected, float[] actual, float tolerance)
    {
        Assert.Equal(expected.Length, actual.Length);
        for (var i = 0; i < expected.Length; i++)
        {
            if (MathF.Abs(expected[i] - actual[i]) > tolerance)
            {
                Assert.Fail($"Index {i} (pixel {i / 4}, channel {i % 4}): expected {expected[i]}, got {actual[i]}.");
            }
        }
    }

    private static void AllClose(byte[] expected, byte[] actual, int tolerance)
    {
        Assert.Equal(expected.Length, actual.Length);
        for (var i = 0; i < expected.Length; i++)
        {
            if (Math.Abs(expected[i] - actual[i]) > tolerance)
            {
                Assert.Fail($"Index {i} (pixel {i / 4}, channel {i % 4}): expected {expected[i]}, got {actual[i]}.");
            }
        }
    }

    private static readonly string[] OperationNames =
    [
        "gaussian", "sharpen", "box", "median", "median-alpha", "bokeh", "bokeh-1", "bokeh-4",
        "pixelate", "oil", "convolve-2d", "convolve-separable", "convolve-row", "convolve-mirror", "convolve-repeat",
    ];

    private static readonly float[] PaintedMiddle = [0.925f, 0.825f, 0.725f, 1f];

    public static TheoryData<string> Operations() => new(OperationNames);

    private static void Describe(ProcessingBuilder p, string operation)
    {
        switch (operation)
        {
            case "gaussian": p.GaussianBlur(2.5f); break;
            case "sharpen": p.GaussianSharpen(1.5f); break;
            case "box": p.BoxBlur(3); break;
            case "median": p.MedianBlur(2); break;
            case "median-alpha": p.MedianBlur(2, preserveAlpha: false); break;
            case "bokeh": p.BokehBlur(6, 2, 3); break;
            case "bokeh-1": p.BokehBlur(5, 1, 1); break;
            case "bokeh-4": p.BokehBlur(7, 4, 2.2f); break;
            case "pixelate": p.Pixelate(5); break;
            case "oil": p.OilPaint(10, 3); break;
            case "convolve-2d": p.Convolve(new Kernel(3, 5, [1, 2, 1, 2, 4, 2, 3, 6, 3, 2, 4, 2, 1, 2, 1], normalize: true)); break;
            case "convolve-separable": p.Convolve(Kernel.Row(1, 2, 3, 2, 1).Normalize(), Kernel.Gaussian(1.2f)); break;
            case "convolve-row": p.Convolve(Kernel.Row(1, 1, 1).Normalize()); break;
            case "convolve-mirror": p.Convolve(Kernel.Gaussian(2).Normalize(), Kernel.Box(2), BorderMode.Mirror); break;
            case "convolve-repeat": p.Convolve(new Kernel(3, 3, [1, 1, 1, 1, 1, 1, 1, 1, 1], normalize: true), BorderMode.Repeat); break;
            default: throw new ArgumentException(operation);
        }
    }

    // ---------------- constant images ----------------

    [Theory]
    [MemberData(nameof(Operations))]
    public void AnOpaqueConstantImageStaysExactlyConstant(string operation)
    {
        using var image = Bytes(Constant(23, 17, 90, 150, 200, 255), 23, 17);
        using var result = image.Derive(p => Describe(p, operation));
        Assert.Equal(Rgba(image), Rgba(result));
    }

    [Theory]
    [MemberData(nameof(Operations))]
    public void ATranslucentConstantImageStaysConstant(string operation)
    {
        using var image = Bytes(Constant(19, 21, 40, 210, 120, 140), 19, 21);
        using var result = image.Derive(p => Describe(p, operation));
        AllClose(Rgba(image), Rgba(result), 1);
    }

    [Theory]
    [MemberData(nameof(Operations))]
    public void AConstantFloatImageStaysConstant(string operation)
    {
        var floats = new float[18 * 13 * 4];
        for (var i = 0; i < floats.Length; i += 4)
        {
            (floats[i], floats[i + 1], floats[i + 2], floats[i + 3]) = (0.3f, 0.55f, 0.8f, 1f);
        }

        using var image = Floats(floats, 18, 13);
        using var result = image.Derive(p => Describe(p, operation));
        AllClose(floats, RgbaF(result), 2e-5f);
    }

    [Theory]
    [InlineData("Rgb8")]
    [InlineData("Gray8")]
    [InlineData("Rgba8Premultiplied")]
    [InlineData("Rgba16")]
    [InlineData("RgbaF16")]
    public void OtherStoragesKeepTheirFormatAndAConstantStaysConstant(string storage)
    {
        var format = storage switch
        {
            "Rgb8" => PixelFormat.Rgb8,
            "Gray8" => PixelFormat.Gray8,
            "Rgba8Premultiplied" => PixelFormat.Rgba8Premultiplied,
            "Rgba16" => PixelFormat.Rgba16,
            _ => PixelFormat.RgbaF16,
        };
        using var image = Bytes(Constant(16, 11, 77, 77, 77, 255), 16, 11, format);
        foreach (var operation in OperationNames)
        {
            using var result = image.Derive(p => Describe(p, operation));
            Assert.Equal(format, result.Format);
            AllClose(Rgba(image), Rgba(result), 1);
        }
    }

    // ---------------- kernels ----------------

    [Fact]
    public void IdentityKernelsReturnTheInput()
    {
        using var image = Bytes(RandomBytes(31, 9, 1), 31, 9);
        using var one = image.Derive(p => p.Convolve(Kernel.Identity));
        using var three = image.Derive(p => p.Convolve(new Kernel(3, 3, [0, 0, 0, 0, 1, 0, 0, 0, 0])));
        using var separable = image.Derive(p => p.Convolve(Kernel.Row(0, 1, 0), Kernel.Column(0, 0, 1, 0, 0)));
        Assert.Equal(Rgba(image), Rgba(one));
        Assert.Equal(Rgba(image), Rgba(three));
        Assert.Equal(Rgba(image), Rgba(separable));
    }

    [Fact]
    public void AKnown3x3KernelMatchesAHandComputation()
    {
        // Grey values 1 … 9 in a 3 × 3 image, scaled to 0..1.
        var floats = new float[9 * 4];
        for (var i = 0; i < 9; i++)
        {
            floats[i * 4] = floats[i * 4 + 1] = floats[i * 4 + 2] = (i + 1) / 10f;
            floats[i * 4 + 3] = 1;
        }

        using var image = Floats(floats, 3, 3);
        var kernel = new Kernel(3, 3, [0, 1, 0, 2, 3, 4, 0, 5, 0]);
        using var result = image.Derive(p => p.Convolve(kernel));
        var output = RgbaF(result);

        // Centre: 1·0.2 + 2·0.4 + 3·0.5 + 4·0.6 + 5·0.8 = 8.9.
        Assert.Equal(8.9f, output[4 * 4], 1e-4);

        // Top-left corner, edges clamped: up 0.1, left 0.1, centre 0.1, right 0.2, down 0.4.
        // 1·0.1 + 2·0.1 + 3·0.1 + 4·0.2 + 5·0.4 = 3.4.
        Assert.Equal(3.4f, output[0], 1e-4);

        // Weight (i, j) multiplies the pixel at offset (i − 1, j − 1): a single weight top-left shifts the image down and right.
        using var shifted = image.Derive(p => p.Convolve(new Kernel(3, 3, [1, 0, 0, 0, 0, 0, 0, 0, 0])));
        Assert.Equal(0.5f, RgbaF(shifted)[8 * 4], 1e-5);
    }

    [Theory]
    [InlineData(0.5f)]
    [InlineData(1f)]
    [InlineData(3f)]
    [InlineData(5f)]
    public void GaussianWeightsSumToOneAndFollowTheBellCurve(float sigma)
    {
        var kernel = Kernel.Gaussian(sigma);
        var r = (int)Math.Ceiling(3 * sigma);
        Assert.Equal(2 * r + 1, kernel.Width);
        Assert.Equal(1, kernel.Height);
        Assert.Equal(1f, kernel.Sum, 1e-5);

        var centre = kernel[r, 0];
        for (var x = -r; x <= r; x++)
        {
            var expected = centre * Math.Exp(-(x * x) / (2.0 * sigma * sigma));
            Assert.Equal(expected, kernel[x + r, 0], 1e-6);
            Assert.Equal(kernel[r + x, 0], kernel[r - x, 0]);
        }
    }

    [Theory]
    [InlineData(BorderMode.Clamp)]
    [InlineData(BorderMode.Repeat)]
    [InlineData(BorderMode.Mirror)]
    public void SeparableConvolutionEqualsTheOuterProductKernel(BorderMode border)
    {
        var floats = RandomFloats(37, 23, 7);
        using var image = Floats(floats, 37, 23);
        var horizontal = Kernel.Row(0.1f, -0.3f, 0.5f, 0.2f, 0.4f, 0.05f, 0.05f);
        var vertical = Kernel.Column(0.25f, 0.5f, 0.15f, 0.1f, -0.2f);
        using var separable = image.Derive(p => p.Convolve(horizontal, vertical, border));
        using var full = image.Derive(p => p.Convolve(Kernel.Outer(horizontal, vertical), border));
        AllClose(RgbaF(full), RgbaF(separable), 2e-5f);
    }

    [Fact]
    public void TwoDimensionalConvolutionMatchesADirectSum()
    {
        const int w = 21, h = 14;
        var floats = RandomFloats(w, h, 3);
        using var image = Floats(floats, w, h);
        var weights = new float[5 * 3];
        var random = new Random(5);
        for (var i = 0; i < weights.Length; i++)
        {
            weights[i] = random.NextSingle() - 0.3f;
        }

        var kernel = new Kernel(5, 3, weights);
        using var result = image.Derive(p => p.Convolve(kernel));
        var output = RgbaF(result);
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                Assert.Equal(1f, output[(y * w + x) * 4 + 3], 1e-6);
                for (var c = 0; c < 3; c++)
                {
                    double sum = 0;
                    for (var j = 0; j < 3; j++)
                    {
                        for (var i = 0; i < 5; i++)
                        {
                            sum += weights[j * 5 + i] * floats[(Clamp(y + j - 1, h) * w + Clamp(x + i - 2, w)) * 4 + c];
                        }
                    }

                    Assert.Equal(sum, output[(y * w + x) * 4 + c], 1e-4);
                }
            }
        }
    }

    [Theory]
    [InlineData(BorderMode.Clamp, 1, 4)]
    [InlineData(BorderMode.Repeat, 4, 2)]
    [InlineData(BorderMode.Mirror, 2, 2)]
    public void BorderModesReadPastTheEdgeAsSpecified(BorderMode border, int leftOfFirst, int twoRightOfLast)
    {
        // A row 1 … 4 (tenths): the reading left of 1 and two right of 4 identify the mode.
        // Clamp 1 | … | 4 4; repeat 4 | … | 1 2; mirror 2 | … | 3 2.
        var floats = new float[4 * 4];
        for (var i = 0; i < 4; i++)
        {
            floats[i * 4] = floats[i * 4 + 1] = floats[i * 4 + 2] = (i + 1) / 10f;
            floats[i * 4 + 3] = 1;
        }

        using var image = Floats(floats, 4, 1);
        using var left = image.Derive(p => p.Convolve(Kernel.Row(1, 0, 0), border));
        using var right = image.Derive(p => p.Convolve(Kernel.Row(0, 0, 0, 0, 1), border));
        Assert.Equal(leftOfFirst / 10f, RgbaF(left)[0], 1e-5);

        // Two to the right of the last pixel (index 5).
        Assert.Equal(twoRightOfLast / 10f, RgbaF(right)[3 * 4], 1e-5);

        // Vertical borders behave the same way.
        using var column = Floats(floats, 1, 4);
        using var up = column.Derive(p => p.Convolve(Kernel.Column(1, 0, 0), border));
        Assert.Equal(leftOfFirst / 10f, RgbaF(up)[0], 1e-5);
    }

    [Fact]
    public void BordersWiderThanTheImageStillMapInside()
    {
        var floats = RandomFloats(3, 2, 11);
        using var image = Floats(floats, 3, 2);
        foreach (var border in new[] { BorderMode.Clamp, BorderMode.Repeat, BorderMode.Mirror })
        {
            using var result = image.Derive(p => p.Convolve(Kernel.Gaussian(4), Kernel.Box(5), border));
            Assert.All(RgbaF(result), v => Assert.InRange(v, 0f, 1.0001f));
        }
    }

    // ---------------- blurs ----------------

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(5)]
    public void BoxBlurEqualsTheNaiveMean(int radius)
    {
        const int w = 40, h = 27;
        var floats = RandomFloats(w, h, radius);
        using var image = Floats(floats, w, h);
        using var result = image.Derive(p => p.BoxBlur(radius));
        var output = RgbaF(result);
        var n = (2 * radius + 1) * (2 * radius + 1);
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                for (var c = 0; c < 4; c++)
                {
                    double sum = 0;
                    for (var dy = -radius; dy <= radius; dy++)
                    {
                        for (var dx = -radius; dx <= radius; dx++)
                        {
                            sum += floats[(Clamp(y + dy, h) * w + Clamp(x + dx, w)) * 4 + c];
                        }
                    }

                    Assert.Equal(sum / n, output[(y * w + x) * 4 + c], 2e-6);
                }
            }
        }
    }

    [Fact]
    public void BoxBlurOnBytesIsWithinRoundingOfTheExactMean()
    {
        const int w = 600, h = 300, radius = 5;
        var bytes = RandomBytes(w, h, 9);
        using var image = Bytes(bytes, w, h);
        using var result = image.Derive(p => p.BoxBlur(radius));
        var output = Rgba(result);
        var n = (2 * radius + 1) * (2 * radius + 1);
        for (var y = 0; y < h; y += 7)
        {
            for (var x = 0; x < w; x += 3)
            {
                for (var c = 0; c < 3; c++)
                {
                    var sum = 0;
                    for (var dy = -radius; dy <= radius; dy++)
                    {
                        for (var dx = -radius; dx <= radius; dx++)
                        {
                            sum += bytes[(Clamp(y + dy, h) * w + Clamp(x + dx, w)) * 4 + c];
                        }
                    }

                    Assert.InRange(output[(y * w + x) * 4 + c], (sum / (double)n) - 0.51, (sum / (double)n) + 0.51);
                }
            }
        }
    }

    [Fact]
    public void GaussianBlurMatchesTheSeparableKernelAndBytesMatchFloats()
    {
        const int w = 700, h = 90;
        var bytes = RandomBytes(w, h, 4);
        using var image = Bytes(bytes, w, h);
        using var asFloats = image.ConvertTo(PixelFormat.RgbaF32);
        using var blurred = image.Derive(p => p.GaussianBlur(2f));
        using var reference = asFloats.Derive(p => p.Convolve(Kernel.Gaussian(2f), Kernel.Gaussian(2f).Transpose()));
        var expected = RgbaF(reference).Select(v => (byte)(Math.Clamp(v, 0, 1) * 255 + 0.5f)).ToArray();
        AllClose(expected, Rgba(blurred), 1);
    }

    [Fact]
    public void GaussianSharpenIsTwiceTheImageLessItsBlurClamped()
    {
        const int w = 64, h = 20;
        var floats = RandomFloats(w, h, 8);
        using var image = Floats(floats, w, h);
        using var sharpened = image.Derive(p => p.GaussianSharpen(1.3f));
        using var blurred = image.Derive(p => p.GaussianBlur(1.3f));
        var b = RgbaF(blurred);
        var expected = floats.Select((v, i) => Math.Clamp(2 * v - b[i], 0, 1)).ToArray();
        AllClose(expected, RgbaF(sharpened), 1e-5f);
    }

    [Fact]
    public void BlursDoNotBleedTheColourOfTransparentPixels()
    {
        // Left half opaque red, right half fully transparent green.
        const int w = 32, h = 12;
        var bytes = new byte[w * h * 4];
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                var o = (y * w + x) * 4;
                if (x < w / 2)
                {
                    (bytes[o], bytes[o + 3]) = (255, 255);
                }
                else
                {
                    (bytes[o + 1], bytes[o + 3]) = (255, 0);
                }
            }
        }

        using var image = Bytes(bytes, w, h);
        foreach (var operation in new[] { "gaussian", "box", "bokeh", "pixelate", "oil", "median-alpha", "convolve-2d", "convolve-separable" })
        {
            using var result = image.Derive(p => Describe(p, operation));
            var output = Rgba(result);
            var blended = false;
            for (var i = 0; i < output.Length; i += 4)
            {
                if (output[i + 3] > 0)
                {
                    Assert.True(output[i + 1] == 0 && output[i + 2] == 0, $"{operation}: pixel {i / 4} took colour from transparent pixels: {output[i]}, {output[i + 1]}, {output[i + 2]}, {output[i + 3]}.");
                    blended |= output[i + 3] is > 0 and < 255;
                }
            }

            Assert.True(blended || operation.StartsWith("median", StringComparison.Ordinal) || operation == "oil", $"{operation} should have blurred alpha.");
        }
    }

    [Fact]
    public void BokehSpreadsAPointIntoADiscOfTheGivenRadius()
    {
        const int size = 41, radius = 10;
        var floats = new float[size * size * 4];
        for (var i = 3; i < floats.Length; i += 4)
        {
            floats[i] = 1;
        }

        var centre = (size / 2 * size + size / 2) * 4;
        floats[centre] = floats[centre + 1] = floats[centre + 2] = 1;
        using var image = Floats(floats, size, size);
        using var result = image.Derive(p => p.BokehBlur(radius, 4, 1));
        var output = RgbaF(result);
        float At(int dx, int dy) => output[((size / 2 + dy) * size + size / 2 + dx) * 4];

        // Inside the disc the response is roughly flat and clearly positive; well outside it, near zero.
        var inside = new[] { At(0, 0), At(3, 0), At(0, 5), At(-5, -3), At(6, 0) };
        var mean = inside.Average();
        Assert.All(inside, v => Assert.InRange(v, mean * 0.5f, mean * 1.6f));
        Assert.All(new[] { At(14, 0), At(0, -15), At(12, 12), At(-17, 4) }, v => Assert.True(MathF.Abs(v) < mean * 0.15f, $"{v} vs {mean}"));
    }

    // ---------------- median ----------------

    public static TheoryData<string, int> MedianCases() => new()
    {
        { "Rgba8", 1 }, { "Rgba8", 3 }, { "Rgb8", 2 }, { "Gray8", 4 }, { "RgbaF32", 2 }, { "Rgba16", 1 },
    };

    [Theory]
    [MemberData(nameof(MedianCases))]
    public void MedianEqualsABruteForceMedian(string storage, int radius)
    {
        const int w = 45, h = 26;
        var format = storage switch
        {
            "Rgb8" => PixelFormat.Rgb8,
            "Gray8" => PixelFormat.Gray8,
            "RgbaF32" => PixelFormat.RgbaF32,
            "Rgba16" => PixelFormat.Rgba16,
            _ => PixelFormat.Rgba8,
        };

        using var image = format == PixelFormat.RgbaF32 ? Floats(RandomFloats(w, h, radius), w, h) : Bytes(RandomBytes(w, h, radius), w, h, format);
        var input = RgbaF(image);
        using var result = image.Derive(p => p.MedianBlur(radius));
        var output = RgbaF(result);
        var window = new float[(2 * radius + 1) * (2 * radius + 1)];
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                for (var c = 0; c < 3; c++)
                {
                    var n = 0;
                    for (var dy = -radius; dy <= radius; dy++)
                    {
                        for (var dx = -radius; dx <= radius; dx++)
                        {
                            window[n++] = input[(Clamp(y + dy, h) * w + Clamp(x + dx, w)) * 4 + c];
                        }
                    }

                    Array.Sort(window);
                    Assert.Equal(window[window.Length / 2], output[(y * w + x) * 4 + c], 1e-6);
                }
            }
        }
    }

    [Fact]
    public void MedianPreservesAlphaOnRequestAndFiltersItOtherwise()
    {
        const int w = 30, h = 20;
        var bytes = RandomBytes(w, h, 12, opaque: false);
        using var image = Bytes(bytes, w, h);
        using var kept = image.Derive(p => p.MedianBlur(1));
        using var filtered = image.Derive(p => p.MedianBlur(1, preserveAlpha: false));
        var k = Rgba(kept);
        var f = Rgba(filtered);
        for (var i = 3; i < bytes.Length; i += 4)
        {
            Assert.Equal(bytes[i], k[i]);
        }

        // Interior alpha is the median of the nine alphas around it.
        var window = new byte[9];
        for (var y = 1; y < h - 1; y++)
        {
            for (var x = 1; x < w - 1; x++)
            {
                var n = 0;
                for (var dy = -1; dy <= 1; dy++)
                {
                    for (var dx = -1; dx <= 1; dx++)
                    {
                        window[n++] = bytes[((y + dy) * w + x + dx) * 4 + 3];
                    }
                }

                Array.Sort(window);
                Assert.Equal(window[4], f[(y * w + x) * 4 + 3]);
            }
        }
    }

    [Fact]
    public void MedianRemovesIsolatedSpeckle()
    {
        var bytes = Constant(15, 15, 100, 100, 100, 255);
        var o = (7 * 15 + 7) * 4;
        bytes[o] = bytes[o + 1] = bytes[o + 2] = 255;
        using var image = Bytes(bytes, 15, 15);
        using var result = image.Derive(p => p.MedianBlur(1));
        Assert.Equal(Constant(15, 15, 100, 100, 100, 255), Rgba(result));
    }

    // ---------------- edges ----------------

    public static TheoryData<string> EdgeFamilies() =>
    [
        "Kayyali", "Kirsch", "Laplacian3x3", "Laplacian5x5", "LaplacianOfGaussian", "Prewitt", "RobertsCross", "Robinson", "Scharr", "Sobel",
    ];

    private static EdgeKernel Family(string name) => name switch
    {
        "Kayyali" => EdgeKernel.Kayyali,
        "Kirsch" => EdgeKernel.Kirsch,
        "Laplacian3x3" => EdgeKernel.Laplacian3x3,
        "Laplacian5x5" => EdgeKernel.Laplacian5x5,
        "LaplacianOfGaussian" => EdgeKernel.LaplacianOfGaussian,
        "Prewitt" => EdgeKernel.Prewitt,
        "RobertsCross" => EdgeKernel.RobertsCross,
        "Robinson" => EdgeKernel.Robinson,
        "Scharr" => EdgeKernel.Scharr,
        _ => EdgeKernel.Sobel,
    };

    [Theory]
    [MemberData(nameof(EdgeFamilies))]
    public void EdgeDetectorsGiveZeroOnFlatInputAndKeepAlpha(string name)
    {
        using var image = Bytes(Constant(20, 14, 180, 60, 90, 200), 20, 14);
        foreach (var grayscale in new[] { true, false })
        {
            using var result = image.Derive(p => p.DetectEdges(Family(name), grayscale));
            var output = Rgba(result);
            for (var i = 0; i < output.Length; i += 4)
            {
                Assert.Equal(0, output[i]);
                Assert.Equal(0, output[i + 1]);
                Assert.Equal(0, output[i + 2]);
                Assert.Equal(200, output[i + 3]);
            }
        }
    }

    [Theory]
    [MemberData(nameof(EdgeFamilies))]
    public void EdgeDetectorsRespondStronglyOnlyAlongAStep(string name)
    {
        if (name == "Kayyali")
        {
            // Kayyali's diagonal weights cancel on any axis-aligned step; see the corner test.
            return;
        }

        // A vertical step between columns 9 and 10, and separately a horizontal one between rows 9 and 10.
        foreach (var vertical in new[] { true, false })
        {
            const int size = 20;
            var bytes = new byte[size * size * 4];
            for (var y = 0; y < size; y++)
            {
                for (var x = 0; x < size; x++)
                {
                    var bright = (vertical ? x : y) >= 10;
                    var o = (y * size + x) * 4;
                    bytes[o] = bytes[o + 1] = bytes[o + 2] = (byte)(bright ? 200 : 40);
                    bytes[o + 3] = 255;
                }
            }

            using var image = Bytes(bytes, size, size);
            using var result = image.Derive(p => p.DetectEdges(Family(name)));
            var output = Rgba(result);
            for (var y = 0; y < size; y++)
            {
                for (var x = 0; x < size; x++)
                {
                    var across = vertical ? x : y;
                    var v = output[(y * size + x) * 4];
                    if (across is < 7 or > 12)
                    {
                        Assert.Equal(0, v);
                    }
                }
            }

            // The strongest response lies on the step, the same all along it.
            var line = Enumerable.Range(0, size).Select(i => vertical ? output[(5 * size + i) * 4] : output[(i * size + 5) * 4]).ToArray();
            var peak = Array.IndexOf(line, line.Max());
            Assert.InRange(peak, 8, 11);
            Assert.True(line.Max() >= 150, $"{name}: peak {line.Max()}");
            for (var k = 0; k < size; k++)
            {
                var along = vertical ? output[(k * size + peak) * 4] : output[(peak * size + k) * 4];
                Assert.Equal(line[peak], along);
            }
        }
    }

    [Fact]
    public void KayyaliAnswersACornerButNotAStraightStep()
    {
        // Bright bottom-right quadrant from (8, 8).
        const int size = 16;
        var bytes = new byte[size * size * 4];
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                var o = (y * size + x) * 4;
                bytes[o] = bytes[o + 1] = bytes[o + 2] = (byte)(x >= 8 && y >= 8 ? 100 : 0);
                bytes[o + 3] = 255;
            }
        }

        using var image = Bytes(bytes, size, size);
        using var result = image.Derive(p => p.DetectEdges(EdgeKernel.Kayyali));
        var output = Rgba(result);
        Assert.Equal(255, output[(7 * size + 7) * 4]);
        Assert.Equal(0, output[(12 * size + 7) * 4]);
        Assert.Equal(0, output[(7 * size + 12) * 4]);
        Assert.Equal(0, output[(2 * size + 2) * 4]);
    }

    [Fact]
    public void GradientKernelsKeepTheirOrientation()
    {
        // Dark left, bright right: the x-gradient kernel answers positive, the y-gradient kernel not at all.
        const int w = 12, h = 6;
        var floats = new float[w * h * 4];
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                var o = (y * w + x) * 4;
                floats[o] = floats[o + 1] = floats[o + 2] = x < 6 ? 0.1f : 0.3f;
                floats[o + 3] = 1;
            }
        }

        using var image = Floats(floats, w, h);
        var sobel = EdgeKernel.Sobel;
        using var gx = image.Derive(p => p.Convolve(sobel.Kernels[0]));
        using var gy = image.Derive(p => p.Convolve(sobel.Kernels[1]));
        Assert.Equal(0.8f, RgbaF(gx)[(2 * w + 5) * 4], 1e-5);
        Assert.Equal(0.8f, RgbaF(gx)[(2 * w + 6) * 4], 1e-5);
        Assert.All(RgbaF(gy).Where((_, i) => i % 4 == 0), v => Assert.Equal(0f, v, 6));
    }

    [Fact]
    public void CompassFamiliesAreEightTurnsOfTheirNorthKernel()
    {
        Assert.Equal(EdgeKernelKind.Compass, EdgeKernel.Kirsch.Kind);
        Assert.Equal(8, EdgeKernel.Kirsch.Kernels.Count);
        var north = EdgeKernel.Kirsch.Kernels[0].Weights.ToArray();
        Assert.Equal(new float[] { 5, 5, 5, -3, 0, -3, -3, -3, -3 }, north);

        // A quarter turn anticlockwise puts the fives down the left side.
        Assert.Equal(new float[] { 5, -3, -3, 5, 0, -3, 5, -3, -3 }, EdgeKernel.Kirsch.Kernels[2].Weights.ToArray());

        // Robinson's south kernel is its north kernel negated.
        var robinson = EdgeKernel.Robinson.Kernels;
        Assert.Equal(robinson[0].Weights.ToArray().Select(v => -v), robinson[4].Weights.ToArray());
        Assert.All(robinson, k => Assert.Equal(0f, k.Sum));
    }

    [Fact]
    public void ColourEdgesWorkPerChannel()
    {
        // A step in red only: colour detection sees it in red alone, grey detection sees its luma.
        const int size = 12;
        var bytes = new byte[size * size * 4];
        for (var i = 0; i < size * size; i++)
        {
            bytes[i * 4] = (byte)(i % size >= 6 ? 120 : 0);
            bytes[i * 4 + 3] = 255;
        }

        using var image = Bytes(bytes, size, size);
        using var colour = image.Derive(p => p.DetectEdges(EdgeKernel.Prewitt, grayscale: false));
        using var grey = image.Derive(p => p.DetectEdges(EdgeKernel.Prewitt));
        var c = Rgba(colour);
        var g = Rgba(grey);
        var o = (4 * size + 6) * 4;
        Assert.Equal(255, c[o]);
        Assert.Equal(0, c[o + 1]);
        Assert.Equal(0, c[o + 2]);
        Assert.Equal(g[o], g[o + 1]);
        Assert.InRange(g[o], 70, 80); // 3 × 0.2126 × 120
    }

    // ---------------- effects ----------------

    [Fact]
    public void PixelateFillsEachBlockWithItsMean()
    {
        const int w = 10, h = 7, size = 4;
        var floats = RandomFloats(w, h, 21);
        using var image = Floats(floats, w, h);
        using var result = image.Derive(p => p.Pixelate(size));
        var output = RgbaF(result);
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                var bx = x / size * size;
                var by = y / size * size;
                for (var c = 0; c < 4; c++)
                {
                    double sum = 0;
                    var n = 0;
                    for (var yy = by; yy < Math.Min(h, by + size); yy++)
                    {
                        for (var xx = bx; xx < Math.Min(w, bx + size); xx++)
                        {
                            sum += floats[(yy * w + xx) * 4 + c];
                            n++;
                        }
                    }

                    Assert.Equal(sum / n, output[(y * w + x) * 4 + c], 1e-5);
                }
            }
        }
    }

    [Fact]
    public void PixelateOnBytesAveragesPremultiplied()
    {
        // One block: an opaque white pixel and three transparent black ones.
        var bytes = new byte[2 * 2 * 4];
        bytes[0] = bytes[1] = bytes[2] = bytes[3] = 255;
        using var image = Bytes(bytes, 2, 2);
        using var result = image.Derive(p => p.Pixelate(2));
        var output = Rgba(result);
        for (var i = 0; i < 16; i += 4)
        {
            Assert.Equal(new byte[] { 255, 255, 255, 64 }, output[i..(i + 4)]);
        }
    }

    [Theory]
    [InlineData(4)]
    [InlineData(7)]
    [InlineData(16)]
    public void PixelateOnBytesMatchesTheFloatPath(int size)
    {
        // Opaque on the left half, random alpha on the right, so blocks are opaque, mixed and translucent.
        const int w = 70, h = 33;
        var bytes = RandomBytes(w, h, size, opaque: false);
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w / 2; x++)
            {
                bytes[(y * w + x) * 4 + 3] = 255;
            }
        }

        using var image = Bytes(bytes, w, h);
        using var asFloats = image.ConvertTo(PixelFormat.RgbaF32);
        using var fromBytes = image.Derive(p => p.Pixelate(size));
        using var fromFloats = asFloats.Derive(p => p.Pixelate(size));
        AllClose(Rgba(fromFloats), Rgba(fromBytes), 1);
    }

    [Fact]
    public void OilPaintTakesTheMeanOfTheCommonestLevel()
    {
        // Mostly a mid grey with some scattered dark pixels: the grey level wins everywhere.
        const int w = 16, h = 16;
        var bytes = Constant(w, h, 128, 128, 128, 255);
        foreach (var (x, y) in new[] { (3, 3), (8, 9), (12, 2) })
        {
            var o = (y * w + x) * 4;
            bytes[o] = bytes[o + 1] = bytes[o + 2] = 10;
        }

        using var image = Bytes(bytes, w, h);
        using var result = image.Derive(p => p.OilPaint(8, 2));
        Assert.Equal(Constant(w, h, 128, 128, 128, 255), Rgba(result));

        // Two levels in equal measure inside a window: the mean colour of the winning level's pixels.
        var floats = new float[3 * 1 * 4];
        (floats[0], floats[1], floats[2], floats[3]) = (0.9f, 0.8f, 0.7f, 1);
        (floats[4], floats[5], floats[6], floats[7]) = (0.95f, 0.85f, 0.75f, 1);
        (floats[8], floats[9], floats[10], floats[11]) = (0.1f, 0.1f, 0.1f, 1);
        using var row = Floats(floats, 3, 1);
        using var painted = row.Derive(p => p.OilPaint(4, 1));
        var middle = RgbaF(painted).AsSpan(4, 4).ToArray();
        AllClose(PaintedMiddle, middle, 1e-5f);
    }

    // ---------------- areas ----------------

    [Theory]
    [MemberData(nameof(Operations))]
    public void AnAreaLeavesEveryPixelOutsideItIdentical(string operation)
    {
        const int w = 48, h = 30;
        var bytes = RandomBytes(w, h, 17, opaque: false);
        using var image = Bytes(bytes, w, h);
        var area = new Rectangle(7, 5, 23, 14);
        using var result = image.Derive(p => DescribeIn(p, operation, area));
        var output = Rgba(result);
        var changed = false;
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                var inside = x >= area.X && x < area.Right && y >= area.Y && y < area.Bottom;
                for (var c = 0; c < 4; c++)
                {
                    var i = (y * w + x) * 4 + c;
                    if (!inside)
                    {
                        Assert.Equal(bytes[i], output[i]);
                    }
                    else
                    {
                        changed |= bytes[i] != output[i];
                    }
                }
            }
        }

        Assert.True(changed);
    }

    [Fact]
    public void AnAreaComputesTheSameValuesAsTheWholeImage()
    {
        const int w = 50, h = 40;
        var floats = RandomFloats(w, h, 2);
        using var image = Floats(floats, w, h);
        var area = new Rectangle(10, 12, 25, 9);
        using var whole = image.Derive(p => p.GaussianBlur(3));
        using var part = image.Derive(p => p.GaussianBlur(3, area));
        var a = RgbaF(whole);
        var b = RgbaF(part);
        for (var y = area.Y; y < area.Bottom; y++)
        {
            for (var x = area.X; x < area.Right; x++)
            {
                for (var c = 0; c < 4; c++)
                {
                    Assert.Equal(a[(y * w + x) * 4 + c], b[(y * w + x) * 4 + c], 1e-6);
                }
            }
        }
    }

    [Fact]
    public void AnAreaOutsideTheImageChangesNothing()
    {
        using var image = Bytes(RandomBytes(10, 10, 1), 10, 10);
        using var result = image.Derive(p => p.GaussianBlur(2, new Rectangle(20, 20, 5, 5)));
        Assert.Equal(Rgba(image), Rgba(result));
    }

    private static void DescribeIn(ProcessingBuilder p, string operation, Rectangle area)
    {
        switch (operation)
        {
            case "gaussian": p.GaussianBlur(2.5f, area); break;
            case "sharpen": p.GaussianSharpen(1.5f, area); break;
            case "box": p.BoxBlur(3, area); break;
            case "median": p.MedianBlur(2, true, area); break;
            case "median-alpha": p.MedianBlur(2, false, area); break;
            case "bokeh": p.BokehBlur(6, 2, 3, area); break;
            case "bokeh-1": p.BokehBlur(5, 1, 1, area); break;
            case "bokeh-4": p.BokehBlur(7, 4, 2.2f, area); break;
            case "pixelate": p.Pixelate(5, area); break;
            case "oil": p.OilPaint(10, 3, area); break;
            case "convolve-2d": p.Convolve(new Kernel(3, 5, [1, 2, 1, 2, 4, 2, 3, 6, 3, 2, 4, 2, 1, 2, 1], normalize: true), area: area); break;
            case "convolve-separable": p.Convolve(Kernel.Row(1, 2, 3, 2, 1).Normalize(), Kernel.Gaussian(1.2f), area: area); break;
            case "convolve-row": p.Convolve(Kernel.Row(1, 1, 1).Normalize(), area: area); break;
            case "convolve-mirror": p.Convolve(Kernel.Gaussian(2).Normalize(), Kernel.Box(2), BorderMode.Mirror, area); break;
            case "convolve-repeat": p.Convolve(new Kernel(3, 3, [1, 1, 1, 1, 1, 1, 1, 1, 1], normalize: true), BorderMode.Repeat, area); break;
            default: throw new ArgumentException(operation);
        }
    }

    // ---------------- large images and validation ----------------

    [Fact]
    public void LargeImagesSplitIntoTilesGiveTheSameResultAsOneTile()
    {
        // Wide and tall enough to be cut into several strips and bands.
        const int w = 1300, h = 700;
        var bytes = RandomBytes(w, h, 30);
        using var image = Bytes(bytes, w, h);
        var serial = new ImagingConfiguration { MaxDegreeOfParallelism = 1 };
        using var single = Image.FromPixels(bytes, w, h, ExchangeFormat.Rgba8, configuration: serial);
        foreach (var operation in new[] { "gaussian", "sharpen", "box", "median", "bokeh", "pixelate", "oil", "convolve-2d" })
        {
            using var parallel = image.Derive(p => Describe(p, operation));
            using var serialResult = single.Derive(p => Describe(p, operation));

            // Running sums restart in each band, so the box blur may differ in the last float bit.
            AllClose(Rgba(serialResult), Rgba(parallel), operation == "box" ? 1 : 0);
        }

        foreach (var family in new[] { EdgeKernel.Sobel, EdgeKernel.Laplacian5x5, EdgeKernel.Kirsch })
        {
            using var parallel = image.Derive(p => p.DetectEdges(family));
            using var serialResult = single.Derive(p => p.DetectEdges(family));
            Assert.Equal(Rgba(serialResult), Rgba(parallel));
        }
    }

    [Fact]
    public void InvalidArgumentsAreRejected()
    {
        Assert.Throws<ArgumentException>(() => new Kernel(2, 3, new float[6]));
        Assert.Throws<ArgumentException>(() => new Kernel(3, 3, new float[8]));
        Assert.Throws<ArgumentException>(() => new Kernel(3, 1, [1, -2, 1], normalize: true));
        Assert.Throws<ArgumentOutOfRangeException>(() => Kernel.Gaussian(0));
        using var image = Bytes(Constant(4, 4, 1, 2, 3, 255), 4, 4);
        Assert.Throws<ArgumentOutOfRangeException>(() => image.Derive(p => p.GaussianBlur(-1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => image.Derive(p => p.BoxBlur(-1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => image.Derive(p => p.BokehBlur(8, 5, 3)));
        Assert.Throws<ArgumentOutOfRangeException>(() => image.Derive(p => p.Pixelate(0)));
        Assert.Throws<ArgumentOutOfRangeException>(() => image.Derive(p => p.OilPaint(0, 3)));
        Assert.Throws<ArgumentException>(() => image.Derive(p => p.Convolve(new Kernel(3, 3, new float[9]), Kernel.Row(1))));
    }
}
