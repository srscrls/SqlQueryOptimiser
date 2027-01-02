namespace SqlQueryOptimiser.Core.Analysis;

public sealed record QueryMeasurement(long Rows, long CpuMilliseconds, long ElapsedMilliseconds,
    IReadOnlyDictionary<string, long> ReadsByTable)
{
    public long LogicalReads => ReadsByTable.Values.Sum();
}
