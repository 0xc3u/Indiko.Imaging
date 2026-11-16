using System.Globalization;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Jobs;
using BenchmarkDotNet.Running;

namespace Indiko.Imaging.Benchmarks;

/// <summary>
/// The command line every harness shares, so the same words measure any library:
/// <code>
/// list                                  scenarios and whether this harness runs them
/// verify                                check the corpus against the manifest
/// smoke [--scenarios glob]              run each supported scenario once, untimed, to find failures fast
/// run [--scenarios glob[,glob]] [--quick] [--out file]
/// gate &lt;ours.json&gt; &lt;baseline.json&gt; [--tolerance 0.02] [--require-complete] [--markdown file]
/// </code>
/// Every command accepts <c>--bench-root folder</c> for a harness outside this repository.
/// </summary>
public static class HarnessCli
{
    /// <summary>Run a command. Returns the process exit code.</summary>
    /// <typeparam name="TBenchmark">The harness's <see cref="ScenarioBenchmark"/> (not sealed).</typeparam>
    /// <param name="args">The command line.</param>
    /// <param name="label">Whose numbers these are; names the result file.</param>
    /// <param name="createRunner">Creates the runner for the library under test.</param>
    /// <param name="resultsFolder">
    /// Where results and BenchmarkDotNet artifacts go. Defaults to <c>bench/results</c>; a harness
    /// outside the repository keeps its output outside it too.
    /// </param>
    public static int Main<TBenchmark>(string[] args, string label, Func<ScenarioRunner> createRunner, string? resultsFolder = null)
        where TBenchmark : ScenarioBenchmark
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(createRunner);

        var options = Options.Parse(args);
        if (options.Get("bench-root") is { } root)
        {
            BenchEnvironment.UseRoot(root);
        }

        try
        {
            switch (options.Command)
            {
                case "list":
                    return List(createRunner);
                case "verify":
                    return Verify();
                case "smoke":
                    return Smoke(options, createRunner);
                case "run":
                    return Run<TBenchmark>(options, label, resultsFolder ?? Path.Combine(BenchEnvironment.Root, "results"));
                case "gate":
                    return RunGate(options);
                default:
                    Console.Error.WriteLine("Commands: list | verify | smoke [--scenarios glob] | run [--scenarios glob] [--quick] [--out file] | gate <ours> <baseline> [--tolerance t] [--require-complete] [--markdown file]");
                    return 2;
            }
        }
        catch (Exception ex) when (ex is IOException or FormatException or InvalidOperationException or KeyNotFoundException)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }

    private static int List(Func<ScenarioRunner> createRunner)
    {
        using var runner = createRunner();
        var supported = 0;
        foreach (var scenario in BenchEnvironment.Catalog.Scenarios)
        {
            var yes = runner.Supports(scenario);
            supported += yes ? 1 : 0;
            Console.WriteLine($"{(yes ? "run    " : "pending")}  {scenario.Id,-36} {scenario.Input}");
        }

        Console.WriteLine();
        Console.WriteLine($"{supported} of {BenchEnvironment.Catalog.Scenarios.Count} scenarios supported.");
        return 0;
    }

    private static int Smoke(Options options, Func<ScenarioRunner> createRunner)
    {
        BenchEnvironment.Corpus.EnsureValid();
        var filter = ScenarioBenchmark.GlobFilter(options.Get("scenarios"));
        var failures = 0;
        foreach (var scenario in BenchEnvironment.Catalog.Scenarios.Where(s => filter(s.Id)))
        {
            using var runner = createRunner();
            if (!runner.Supports(scenario))
            {
                Console.WriteLine($"pending  {scenario.Id}");
                continue;
            }

            var clock = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                runner.Setup(scenario, BenchEnvironment.Corpus);
                clock.Restart();
                runner.Release(runner.Run());
                Console.WriteLine($"ok       {scenario.Id,-36} {GateReport.FormatTime(clock.Elapsed.TotalNanoseconds),12} (first call)");
            }
#pragma warning disable CA1031 // a smoke test reports every failure and carries on
            catch (Exception ex)
#pragma warning restore CA1031
            {
                failures++;
                Console.WriteLine($"FAILED   {scenario.Id}: {ex.GetType().Name}: {ex.Message}");
            }
        }

        return failures == 0 ? 0 : 1;
    }

    private static int Verify()
    {
        var corpus = BenchEnvironment.Corpus;
        var problems = corpus.Verify();
        foreach (var problem in problems)
        {
            Console.Error.WriteLine(problem);
        }

        var missing = BenchEnvironment.Catalog.ReferencedFiles()
            .Where(name => corpus.Manifest.Files.All(f => f.Name != name))
            .ToArray();
        foreach (var name in missing)
        {
            Console.Error.WriteLine($"{name}: used by the catalog, absent from the manifest");
        }

        if (problems.Count == 0 && missing.Length == 0)
        {
            Console.WriteLine($"Corpus OK: {corpus.Manifest.Files.Count} files in {corpus.Folder}");
            return 0;
        }

        return 1;
    }

    private static int Run<TBenchmark>(Options options, string label, string resultsFolder)
        where TBenchmark : ScenarioBenchmark
    {
        // Resolve the root now: the variable is what the benchmark child processes find it by.
        BenchEnvironment.UseRoot(BenchEnvironment.Root);
        BenchEnvironment.Corpus.EnsureValid();

        if (options.Get("scenarios") is { } filter)
        {
            Environment.SetEnvironmentVariable(ScenarioBenchmark.FilterVariable, filter);
        }

        var job = options.Has("quick") ? Job.ShortRun : Job.Default;
        var artifacts = Path.Combine(resultsFolder, "artifacts", label);
        var config = DefaultConfig.Instance
            .AddJob(job)
            .WithArtifactsPath(artifacts)
            .WithOptions(ConfigOptions.DisableLogFile);

        var summary = BenchmarkRunner.Run<TBenchmark>(config);
        var fresh = ResultFile.FromSummaries(label, [summary]);
        if (fresh.Results.Count == 0)
        {
            Console.Error.WriteLine("Nothing was measured; no result file written.");
            return 1;
        }

        var output = options.Get("out") ?? Path.Combine(resultsFolder, $"{label}.json");
        var merged = File.Exists(output) && ResultFile.Load(output) is var existing
            && existing.Machine.Fingerprint == fresh.Machine.Fingerprint
            ? existing.MergedWith(fresh)
            : fresh;
        merged.Save(output);

        Console.WriteLine($"{fresh.Results.Count} scenarios measured, {merged.Results.Count} in {output}");
        return summary.HasCriticalValidationErrors ? 1 : 0;
    }

    private static int RunGate(Options options)
    {
        if (options.Positional.Count != 2)
        {
            Console.Error.WriteLine("gate <ours.json> <baseline.json>");
            return 2;
        }

        var tolerance = options.Get("tolerance") is { } t
            ? double.Parse(t, NumberStyles.Float, CultureInfo.InvariantCulture)
            : Gate.DefaultTolerance;
        var report = Gate.Compare(ResultFile.Load(options.Positional[0]), ResultFile.Load(options.Positional[1]), tolerance);
        var markdown = report.ToMarkdown();
        Console.WriteLine(markdown);
        if (options.Get("markdown") is { } path)
        {
            File.WriteAllText(path, markdown);
        }

        var passed = report.Passed(options.Has("require-complete"));
        Console.WriteLine(passed ? "Gate passed." : "Gate FAILED.");
        return passed ? 0 : 1;
    }

    private sealed class Options
    {
        private readonly Dictionary<string, string?> _named = new(StringComparer.Ordinal);

        public string Command { get; private set; } = "";

        public List<string> Positional { get; } = [];

        public string? Get(string name) => _named.GetValueOrDefault(name);

        public bool Has(string name) => _named.ContainsKey(name);

        public static Options Parse(string[] args)
        {
            var options = new Options();
            for (var i = 0; i < args.Length; i++)
            {
                var arg = args[i];
                if (arg.StartsWith("--", StringComparison.Ordinal))
                {
                    var name = arg[2..];
                    var takesValue = name is "scenarios" or "out" or "tolerance" or "markdown" or "bench-root";
                    options._named[name] = takesValue && i + 1 < args.Length ? args[++i] : null;
                }
                else if (options.Command.Length == 0)
                {
                    options.Command = arg;
                }
                else
                {
                    options.Positional.Add(arg);
                }
            }

            return options;
        }
    }
}
