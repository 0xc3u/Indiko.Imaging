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
    private readonly MemoryStream _output = new();
    private bool _reusesOutput;

    /// <inheritdoc/>
    public override bool Supports(Scenario scenario) => scenario.Kind switch
    {
        // Every format identifies; the catalog's identify scenarios need nothing more.
        ScenarioKind.Identify => true,
        ScenarioKind.Decode or ScenarioKind.DecodeToSize => CanDecode(scenario.Input) && scenario.Kind == ScenarioKind.Decode,
        ScenarioKind.Encode => CanDecode(scenario.Input) && scenario.Arg("format") == "ppm",
        ScenarioKind.Convert => CanDecode(scenario.Input),
        ScenarioKind.Process => CanDecode(scenario.Input) && scenario.Arg("op") is "invert" or "chain" or "brightness" or "contrast" or "grayscale",
        _ => false,
    };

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

            case ScenarioKind.Encode:
            {
                _source = Image.Load(bytes);
                var encoder = new NetpbmEncoder();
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

                var describe = Operation(scenario);
                var source = _source;
                _run = () => source.Derive(describe);
                break;
            }

            default:
                throw new NotSupportedException(scenario.Id);
        }
    }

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

    private static Action<ProcessingBuilder> Operation(Scenario scenario) => scenario.Arg("op") switch
    {
        "invert" => p => p.Invert(),
        "brightness" => p => p.Brightness(scenario.FloatArg("amount")),
        "contrast" => p => p.Contrast(scenario.FloatArg("amount")),
        "grayscale" => p => p.Grayscale(),
        "chain" => p => p.Brightness(1.2f).Contrast(1.2f).Grayscale(),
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
