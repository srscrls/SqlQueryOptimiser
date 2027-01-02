namespace SqlQueryOptimiser.Core.Analysis;

public sealed record CardinalityStage(string Operation, string Scope, string Label, double? Estimated,
    string CountSql, ReferenceId? Reference = null, long? Actual = null)
{
    public double? Difference => Actual - Estimated;
    public double? RelativeError => Estimated > 0 ? Difference / Estimated : null;
    public string Assessment => (Estimated, Actual) switch
    {
        (_, null) => "Pending",
        (null, _) => "No estimate",
        (0, 0) => "Exact",
        (0, _) => "Estimated zero",
        (_, 0) => "Actual zero",
        _ when Difference == 0 => "Exact",
        _ when Difference > 0 => "Underestimated",
        _ => "Overestimated"
    };
}
