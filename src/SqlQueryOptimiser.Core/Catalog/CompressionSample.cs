namespace SqlQueryOptimiser.Core.Analysis;

/// <summary>Mean occupied bytes per sample record, excluding its slot.</summary>
public sealed record CompressionSample(long Rows, double LeafBytes, double? BranchBytes);
