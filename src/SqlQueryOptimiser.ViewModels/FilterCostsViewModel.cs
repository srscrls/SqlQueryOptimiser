using System.ComponentModel;
using SqlQueryOptimiser.Core;
using SqlQueryOptimiser.Core.Analysis;

namespace SqlQueryOptimiser.ViewModels;

public sealed record CostRow(IndexCost Cost, bool IsBranch = false)
{
    public bool IsUnion => Cost.Union != null;
    public string DisplayIndex => Cost.Union is { } union ? $"{union.Branches.Count} indexes"
        : IsBranch ? $"    ↳  {Cost.Index}" : Cost.Index;
    public IEnumerable<CostRow> WithBranches()
    {
        yield return this;
        if (Cost.Union == null) yield break;
        foreach (var branch in Cost.Union.Branches)
        {
            // Branch costs originally describe standalone paths. The union pays for lookups only once.
            yield return new(branch with { Lookup = false, LookupRows = 0, LookupPages = 0 }, true);
        }
    }
    public string Operation => (Cost.Union != null ? "Index union" : Cost.Seek ? "Seek" : "Scan") +
        (!Cost.Lookup ? "" : Cost.Heap ? " + RID lookup" : " + Key lookup");
}

public sealed record PlanRow(JoinStep? Step, IndexCost? Branch = null)
{
    public bool IsUnion => Step?.Union != null;
    public bool IsBranch => Branch != null;
    public string? DisplayIndex => Step?.Union is { } union ? $"{union.Branches.Count} indexes"
        : IsBranch ? $"    ↳  {Branch!.Index}" : Step?.Index;
    public string? Access => IsBranch ? "Seek" : Step?.Access;
    public double? Rows => IsBranch ? Branch?.RowsRead : Step?.OutputRows;
    public double? Pages => IsBranch ? Branch?.IndexPages : Step?.Pages;

    public static IEnumerable<PlanRow> ForStep(JoinStep step)
    {
        yield return new(step);
        if (step.Union == null) yield break;
        foreach (var branch in step.Union.Branches) yield return new(null, branch);
    }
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

    public void Load(DependencyReport? report)
    {
        var costs = new Dictionary<ReferenceId, FilterEstimate>();
        Tables = Create(report, costs).ToArray();
        Plan = report?.Analysis == null ? new("Analyse a query to compare join orders.", [])
            : costs.Count == 0 ? new("No complete table estimates available.", [])
            : JoinPlanner.Plan(report.Analysis, costs);
        PlanRows = Plan.Steps.SelectMany(PlanRow.ForStep).ToArray();
        PropertyChanged?.Invoke(this, new(nameof(PlanRows)));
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
