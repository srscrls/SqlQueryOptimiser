namespace SqlQueryOptimiser.Core.Analysis;

public sealed record CardinalityAnalysis(
    IReadOnlyList<RowCount> Counts,
    IReadOnlyList<Diagnostic> Diagnostics);
