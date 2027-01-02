namespace SqlQueryOptimiser.Core.Analysis;

public sealed record JoinCalculation(double SourceRows, double TargetRows, double Selectivity, bool Outer,
    double? RowsPerProbe, string? Literal, string? ParameterName = null);
