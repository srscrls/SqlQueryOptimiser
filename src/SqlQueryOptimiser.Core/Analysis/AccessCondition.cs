namespace SqlQueryOptimiser.Core.Analysis;

/// <summary>One independent filter or a directed set of join keys, scoped to a table occurrence.</summary>
public sealed record AccessCondition(string Sql, ReferenceId Target, IReadOnlyList<ColumnPredicate> Predicates,
    JoinKind? Join = null, ReferenceId? Source = null, IReadOnlyList<string>? SourceColumns = null)
{
    public LiteralFilter? LiteralFilter { get; init; }
    public IReadOnlyList<IReadOnlyList<ColumnPredicate>> Alternatives { get; init; } = [];
    public IReadOnlyDictionary<string, SeekAssessment> Seeks { get; init; } =
        new Dictionary<string, SeekAssessment>();
}
