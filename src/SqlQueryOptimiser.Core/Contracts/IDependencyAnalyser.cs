namespace SqlQueryOptimiser.Core.Analysis;

public interface IDependencyAnalyser
{
    DependencyAnalysis Analyse(ExpandedQuery query);
}
