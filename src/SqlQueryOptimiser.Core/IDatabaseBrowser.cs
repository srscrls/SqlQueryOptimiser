using SqlQueryOptimiser.Core.Analysis;

namespace SqlQueryOptimiser.Core;

public sealed record ServerConnection(string Name, bool TrustServerCertificate = false)
{
    public CpuProfile Cpu { get; init; } = CpuProfile.Default;
    public QueryParameters Parameters { get; init; } = QueryParameters.Empty;
    public IndexCompression RecommendationCompression { get; init; }
    public bool SampleIndexSizes { get; init; } = true;
}

public interface IDatabaseBrowser
{
    Task<IReadOnlyList<string>> ListAsync(ServerConnection server, CancellationToken token);
    IObjectCatalog GetCatalog(ServerConnection server, string database);
}

public interface IDependencyService
{
    Task<DependencyReport> AnalyseAsync(ServerConnection server, string database, string sql, CancellationToken token);
}

public sealed record DependencyReport(DependencyAnalysis? Analysis, IReadOnlyList<Diagnostic> Diagnostics)
{
    public RelationshipReport Relationships { get; init; } = RelationshipReport.Empty;
    public IReadOnlyList<IndexRecommendation>? Recommendations { get; init; }
}
