namespace SqlQueryOptimiser.Core.Analysis;

public sealed record SensitivityReport(IReadOnlyList<SensitivityCase> Cases, string Summary)
{
    public static SensitivityReport Empty { get; } = new([], "Choose a parameter to compare values from the leading-key histogram.");
    public SensitivityCase? Baseline => Cases.FirstOrDefault();
    public int Changes => Cases.Count(c => c.Changed);
}
