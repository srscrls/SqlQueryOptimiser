namespace SqlQueryOptimiser.Core.Analysis;

public enum BlockStrategy { Inline, Preserve, Heap, Clustered, Nonclustered }

public sealed record StrategyEstimate(BlockStrategy Strategy, string Sql, string Explanation,
    double? Reads = null, double? Writes = null, double? SortWork = null, double? MemoryKb = null)
{
    public IMaterialisationPlan? Plan { get; init; }
    public double TempKb { get; init; }
    public double? EstimatedCpuMs { get; init; }
    public bool CopiedFilter { get; init; }
    public double? CpuWork { get; init; }
    public double? Cost => Reads + Writes + SortWork + CpuWork;
    public int? Rank { get; init; }
    public bool Available => Sql.Length > 0;
}

// Compatibility helpers for callers without a measured profile.
public static class OperatorCost
{
    public static double Access(double rows, int predicates, bool seek) => CpuProfile.Default.Access(rows, predicates, seek);
    public static double Aggregate(double rows, bool ordered) => CpuProfile.Default.Aggregate(rows, ordered);
    public static double Hash(double build, double probe) => CpuProfile.Default.Hash(build, probe);
    public static double Loop(double probes, double matches) => CpuProfile.Default.Loop(probes, matches);
    public static double Insert(double rows, bool index) => CpuProfile.Default.Insert(rows, index);
    public static double Sort(double rows) => CpuProfile.Default.Sort(rows);
}

public static class BlockStrategyEstimator
{
    public static IReadOnlyList<StrategyEstimate> Rank(IEnumerable<StrategyEstimate> options)
    {
        var estimates = options.OrderBy(s => s.Cost ?? double.PositiveInfinity).ThenBy(s => s.Strategy).ToArray();
        return estimates.Select(s => s with
        {
            Rank = s.Cost == null ? null : 1 + estimates.Count(other => other.Cost < s.Cost)
        }).ToArray();
    }
}
