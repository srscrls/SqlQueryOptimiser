using Microsoft.SqlServer.TransactSql.ScriptDom;
using SqlQueryOptimiser.Core.Analysis;

namespace SqlQueryOptimiser.Infrastructure;

internal sealed class BlockStrategyPlanner(ExpandedQuery query, BlockReport report, StringComparer comparer)
{
    private readonly SqlMaterialisationPlanner planner = new(comparer);
    private readonly WholeQueryEstimator estimator = new(query, report, comparer);
    private readonly string original = query.BindingSql ?? query.Original.Sql;

    public static BlockReport Add(ExpandedQuery query, BlockReport report, StringComparer comparer)
    {
        if (report.Blocks.Count < 2) return report;
        var planner = new BlockStrategyPlanner(query, report, comparer);
        return report with { Blocks = report.Blocks.Select(planner.Evaluate).ToArray() };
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
