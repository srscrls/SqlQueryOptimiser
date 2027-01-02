using Microsoft.SqlServer.TransactSql.ScriptDom;
using SqlQueryOptimiser.Core.Analysis;
using static SqlQueryOptimiser.Infrastructure.ProbeExpression;

namespace SqlQueryOptimiser.Infrastructure;

internal sealed class CardinalityProbes(DependencyAnalysis analysis, IndexScenario scenario)
{
    private sealed record Input(string Alias, string From, string[] Columns, List<CardinalityStage> Stages,
        ObjectReference? Reference, JoinStep? Step);
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    private readonly ExpandedQuery query = analysis.Query;
    private readonly Queue<JoinStep> steps = new(scenario.Plan.Steps);
    private readonly HashSet<ReferenceId> seen = [];
    public static string Table(ObjectName name) => Quote(name.Schema ?? "dbo") + "." + Quote(name.Name);

    public static CardinalityAnalysis Report(IReadOnlyList<CardinalityStage> stages) =>
        new(stages.Where(s => s.Reference != null).Select(s => new RowCount(s.Reference!.Value, s.Estimated, s.Actual)).ToArray(), [])
        { Stages = stages };

    public static CardinalityAnalysis Prepare(DependencyAnalysis analysis)
    {
        var query = analysis.Query;
        if (analysis.Diagnostics.Concat(query.Diagnostics).Any(d => d.Severity != DiagnosticSeverity.Information) ||
            query.References.Any(r => r.Name.Server != null || r.Name.Database != null ||
                query.ResolvedObjects.GetValueOrDefault(r.Id) is not
                {
                    HasSecurityPolicy: false, Name.Server: null,
                    Kind: ObjectKind.Table or ObjectKind.View
                }))
            return Skip("Counts need fully resolved local tables without row-level security or analysis warnings.");
        if (!query.UnderlyingTables.Any()) return Skip("No base table to profile.");
        try
        {
            var scenario = new IndexScenarioOptimiser(new IndexAnalyser()).Evaluate(analysis, []);
            var plan = scenario.Plan;
            if (query.Blocks.HasBoundaries && plan.AggregateSql == null) throw Unsupported();
            var text = query.BindingSql ?? query.Original.Sql;
            if (query.UnderlyingTables.Count() > 1 || plan.AggregateSql != null)
            {
                if (plan.Steps.Count == 0 || plan.Steps.Any(s => s.Union != null)) throw Unsupported();
                text = new OptimisedSqlGenerator().Generate(query, plan).Sql;
            }
            using var reader = new StringReader(text);
            if (new TSql170Parser(true).Parse(reader, out var errors) is not TSqlScript
                {
                    Batches: [
                    {
                        Statements: [SelectStatement
                        {
                            Into: null, WithCtesAndXmlNamespaces: null,
                            QueryExpression: QuerySpecification body
                        }]
                    }]
                } || errors.Count != 0) throw Unsupported();
            var builder = new CardinalityProbes(analysis, scenario);
            var root = builder.Block(body, "Query", true);
            if (builder.steps.Count != 0 || builder.seen.Count != query.UnderlyingTables.Count()) throw Unsupported();
            return Report(root.Stages);
        }
        catch (NotSupportedException error) { return Skip(error.Message); }

        static CardinalityAnalysis Skip(string message) => new([], [new(DiagnosticSeverity.Warning, message)]);
    }

    private static NotSupportedException Unsupported() =>
        new("Counts require a supported SELECT and a matching join plan. Complex subqueries, grouping sets and cross-table filters are skipped.");

    private Input Source(TableReference node)
    {
        if (node is QueryDerivedTable { Alias: { } alias, Columns.Count: 0, QueryExpression: QuerySpecification block })
            return Block(block, alias.Value, false);
        if (node is not NamedTableReference { TemporalClause: null, TableSampleClause: null } table) throw Unsupported();
        var step = steps.Count > 0 ? steps.Dequeue() : null;
        var reference = step == null && query.References.Count == 1 ? query.References[0] :
            query.References.FirstOrDefault(r => r.Id == step?.Reference);
        var label = table.Alias?.Value ?? table.SchemaObject.BaseIdentifier.Value;
        if (reference == null || step?.IsAggregate == true || !seen.Add(reference.Id) ||
            !Names.Equals(label, reference.Alias ?? reference.Name.Name) ||
            !Names.Equals(table.SchemaObject.BaseIdentifier.Value, reference.Name.Name) ||
            query.ResolvedObjects[reference.Id] is not { Kind: ObjectKind.Table } metadata) throw Unsupported();
        return new(label, Table(metadata.Name) + " AS " + Quote(label), metadata.Columns.Select(c => c.Name).ToArray(), [], reference, step);
    }

    private Input Block(QuerySpecification body, string scope, bool root)
    {
        if (body.FromClause?.TableReferences is not [var first] || body.UniqueRowFilter == UniqueRowFilter.Distinct ||
            body.GroupByClause is { GroupByOption: not GroupByOption.None } || body.HavingClause != null ||
            !root && (body.TopRowFilter != null || body.OffsetClause != null)) throw Unsupported();
        var joins = new List<QualifiedJoin>();
        while (first is QualifiedJoin join)
        {
            if (join.QualifiedJoinType is not (QualifiedJoinType.Inner or QualifiedJoinType.LeftOuter)) throw Unsupported();
            joins.Add(join);
            first = join.FirstTableReference;
        }
        joins.Reverse();
        var sources = joins.Select(j => j.SecondTableReference).Prepend(first).Select(Source).ToArray();
        var columns = new Dictionary<string, string[]>(Names);
        foreach (var input in sources)
            if (!columns.TryAdd(input.Alias, input.Columns)) throw Unsupported();
        var filters = new Dictionary<string, List<string>>(Names);
        foreach (var term in AccessConditions.Terms(body.WhereClause?.SearchCondition))
        {
            var predicate = new ProbeExpression(columns, query.Parameters);
            var sql = predicate.Predicate(term);
            if (predicate.Owners.Count != 1) throw Unsupported();
            var owner = predicate.Owners.Single();
            if (!filters.TryGetValue(owner, out var list)) filters[owner] = list = [];
            list.Add(sql);
        }

        var stages = new List<CardinalityStage>();
        var active = new List<string>();
        var from = "";
        var render = new ProbeExpression(columns, query.Parameters);
        for (var i = 0; i < sources.Length; i++)
        {
            var input = sources[i];
            stages.AddRange(input.Stages);
            var local = filters.GetValueOrDefault(input.Alias) ?? [];
            var left = i > 0 && joins[i - 1].QualifiedJoinType == QualifiedJoinType.LeftOuter;
            if (left && local.Count > 0) throw new NotSupportedException("A WHERE predicate on a null-extended input cannot be counted as a local filter.");
            if (input.Reference is { } reference)
            {
                var estimate = scenario.Costs.GetValueOrDefault(reference.Id);
                var metadata = query.ResolvedObjects[reference.Id];
                var label = $"{metadata.Name.Name} {input.Alias}";
                if (local.Count > 1)
                {
                    var terms = AccessConditions.Terms(body.WhereClause?.SearchCondition).ToArray();
                    foreach (var condition in terms)
                    {
                        var term = new ProbeExpression(columns, query.Parameters);
                        var sql = term.Predicate(condition);
                        if (!term.Owners.Contains(input.Alias)) continue;
                        var predicted = PredicateEstimate(reference, metadata, condition);
                        stages.Add(new("Predicate", scope, sql, predicted, Count(input.From, [sql])));
                    }
                }
                var estimated = local.Count == 0 ? metadata.ApproximateTableRows :
                    estimate?.OutputRows ?? (i == 0 ? input.Step?.OutputRows : null);
                stages.Add(new(local.Count == 0 ? "Table" : "Filter", scope, label, estimated, Count(input.From, local), reference.Id));
            }
            active.AddRange(local);
            if (i == 0) from = input.From;
            else
            {
                var on = render.Predicate(joins[i - 1].SearchCondition);
                from += "\n" + (left ? "LEFT" : "INNER") + " JOIN " + input.From + " ON " + on;
                var target = input.Reference == null ? $"Derived table {input.Alias}" :
                    $"{query.ResolvedObjects[input.Reference.Id].Name.Name} {input.Alias}";
                stages.Add(new(left ? "Left join" : "Inner join", scope, target,
                    input.Step?.OutputRows, Count(from, active)));
            }
        }
        var source = " FROM " + from + Where(active);
        JoinStep? aggregate = null;
        if (body.GroupByClause is { } group)
        {
            var keys = group.GroupingSpecifications.Select(g => g is ExpressionGroupingSpecification
            { Expression: ColumnReferenceExpression key } ? render.Column(key) : throw Unsupported()).ToArray();
            if (keys.Length == 0) throw Unsupported();
            source += "\nGROUP BY " + string.Join(", ", keys);
            if (!root && (!steps.TryDequeue(out aggregate) || !aggregate.IsAggregate)) throw Unsupported();
            var predicted = scenario.Plan.Ordering.FirstOrDefault()?.OutputRows ??
                (root ? EstimateJoinedGroups() : aggregate?.OutputRows);
            stages.Add(new("Group by", scope, string.Join(", ", keys), predicted,
                "SELECT COUNT_BIG(*) FROM (SELECT 1 AS n" + source + ") AS grouped_rows;"));
        }
        if (root) return new(scope, "", [], stages, null, null);
        // Only expose direct keys. Aggregate expressions are never copied or evaluated.
        var projection = new Dictionary<string, string>(Names);
        foreach (var item in body.SelectElements.OfType<SelectScalarExpression>())
            if (item.Expression is ColumnReferenceExpression c)
            {
                var column = render.Column(c);
                var name = item.ColumnName?.Value ?? c.MultiPartIdentifier.Identifiers.Last().Value;
                if (!projection.TryAdd(name, column + " AS " + Quote(name))) throw Unsupported();
            }
        if (projection.Count == 0) throw Unsupported();
        return new(scope, "(SELECT " + string.Join(", ", projection.Values) + source + ") AS " + Quote(scope),
            projection.Keys.ToArray(), stages, null, aggregate);
    }

    private long? PredicateEstimate(ObjectReference reference, ObjectMetadata table, BooleanExpression condition)
    {
        var dependency = analysis.Dependencies.FirstOrDefault(d => d.Reference == reference.Id);
        if (dependency == null) return null;
        var predicates = new List<ColumnPredicate>();
        BoundColumn? Bind(ColumnReferenceExpression c)
        {
            var name = c.MultiPartIdentifier?.Identifiers.LastOrDefault()?.Value;
            var column = table.Columns.FirstOrDefault(k => Names.Equals(k.Name, name));
            return column == null ? null : new(reference.Id, column.Name);
        }
        new PredicateReader(Bind, (_, p) => predicates.Add(p), query.Parameters).Read(condition);
        if (predicates.Count == 0) return null;
        // Filtered indexes proven for the whole conjunction may be unsafe for a term in isolation.
        var unrestricted = table with { Indexes = table.Indexes.Where(i => i.FilterPredicate == null).ToArray() };
        return new FilterCostEstimator(new IndexAnalyser()).Estimate(unrestricted, dependency, predicates).OutputRows;
    }

    // Multi-table grouping keys may have no single index order. Estimate their domain
    // from the same leading-key densities used for join planning.
    private double? EstimateJoinedGroups()
    {
        if (scenario.Plan.Steps.LastOrDefault() is not { } last || query.Blocks.HasBoundaries) return null;
        var rows = last.OutputRows;
        double domain = 1;
        var found = false;
        foreach (var dependency in analysis.Dependencies)
        {
            var table = query.ResolvedObjects[dependency.Reference];
            var keys = dependency.Columns.Where(c => c.Uses.Contains(ColumnUse.Grouping)).ToArray();
            if (keys.Length == 0) continue;
            found = true;
            if (table.ApproximateTableRows is not > 0) return null;
            var fixedKeys = analysis.Conditions.Where(c => c.Target == dependency.Reference && c.Join == null &&
                c.Alternatives.Count == 0 && c.Predicates is [{ Kind: PredicateKind.Equality }])
                .Select(c => c.Predicates[0].Column).ToHashSet(Names);
            double combinations = 1;
            foreach (var key in keys.Where(k => !fixedKeys.Contains(k.Name)))
            {
                if (AggregateCost.Frequency(table, key.Name) is not double frequency || frequency <= 0) return null;
                combinations *= table.ApproximateTableRows.Value / frequency;
            }
            domain *= Math.Min(combinations, table.ApproximateTableRows.Value);
        }
        return found ? AggregateCost.Groups(rows, domain) : null;
    }

    private static string Where(IReadOnlyList<string> terms) =>
        terms.Count == 0 ? "" : "\nWHERE " + string.Join(" AND ", terms);
    private static string Count(string from, IReadOnlyList<string> filters) =>
        "SELECT COUNT_BIG(*) FROM " + from + Where(filters) + ";";
}
