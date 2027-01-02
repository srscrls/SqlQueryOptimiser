namespace SqlQueryOptimiser.Core.Analysis;

/// <summary>Missing definitions and unknown table sizes are represented by null.</summary>
public sealed record ObjectMetadata(
    ObjectName Name,
    ObjectKind Kind,
    IReadOnlyList<ColumnMetadata> Columns,
    IReadOnlyList<IndexMetadata> Indexes,
    string? DefinitionSql,
    long? ApproximateTableRows)
{
    public IReadOnlyList<ForeignKeyMetadata> ForeignKeys { get; init; } = [];
    public bool HasSecurityPolicy { get; init; }
}
