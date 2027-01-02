namespace SqlQueryOptimiser.Core.Analysis;

/// <summary>Unavailable stages remain null. Diagnostics aggregate all attempted stages.</summary>
public sealed record AnalysisResult(
    DependencyAnalysis? Dependencies,
    CardinalityAnalysis? Cardinality,
    ExecutionPlan? OriginalPlan,
    IReadOnlyList<RewriteCandidate> Candidates,
    IReadOnlyList<Diagnostic> Diagnostics);
