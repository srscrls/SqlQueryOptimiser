namespace SqlQueryOptimiser.Core.Analysis;

public sealed record BlockReport(IReadOnlyList<QueryBlock> Blocks, string? RewrittenSql,
    IReadOnlyList<string> Transformations, bool HasBoundaries)
{
    public JoinPlan? AggregatePlan { get; init; }
    public CombinationSearch Search { get; init; } = CombinationSearch.Empty;
    public IMaterialisationPlan? Materialisation { get; init; }
    public string MaterialisationMessage { get; init; } = "No intermediate query block to materialise.";
    public static BlockReport Empty { get; } = new([], null, [], false);
}
