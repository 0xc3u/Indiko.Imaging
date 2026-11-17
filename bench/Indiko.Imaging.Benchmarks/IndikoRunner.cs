using Indiko.Imaging.Formats;
using Indiko.Imaging.Memory;
using Indiko.Imaging.Processing;

namespace Indiko.Imaging.Benchmarks;

/// <summary>Runs catalog scenarios on Indiko.Imaging.</summary>
/// <remarks>
/// <see cref="Supports"/> grows with the library: a scenario is supported once the code it
/// measures exists, and never before. Until then the gate reports it as pending.
/// </remarks>
public sealed class IndikoRunner : ScenarioRunner
{
    private Func<object?> _run = () => null;
    private Image? _source;
    private Image? _overlay;
    private readonly MemoryStream _output = new();
    private bool _reusesOutput;

    /// <inheritdoc/>
    public override bool Supports(Scenario scenario) => scenario.Kind switch
    {
        // Every format identifies; the catalog's identify scenarios need nothing more.
        ScenarioKind.Identify => true,
        ScenarioKind.Decode or ScenarioKind.DecodeToSize => CanDecode(scenario.Input) && (scenario.Id != "decode/tiff-ccitt-g4" || CcittAvailable.Value)
            && (!NeedsWebpLossless(scenario.Input) || WebpLosslessDecodeAvailable.Value),
        ScenarioKind.Encode => CanDecode(scenario.Input) && (scenario.Arg("format") is "ppm" or "png" or "jpeg" or "tiff" or "gif" or "tga" or "qoi" or "bmp"
            || (scenario.Arg("format") == "webp" && WebpAvailable(scenario.OptionalArg("lossless") == "true"))),
        ScenarioKind.Convert => CanDecode(scenario.Input),
        ScenarioKind.Process => CanDecode(scenario.Input) && (scenario.OptionalArg("overlay") is not { } overlay || CanDecode(overlay)),
        ScenarioKind.Pipeline => scenario.Id is "pipeline/thumbnail-jpeg" or "pipeline/jpeg-filters-jpeg"
            || (scenario.Id == "pipeline/png-to-webp" && WebpAvailable(lossless: false)),
        _ => false,
    };

    /// <summary>Whether the CCITT codecs TIFF uses for bilevel pages exist yet: a one-pixel Group 4 file is written.</summary>
    private static readonly Lazy<bool> CcittAvailable = new(() =>
    {
        try
        {
            using var pixel = Image.Create(1, 1, PixelFormat.Gray8);
            pixel.Save(Stream.Null, new Formats.Tiff.TiffEncoder { Compression = Formats.Tiff.TiffCompression.CcittT6 });
            return true;
        }
        catch (NotImplementedException)
        {
            return false;
        }
    });

    /// <summary>
    /// WebP inputs other than the plain lossy photograph use the lossless bitstream: the lossless
    /// file itself, and the animation, whose alpha is lossless-coded.
    /// </summary>
    private static bool NeedsWebpLossless(string input) =>
        input.EndsWith(".webp", StringComparison.OrdinalIgnoreCase) && input != "photo-12mp-lossy.webp";

    /// <summary>Whether the WebP lossless decoder exists yet: a one-pixel lossless file is read.</summary>
    private static readonly Lazy<bool> WebpLosslessDecodeAvailable = new(() =>
    {
        // RIFF/WEBP, a VP8L chunk: signature, 1 × 1, no transforms, five one-symbol prefix codes.
        byte[] file = [.. "RIFF"u8, 20, 0, 0, 0, .. "WEBPVP8L"u8, 8, 0, 0, 0, 0x2F, 0, 0, 0, 0, 0x88, 0x88, 0x08];
        try
        {
            using var pixel = Image.Load(file);
            return true;
        }
        catch (NotImplementedException)
        {
            return false;
        }
        catch (InvalidImageContentException)
        {
            return true; // the code exists, whatever it makes of this file
        }
    });

    /// <summary>Whether the WebP encoder for lossy or lossless exists yet: a one-pixel image is written.</summary>
    private static bool WebpAvailable(bool lossless) => (lossless ? WebpLosslessAvailable : WebpLossyAvailable).Value;

    private static readonly Lazy<bool> WebpLossyAvailable = new(() => TryWebp(lossless: false));

    private static readonly Lazy<bool> WebpLosslessAvailable = new(() => TryWebp(lossless: true));

    private static bool TryWebp(bool lossless)
    {
        try
        {
            using var pixel = Image.Create(1, 1, PixelFormat.Rgb8);
            pixel.Save(Stream.Null, new Formats.Webp.WebpEncoder { Lossless = lossless });
            return true;
        }
        catch (NotImplementedException)
        {
            return false;
        }
    }

    private static bool CanDecode(string input) =>
        ImagingConfiguration.Default.Formats.FindByExtension(Path.GetExtension(input))?.CanDecode == true;

    /// <inheritdoc/>
    public override void Setup(Scenario scenario, Corpus corpus)
    {
        var bytes = corpus.Read(scenario.Input);
        switch (scenario.Kind)
        {
            case ScenarioKind.Identify:
                _run = () => Image.Identify(bytes);
                break;

            case ScenarioKind.Decode:
                _run = () => Image.Load(bytes);
                break;

            case ScenarioKind.DecodeToSize:
            {
                var options = new LoadOptions { TargetSize = new Size(scenario.IntArg("width"), scenario.IntArg("height")) };
                _run = () => Image.Load(bytes, options);
                break;
            }

            case ScenarioKind.Encode:
            {
                _source = Image.Load(bytes);
                var encoder = Encoder(scenario);
                var image = _source;
                _reusesOutput = true;
                _run = () =>
                {
                    _output.SetLength(0);
                    image.Save(_output, encoder);
                    return _output;
                };
                break;
            }

            case ScenarioKind.Convert:
                SetupConvert(scenario, bytes);
                break;

            case ScenarioKind.Process:
            {
                // Processing scenarios start from 8-bit RGBA, whatever the file held.
                using (var decoded = Image.Load(bytes))
                {
                    _source = decoded.ConvertTo(PixelFormat.Rgba8);
                }

                if (scenario.OptionalArg("overlay") is { } overlayName)
                {
                    using var decodedOverlay = Image.Load(corpus.Read(overlayName));
                    _overlay = decodedOverlay.ConvertTo(PixelFormat.Rgba8);
                }

                var describe = Operation(scenario, _overlay);
                var source = _source;
                _run = () => source.Derive(describe);
                break;
            }

            case ScenarioKind.Pipeline when scenario.Id == "pipeline/jpeg-filters-jpeg":
            {
                // Decode, resize, adjust, sharpen, encode: one fused plan between decode and encode.
                var jpeg = new Formats.Jpeg.JpegEncoder { Quality = 85, Subsampling = Formats.Jpeg.JpegSubsampling.Ratio420 };
                _reusesOutput = true;
                _run = () =>
                {
                    using var image = Image.Load(bytes);
                    image.Apply(p => p.Resize(2000, 1500, Resampler.Bicubic).Contrast(1.1f).Saturate(1.1f).GaussianSharpen(1f));
                    _output.SetLength(0);
                    image.Save(_output, jpeg);
                    return _output;
                };
                break;
            }

            case ScenarioKind.Pipeline when scenario.Id == "pipeline/png-to-webp":
            {
                // "decode; encode webp lossy q75 method 4"
                var webp = new Formats.Webp.WebpEncoder { Quality = 75, Method = 4 };
                _reusesOutput = true;
                _run = () =>
                {
                    using var image = Image.Load(bytes);
                    _output.SetLength(0);
                    image.Save(_output, webp);
                    return _output;
                };
                break;
            }

            case ScenarioKind.Pipeline:
            {
                // Decode straight to about the target size, fit it exactly, encode.
                var options = new LoadOptions { TargetSize = new Size(800, 600) };
                var fit = new ResizeOptions { Size = new Size(800, 600), Mode = FitMode.Max, Filter = Resampler.Lanczos3 };
                var jpeg = new Formats.Jpeg.JpegEncoder { Quality = 85 };
                _reusesOutput = true;
                _run = () =>
                {
                    using var image = Image.Load(bytes, options);
                    image.Apply(p => p.Resize(fit));
                    _output.SetLength(0);
                    image.Save(_output, jpeg);
                    return _output;
                };
                break;
            }

            default:
                throw new NotSupportedException(scenario.Id);
        }
    }

    private static ImageEncoder Encoder(Scenario scenario) => scenario.Arg("format") switch
    {
        "ppm" => new NetpbmEncoder(),
        "bmp" => new Formats.Bmp.BmpEncoder { BitsPerPixel = scenario.IntArg("bits") },
        "png" when scenario.OptionalArg("colors") is { } colors => new Formats.Png.PngEncoder
        {
            ColorType = Formats.Png.PngColorType.Palette,
            Quantizer = new Processing.Quantization.WuQuantizer
            {
                MaxColors = int.Parse(colors, System.Globalization.CultureInfo.InvariantCulture),
                Dithering = scenario.OptionalArg("dither") == "floyd-steinberg"
                    ? Processing.Quantization.Dithering.FloydSteinberg
                    : Processing.Quantization.Dithering.None,
            },
        },
        "png" => new Formats.Png.PngEncoder(),
        "jpeg" => new Formats.Jpeg.JpegEncoder
        {
            Quality = scenario.IntArg("quality"),
            Subsampling = scenario.Arg("subsampling") == "444" ? Formats.Jpeg.JpegSubsampling.Ratio444 : Formats.Jpeg.JpegSubsampling.Ratio420,
            Progressive = scenario.BoolArg("progressive"),
        },
        "tiff" => new Formats.Tiff.TiffEncoder
        {
            Compression = scenario.Arg("compression") switch
            {
                "lzw" => Formats.Tiff.TiffCompression.Lzw,
                "deflate" => Formats.Tiff.TiffCompression.Deflate,
                "packbits" => Formats.Tiff.TiffCompression.PackBits,
                "none" => Formats.Tiff.TiffCompression.None,
                var c => throw new NotSupportedException(c),
            },
            Predictor = scenario.OptionalArg("predictor") == "horizontal" ? Formats.Tiff.TiffPredictor.Horizontal : Formats.Tiff.TiffPredictor.None,
        },
        "gif" => new Formats.Gif.GifEncoder
        {
            Quantizer = scenario.OptionalArg("quantizer") switch
            {
                "octree" => new Processing.Quantization.OctreeQuantizer
                {
                    MaxColors = int.Parse(scenario.OptionalArg("colors") ?? "256", System.Globalization.CultureInfo.InvariantCulture),
                    Dithering = GifDither(scenario),
                },
                _ => new Processing.Quantization.WuQuantizer
                {
                    MaxColors = int.Parse(scenario.OptionalArg("colors") ?? "256", System.Globalization.CultureInfo.InvariantCulture),
                    Dithering = GifDither(scenario),
                },
            },
        },
        "tga" => new Formats.Tga.TgaEncoder
        {
            BitsPerPixel = (Formats.Tga.TgaBitsPerPixel)scenario.IntArg("bits"),
            Compression = scenario.Arg("compression") == "rle" ? Formats.Tga.TgaCompression.RunLength : Formats.Tga.TgaCompression.None,
        },
        "qoi" => new Formats.Qoi.QoiEncoder(),
        "webp" => new Formats.Webp.WebpEncoder
        {
            Lossless = scenario.OptionalArg("lossless") == "true",
            Quality = scenario.OptionalArg("quality") is { } quality ? int.Parse(quality, System.Globalization.CultureInfo.InvariantCulture) : null,
            Method = int.Parse(scenario.OptionalArg("method") ?? "4", System.Globalization.CultureInfo.InvariantCulture),
        },
        var f => throw new NotSupportedException(f),
    };

    private static Processing.Quantization.Dithering GifDither(Scenario scenario) =>
        scenario.OptionalArg("dither") is null or "floyd-steinberg"
            ? Processing.Quantization.Dithering.FloydSteinberg
            : Processing.Quantization.Dithering.None;

    private void SetupConvert(Scenario scenario, byte[] bytes)
    {
        using (var decoded = Image.Load(bytes))
        {
            _source = decoded.ConvertTo(Storage(scenario.Arg("from")));
        }

        var source = _source;
        switch (scenario.Arg("to"))
        {
            case "bgra8":
            {
                // Not a storage: the result is a new buffer holding the exported layout.
                var length = source.Width * source.Height * 4;
                _run = () =>
                {
                    var owner = ImageAllocator.Default.Allocate(length, clear: false);
                    source.CopyPixels(owner.Memory.Span, ExchangeFormat.Bgra8);
                    return owner;
                };
                break;
            }

            default:
            {
                var target = Storage(scenario.Arg("to"));
                _run = () => source.ConvertTo(target);
                break;
            }
        }
    }

    private static PixelFormat Storage(string name) => name switch
    {
        "rgb8" => PixelFormat.Rgb8,
        "rgba8" => PixelFormat.Rgba8,
        "rgbaf32" => PixelFormat.RgbaF32,
        "rgba8-premultiplied" => PixelFormat.Rgba8Premultiplied,
        _ => throw new NotSupportedException(name),
    };

    private static Action<ProcessingBuilder> Operation(Scenario scenario, Image? overlay) => scenario.Arg("op") switch
    {
        "invert" => p => p.Invert(),
        "brightness" => p => p.Brightness(scenario.FloatArg("amount")),
        "contrast" => p => p.Contrast(scenario.FloatArg("amount")),
        "grayscale" => p => p.Grayscale(),
        "chain" => p => p.Brightness(1.2f).Contrast(1.2f).Grayscale(),
        "resize" => p => p.Resize(new ResizeOptions
        {
            Size = new Size(scenario.IntArg("width"), scenario.IntArg("height")),
            Filter = scenario.Arg("filter") switch
            {
                "lanczos3" => Resampler.Lanczos3,
                "bicubic" => Resampler.Bicubic,
                "nearest" => Resampler.NearestNeighbor,
                var f => throw new NotSupportedException(f),
            },
            Linear = scenario.BoolArg("linear"),
        }),
        "crop" => p => p.Crop(new Rectangle(scenario.IntArg("x"), scenario.IntArg("y"), scenario.IntArg("width"), scenario.IntArg("height"))),
        "rotate" => p => p.Rotate(scenario.FloatArg("degrees")),
        "flip" => p => p.Flip(scenario.Arg("axis") == "horizontal" ? FlipAxis.Horizontal : FlipAxis.Vertical),
        "skew" => p => p.Skew(scenario.FloatArg("x"), scenario.FloatArg("y")),
        "projective" => p => p.Transform(new ProjectiveTransformBuilder().AppendTaper(TaperSide.Right, TaperCorner.Both, scenario.FloatArg("taper-fraction"))),
        "gaussian-blur" => p => p.GaussianBlur(scenario.FloatArg("sigma")),
        "gaussian-sharpen" => p => p.GaussianSharpen(scenario.FloatArg("sigma")),
        "box-blur" => p => p.BoxBlur(scenario.IntArg("radius")),
        "median" => p => p.MedianBlur(scenario.IntArg("radius")),
        "bokeh-blur" => p => p.BokehBlur(scenario.IntArg("radius"), scenario.IntArg("components"), scenario.FloatArg("gamma")),
        "edges" => p => p.DetectEdges(scenario.Arg("kernel") == "sobel" ? Processing.Convolution.EdgeKernel.Sobel : Processing.Convolution.EdgeKernel.Laplacian5x5),
        "sepia" => p => p.Sepia(),
        "saturate" => p => p.Saturate(scenario.FloatArg("amount")),
        "hue" => p => p.HueRotate(scenario.FloatArg("degrees")),
        "color-matrix" => p => p.PolaroidMatrix(),
        "vignette" => p => p.Vignette(),
        "glow" => p => p.Glow(),
        "pixelate" => p => p.Pixelate(scenario.IntArg("size")),
        "oil-paint" => p => p.OilPaint(scenario.IntArg("levels"), scenario.IntArg("brush")),
        "histogram-equalize" => p => p.HistogramEqualization(new HistogramOptions
        {
            Method = scenario.Arg("method") == "global" ? HistogramMethod.Global : HistogramMethod.AdaptiveTiles,
            ClipHistogram = scenario.BoolArg("clip"),
        }),
        "threshold" => p => p.BinaryThreshold(scenario.FloatArg("level")),
        "adaptive-threshold" => p => p.AdaptiveThreshold(),
        "quantize" => p => p.Quantize(scenario.Arg("method") == "wu"
            ? new Processing.Quantization.WuQuantizer { MaxColors = scenario.IntArg("colors") }
            : new Processing.Quantization.OctreeQuantizer { MaxColors = scenario.IntArg("colors") }),
        "binary-dither" => p => p.BinaryDither(Processing.Quantization.Ditherer.Bayer8x8),
        "draw-image" => p => p.DrawImage(
            overlay!,
            new Point(scenario.IntArg("x"), scenario.IntArg("y")),
            scenario.Arg("blend") == "multiply" ? Processing.Compositing.BlendMode.Multiply : Processing.Compositing.BlendMode.Normal,
            Processing.Compositing.AlphaComposition.SourceOver,
            scenario.FloatArg("opacity")),
        "entropy-crop" => p => p.EntropyCrop(),
        var op => throw new NotSupportedException(op),
    };

    /// <inheritdoc/>
    public override object? Run() => _run();

    /// <inheritdoc/>
    public override void Release(object? result)
    {
        if (!_reusesOutput)
        {
            base.Release(result);
        }
    }

    /// <inheritdoc/>
    protected override void Dispose(bool disposing)
    {
        _source?.Dispose();
        _overlay?.Dispose();
        _output.Dispose();
        base.Dispose(disposing);
    }
}

/// <summary>The catalog, measured on Indiko.Imaging.</summary>
public class IndikoBenchmark : ScenarioBenchmark
{
    /// <inheritdoc/>
    protected override ScenarioRunner CreateRunner() => new IndikoRunner();
}
