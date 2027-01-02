namespace SqlQueryOptimiser.Core.Analysis;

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
