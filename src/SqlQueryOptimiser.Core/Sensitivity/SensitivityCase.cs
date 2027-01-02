namespace SqlQueryOptimiser.Core.Analysis;

public sealed record SensitivityCase(string Value, string Source, long? FilterRows, double? Frequency,
    JoinPlan Plan, int Variant, string Change)
{
    public double? Skew { get; init; }
    public double? Reads => Variant == 0 ? null : Plan.Pages;
    public bool Changed => Variant > 1;
    public string PlanName => Variant == 0 ? "Unavailable" : $"P{Variant}";
    public string Driver => Plan.Steps.FirstOrDefault()?.Table ?? "—";
    public string Access => Plan.Steps.FirstOrDefault()?.Access ?? "—";
    public string Index => Plan.Steps.FirstOrDefault()?.Index ?? "—";
    public string Operators => string.Join(" → ", Plan.Steps.Skip(1).Where(s => s.Algorithm != "Start").Select(s => s.Algorithm));
    public string Details => Plan.Summary + Environment.NewLine + string.Join(Environment.NewLine,
        Plan.Steps.Select(s => $"{s.Number}. {s.Table} · {s.Algorithm} · {s.Access} {s.Index} · {s.OutputRows:N2} rows · {s.Pages:N2} pages"));
}
