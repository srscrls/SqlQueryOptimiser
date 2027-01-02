namespace SqlQueryOptimiser.Core.Analysis;

public interface IQueryComparisonService
{
    Task<QueryComparison> CompareAsync(ServerConnection server, string database, string original,
        string optimised, CancellationToken token);
}
