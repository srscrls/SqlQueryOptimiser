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
        var catalog = browser.GetCatalog(server, database);
        var expander = new ScriptDomQueryExpander(catalog);
        var expanded = await expander.ExpandAsync(parsed.Query, token).ConfigureAwait(false);
        var result = await Task.Run(() => analyser.Analyse(expanded), token).ConfigureAwait(false);
        var report = new DependencyReport(result, [.. parsed.Diagnostics, .. expanded.Diagnostics, .. result.Diagnostics]);
        if (server.RecommendationCompression is not (IndexCompression.Row or IndexCompression.Page) ||
            report.Diagnostics.Any(d => d.Severity != DiagnosticSeverity.Information)) return report;

        var sizing = new IndexSizeEstimator();
        var candidates = new IndexRecommender(sizing, server.RecommendationCompression).Suggest(result);
        var recommendations = new List<IndexRecommendation>();
        foreach (var candidate in candidates)
        {
            token.ThrowIfCancellationRequested();
            var table = result.Query.ResolvedObjects.Values.First(t => t.Name == candidate.Table);
            var sample = catalog is IIndexCompressionSampler sampler
                ? await sampler.MeasureAsync(table, candidate.Index, token).ConfigureAwait(false) : null;
            var index = candidate.Index with { CompressionSample = sample };
            var size = sizing.Estimate(table, index) ?? candidate.Size;
            recommendations.Add(candidate with
            {
                Index = index with { LeafPages = size.Leaves, Depth = size.Depth }, Size = size
            });
        }
        return report with { Recommendations = recommendations };
    }
}
