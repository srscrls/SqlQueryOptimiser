using SqlQueryOptimiser.Core.Analysis;

namespace SqlQueryOptimiser.Core;

public interface IDependencyService
{
    Task<DependencyReport> AnalyseAsync(ServerConnection server, string database, string sql, CancellationToken token);
}
