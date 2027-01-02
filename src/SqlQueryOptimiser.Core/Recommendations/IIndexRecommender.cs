namespace SqlQueryOptimiser.Core.Analysis;

public interface IIndexRecommender
{
    IReadOnlyList<IndexRecommendation> Suggest(DependencyAnalysis analysis);
}
