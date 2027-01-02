using SqlQueryOptimiser.Core;
using SqlQueryOptimiser.Core.Analysis;

namespace SqlQueryOptimiser.ViewModels;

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
