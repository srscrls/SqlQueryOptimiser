namespace SqlQueryOptimiser.Core.Analysis;

/// <summary>Obtain an estimated plan without executing the supplied statement.</summary>
public interface IEstimatedPlanProvider
{
    Task<ExecutionPlan?> GetPlanAsync(ParsedQuery query, CancellationToken cancellationToken = default);
}
