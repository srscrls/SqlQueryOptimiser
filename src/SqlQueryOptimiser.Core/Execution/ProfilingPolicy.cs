namespace SqlQueryOptimiser.Core.Analysis;

/// <summary>Live profiling is opt-in. The limit applies to each underlying table before filtering.</summary>
public sealed record ProfilingPolicy
{
    public static ProfilingPolicy EstimatesOnly { get; } = new();

    public long? MaxRowsPerTable { get; }

    private ProfilingPolicy() { }

    public static ProfilingPolicy AllowLiveCounts(long maxRowsPerTable)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxRowsPerTable);
        return new ProfilingPolicy(maxRowsPerTable);
    }

    private ProfilingPolicy(long limit) => MaxRowsPerTable = limit;

    // Call with a verified size, never a catalog estimate.
    public bool AllowsTable(long? verifiedRows) =>
        MaxRowsPerTable is long limit && verifiedRows is >= 0 && verifiedRows <= limit;
}
