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
