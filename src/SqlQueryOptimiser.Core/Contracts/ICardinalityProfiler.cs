namespace SqlQueryOptimiser.Core.Analysis;

/// <summary>
/// Never execute user SQL. Only issue read-only probes for fully resolved dependencies
/// when every underlying table passes the policy. Report skipped probes as diagnostics.
/// </summary>
public interface ICardinalityProfiler
{
    Task<CardinalityAnalysis> ProfileAsync(
        DependencyAnalysis dependencies,
        ProfilingPolicy policy,
        CancellationToken cancellationToken = default);
}
