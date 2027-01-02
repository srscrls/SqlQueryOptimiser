using SqlQueryOptimiser.Core.Analysis;

namespace SqlQueryOptimiser.Core;

public sealed record ServerConnection(string Name, bool TrustServerCertificate = false)
{
    public CpuProfile Cpu { get; init; } = CpuProfile.Default;
    public QueryParameters Parameters { get; init; } = QueryParameters.Empty;
    public IndexCompression RecommendationCompression { get; init; }
    public bool SampleIndexSizes { get; init; } = true;
}
