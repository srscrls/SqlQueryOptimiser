using SqlQueryOptimiser.Core.Analysis;

namespace SqlQueryOptimiser.Core;

public sealed record DependencyReport(DependencyAnalysis? Analysis, IReadOnlyList<Diagnostic> Diagnostics)
{
    public CardinalityAnalysis Cardinality { get; init; } = CardinalityAnalysis.Empty;
    public RelationshipReport Relationships { get; init; } = RelationshipReport.Empty;
    public IReadOnlyList<IndexRecommendation>? Recommendations { get; init; }
}
