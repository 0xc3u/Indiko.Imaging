using System.Runtime.InteropServices;
using System.Text.Json;
using BenchmarkDotNet.Reports;

namespace Indiko.Imaging.Benchmarks;

/// <summary>The machine a result file was measured on.</summary>
/// <remarks>
/// Timings are only comparable between runs on the same machine. The gate refuses to compare
/// two files whose fingerprints differ instead of producing a ratio that means nothing.
/// </remarks>
public sealed record MachineInfo(string Cpu, string Os, string Runtime, int LogicalCores, string Architecture)
{
    /// <summary>What has to match for two result files to be compared.</summary>
    public string Fingerprint => $"{Cpu} | {LogicalCores} threads | {Architecture} | {Os}";

    /// <summary>The machine this process runs on.</summary>
    public static MachineInfo Current() => new(
        CpuName(),
        RuntimeInformation.OSDescription,
        RuntimeInformation.FrameworkDescription,
        Environment.ProcessorCount,
        RuntimeInformation.ProcessArchitecture.ToString());

    private static string CpuName()
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
                if (key?.GetValue("ProcessorNameString") is string name)
                {
                    return name.Trim();
                }
            }
            else if (File.Exists("/proc/cpuinfo"))
            {
                var line = File.ReadLines("/proc/cpuinfo").FirstOrDefault(l => l.StartsWith("model name", StringComparison.Ordinal));
                if (line is not null)
                {
                    return line[(line.IndexOf(':', StringComparison.Ordinal) + 1)..].Trim();
                }
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }

        return "unknown";
    }
}

/// <summary>One scenario's measurement. Times in nanoseconds per operation.</summary>
public sealed record ScenarioResult(string Id, double MedianNs, double MeanNs, double StdDevNs, long? AllocatedBytes);

/// <summary>
/// A library-neutral record of one benchmark run: which machine, which scenarios, how long.
/// The label says whose numbers they are -- <c>indiko</c> for this repository, <c>baseline</c>
/// for the reference the gate holds us to.
/// </summary>
public sealed record ResultFile(
    string Label,
    DateTimeOffset Measured,
    int CatalogVersion,
    string CorpusEncoder,
    MachineInfo Machine,
    IReadOnlyList<ScenarioResult> Results)
{
    /// <summary>Read a result file.</summary>
    public static ResultFile Load(string path) =>
        JsonSerializer.Deserialize<ResultFile>(File.ReadAllText(path), CorpusManifest.JsonOptions)
        ?? throw new FormatException($"'{path}' is not a result file.");

    /// <summary>Write a result file.</summary>
    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        File.WriteAllText(path, JsonSerializer.Serialize(this, CorpusManifest.JsonOptions) + "\n");
    }

    /// <summary>Collect the results of BenchmarkDotNet summaries into a result file.</summary>
    public static ResultFile FromSummaries(string label, IEnumerable<Summary> summaries)
    {
        var results = new List<ScenarioResult>();
        foreach (var summary in summaries)
        {
            foreach (var report in summary.Reports)
            {
                var stats = report.ResultStatistics;
                if (stats is null)
                {
                    continue; // the case failed; it is reported by BenchmarkDotNet and absent here
                }

                var id = (string)report.BenchmarkCase.Parameters[nameof(ScenarioBenchmark.Scenario)];
                var allocated = report.GcStats.GetBytesAllocatedPerOperation(report.BenchmarkCase);
                results.Add(new ScenarioResult(id, stats.Median, stats.Mean, stats.StandardDeviation, allocated));
            }
        }

        return new ResultFile(
            label,
            DateTimeOffset.UtcNow,
            BenchEnvironment.Catalog.Version,
            BenchEnvironment.Corpus.Manifest.Encoder,
            MachineInfo.Current(),
            results.OrderBy(r => r.Id, StringComparer.Ordinal).ToArray());
    }

    /// <summary>
    /// This file with <paramref name="newer"/>'s results replacing any for the same scenario.
    /// Lets a partial run (one filter) update a full file.
    /// </summary>
    public ResultFile MergedWith(ResultFile newer)
    {
        var byId = Results.ToDictionary(r => r.Id, StringComparer.Ordinal);
        foreach (var result in newer.Results)
        {
            byId[result.Id] = result;
        }

        return newer with { Results = byId.Values.OrderBy(r => r.Id, StringComparer.Ordinal).ToArray() };
    }
}
