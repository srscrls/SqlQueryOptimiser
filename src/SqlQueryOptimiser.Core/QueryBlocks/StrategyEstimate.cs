namespace SqlQueryOptimiser.Core.Analysis;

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
