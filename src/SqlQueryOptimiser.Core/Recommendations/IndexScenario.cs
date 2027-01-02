namespace SqlQueryOptimiser.Core.Analysis;

public sealed record IndexScenario(JoinPlan Plan, IReadOnlyDictionary<ReferenceId, FilterEstimate> Costs)
{
    public double? Pages => Plan.Steps.Count > 0 ? Plan.Pages : Costs.Count == 1
        ? (double?)Costs.Values.Single().Paths.FirstOrDefault(p => p.Pages != null)?.Pages : null;
}
