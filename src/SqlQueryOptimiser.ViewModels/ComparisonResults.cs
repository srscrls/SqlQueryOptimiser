using SqlQueryOptimiser.Core.Analysis;

namespace SqlQueryOptimiser.ViewModels;

public sealed record MetricRow(string Metric, long Original, long Optimised)
{
    public long Difference => Optimised - Original;
    public double? Change => Original == 0 ? null : (double)Difference / Original;
}

public sealed record ReadComparison(string Table, long Original, long Optimised, double? Estimated)
{
    public double? Error => Optimised - Estimated;
    public double? RelativeError => Estimated > 0 ? Error / Estimated : null;
}

public sealed class ComparisonResults
{
    public IReadOnlyList<MetricRow> Metrics { get; }
    public IReadOnlyList<ReadComparison> Reads { get; }
    public string Message { get; }

    public ComparisonResults(QueryComparison result, IReadOnlyDictionary<string, double> estimates, double? wholeQueryReads = null)
    {
        var (original, optimised) = result;
        Metrics =
        [
            new("Logical reads", original.LogicalReads, optimised.LogicalReads),
            new("CPU time (ms)", original.CpuMilliseconds, optimised.CpuMilliseconds),
            new("Elapsed time (ms)", original.ElapsedMilliseconds, optimised.ElapsedMilliseconds),
            new("Rows returned", original.Rows, optimised.Rows)
        ];
        Message = original.Rows == optimised.Rows
            ? "Row counts match. Result values were not compared."
            : "Warning — row counts differ. Check the queries and any concurrent data changes.";
        var names = estimates.Keys.Concat(original.ReadsByTable.Keys).Concat(optimised.ReadsByTable.Keys)
            .Distinct(StringComparer.Ordinal);
        Reads = [
            new("Total", original.LogicalReads, optimised.LogicalReads, wholeQueryReads ?? (estimates.Count == 0 ? null : estimates.Values.Sum())),
            .. names.Select(name => new ReadComparison(name, original.ReadsByTable.GetValueOrDefault(name),
                optimised.ReadsByTable.GetValueOrDefault(name), estimates.TryGetValue(name, out var pages) ? pages : null))
        ];
    }

    // STATISTICS IO identifies tables by unqualified name, including repeated self-join inputs.
    public static IReadOnlyDictionary<string, double> Estimates(ExpandedQuery query, JoinPlan plan) =>
        plan.Steps.GroupBy(s => query.ResolvedObjects[s.Reference].Name.Name, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Sum(s => s.Pages), StringComparer.Ordinal);
}
