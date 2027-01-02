namespace SqlQueryOptimiser.Core.Analysis;

public sealed record IndexScenario(JoinPlan Plan, IReadOnlyDictionary<ReferenceId, FilterEstimate> Costs)
{
    public double? Pages => Plan.Steps.Count > 0 ? Plan.Pages : Costs.Count == 1
        ? (double?)Costs.Values.Single().Paths.FirstOrDefault(p => p.Pages != null)?.Pages : null;
}

public interface IIndexScenarioOptimiser
{
    IndexScenario Evaluate(DependencyAnalysis analysis, IReadOnlyList<IndexRecommendation> selected);
}

/// <summary>Rebind candidate access paths on a copy, leaving the executable plan and catalog untouched.</summary>
public sealed class IndexScenarioOptimiser(IIndexAnalyser analyser) : IIndexScenarioOptimiser
{
    public IndexScenario Evaluate(DependencyAnalysis analysis, IReadOnlyList<IndexRecommendation> selected)
    {
        if (analysis.Query.Blocks.HasBoundaries)
            return new(JoinPlanner.Plan(analysis, new Dictionary<ReferenceId, FilterEstimate>()),
                new Dictionary<ReferenceId, FilterEstimate>());
        var literals = analysis.Conditions.Where(c => c.LiteralFilter != null).ToLookup(c => c.Target, c => c.LiteralFilter);
        var additions = analysis.Query.UnderlyingTables.ToDictionary(r => r.Id, r => selected
            .Where(s => s.Table == analysis.Query.ResolvedObjects[r.Id].Name && s.Index.Eligible &&
                s.Index.MatchedFilter.All(f => literals[r.Id].Contains(f)))
            .Select(s => s.Index).ToArray());
        var tables = analysis.Query.ResolvedObjects.ToDictionary(k => k.Key, pair =>
        {
            var table = pair.Value;
            return !additions.ContainsKey(pair.Key) ? table :
                table with { Indexes = table.Indexes.Concat(additions[pair.Key]).ToArray() };
        });
        var dependencies = analysis.Dependencies.Select(d =>
        {
            var table = tables[d.Reference];
            var extra = additions[d.Reference].Where(i =>
                CoveringIndexes.Missing(table, i, d.Columns, StringComparer.Ordinal).Length == 0);
            return d with { CandidateIndexes = d.CandidateIndexes.Concat(extra.Select(i => i.Name)).ToArray() };
        }).ToArray();
        var conditions = analysis.Conditions.Select(c =>
        {
            var seeks = new Dictionary<string, SeekAssessment>(c.Seeks);
            foreach (var index in additions[c.Target])
                seeks[index.Name] = analyser.Assess(index, [], c.Predicates, true);
            return c with { Seeks = seeks };
        }).ToArray();
        var simulation = analysis with
        {
            Query = analysis.Query with { ResolvedObjects = tables },
            Dependencies = dependencies,
            Conditions = conditions
        };
        var estimator = new IndexUnionEstimator(new FilterCostEstimator(analyser));
        var filters = conditions.Where(c => c.Join == null).ToLookup(c => c.Target);
        var costs = dependencies.Where(d => tables[d.Reference].Kind == ObjectKind.Table)
            .ToDictionary(d => d.Reference, d => estimator.Estimate(tables[d.Reference], d, filters[d.Reference].ToArray()));
        return new(JoinPlanner.Plan(simulation, costs), costs);
    }
}
