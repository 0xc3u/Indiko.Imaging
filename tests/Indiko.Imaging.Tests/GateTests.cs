using Indiko.Imaging.Benchmarks;

namespace Indiko.Imaging.Tests;

/// <summary>The speed gate decides what it claims to decide.</summary>
public sealed class GateTests
{
    private static readonly MachineInfo Here = new("Test CPU", "Test OS", ".NET", 16, "X64");

    private static ResultFile Results(string label, MachineInfo machine, params (string Id, double MedianNs)[] results) =>
        new(label, DateTimeOffset.UnixEpoch, 1, "encoder", machine,
            results.Select(r => new ScenarioResult(r.Id, r.MedianNs, r.MedianNs, 0, 0)).ToArray());

    [Fact]
    public void EachScenarioIsJudgedOnTheMedianRatioAgainstTheTolerance()
    {
        var ours = Results("indiko", Here, ("a", 90), ("b", 101), ("c", 103));
        var baseline = Results("baseline", Here, ("a", 100), ("b", 100), ("c", 100));

        var report = Gate.Compare(ours, baseline, tolerance: 0.02);

        Assert.Equal(Verdict.Faster, report.Comparisons.Single(c => c.Id == "a").Verdict);
        Assert.Equal(Verdict.Par, report.Comparisons.Single(c => c.Id == "b").Verdict);
        Assert.Equal(Verdict.Slower, report.Comparisons.Single(c => c.Id == "c").Verdict);
        Assert.False(report.Passed());
    }

    [Fact]
    public void AScenarioWeCannotRunYetIsPendingAndOnlyFailsAParityCheck()
    {
        var ours = Results("indiko", Here, ("a", 90));
        var baseline = Results("baseline", Here, ("a", 100), ("b", 100));

        var report = Gate.Compare(ours, baseline);

        Assert.Equal(Verdict.Pending, report.Comparisons.Single(c => c.Id == "b").Verdict);
        Assert.True(report.Passed());
        Assert.False(report.Passed(requireComplete: true));
    }

    [Fact]
    public void ResultsFromDifferentMachinesAreNeverCompared()
    {
        var elsewhere = Here with { Cpu = "Other CPU" };
        var ours = Results("indiko", Here, ("a", 50));
        var baseline = Results("baseline", elsewhere, ("a", 100));

        var report = Gate.Compare(ours, baseline);

        Assert.False(report.SameMachine);
        Assert.False(report.Passed());
        Assert.Contains("different machine", report.ToMarkdown(), StringComparison.Ordinal);
    }

    [Fact]
    public void APartialRunReplacesOnlyTheScenariosItMeasured()
    {
        var full = Results("indiko", Here, ("a", 100), ("b", 100));
        var partial = Results("indiko", Here, ("b", 80));

        var merged = full.MergedWith(partial);

        Assert.Equal(100, merged.Results.Single(r => r.Id == "a").MedianNs);
        Assert.Equal(80, merged.Results.Single(r => r.Id == "b").MedianNs);
    }
}
