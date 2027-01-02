namespace SqlQueryOptimiser.Core.Analysis;

public sealed record DependencyAnalysis(
    ExpandedQuery Query,
    IReadOnlyList<ObjectDependency> Dependencies,
    IReadOnlyList<Diagnostic> Diagnostics)
{
    public OrderRequirement? Ordering { get; init; }
    public IReadOnlyList<AccessCondition> Conditions { get; init; } = [];
}
