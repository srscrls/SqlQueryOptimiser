using System.ComponentModel;
using SqlQueryOptimiser.Core;
using SqlQueryOptimiser.Core.Analysis;

namespace SqlQueryOptimiser.ViewModels;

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
