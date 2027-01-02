using System.ComponentModel;
using SqlQueryOptimiser.Core;
using SqlQueryOptimiser.Core.Analysis;

namespace SqlQueryOptimiser.ViewModels;

public sealed class FilterCostsViewModel : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    public IReadOnlyList<TableCostRow> Tables { get; private set; } = [];
    public JoinPlan Plan { get; private set; } = new("Analyse a query to compare join orders.", []);
    public IReadOnlyList<PlanRow> PlanRows { get; private set; } = [];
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
        .Where(p => ShowScanLookups || p.Cost.Seek || !p.Cost.Lookup)
        .SelectMany(p => p.WithBranches()).ToArray() ?? [];

    private void Changed(string name)
    {
        PropertyChanged?.Invoke(this, new(name));
        PropertyChanged?.Invoke(this, new(nameof(Paths)));
    }

    public string OrderSummary => Plan.Ordering.Count > 0 ? Plan.Summary +
        (Plan.AggregateSql == null ? "" : " The grid shows reads inside the derived table only.") :
        "Analyse a supported SELECT with GROUP BY or ORDER BY on base table columns. Nested blocks and window functions need separate analysis.";

    public string PlanNotes => Plan.AggregateSql == null
        ? "Indented seeks are inputs to the intersection or union above. Step totals already include their page reads. Equal page costs favour smaller peak hash builds, then less row work. Peak is the largest individual hash estimate, excluding concurrent grants and spills."
        : "Indented tables belong to the indicated query block. GROUP BY compares filtered input reads with a full input scan. Its step adds zero reads because the input steps already include them. Matching groups assume a uniform distribution of the remaining key.";

    public void Load(DependencyReport? report)
    {
        var costs = new Dictionary<ReferenceId, FilterEstimate>();
        Tables = Create(report, costs).ToArray();
        Plan = report?.Analysis == null ? new("Analyse a query to compare join orders.", [])
            : costs.Count == 0 ? new("No complete table estimates available.", [])
            : JoinPlanner.Plan(report.Analysis, costs);
        PlanRows = Plan.Steps.SelectMany(s => Plan.AggregateSql != null
            ? new[] { new PlanRow(s) }
            : PlanRow.ForStep(s, report!.Analysis!, costs[s.Reference])).ToArray();
        PropertyChanged?.Invoke(this, new(nameof(PlanRows)));
        PropertyChanged?.Invoke(this, new(nameof(Plan)));
        PropertyChanged?.Invoke(this, new(nameof(PlanNotes)));
        PropertyChanged?.Invoke(this, new(nameof(OrderSummary)));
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
                string.Join(" AND ", filters.Select(f => $"({f.Sql})")), estimate, table);
        }
    }
}
