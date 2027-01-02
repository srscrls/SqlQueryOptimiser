namespace SqlQueryOptimiser.Core.Analysis;

public enum BlockStrategy { Inline, Preserve, Heap, Clustered, Nonclustered }

public sealed record StrategyEstimate(BlockStrategy Strategy, string Sql, string Explanation,
    double? Reads = null, double? Writes = null, double? SortWork = null, double? MemoryKb = null)
{
    public IMaterialisationPlan? Plan { get; init; }
    public double? CpuWork { get; init; }
    public double? Cost => Reads + Writes + SortWork + CpuWork;
    public int? Rank { get; init; }
    public bool Available => Sql.Length > 0;
}

// Relative page equivalents, not milliseconds. Keep row weights independent of storage I/O.
public static class OperatorCost
{
    public static double Access(double rows, int predicates, bool seek) =>
        rows * ((seek ? 1.5 : 1) + predicates * 0.5) / 1024;
    public static double Aggregate(double rows, bool ordered) => rows * (ordered ? 1 : 2.5) / 1024;
    public static double Hash(double build, double probe) => (build * 3 + probe * 1.5) / 1024;
    public static double Loop(double probes, double matches) => (probes * 4 + matches) / 1024;
    public static double Insert(double rows, bool index) => rows * (index ? 5 : 3) / 1024;
    public static double Sort(double rows) => rows * Math.Log2(Math.Max(1, rows)) / 2048;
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
