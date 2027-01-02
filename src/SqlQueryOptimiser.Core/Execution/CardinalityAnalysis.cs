namespace SqlQueryOptimiser.Core.Analysis;

public sealed record CardinalityAnalysis(
    IReadOnlyList<RowCount> Counts,
    IReadOnlyList<Diagnostic> Diagnostics)
{
    public static CardinalityAnalysis Empty { get; } = new([], []);
    public IReadOnlyList<CardinalityStage> Stages { get; init; } = [];
}
