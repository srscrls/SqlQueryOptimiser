namespace SqlQueryOptimiser.Core.Analysis;

/// <summary>Unquoted identifier parts. Preserve case and resolve names using database collation.</summary>
public sealed record ObjectName(string Name, string? Schema = null, string? Database = null, string? Server = null);

public enum ObjectKind
{
    Table, View, ScalarFunction, InlineTableValuedFunction, MultiStatementTableValuedFunction
}

public sealed record ColumnMetadata(string Name, string SqlType, bool IsNullable)
{
    public bool IsComputed { get; init; }
    public bool VariableLength => MaxBytes == -1 || SqlType.Split('(')[0] is "varchar" or "nvarchar" or "varbinary" or "sql_variant";
    public double? AverageBytes { get; init; }
    public int? MaxBytes { get; init; }
}

public sealed record StatisticsSnapshot(DateTime? Updated, long? Rows, long? Sampled, long? Modifications)
{
    public double? SamplePercent => Rows > 0 ? 100d * Sampled / Rows : null;
}

public sealed record IndexKey(string Column, bool Descending = false);

public enum IndexCompression { None, Row, Page, Mixed }

/// <summary>Mean occupied bytes per sample record, excluding its slot.</summary>
public sealed record CompressionSample(long Rows, double LeafBytes, double? BranchBytes);

public interface IFilteredIndexSampler
{
    Task<long?> CountAsync(ObjectMetadata table, IReadOnlyList<LiteralFilter> terms, CancellationToken token);
}

public interface IIndexCompressionSampler
{
    Task<CompressionSample?> MeasureAsync(ObjectMetadata table, IndexMetadata index, CancellationToken token);
}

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

public sealed record ForeignKeyPair(string Column, string ReferencedColumn);
public sealed record ForeignKeyMetadata(string Name, ObjectName Target, IReadOnlyList<ForeignKeyPair> Columns,
    bool Trusted, bool Disabled);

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
