namespace SqlQueryOptimiser.Core.Analysis;

public interface IMaterialisationPlanner
{
    BlockReport Plan(ExpandedQuery query, BlockReport report);
}
