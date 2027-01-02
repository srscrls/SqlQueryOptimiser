namespace SqlQueryOptimiser.Core.Analysis;

public interface IMaterialisationComparison
{
    Task<QueryComparison> CompareMaterialisedAsync(ServerConnection server, string database,
        string original, IMaterialisationPlan plan, CancellationToken token);
}
