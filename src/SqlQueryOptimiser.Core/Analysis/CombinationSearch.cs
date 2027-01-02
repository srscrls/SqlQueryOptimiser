namespace SqlQueryOptimiser.Core.Analysis;

public sealed record CombinedPlan(string Choices, StrategyEstimate Estimate);

public sealed record CombinationSearch(IReadOnlyList<CombinedPlan> Plans, int Evaluated, bool Exhaustive)
{
    public static CombinationSearch Empty { get; } = new([], 0, true);
    public CombinedPlan? Best => Plans.FirstOrDefault();
    public string Summary => Plans.Count == 0 ? "No costed combinations available." :
        $"{(Exhaustive ? "Exhaustive" : "Bounded")} search · {Evaluated:N0} candidates evaluated · {Plans.Count} previews";
}
