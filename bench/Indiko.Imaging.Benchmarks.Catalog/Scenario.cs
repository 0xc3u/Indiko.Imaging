using System.Globalization;

namespace Indiko.Imaging.Benchmarks;

/// <summary>What a scenario measures.</summary>
public enum ScenarioKind
{
    /// <summary>Read dimensions and format from the header, no pixels.</summary>
    Identify,

    /// <summary>Encoded bytes in memory to pixels in the format's natural layout.</summary>
    Decode,

    /// <summary>Encoded bytes to pixels no larger than the target size, by whatever route is fastest.</summary>
    DecodeToSize,

    /// <summary>Pixels decoded during setup to encoded bytes.</summary>
    Encode,

    /// <summary>Pixels decoded during setup, in the <c>from</c> layout, to a new buffer in the <c>to</c> layout.</summary>
    Convert,

    /// <summary>One operation on pixels decoded during setup. Produces a new image; the source is never touched.</summary>
    Process,

    /// <summary>Several steps end to end, from encoded bytes to encoded bytes.</summary>
    Pipeline,
}

/// <summary>One entry of <c>bench/scenarios.json</c>.</summary>
public sealed record Scenario(string Id, ScenarioKind Kind, string Input, IReadOnlyDictionary<string, string> Args)
{
    /// <summary>A required argument.</summary>
    public string Arg(string name) =>
        Args.TryGetValue(name, out var value)
            ? value
            : throw new KeyNotFoundException($"Scenario '{Id}' has no argument '{name}'.");

    /// <summary>An argument that may be absent.</summary>
    public string? OptionalArg(string name) => Args.TryGetValue(name, out var value) ? value : null;

    /// <summary>A required integer argument.</summary>
    public int IntArg(string name) => int.Parse(Arg(name), NumberStyles.Integer, CultureInfo.InvariantCulture);

    /// <summary>A required floating-point argument.</summary>
    public float FloatArg(string name) => float.Parse(Arg(name), NumberStyles.Float, CultureInfo.InvariantCulture);

    /// <summary>A boolean argument, <paramref name="fallback"/> when absent.</summary>
    public bool BoolArg(string name, bool fallback = false) =>
        OptionalArg(name) is { } value ? bool.Parse(value) : fallback;

    /// <inheritdoc/>
    public override string ToString() => Id;
}
