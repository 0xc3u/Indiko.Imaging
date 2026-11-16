namespace Indiko.Imaging.Benchmarks;

/// <summary>
/// Where the catalog and corpus live. A harness inside this repository finds them by walking
/// up from its own folder; a harness elsewhere sets <see cref="RootVariable"/>.
/// The benchmark child processes inherit the variable, so the host sets it before running.
/// </summary>
public static class BenchEnvironment
{
    /// <summary>Environment variable naming the <c>bench</c> folder.</summary>
    public const string RootVariable = "INDIKO_IMAGING_BENCH";

    private static readonly Lazy<string> LazyRoot = new(FindRoot);
    private static readonly Lazy<ScenarioCatalog> LazyCatalog = new(() => ScenarioCatalog.Load(Path.Combine(Root, "scenarios.json")));
    private static readonly Lazy<Corpus> LazyCorpus = new(() => Corpus.Open(Root));

    /// <summary>The <c>bench</c> folder.</summary>
    public static string Root => LazyRoot.Value;

    /// <summary>The scenario catalog.</summary>
    public static ScenarioCatalog Catalog => LazyCatalog.Value;

    /// <summary>The corpus, as pinned by the manifest.</summary>
    public static Corpus Corpus => LazyCorpus.Value;

    /// <summary>Pin the root for this process and every child it starts.</summary>
    public static void UseRoot(string benchFolder)
    {
        var full = Path.GetFullPath(benchFolder);
        if (!File.Exists(Path.Combine(full, "scenarios.json")))
        {
            throw new DirectoryNotFoundException($"'{full}' holds no scenarios.json.");
        }

        Environment.SetEnvironmentVariable(RootVariable, full);
    }

    private static string FindRoot()
    {
        if (Environment.GetEnvironmentVariable(RootVariable) is { Length: > 0 } configured)
        {
            return configured;
        }

        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "bench");
            if (File.Exists(Path.Combine(candidate, "scenarios.json")))
            {
                Environment.SetEnvironmentVariable(RootVariable, candidate);
                return candidate;
            }
        }

        throw new DirectoryNotFoundException(
            $"Cannot find the bench folder above '{AppContext.BaseDirectory}'. Set {RootVariable}.");
    }
}
