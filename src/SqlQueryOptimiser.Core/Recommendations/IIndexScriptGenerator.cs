namespace SqlQueryOptimiser.Core.Analysis;

public interface IIndexScriptGenerator
{
    string Generate(IndexRecommendation recommendation);
}
