namespace SqlQueryOptimiser.Core.Analysis;

public sealed record QueryMeasurement(long Rows, long CpuMilliseconds, long ElapsedMilliseconds,
    IReadOnlyDictionary<string, long> ReadsByTable)
{
    public long LogicalReads => ReadsByTable.Values.Sum();
}

public sealed record QueryComparison(QueryMeasurement Original, QueryMeasurement Optimised);

public interface IQueryComparisonService
{
    Task<QueryComparison> CompareAsync(ServerConnection server, string database, string original,
        string optimised, CancellationToken token);
}
