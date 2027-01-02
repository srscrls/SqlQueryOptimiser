namespace SqlQueryOptimiser.Core.Analysis;

public sealed record ColumnMetadata(string Name, string SqlType, bool IsNullable)
{
    public bool IsComputed { get; init; }
    public bool VariableLength => MaxBytes == -1 || SqlType.Split('(')[0] is "varchar" or "nvarchar" or "varbinary" or "sql_variant";
    public double? AverageBytes { get; init; }
    public int? MaxBytes { get; init; }
}
