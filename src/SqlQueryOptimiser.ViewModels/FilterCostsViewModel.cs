using System.ComponentModel;
using SqlQueryOptimiser.Core;
using SqlQueryOptimiser.Core.Analysis;

namespace SqlQueryOptimiser.ViewModels;

public sealed record CostRow(IndexCost Cost)
{
    public string Operation => (Cost.Union != null ? "Index union" : Cost.Seek ? "Seek" : "Scan") +
        (!Cost.Lookup ? "" : Cost.Heap ? " + RID lookup" : " + Key lookup");
    public string Breakdown => Cost.Union is { } union
        ? string.Join(" + ", union.Branches.Select(b => $"{b.Index} ({b.RowsRead:N0} rows, {b.IndexPages:N0} pages)"))
            + $" → {union.DistinctRows:N0} distinct rows"
        : "";
}

public sealed record TableCostRow(string Table, string Filters, FilterEstimate Estimate)
{
    public IReadOnlyList<CostRow> Paths { get; } = Estimate.Paths.Select(p => new CostRow(p)).ToArray();
    public CostRow? Best => Paths.FirstOrDefault(p => p.Cost.Pages != null);
}

public sealed class FilterCostsViewModel : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    public IReadOnlyList<TableCostRow> Tables { get; private set; } = [];
    public JoinPlan Plan { get; private set; } = new("Analyse a query to compare join orders.", []);
    public TableCostRow? Selected
    {
        get;
        set
        {
            if (ReferenceEquals(field, value)) return;
            field = value;
            Changed(nameof(Selected));
        }
    }

    public bool ShowScanLookups
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            Changed(nameof(ShowScanLookups));
        }
    }

    public IReadOnlyList<CostRow> Paths => Selected?.Paths
        .Where(p => ShowScanLookups || p.Cost.Seek || !p.Cost.Lookup).ToArray() ?? [];

    private void Changed(string name)
    {
        PropertyChanged?.Invoke(this, new(name));
        PropertyChanged?.Invoke(this, new(nameof(Paths)));
    }

    public void Load(DependencyReport? report)
    {
        var costs = new Dictionary<ReferenceId, FilterEstimate>();
        Tables = Create(report, costs).ToArray();
        Plan = report?.Analysis == null ? new("Analyse a query to compare join orders.", [])
            : costs.Count == 0 ? new("No complete table estimates available.", [])
            : JoinPlanner.Plan(report.Analysis, costs);
        PropertyChanged?.Invoke(this, new(nameof(Plan)));
        PropertyChanged?.Invoke(this, new(nameof(Tables)));
        Selected = Tables.FirstOrDefault();
    }

    private static IEnumerable<TableCostRow> Create(DependencyReport? report, Dictionary<ReferenceId, FilterEstimate> costs)
    {
        if (report?.Analysis is not { } analysis ||
            report.Diagnostics.Any(d => d.Severity != DiagnosticSeverity.Information)) yield break;

        var estimator = new IndexUnionEstimator(new FilterCostEstimator(new IndexAnalyser()));
        var dependencies = analysis.Dependencies.ToDictionary(d => d.Reference);
        var conditions = analysis.Conditions.Where(c => c.Join == null).ToLookup(c => c.Target);
        foreach (var reference in analysis.Query.UnderlyingTables)
        {
            if (!dependencies.TryGetValue(reference.Id, out var dependency)) continue;
            var table = analysis.Query.ResolvedObjects[reference.Id];
            var filters = conditions[reference.Id].ToArray();
            var name = table.Name.Schema == null ? table.Name.Name : $"{table.Name.Schema}.{table.Name.Name}";
            var label = $"{name} {reference.Alias}".TrimEnd() + $" · #{reference.Id.Value}";
            var estimate = estimator.Estimate(table, dependency, filters);
            costs[reference.Id] = estimate;
            yield return new(label, filters.Length == 0 ? "No bound filters" :
                string.Join(" AND ", filters.Select(f => $"({f.Sql})")), estimate);
        }
    }
}
