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
    public bool ShowAllIndexes
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            PropertyChanged?.Invoke(this, new(nameof(ShowAllIndexes)));
            Refresh();
        }
    }
    public IReadOnlyList<IndexRow> Indexes { get; private set; } = [];
    public string Title => Selected == null ? "No condition selected" : $"Indexes · {Selected.Target}";

    private void Refresh()
    {
        var visible = new List<IndexRow>();
        foreach (var index in Selected?.Indexes ?? [])
        {
            if (!ShowAllIndexes && index.Rank > 2) continue;
            visible.Add(index);
            visible.AddRange(index.Branches);
        }
        Indexes = visible;
        PropertyChanged?.Invoke(this, new(nameof(Indexes)));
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
            var costs = joins || uncertain ? null : new IndexUnionEstimator(new FilterCostEstimator(new IndexAnalyser()))
                .Estimate(table, dependency, [item]);
            var seeks = costs?.Paths.Where(p => p.Seek && p.Branches.Count == 0)
                .ToDictionary(p => p.Index, p => (double?)p.Pages);
            var clustered = table.Indexes.FirstOrDefault(i => i.TypeDescription == "CLUSTERED" && !i.IsDisabled);
            var output = uncertain || !joins ? null : JoinEstimator.RowsPerSource(query, item);
            var indexes = table.Indexes.Select(i =>
            {
                var row = AnalysisRows.Describe(table, i, dependency, uncertain);
                var rows = joins && !uncertain ? JoinEstimator.RowsRead(i, item) : null;
                var pages = joins
                    ? JoinEstimator.SeekPages(i, table.ApproximateTableRows, rows, row.Rank == 1, clustered)
                    : seeks?.GetValueOrDefault(i.Name);
                var cost = costs?.Paths.FirstOrDefault(p => p.Index == i.Name && p.Seek == (row.Rank < 2));
                return row with
                {
                    ProbeRows = rows, EstimatedPages = row.Rank < 2 ? pages : null,
                    Statistics = new(table, i, row.Assessment, cost, costs, joins && !uncertain ? item : null,
                        row.Rank is 1 or 3, output)
                };
            }).ToArray();
            var estimate = costs?.OutputRows ?? indexes.Where(i => i.ExpectedRows != null)
                .OrderByDescending(i => i.Assessment?.UniquePoint).FirstOrDefault()?.ExpectedRows;
            if (costs != null && item.Alternatives.Count > 0)
            {
                estimate = costs.OutputRows;
                var byName = indexes.ToDictionary(i => i.Name);
                var unions = costs.Paths.Where(p => p.Union != null).Select(p =>
                {
                    var row = new CostRow(p);
                    var reason = $"Combined estimate after duplicate removal · {p.Pages:N0} pages";
                    return new IndexRow(p.Index, "Index union", string.Join(", ", item.Predicates.Select(c => c.Column)),
                        "", p.Lookup ? "No" : "Yes", "", "Enabled", "Yes", reason, costs.TableRows, null)
                    {
                        State = row.Operation, EstimatedPages = (double?)p.Pages,
                        Branches = p.Union!.Branches.Select(branch => byName[branch.Index] with
                        {
                            Statistics = new(table, table.Indexes.First(i => i.Name == branch.Index),
                                Cost: branch with { Lookup = false, LookupRows = 0, LookupPages = 0 }),
                            IsBranch = true, EstimatedPages = branch.IndexPages, State = "Seek", Seek = "Yes", Missing = "", Covering = "—",
                            SeekReason = $"Union input · {branch.IndexPages:N0} estimated page visits",
                            Assessment = new(SeekPotential.Yes, "Union input") { EstimatedRows = branch.RowsRead }
                        }).ToArray(),
                        Assessment = new(SeekPotential.Yes, reason) { EstimatedRows = estimate }
                    };
                });
                indexes = unions.Concat(indexes).ToArray();
            }
            indexes = indexes.OrderBy(i => i.Rank < 2 ? 0 : i.Rank)
                .ThenBy(i => i.EstimatedPages ?? double.MaxValue).ThenBy(i => i.Rank)
                .ThenBy(i => i.LeafPages ?? long.MaxValue)
                .ThenBy(i => i.UsedBytes ?? long.MaxValue).ThenBy(i => i.Name).ToArray();
            var source = item.Source is { } id ? $"{labels[id]} · {string.Join(", ", item.SourceColumns!)}" : null;
            yield return new(labels[item.Target], string.Join(", ", item.Predicates.Select(p => p.Column).Distinct()),
                item.Sql, string.Join(", ", item.Predicates.Select(p => p.Detail).Distinct()), source,
                item.Join?.ToString().ToUpperInvariant(), estimate, table.ApproximateTableRows, indexes)
            {
                RowsPerSource = output
            };
        }
    }
}
