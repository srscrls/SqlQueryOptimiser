using System.Globalization;

namespace SqlQueryOptimiser.Core.Analysis;

public sealed record SeekBound(BoundKind Kind, string? Literal)
{
    public string? ParameterName { get; init; }
    public string? ParameterValue { get; init; }
    public string? EstimateValue => Literal ?? ParameterValue;
}
