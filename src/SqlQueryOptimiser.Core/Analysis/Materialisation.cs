namespace SqlQueryOptimiser.Core.Analysis;

public sealed record TempTableStep(string Table, string Source, int Uses, long? Rows, long? Pages,
    string IndexKeys, string Reason);

public interface IMaterialisationPlan
{
    string Sql { get; }
    IReadOnlyList<TempTableStep> Steps { get; }
}

public interface IMaterialisationPlanner
{
    BlockReport Plan(ExpandedQuery query, BlockReport report);
}

public interface IMaterialisationComparison
{
    Task<QueryComparison> CompareMaterialisedAsync(ServerConnection server, string database,
        string original, IMaterialisationPlan plan, CancellationToken token);
}
