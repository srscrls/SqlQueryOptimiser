namespace SqlQueryOptimiser.Core.Analysis;

public interface IOptimisedSqlGenerator
{
    SqlPreview Generate(ExpandedQuery query, JoinPlan plan);
}
