namespace SqlQueryOptimiser.Core;

public sealed record BenchmarkResult(int Pages, double ScanMilliseconds, double SeekMilliseconds)
{
    public static IReadOnlyList<int> Sizes { get; } = Array.AsReadOnly<int>([100, 1_000, 10_000, 100_000, 1_000_000]);
    public double? Factor => ScanMilliseconds > 0 ? SeekMilliseconds / ScanMilliseconds : null;
}
