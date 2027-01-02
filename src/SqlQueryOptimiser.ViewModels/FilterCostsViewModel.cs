using System.ComponentModel;
using SqlQueryOptimiser.Core;
using SqlQueryOptimiser.Core.Analysis;

namespace SqlQueryOptimiser.ViewModels;

public sealed record CostRow(IndexCost Cost, bool IsBranch = false)
{
    public StatisticsContext? Statistics { get; init; }
    internal ObjectMetadata? Table { get; init; }
    public bool IsGroup => Cost.Branches.Count > 0;
    public long? MatchedRows => Cost.Intersection?.MatchingRows ?? Cost.Union?.DistinctRows;
    public string DisplayIndex => IsGroup ? $"{Cost.Branches.Count} indexes"
        : IsBranch ? $"    ↳  {Cost.Index}" : Cost.Index;
    public IEnumerable<CostRow> WithBranches()
    {
        yield return this;
        foreach (var branch in Cost.Branches)
        {
            // Only the group pays for lookups after matching or deduplicating keys.
            var input = branch with { Lookup = false, LookupRows = 0, LookupPages = 0 };
            var index = Table?.Indexes.FirstOrDefault(i => i.Name == input.Index);
            yield return new(input, true) { Statistics = index == null ? null : new(Table!, index, Cost: input) };
        }
    }
    public string Operation => Cost.Access +
        (!Cost.Lookup ? "" : Cost.Heap ? " + RID lookup" : " + Key lookup");
}

public sealed record PlanRow(JoinStep? Step, IndexCost? Branch = null)
{
    public StatisticsContext? Statistics { get; init; }
    public string? DisplayTable => Step?.Scope is string scope ? $"    {scope} › {Step.Table}" : Step?.Table;
    public double? RowsRead => Branch?.RowsRead ?? Step?.RowsRead;
    public bool IsGroup => Step?.IsAggregate == true || Step?.Branches.Count > 0;
    public bool IsBranch => Branch != null;
    public string? DisplayIndex => IsGroup ? $"{Step!.Branches.Count} indexes"
        : IsBranch ? $"    ↳  {Branch!.Index}" : Step?.Index;
    public string? Access => IsBranch ? "Seek" : Step?.Access;
    public double? Rows => IsBranch ? Branch?.RowsRead : Step?.OutputRows;
    public double? Pages => IsBranch ? Branch?.IndexPages : Step?.Pages;

    public static IEnumerable<PlanRow> ForStep(JoinStep step, DependencyAnalysis analysis, FilterEstimate filters)
    {
        var table = analysis.Query.ResolvedObjects[step.Reference];
        var index = table.Indexes.FirstOrDefault(i => i.Name == step.Index);
        var join = step.ProbeCondition;
        yield return new(step)
        {
            Statistics = index == null ? null : new(table, index, join?.Seeks.GetValueOrDefault(index.Name),
                step.Path, filters, join, step.Access.Contains("lookup"),
                join == null ? null : JoinEstimator.RowsPerSource(analysis.Query, join), step)
        };
        foreach (var branch in step.Branches)
        {
            var input = branch with { Lookup = false, LookupRows = 0, LookupPages = 0 };
            yield return new(null, branch)
            {
                Statistics = new(table, table.Indexes.First(i => i.Name == branch.Index), Cost: input)
            };
        }
    }
}

public sealed record TableCostRow(string Table, string Filters, FilterEstimate Estimate, ObjectMetadata? Metadata = null)
{
    public IReadOnlyList<CostRow> Paths { get; } = Estimate.Paths.Select(p =>
    {
        var index = Metadata?.Indexes.FirstOrDefault(i => i.Name == p.Index);
        return new CostRow(p)
        {
            Table = Metadata,
            Statistics = index == null ? null : new(Metadata!, index, Cost: p, Filters: Estimate)
        };
    }).ToArray();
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
