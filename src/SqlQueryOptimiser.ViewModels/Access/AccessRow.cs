using System.ComponentModel;
using SqlQueryOptimiser.Core;
using SqlQueryOptimiser.Core.Analysis;

namespace SqlQueryOptimiser.ViewModels;

public sealed record AccessRow(string Table, string Columns, string Sql, string Predicate,
    string? Source, string? Join, long? EstimatedRows, long? TableRows, IReadOnlyList<IndexRow> Indexes)
{
    public double? RowsPerSource { get; init; }
    public double? Fraction => TableRows is > 0 ? EstimatedRows / (double)TableRows.Value : null;
    public string Target => $"{Table} · {Columns}";
    public string Seek => Indexes.Any(i => i.Seek == "Yes") ? "Yes"
        : Indexes.Any(i => i.Seek == "Conditional") ? "Conditional"
        : Indexes.Any(i => i.Seek == "Unknown") ? "Unknown" : "No";
}
