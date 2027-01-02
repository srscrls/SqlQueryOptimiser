using SqlQueryOptimiser.Core;
using SqlQueryOptimiser.Core.Analysis;

namespace SqlQueryOptimiser.ViewModels;

public sealed record IndexRow(string Name, string Type, string Keys, string Included,
    string Covering, string Missing, string Status, string Seek, string SeekReason,
    long? ApproximateRows, long? UsedBytes, bool IsUnique = false, long? LeafPages = null,
    int? IntermediateLevels = null, int? Depth = null)
{
    internal int Rank => (Assessment?.Potential, Covering) switch
    {
        (SeekPotential.Yes or SeekPotential.Conditional, "Yes") => 0,
        (SeekPotential.Yes or SeekPotential.Conditional, "No") => 1,
        (SeekPotential.No, "Yes") => 2,
        (SeekPotential.No, "No") => 3,
        _ => 4
    };

    public string State { get; init; } = "—";
    public IReadOnlyList<IndexRow> Branches { get; init; } = [];
    public bool IsGroup => Branches.Count > 0;
    public bool IsBranch { get; init; }
    public string DisplayIndex => IsGroup ? $"{Branches.Count} indexes" : IsBranch ? $"    ↳  {Name}" : Name;
    public string DisplayState => Status is "Disabled" or "Filtered" ? Status : State;
    public StatisticsContext? Statistics { get; init; }
    public string? FilterPredicate { get; init; }
    public string? FilterDisplay => FilterPredicate == null ? null : $"{Status} · {FilterPredicate}";
    public double? EstimatedPages { get; init; }
    public double? ProbeRows { get; init; }
    public Func<TippingPointViewModel>? OpenEstimate { get; init; }
    public bool CanEstimate => OpenEstimate != null;
    internal SeekAssessment? Assessment { get; init; }

    internal IndexRow ForColumn(RequiredColumn column)
    {
        if (!column.Uses.Contains(ColumnUse.Filter) && !column.Uses.Contains(ColumnUse.Join))
            return this with { Seek = "N/A", SeekReason = "No filter or join on this column." };

        var potential = Assessment?.ForColumn(column.Name) ?? SeekPotential.Unknown;
        var reason = potential == SeekPotential.No && Assessment?.Potential is SeekPotential.Yes or SeekPotential.Conditional
            ? $"{column.Name} is outside the seek prefix. {SeekReason}" : SeekReason;
        return this with { Seek = potential.ToString(), SeekReason = reason };
    }

    public long? ExpectedRows => Seek == "Yes" ? Assessment?.EstimatedRows : null;
    public long? RowsRead => Seek == "Yes" ? ExpectedRows ?? ApproximateRows : null;
    public string? RowsReadDisplay => RowsRead is long rows
        ? ExpectedRows == null ? $"{rows:N0} (fallback)" : $"{rows:N0}"
        : null;
    public string? EstimateSource => Seek != "Yes" ? null
        : ApproximateRows == 0 ? "Empty index according to approximate counts."
        : ExpectedRows == null ? "No point estimate. Rows read uses the approximate full index count."
        : Assessment?.UniquePoint == true ? "Full unique key equality. At most one matching row."
        : Assessment?.EstimateDetail;

    public string Size => UsedBytes switch
    {
        null => "—",
        0 => "0 B",
        < (1L << 20) => $"{UsedBytes / 1024d:N0} KiB",
        < (1L << 30) => $"{UsedBytes / (double)(1L << 20):N2} MiB",
        < (1L << 40) => $"{UsedBytes / (double)(1L << 30):N2} GiB",
        _ => $"{UsedBytes / (double)(1L << 40):N2} TiB"
    };
}

public sealed record ColumnRow(string Table, string Alias, int Reference, string Name, string DataType,
    IReadOnlySet<ColumnUse> Uses, bool Indexed, IReadOnlyList<IndexRow> Indexes)
{
    public bool Project => Uses.Contains(ColumnUse.Projection);
    public bool Filter => Uses.Contains(ColumnUse.Filter);
    public bool Join => Uses.Contains(ColumnUse.Join);
    public bool Group => Uses.Contains(ColumnUse.Grouping);
    public bool Order => Uses.Contains(ColumnUse.Ordering);
    public bool Argument => Uses.Contains(ColumnUse.FunctionArgument);
    public string Seek => !Filter && !Join ? "N/A"
        : Indexes.Any(i => i.Seek == "Yes") ? "Yes"
        : Indexes.Any(i => i.Seek == "Conditional") ? "Conditional"
        : Indexes.Any(i => i.Seek == "Unknown") ? "Unknown" : "No";
    public string Label => $"{Table} {Alias}  ·  #{Reference}  ·  {Name}";
}

internal static class AnalysisRows
{
    public static IEnumerable<ColumnRow> Create(DependencyReport report)
    {
        if (report.Analysis is not { } analysis) yield break;
        var references = analysis.Query.References.ToDictionary(r => r.Id);
        var uncertain = report.Diagnostics.Any(d => d.Severity != DiagnosticSeverity.Information);
        foreach (var dependency in analysis.Dependencies)
        {
            var id = dependency.Reference;
            var table = analysis.Query.ResolvedObjects[id];
            var name = string.Join(".", new[] { table.Name.Schema, table.Name.Name }.OfType<string>());
            var alias = references[id].Alias ?? "";
            var indexes = table.Indexes.Select(index => Describe(table, index, dependency, uncertain)).ToArray();
            if (dependency.Columns.Count == 0)
                yield return new(name, alias, id.Value, "(no column identified)", "—", new HashSet<ColumnUse>(), false, indexes);

            foreach (var column in dependency.Columns)
            {
                var type = table.Columns.First(c => c.Name == column.Name).SqlType;
                var indexed = table.Indexes.Any(i => !i.IsDisabled &&
                    (i.OrderedKeys.Any(k => k.Column == column.Name) || i.IncludedColumns.Contains(column.Name)));
                yield return new(name, alias, id.Value, column.Name, type, column.Uses, indexed,
                    indexes.Select(i => i.ForColumn(column)).ToArray());
            }
        }
    }

    internal static IndexRow Describe(ObjectMetadata table, IndexMetadata index, ObjectDependency dependency, bool uncertain)
    {
        var supported = index.TypeDescription is "CLUSTERED" or "NONCLUSTERED";
        var state = index.IsDisabled ? "Disabled" : index.FilterPredicate != null ? (index.Eligible ? "Literal match" : "Filtered out") : "Enabled";
        var covering = uncertain || dependency.Columns.Count == 0 || !supported || !index.Eligible
            ? "Not assessed" : dependency.CandidateIndexes.Contains(index.Name) ? "Yes" : "No";
        var missing = supported && !uncertain
            ? CoveringIndexes.Missing(table, index, dependency.Columns, StringComparer.OrdinalIgnoreCase) : [];
        var assessment = uncertain
            ? new SeekAssessment(SeekPotential.Unknown, "Column binding or expansion is incomplete.")
            : dependency.Seeks.GetValueOrDefault(index.Name);
        var clustered = table.Indexes.FirstOrDefault(i => i.TypeDescription == "CLUSTERED" && !i.IsDisabled);
        var included = index.IncludedColumns.ToList();
        if (index.TypeDescription == "NONCLUSTERED")
        {
            var explicitColumns = index.OrderedKeys.Select(k => k.Column).Concat(included).ToHashSet();
            foreach (var key in clustered?.OrderedKeys ?? [])
                if (explicitColumns.Add(key.Column)) included.Add($"{key.Column} (implicit)");
        }
        return new(index.Name, index.TypeDescription,
            string.Join(", ", index.OrderedKeys.Select(k => k.Column + (k.Descending ? " DESC" : ""))),
            string.Join(", ", included), covering, string.Join(", ", missing), state,
            assessment?.Potential.ToString() ?? "Unknown", assessment?.Reason ?? "No predicate analysis available.",
            index.ApproximateRows, index.UsedBytes, index.IsUnique, index.LeafPages, index.IntermediateLevels, index.Depth)
        {
            FilterPredicate = index.FilterPredicate,
            Statistics = new(table, index, assessment, Lookup: covering == "No"),
            Assessment = assessment,
            OpenEstimate = covering == "No" && clustered != null && index.TypeDescription == "NONCLUSTERED"
                && assessment?.Potential is SeekPotential.Yes or SeekPotential.Conditional
                ? () => new TippingPointViewModel(index, clustered, assessment.PointRows) : null,
            State = AccessState(assessment, covering, clustered != null)
        };
    }

    private static string AccessState(SeekAssessment? assessment, string covering, bool clustered)
    {
        if (covering == "Not assessed" || assessment == null || assessment.Potential == SeekPotential.Unknown)
            return "—";

        var operation = assessment.Potential == SeekPotential.No ? "Scan" : "Seek";
        var lookup = covering == "Yes" ? "" : clustered ? " + Key lookup" : " + RID lookup";
        var qualifier = assessment.Potential == SeekPotential.Conditional ? " (conditional)" : "";
        return operation + lookup + qualifier;
    }
}
