using SqlQueryOptimiser.Core;
using SqlQueryOptimiser.Core.Analysis;

namespace SqlQueryOptimiser.Infrastructure;

public sealed class DependencyService(IDatabaseBrowser browser, IQueryParser parser, IDependencyAnalyser analyser)
    : IDependencyService
{
    public async Task<DependencyReport> AnalyseAsync(ServerConnection server, string database, string sql, CancellationToken token)
    {
        var parsed = await Task.Run(() => parser.Parse(sql), token).ConfigureAwait(false);
        if (parsed.Query is null) return new(null, parsed.Diagnostics);
        var expander = new ScriptDomQueryExpander(browser.GetCatalog(server, database));
        var expanded = await expander.ExpandAsync(parsed.Query, token).ConfigureAwait(false);
        var result = await Task.Run(() => analyser.Analyse(expanded), token).ConfigureAwait(false);
        return new(result, [.. parsed.Diagnostics, .. expanded.Diagnostics, .. result.Diagnostics]);
    }
}
