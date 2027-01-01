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

public sealed class AccessTabViewModel : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    public IReadOnlyList<AccessRow> Rows { get; private set; } = [];
    public AccessRow? Selected
    {
        get;
        set
        {
            if (ReferenceEquals(field, value)) return;
            field = value;
            PropertyChanged?.Invoke(this, new(nameof(Selected)));
            Refresh();
        }
    }
    public bool ShowScanLookups
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            PropertyChanged?.Invoke(this, new(nameof(ShowScanLookups)));
            Refresh();
        }
    }
    public IReadOnlyList<IndexRow> Indexes { get; private set; } = [];
    public string ToggleLabel => $"Show scan + lookup ({Selected?.Indexes.Count(i => i.Rank == 3) ?? 0})";
    public string Title => Selected == null ? "No condition selected" : $"Indexes · {Selected.Target}";

    private void Refresh()
    {
        Indexes = Selected?.Indexes.Where(i => ShowScanLookups || i.Rank != 3).ToArray() ?? [];
        PropertyChanged?.Invoke(this, new(nameof(Indexes)));
        PropertyChanged?.Invoke(this, new(nameof(ToggleLabel)));
        PropertyChanged?.Invoke(this, new(nameof(Title)));
    }

    public void Load(DependencyReport? report, bool joins)
    {
        var rows = Create(report, joins);
        Rows = joins ? rows.ToArray() : rows.OrderBy(r => r.EstimatedRows == null).ThenBy(r => r.EstimatedRows).ToArray();
        PropertyChanged?.Invoke(this, new(nameof(Rows)));
        Selected = Rows.FirstOrDefault();
    }

    private static IEnumerable<AccessRow> Create(DependencyReport? report, bool joins)
    {
        if (report?.Analysis is not { } analysis) yield break;
        var uncertain = report.Diagnostics.Any(d => d.Severity != DiagnosticSeverity.Information);
        var query = analysis.Query;
        var dependencies = analysis.Dependencies.ToDictionary(d => d.Reference);
        var labels = query.UnderlyingTables.ToDictionary(r => r.Id, r =>
        {
            var name = query.ResolvedObjects[r.Id].Name;
            var table = name.Schema == null ? name.Name : $"{name.Schema}.{name.Name}";
            return $"{table} {r.Alias}".TrimEnd() + $" · #{r.Id.Value}";
        });
        foreach (var item in analysis.Conditions.Where(c => (c.Join != null) == joins))
        {
            var table = query.ResolvedObjects[item.Target];
            var dependency = dependencies[item.Target] with { Seeks = item.Seeks };
            var indexes = table.Indexes.Where(i => !i.IsDisabled)
                .Select(i => AnalysisRows.Describe(table, i, dependency, uncertain) with
                {
                    ProbeRows = joins && !uncertain ? JoinEstimator.RowsRead(i, item) : null
                })
                .OrderBy(i => i.Rank).ThenBy(i => i.LeafPages ?? long.MaxValue)
                .ThenBy(i => i.UsedBytes ?? long.MaxValue).ThenBy(i => i.Name).ToArray();
            var estimate = indexes.Where(i => i.ExpectedRows != null)
                .OrderByDescending(i => i.Assessment?.UniquePoint).FirstOrDefault()?.ExpectedRows;
            if (!uncertain && item.Alternatives.Count > 0)
            {
                var costs = new IndexUnionEstimator(new FilterCostEstimator(new IndexAnalyser()))
                    .Estimate(table, dependency, [item]);
                estimate = costs.OutputRows;
                var unions = costs.Paths.Where(p => p.Union != null).Select(p =>
                {
                    var row = new CostRow(p);
                    return new IndexRow(p.Index, "Index union", string.Join(", ", item.Predicates.Select(c => c.Column)),
                        "", p.Lookup ? "No" : "Yes", "", "Enabled", "Yes", row.Breakdown, costs.TableRows, null)
                    {
                        State = row.Operation,
                        Assessment = new(SeekPotential.Yes, row.Breakdown) { EstimatedRows = estimate }
                    };
                });
                indexes = unions.Concat(indexes).OrderBy(i => i.Rank).ToArray();
            }
            var source = item.Source is { } id ? $"{labels[id]} · {string.Join(", ", item.SourceColumns!)}" : null;
            yield return new(labels[item.Target], string.Join(", ", item.Predicates.Select(p => p.Column).Distinct()),
                item.Sql, string.Join(", ", item.Predicates.Select(p => p.Detail).Distinct()), source,
                item.Join?.ToString().ToUpperInvariant(), estimate, table.ApproximateTableRows, indexes)
            {
                RowsPerSource = uncertain || !joins ? null : JoinEstimator.RowsPerSource(query, item)
            };
        }
    }
}
