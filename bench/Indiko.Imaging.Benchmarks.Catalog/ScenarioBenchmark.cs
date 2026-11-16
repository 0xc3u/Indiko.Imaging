using System.Text.RegularExpressions;
using BenchmarkDotNet.Attributes;

namespace Indiko.Imaging.Benchmarks;

/// <summary>
/// The one benchmark class: every catalog scenario the runner supports becomes a case of it.
/// A harness derives a class that only says which runner to create. It must not be sealed:
/// BenchmarkDotNet derives from it.
/// </summary>
/// <remarks>
/// The measured call includes releasing the result (disposing the image, returning its memory).
/// That keeps memory flat across millions of invocations, and it is the same for every library,
/// since each harness releases through its own runner.
/// </remarks>
[MemoryDiagnoser]
public abstract class ScenarioBenchmark
{
    /// <summary>Environment variable restricting the run to ids matching a glob, e.g. <c>decode/*</c>.</summary>
    public const string FilterVariable = "INDIKO_IMAGING_SCENARIOS";

    private ScenarioRunner? _runner;

    /// <summary>The scenario id of this benchmark case.</summary>
    [ParamsSource(nameof(ScenarioIds))]
    public string Scenario { get; set; } = "";

    /// <summary>Create the runner for the library under test.</summary>
    protected abstract ScenarioRunner CreateRunner();

    /// <summary>Ids of the scenarios to run: supported by the runner and matching the filter.</summary>
    public IEnumerable<string> ScenarioIds()
    {
        using var runner = CreateRunner();
        var filter = GlobFilter(Environment.GetEnvironmentVariable(FilterVariable));
        return BenchEnvironment.Catalog.Scenarios
            .Where(s => filter(s.Id) && runner.Supports(s))
            .Select(s => s.Id)
            .ToArray();
    }

    /// <summary>Decode inputs and prepare the runner. Not measured.</summary>
    [GlobalSetup]
    public void Setup()
    {
        BenchEnvironment.Corpus.EnsureValid();
        _runner = CreateRunner();
        _runner.Setup(BenchEnvironment.Catalog.Get(Scenario), BenchEnvironment.Corpus);
    }

    /// <summary>The measured operation.</summary>
    [Benchmark]
    public void Run()
    {
        var runner = _runner!;
        runner.Release(runner.Run());
    }

    /// <summary>Release the runner's inputs.</summary>
    [GlobalCleanup]
    public void Cleanup()
    {
        _runner?.Dispose();
        _runner = null;
    }

    /// <summary>
    /// A predicate for a comma-separated list of globs (<c>*</c> and <c>?</c>). Empty matches everything.
    /// </summary>
    public static Func<string, bool> GlobFilter(string? globs)
    {
        if (string.IsNullOrWhiteSpace(globs))
        {
            return _ => true;
        }

        var patterns = globs
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(g => new Regex(
                "^" + Regex.Escape(g).Replace(@"\*", ".*", StringComparison.Ordinal).Replace(@"\?", ".", StringComparison.Ordinal) + "$",
                RegexOptions.CultureInvariant))
            .ToArray();
        return id => patterns.Any(p => p.IsMatch(id));
    }
}
