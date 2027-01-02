namespace SqlQueryOptimiser.Core.Analysis;

public enum BlockStrategy { Inline, Preserve, Materialise }

public sealed record StrategyEstimate(BlockStrategy Strategy, string Sql, string Explanation,
    double? Reads = null, double? Writes = null, double? SortWork = null, double? MemoryKb = null)
{
    public IMaterialisationPlan? Plan { get; init; }
    public double? Cost => Reads + Writes + SortWork;
    public int? Rank { get; init; }
    public bool Available => Sql.Length > 0;
}

public sealed record BlockWork(double? SourceReads, long? Rows, int? Width, int Uses, bool Grouped)
{
    public double? InlineReads { get; init; }
}

/// <summary>Local page-equivalent model. A sequential read or write costs one unit.
/// Charge one comparison pass per doubling of rows, at 1/16 of a page transfer.</summary>
public static class BlockStrategyEstimator
{
    public static IReadOnlyList<StrategyEstimate> Rank(BlockWork work, IEnumerable<StrategyEstimate> options)
    {
        var estimates = options.Select(Estimate).OrderBy(s => s.Cost ?? double.PositiveInfinity)
            .ThenBy(s => s.Strategy).ToArray();
        return estimates.Select(s => s.Cost == null ? s : s with
        {
            Rank = 1 + estimates.Count(other => other.Cost < s.Cost)
        }).ToArray();

        StrategyEstimate Estimate(StrategyEstimate option)
        {
            if (!option.Available || work.Uses < 1 || work.SourceReads == null)
                return option.Available ? option with { Explanation = option.Explanation + " Source cost unknown." } : option;
            var groupedPages = work.Grouped ? BlockEstimates.Pages(work.Rows, work.Width) : 0;
            var memory = groupedPages * 8d;
            if (option.Plan == null)
                return option with
                {
                    Reads = option.Strategy == BlockStrategy.Inline && work.InlineReads.HasValue
                        ? work.InlineReads : work.SourceReads * work.Uses,
                    Writes = 0, SortWork = 0, MemoryKb = memory
                };

            var stage = option.Plan.Steps.Single();
            if (stage.Pages is not long pages || stage.Rows is not long rows)
                return option with { Explanation = option.Explanation + " Temporary size unknown." };
            var indexed = stage.IndexKeys != "Heap";
            var build = indexed ? (double)pages : 0;
            return option with
            {
                Reads = work.SourceReads + build + (double)pages * work.Uses,
                Writes = pages + build,
                SortWork = build * Math.Log2(Math.Max(1, rows)) / 16,
                MemoryKb = memory.HasValue ? Math.Max(memory.Value, build * 8) : null
            };
        }
    }
}
