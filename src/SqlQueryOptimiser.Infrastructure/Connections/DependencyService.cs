using SqlQueryOptimiser.Core;
using SqlQueryOptimiser.Core.Analysis;

namespace SqlQueryOptimiser.Infrastructure;

public sealed class DependencyService(IDatabaseBrowser browser, IQueryParser parser, IDependencyAnalyser analyser)
    : IDependencyService, IParameterSensitivity
{
    public Task<SensitivityReport> CompareValuesAsync(DependencyAnalysis analysis, ParameterTarget target,
        string extraValues, CancellationToken token) =>
        Task.Run(() => new ParameterSensitivityAnalyser(analyser, new IndexScenarioOptimiser(new IndexAnalyser()))
            .Compare(analysis, target, extraValues, token), token);

    public async Task<DependencyReport> AnalyseAsync(ServerConnection server, string database, string sql, CancellationToken token)
    {
        var inputs = QueryInputs.Read(sql, server.Parameters);
        var parsed = await Task.Run(() => parser.Parse(inputs.Sql), token).ConfigureAwait(false);
        if (parsed.Query is null) return new(null, parsed.Diagnostics);
        var catalog = browser.GetCatalog(server, database);
        var expander = new ScriptDomQueryExpander(catalog);
        var expanded = await expander.ExpandAsync(parsed.Query, token).ConfigureAwait(false);
        expanded = expanded with { Parameters = inputs.Parameters,
            Cpu = StringComparer.OrdinalIgnoreCase.Equals(server.Cpu.Server, server.Name) ? server.Cpu : CpuProfile.Default };
        var result = await Task.Run(() => analyser.Analyse(expanded), token).ConfigureAwait(false);
        var report = new DependencyReport(result, [.. parsed.Diagnostics, .. expanded.Diagnostics, .. result.Diagnostics])
        {
            Cardinality = await Task.Run(() => CardinalityProbes.Prepare(result), token).ConfigureAwait(false),
            Relationships = await RelationshipAnalysis.InspectAsync(result.Query, null, token).ConfigureAwait(false)
        };
        if ((server.RecommendationCompression == IndexCompression.None && catalog is not IFilteredIndexSampler) ||
            report.Diagnostics.Any(d => d.Severity != DiagnosticSeverity.Information)) return report;

        var sizing = new IndexSizeEstimator();
        var candidates = new IndexRecommender(sizing, server.RecommendationCompression).Suggest(result);
        var recommendations = new List<IndexRecommendation>();
        foreach (var candidate in candidates)
        {
            token.ThrowIfCancellationRequested();
            var table = result.Query.ResolvedObjects.Values.First(t => t.Name == candidate.Table);
            var index = candidate.Index;
            if (index.MatchedFilter.Count > 1 && catalog is IFilteredIndexSampler counter)
            {
                var rows = await counter.CountAsync(table, index.MatchedFilter, token).ConfigureAwait(false);
                if (rows == 0 || rows >= table.ApproximateTableRows) continue;
                if (rows != null) index = index with { ApproximateRows = rows, FilterRowsUnknown = false };
            }
            if (index.Compression != IndexCompression.None && catalog is IIndexCompressionSampler sampler)
                index = index with { CompressionSample = await sampler.MeasureAsync(table, index, token).ConfigureAwait(false) };
            var size = sizing.Estimate(table, index) ?? candidate.Size;
            recommendations.Add(candidate with
            {
                Index = index with { LeafPages = size.Leaves, Depth = size.Depth }, Size = size
            });
        }
        return report with { Recommendations = recommendations };
    }
}
