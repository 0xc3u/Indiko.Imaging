using System.Globalization;
using System.Text;

namespace Indiko.Imaging.Benchmarks;

/// <summary>How one scenario compares with the baseline.</summary>
public enum Verdict
{
    /// <summary>Faster than the baseline by more than the tolerance.</summary>
    Faster,

    /// <summary>Within the tolerance either way.</summary>
    Par,

    /// <summary>Slower than the baseline by more than the tolerance. Fails the gate.</summary>
    Slower,

    /// <summary>The baseline has it, we do not yet.</summary>
    Pending,

    /// <summary>We have it, the baseline does not. Nothing to compare against.</summary>
    Unmatched,
}

/// <summary>One row of the gate report. Ratio is ours divided by baseline: below 1 is faster.</summary>
public sealed record Comparison(string Id, double? OursNs, double? BaselineNs, double? Ratio, Verdict Verdict);

/// <summary>The outcome of comparing a result file with the baseline.</summary>
public sealed record GateReport(
    bool SameMachine,
    string OursMachine,
    string BaselineMachine,
    double Tolerance,
    IReadOnlyList<Comparison> Comparisons)
{
    /// <summary>Scenarios slower than the baseline.</summary>
    public IEnumerable<Comparison> Regressions => Comparisons.Where(c => c.Verdict == Verdict.Slower);

    /// <summary>Scenarios the baseline measures and we cannot run yet.</summary>
    public IEnumerable<Comparison> PendingScenarios => Comparisons.Where(c => c.Verdict == Verdict.Pending);

    /// <summary>
    /// Whether the gate passes: same machine and nothing slower. With <paramref name="requireComplete"/>,
    /// pending scenarios fail it too -- the check for a milestone that claims parity.
    /// </summary>
    public bool Passed(bool requireComplete = false) =>
        SameMachine && !Regressions.Any() && (!requireComplete || !PendingScenarios.Any());

    /// <summary>A Markdown table of every comparison, slowest ratio first.</summary>
    public string ToMarkdown()
    {
        var sb = new StringBuilder();
        sb.AppendLine(CultureInfo.InvariantCulture, $"Machine: {OursMachine}");
        if (!SameMachine)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"**Baseline was measured on a different machine:** {BaselineMachine}. No ratio is meaningful.");
            return sb.ToString();
        }

        sb.AppendLine(CultureInfo.InvariantCulture, $"Tolerance: ±{Tolerance:P0} on the median.");
        sb.AppendLine();
        sb.AppendLine("| Scenario | Ours | Baseline | Ratio | Verdict |");
        sb.AppendLine("|---|---:|---:|---:|---|");
        foreach (var c in Comparisons.OrderByDescending(c => c.Ratio ?? double.MinValue).ThenBy(c => c.Id, StringComparer.Ordinal))
        {
            sb.AppendLine(CultureInfo.InvariantCulture,
                $"| {c.Id} | {FormatTime(c.OursNs)} | {FormatTime(c.BaselineNs)} | {(c.Ratio is { } r ? r.ToString("0.00", CultureInfo.InvariantCulture) + "×" : "–")} | {c.Verdict} |");
        }

        var counts = Comparisons.GroupBy(c => c.Verdict).OrderBy(g => g.Key).Select(g => $"{g.Key}: {g.Count()}");
        sb.AppendLine();
        sb.AppendLine(string.Join(", ", counts));
        return sb.ToString();
    }

    /// <summary>A duration in the most readable unit.</summary>
    public static string FormatTime(double? ns) => ns switch
    {
        null => "–",
        < 1_000 => $"{ns.Value.ToString("0", CultureInfo.InvariantCulture)} ns",
        < 1_000_000 => $"{(ns.Value / 1_000).ToString("0.0", CultureInfo.InvariantCulture)} µs",
        < 1_000_000_000 => $"{(ns.Value / 1_000_000).ToString("0.00", CultureInfo.InvariantCulture)} ms",
        _ => $"{(ns.Value / 1_000_000_000).ToString("0.00", CultureInfo.InvariantCulture)} s",
    };
}

/// <summary>Compares our result file with the baseline's.</summary>
public static class Gate
{
    /// <summary>The default tolerance: two percent on the median.</summary>
    public const double DefaultTolerance = 0.02;

    /// <summary>Compare every scenario either file measured.</summary>
    public static GateReport Compare(ResultFile ours, ResultFile baseline, double tolerance = DefaultTolerance)
    {
        ArgumentNullException.ThrowIfNull(ours);
        ArgumentNullException.ThrowIfNull(baseline);
        ArgumentOutOfRangeException.ThrowIfNegative(tolerance);

        var sameMachine = ours.Machine.Fingerprint == baseline.Machine.Fingerprint;
        var oursById = ours.Results.ToDictionary(r => r.Id, StringComparer.Ordinal);
        var baseById = baseline.Results.ToDictionary(r => r.Id, StringComparer.Ordinal);

        var comparisons = oursById.Keys.Union(baseById.Keys, StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .Select(id =>
            {
                var o = oursById.GetValueOrDefault(id);
                var b = baseById.GetValueOrDefault(id);
                if (o is null)
                {
                    return new Comparison(id, null, b!.MedianNs, null, Verdict.Pending);
                }

                if (b is null)
                {
                    return new Comparison(id, o.MedianNs, null, null, Verdict.Unmatched);
                }

                var ratio = o.MedianNs / b.MedianNs;
                var verdict = ratio > 1 + tolerance ? Verdict.Slower
                    : ratio < 1 - tolerance ? Verdict.Faster
                    : Verdict.Par;
                return new Comparison(id, o.MedianNs, b.MedianNs, ratio, verdict);
            })
            .ToArray();

        return new GateReport(sameMachine, ours.Machine.Fingerprint, baseline.Machine.Fingerprint, tolerance, comparisons);
    }
}
