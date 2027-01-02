using System.Globalization;

namespace SqlQueryOptimiser.Core.Analysis;

public sealed record HistogramStep(object? High, double Equal, double Range, double Distinct, double Average);
