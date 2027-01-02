namespace SqlQueryOptimiser.Core.Analysis;

public interface IMaterialisationPlan
{
    string Sql { get; }
    IReadOnlyList<TempTableStep> Steps { get; }
}
