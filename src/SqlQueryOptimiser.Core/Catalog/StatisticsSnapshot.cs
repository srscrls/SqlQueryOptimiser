namespace SqlQueryOptimiser.Core.Analysis;

public sealed record StatisticsSnapshot(DateTime? Updated, long? Rows, long? Sampled, long? Modifications)
{
    public double? SamplePercent => Rows > 0 ? 100d * Sampled / Rows : null;
}
