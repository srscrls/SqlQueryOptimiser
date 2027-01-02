namespace SqlQueryOptimiser.Core.Analysis;

public interface IQueryOptimiser
{
    Task<IReadOnlyList<RewriteCandidate>> ProposeAsync(
        DependencyAnalysis dependencies,
        CardinalityAnalysis cardinality,
        ExecutionPlan? originalPlan,
        CancellationToken cancellationToken = default);
}
