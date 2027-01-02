using SqlQueryOptimiser.Core.Analysis;

namespace SqlQueryOptimiser.ViewModels;

public sealed record ReadComparison(string Table, long Original, long Optimised, double? Estimated)
{
    public double? Error => Optimised - Estimated;
    public double? RelativeError => Estimated > 0 ? Error / Estimated : null;
}
