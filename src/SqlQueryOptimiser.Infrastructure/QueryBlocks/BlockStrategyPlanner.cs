using Microsoft.SqlServer.TransactSql.ScriptDom;
using SqlQueryOptimiser.Core.Analysis;

namespace SqlQueryOptimiser.Infrastructure;

internal sealed class BlockStrategyPlanner(ExpandedQuery query, BlockReport report, StringComparer comparer)
{
    private readonly SqlMaterialisationPlanner planner = new(comparer);
    private readonly WholeQueryEstimator estimator = new(query, report, comparer);
    private readonly string original = query.BindingSql ?? query.Original.Sql;

    public static BlockReport Add(ExpandedQuery query, BlockReport report, StringComparer comparer, int previewLimit)
    {
        if (report.Blocks.Count < 2) return report;
        var planner = new BlockStrategyPlanner(query, report, comparer);
        var blocks = report.Blocks.Select(planner.Evaluate).ToArray();
        return report with { Blocks = blocks, Search = planner.Search(blocks, Math.Clamp(previewLimit, 1, 256)) };
    }

    private CombinationSearch Search(QueryBlock[] blocks, int limit)
    {
        var targets = blocks.Where(b => b.Strategies.Count > 0).ToArray();
        if (targets.Length == 0) return CombinationSearch.Empty;
        if (targets.Length == 1)
        {
            var plans = targets[0].Strategies.Where(s => s.Available && s.Cost.HasValue)
                .Select(s => new CombinedPlan($"{targets[0].Name}: {s.Strategy}", s)).ToArray();
            return new(plans.Take(limit).ToArray(), plans.Length, true);
        }
        // Expand all combinations through three five-way decisions. For larger searches
        // retain the cheapest complete prefixes, with remaining blocks left open.
        var candidates = new List<Dictionary<int, StrategyEstimate>> { new() };
        int evaluated = 0;
        bool exhaustive = true;
        StrategyEstimate Score(Dictionary<int, StrategyEstimate> map) =>
            estimator.Estimate(map, new(BlockStrategy.Inline, original, "Combined plan."));
        foreach (var block in targets)
        {
            var variants = block.Strategies.Where(s => s.Available && s.Cost.HasValue).ToArray();
            if (variants.Length == 0) return CombinationSearch.Empty;
            if (candidates.Count * variants.Length > 256)
            {
                exhaustive = false;
                evaluated += candidates.Count;
                candidates = candidates.OrderBy(c => Score(c).Cost ?? double.MaxValue).Take(24).ToList();
            }
            candidates = candidates.SelectMany(map => variants.Select(s =>
                new Dictionary<int, StrategyEstimate>(map) { [block.Id] = s })).ToList();
        }
        evaluated += candidates.Count;
        var previews = new List<CombinedPlan>();
        foreach (var (map, score) in candidates.Select(c => (Map: c, Score: Score(c)))
            .Where(x => x.Score.Cost.HasValue).OrderBy(x => x.Score.Cost)
            .ThenBy(x => x.Map.Values.Count(s => s.Strategy != BlockStrategy.Inline)))
        {
            var generated = planner.Build(query, report with { Materialisation = null }, null, map).Materialisation;
            if (generated == null) continue;
            var label = string.Join(" · ", targets.Select(b => $"{b.Name} #{b.Id}: {map[b.Id].Strategy}"));
            var rank = 1 + previews.Count(p => p.Estimate.Cost < score.Cost);
            previews.Add(new(label, score with { Sql = generated.Sql, Rank = rank,
                Plan = generated.Steps.Count == 0 ? null : generated }));
            if (previews.Count == limit) break;
        }
        return new(previews, evaluated, exhaustive);
    }

    private QueryBlock Evaluate(QueryBlock block)
    {
        if (block.Kind is BlockKind.Main or BlockKind.Branch) return block;
        var options = new List<StrategyEstimate>();
        foreach (var storage in new[] { BlockStrategy.Heap, BlockStrategy.Clustered, BlockStrategy.Nonclustered })
        {
            var alternative = new SqlMaterialisationPlanner.Alternative(block, storage);
            var staged = planner.Build(query, report with { Materialisation = null }, alternative);
            var plan = staged.Materialisation;
            if (storage == BlockStrategy.Heap)
            {
                var inline = report.Blocks.Count == 2 && report.RewrittenSql != null
                    ? report.RewrittenSql : plan != null && Valid(alternative.Inline) ? alternative.Inline! : original;
                var preserve = plan != null && Valid(alternative.Preserve) ? alternative.Preserve! : "";
                Add(new(BlockStrategy.Inline, inline, inline == original
                    ? "Original SELECT with optimiser-controlled unnesting." : "Direct rewrite."));
                Add(new(BlockStrategy.Preserve, preserve, preserve == "" ? staged.MaterialisationMessage :
                    "TOP boundary without a forced sort."));
            }
            Add(new(storage, plan?.Sql ?? "", plan?.Steps.Single().Reason ?? staged.MaterialisationMessage) { Plan = plan });

            void Add(StrategyEstimate option) => options.Add(option.Available
                ? estimator.Estimate(block, option, alternative.PushedFilter != null) : option);
        }
        return block with { Strategies = BlockStrategyEstimator.Rank(options) };
    }

    private static bool Valid(string? sql)
    {
        if (string.IsNullOrEmpty(sql)) return false;
        using var input = new StringReader(sql);
        return new TSql170Parser(true).Parse(input, out var errors) is TSqlScript
            { Batches: [{ Statements: [SelectStatement { Into: null }] }] } && errors.Count == 0;
    }
}
