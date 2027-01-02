using SqlQueryOptimiser.Core.Analysis;

namespace SqlQueryOptimiser.ViewModels;

public sealed record MetricRow(string Metric, long Original, long Optimised)
{
    public long Difference => Optimised - Original;
    public double? Change => Original == 0 ? null : (double)Difference / Original;
}
