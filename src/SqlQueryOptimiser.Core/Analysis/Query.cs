namespace SqlQueryOptimiser.Core.Analysis;

/// <summary>Unique per occurrence within an analysis, including self-joins and nested scopes.</summary>
public readonly record struct ReferenceId(int Value);

public sealed record ObjectReference(
    ReferenceId Id,
    ObjectName Name,
    string? Alias,
    ReferenceId? ExpandedFrom = null);

public sealed record ParsedQuery(string Sql, IReadOnlyList<ObjectReference> References);

public enum DiagnosticSeverity { Information, Warning, Error }

public sealed record Diagnostic(
    DiagnosticSeverity Severity, string Message, ReferenceId? Reference = null);

/// <summary>Query is null when parsing failed.</summary>
public sealed record ParseResult(ParsedQuery? Query, IReadOnlyList<Diagnostic> Diagnostics);

public sealed record ViewJoinDecision(string View, string Alias, string Join, string Decision, string Reason);

public sealed record ExpandedQuery(
    ParsedQuery Original,
    string ExpandedSql,
    IReadOnlyList<ObjectReference> References,
    IReadOnlyDictionary<ReferenceId, ObjectMetadata> ResolvedObjects,
    IReadOnlyList<Diagnostic> Diagnostics)
{
    public IReadOnlyList<ViewJoinDecision> ViewJoins { get; init; } = [];
    public CpuProfile Cpu { get; init; } = CpuProfile.Default;
    public BlockReport Blocks { get; init; } = BlockReport.Empty;
    public QueryParameters Parameters { get; init; } = QueryParameters.Empty;
    public string? BindingSql { get; init; }

    /// <summary>Base table occurrences, preserving aliases and paths for self-joins.</summary>
    public IEnumerable<ObjectReference> UnderlyingTables => References.Where(reference =>
        ResolvedObjects.TryGetValue(reference.Id, out var metadata) && metadata.Kind == ObjectKind.Table);
}

public enum ColumnUse { Projection, Filter, Join, Grouping, Ordering, FunctionArgument }

public sealed record RequiredColumn(string Name, IReadOnlySet<ColumnUse> Uses);

/// <summary>Candidate indexes are existing indexes on the resolved object, not guaranteed plan choices.</summary>
public sealed record ObjectDependency(
    ReferenceId Reference,
    IReadOnlyList<RequiredColumn> Columns,
    IReadOnlyList<string> CandidateIndexes)
{
    public IReadOnlyDictionary<string, SeekAssessment> Seeks { get; init; } =
        new Dictionary<string, SeekAssessment>();
}

public sealed record DependencyAnalysis(
    ExpandedQuery Query,
    IReadOnlyList<ObjectDependency> Dependencies,
    IReadOnlyList<Diagnostic> Diagnostics)
{
    public IReadOnlyList<AccessCondition> Conditions { get; init; } = [];
}

public enum JoinKind { Inner, Left, Right }

/// <summary>One independent filter or a directed set of join keys, scoped to a table occurrence.</summary>
public sealed record AccessCondition(string Sql, ReferenceId Target, IReadOnlyList<ColumnPredicate> Predicates,
    JoinKind? Join = null, ReferenceId? Source = null, IReadOnlyList<string>? SourceColumns = null)
{
    public LiteralFilter? LiteralFilter { get; init; }
    public IReadOnlyList<IReadOnlyList<ColumnPredicate>> Alternatives { get; init; } = [];
    public IReadOnlyDictionary<string, SeekAssessment> Seeks { get; init; } =
        new Dictionary<string, SeekAssessment>();
}
