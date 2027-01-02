namespace SqlQueryOptimiser.Core.Analysis;

public sealed record JoinPlan(string Summary, IReadOnlyList<JoinStep> Steps)
{
    public IReadOnlyList<OrderAlternative> Ordering { get; init; } = [];
    public string? AggregateSql { get; init; }
    public double Pages => Steps.Sum(s => s.Pages);
    public double RowsRead => Steps.Sum(s => s.RowsRead);
    public double PeakHashKiB => Steps.Select(s => s.Build?.KiB ?? 0).DefaultIfEmpty().Max();
}
