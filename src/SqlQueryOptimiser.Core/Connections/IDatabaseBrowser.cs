using SqlQueryOptimiser.Core.Analysis;

namespace SqlQueryOptimiser.Core;

public interface IDatabaseBrowser
{
    Task<IReadOnlyList<string>> ListAsync(ServerConnection server, CancellationToken token);
    IObjectCatalog GetCatalog(ServerConnection server, string database);
}
