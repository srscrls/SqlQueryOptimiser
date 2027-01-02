namespace SqlQueryOptimiser.Core.Analysis;

public interface IQueryAnalyser
{
    Task<AnalysisResult> AnalyseAsync(AnalysisRequest request, CancellationToken cancellationToken = default);
}
