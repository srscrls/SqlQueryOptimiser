using Microsoft.SqlServer.TransactSql.ScriptDom;
using SqlQueryOptimiser.Core.Analysis;

namespace SqlQueryOptimiser.Infrastructure;

/// <summary>Vary one boundary at a time. Estimates are local, not additive across blocks.</summary>
internal sealed class BlockStrategyPlanner(ExpandedQuery query, BlockReport report, StringComparer comparer)
{
    private readonly SqlMaterialisationPlanner planner = new(comparer);
    private readonly Dictionary<int, double?> reads = [];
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
        var alternative = new SqlMaterialisationPlanner.Alternative(block);
        var staged = planner.Build(query, report with { Materialisation = null }, alternative);
        var plan = staged.Materialisation;
        var inline = report.Blocks.Count == 2 && report.RewrittenSql != null
            ? report.RewrittenSql : plan != null && Valid(alternative.Inline) ? alternative.Inline! : original;
        var preserve = plan != null && Valid(alternative.Preserve) ? alternative.Preserve! : "";
        var barrier = alternative.PushedFilter == null ? "Retain a TOP boundary without forcing a sort."
            : "Copy the consumer filter below TOP before preserving the block.";
        var unsupported = plan == null ? staged.MaterialisationMessage : "Unable to verify the preservation query.";
        StrategyEstimate[] options =
        [
            new(BlockStrategy.Inline, inline, inline == original
                ? "Original SELECT. SQL Server decides whether to unnest this block."
                : "Use the direct rewrite without an artificial boundary."),
            new(BlockStrategy.Preserve, preserve, preserve == "" ? unsupported : barrier),
            new(BlockStrategy.Materialise, plan?.Sql ?? "", plan == null ? unsupported :
                $"Load once. {plan.Steps.Single().Reason}. Includes all temporary scans and index build.") { Plan = plan }
        ];
        var cost = block.Correlated && plan == null ? null : Source(block, alternative.PushedFilter);
        var work = new BlockWork(cost, block.OutputRows, block.RowBytes, block.References,
            block.Explanation.Contains("Groups use", StringComparison.Ordinal));
        if (plan != null && alternative.ConsumerFilters.Count == block.References &&
            alternative.ConsumerFilters.Any(c => c != null))
        {
            double? combined = 0;
            foreach (var filter in alternative.ConsumerFilters) combined += Source(block, filter);
            work = work with { InlineReads = combined };
            options[0] = options[0] with
            {
                Explanation = options[0].Explanation + " Cost assumes consumer predicates can reach each source separately."
            };
        }
        return block with { Strategies = BlockStrategyEstimator.Rank(work, options) };
    }

    private static bool Valid(string? sql)
    {
        if (string.IsNullOrEmpty(sql)) return false;
        using var input = new StringReader(sql);
        return new TSql170Parser(true).Parse(input, out var errors) is TSqlScript
            { Batches: [{ Statements: [SelectStatement { Into: null }] }] } && errors.Count == 0;
    }

    private double? Source(QueryBlock block, BooleanExpression? pushed = null)
    {
        if (pushed == null && reads.TryGetValue(block.Id, out var known)) return known;
        double? total = 0;
        foreach (var input in block.Inputs)
        {
            if (input.BlockId is int child)
                total += Source(report.Blocks.First(b => b.Id == child));
            else if (input.Reference is { } reference && query.ResolvedObjects.TryGetValue(reference, out var table))
                total += Physical(block, reference, table, pushed);
            else return null;
        }
        foreach (var nested in report.Blocks.Where(b => b.ParentId == block.Id &&
            b.Kind is BlockKind.Exists or BlockKind.Scalar or BlockKind.In))
        {
            if (nested.Correlated) return null;
            total += Source(nested);
        }
        if (pushed == null) reads[block.Id] = total;
        return total;
    }

    private double? Physical(QueryBlock block, ReferenceId reference, ObjectMetadata table, BooleanExpression? pushed)
    {
        if (table.Kind != ObjectKind.Table) return null;
        var scan = table.Indexes.FirstOrDefault(i => i.TypeDescription == "CLUSTERED" && i.Eligible)?.LeafPages;
        if (scan == null)
        {
            var widths = table.Columns.Select(c => new BlockColumn(c.Name, c.SqlType,
                c.AverageBytes is double average ? (int)Math.Ceiling(average) :
                IndexSizeEstimator.MaxBytes(c) is > 0 and var bytes ? bytes : null, c.IsNullable, [])).ToArray();
            scan = BlockEstimates.Pages(table.ApproximateTableRows, BlockEstimates.Width(widths));
        }
        if (block.Inputs.Count != 1 || block.Correlated) return scan;
        using var text = new StringReader(block.Sql);
        if (new TSql170Parser(true).Parse(text, out _) is not TSqlScript
            { Batches: [{ Statements: [SelectStatement { QueryExpression: QuerySpecification spec }] }] }) return scan;

        var usage = new Required();
        spec.Accept(usage);
        var columns = table.Columns.Where(c => usage.All || usage.Names.Any(n => comparer.Equals(n, c.Name)))
            .Select(c => new RequiredColumn(c.Name, new HashSet<ColumnUse> { ColumnUse.Projection })).ToArray();
        var filters = new List<ColumnPredicate>();
        void Read(BooleanExpression? condition, bool outer)
        {
            new PredicateReader(c =>
            {
                var name = c.MultiPartIdentifier?.Identifiers.LastOrDefault()?.Value;
                if (outer)
                {
                    var index = block.Columns.ToList().FindIndex(col => comparer.Equals(col.Name, name));
                    if (index < 0 || index >= spec.SelectElements.Count || spec.SelectElements[index] is not
                        SelectScalarExpression { Expression: ColumnReferenceExpression direct }) return null;
                    name = direct.MultiPartIdentifier?.Identifiers.LastOrDefault()?.Value;
                }
                var column = table.Columns.FirstOrDefault(t => comparer.Equals(t.Name, name));
                return column == null ? null : new(reference, column.Name);
            }, (_, predicate) => filters.Add(predicate), query.Parameters).Read(condition);
        }
        Read(spec.WhereClause?.SearchCondition, false);
        Read(pushed, true);
        var estimate = new FilterCostEstimator(new IndexAnalyser()).Estimate(table, new(reference, columns, []), filters);
        var path = estimate.Paths.FirstOrDefault(p => p.Pages != null);
        return path?.Pages is decimal pages ? (double)pages : scan;
    }

    private sealed class Required : TSqlFragmentVisitor
    {
        public bool All { get; private set; }
        public List<string> Names { get; } = [];
        public override void Visit(SelectStarExpression node) => All = true;
        public override void Visit(ColumnReferenceExpression node)
        {
            if (node.MultiPartIdentifier?.Identifiers.LastOrDefault() is { } id) Names.Add(id.Value);
        }
    }
}
