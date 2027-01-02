using System.ComponentModel;
using SqlQueryOptimiser.Core;
using SqlQueryOptimiser.Core.Analysis;

namespace SqlQueryOptimiser.ViewModels;

public sealed record PlanRow(JoinStep? Step, IndexCost? Branch = null)
{
    public StatisticsContext? Statistics { get; init; }
    public string? DisplayTable => Step?.Scope is string scope ? $"    {scope} › {Step.Table}" : Step?.Table;
    public double? RowsRead => Branch?.RowsRead ?? Step?.RowsRead;
    public bool IsGroup => Step?.IsAggregate == true || Step?.Branches.Count > 0;
    public bool IsBranch => Branch != null;
    public string? DisplayIndex => Step?.Branches.Count > 0 ? $"{Step.Branches.Count} indexes"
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
