namespace Indiko.Imaging.Benchmarks;

/// <summary>
/// Runs catalog scenarios on Indiko.Imaging.
/// </summary>
/// <remarks>
/// <see cref="Supports"/> grows with the library: a scenario is supported once the code it
/// measures exists, and never before. Until then the gate reports it as pending.
/// </remarks>
public sealed class IndikoRunner : ScenarioRunner
{
    /// <inheritdoc/>
    public override bool Supports(Scenario scenario) => false;

    /// <inheritdoc/>
    public override void Setup(Scenario scenario, Corpus corpus) =>
        throw new NotSupportedException($"'{scenario}' is not implemented yet.");

    /// <inheritdoc/>
    public override object? Run() => throw new NotSupportedException();
}

/// <summary>The catalog, measured on Indiko.Imaging.</summary>
public class IndikoBenchmark : ScenarioBenchmark
{
    /// <inheritdoc/>
    protected override ScenarioRunner CreateRunner() => new IndikoRunner();
}
