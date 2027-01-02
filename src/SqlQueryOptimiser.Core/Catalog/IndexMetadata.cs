namespace SqlQueryOptimiser.Core.Analysis;

public sealed record IndexMetadata(
    string Name,
    string TypeDescription,
    bool IsUnique,
    IReadOnlyList<IndexKey> OrderedKeys,
    IReadOnlyList<string> IncludedColumns,
    string? FilterPredicate,
    bool IsDisabled,
    long? ApproximateRows = null,
    long? UsedBytes = null,
    long? LeafPages = null,
    int? Depth = null,
    double? AverageRowsPerLeadingValue = null)
{
    public IReadOnlyList<LiteralFilter> MatchedFilter { get; init; } = [];
    public bool FilterRowsUnknown { get; init; }
    public bool Eligible => !IsDisabled && (FilterPredicate == null || MatchedFilter.Count > 0);
    public IndexCompression Compression { get; init; }
    public CompressionSample? CompressionSample { get; init; }
    public double? LeafUtilisation { get; init; }
    public StatisticsSnapshot? Statistics { get; init; }
    public IReadOnlyList<HistogramStep> Histogram { get; init; } = [];
    public int? IntermediateLevels => Depth is > 0 ? Math.Max(Depth.Value - 2, 0) : null;
}
