using SqlQueryOptimiser.Core.Analysis;

namespace SqlQueryOptimiser.ViewModels;

public sealed record HistogramRow(int Number, HistogramStep Step, bool Matched);
