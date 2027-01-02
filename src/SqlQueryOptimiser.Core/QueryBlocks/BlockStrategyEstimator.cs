namespace SqlQueryOptimiser.Core.Analysis;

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
