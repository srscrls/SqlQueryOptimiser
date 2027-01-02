namespace SqlQueryOptimiser.Core.Analysis;

public interface IIndexScenarioOptimiser
{
    IndexScenario Evaluate(DependencyAnalysis analysis, IReadOnlyList<IndexRecommendation> selected);
}
