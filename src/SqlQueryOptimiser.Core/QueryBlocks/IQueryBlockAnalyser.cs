namespace SqlQueryOptimiser.Core.Analysis;

public interface IQueryBlockAnalyser
{
    ExpandedQuery Analyse(ExpandedQuery query);
}
