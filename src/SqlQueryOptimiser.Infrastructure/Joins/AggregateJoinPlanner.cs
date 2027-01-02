using Microsoft.SqlServer.TransactSql.ScriptDom;
using SqlQueryOptimiser.Core.Analysis;

namespace SqlQueryOptimiser.Infrastructure;

/// <summary>Cost a single grouped input reached by an equality on a unique driver key.</summary>
internal sealed class AggregateJoinPlanner
{
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    private sealed record Key(string Alias, string Name, ColumnReferenceExpression Expression);
    private sealed record Link(Key A, Key B, QualifiedJoin Join);
    private sealed record Source(NamedTableReference Node, ObjectMetadata Table, ObjectDependency Dependency)
    {
        public string Label => $"{Table.Name.Name} {Alias(Node)}";
    }
    private sealed record Operation(TableReference Node, QualifiedJoin? Join, JoinStep Step);
    private sealed record Route(List<Operation> Parts, double Rows)
    {
        public double Pages => Parts.Sum(p => p.Step.Pages);
    }

    private readonly Dictionary<NamedTableReference, Source> sources = [];
    private readonly List<JoinStep> steps = [];
    private readonly bool push;
    private readonly string literal;
    private AggregateJoinPlanner(bool push, string literal) => (this.push, this.literal) = (push, literal);

    public static JoinPlan? TryPlan(DependencyAnalysis analysis)
    {
        var query = analysis.Query;
        if (!query.Blocks.Blocks.Any(b => b.Kind == BlockKind.Derived)) return null;
        var probe = Build(analysis, true);
        if (probe == null) return null;
        var probeGroup = probe.Steps.Single(s => s.IsAggregate);
        var scan = Build(analysis, false, probeGroup.OutputRows);
        if (scan == null) return null;
        var best = probe.Pages <= scan.Pages ? probe : scan;
        var rows = best.Steps.Single(s => s.IsAggregate).OutputRows;
        var summary = $"Estimated logical reads · filtered loops {probe.Pages:N1} vs full aggregate hash {scan.Pages:N1}. " +
            $"Chosen {best.Pages:N1} pages · {rows:N1} matching groups. Uniform distinct values, no spills or CPU cost.";
        if (best.Ordering.FirstOrDefault() is { } grouping)
            summary += $" {grouping.Aggregation} aggregate inside the derived table.";
        double BlockReads(JoinPlan plan) => plan.Steps.Skip(1).TakeWhile(s => !s.IsAggregate).Sum(s => s.Pages);
        return best with
        {
            Summary = summary,
            Steps = best.Steps.Select(s => !s.IsAggregate ? s :
            s with { LoopPages = BlockReads(probe), HashPages = BlockReads(scan) }).ToArray()
        };
    }

    private static JoinPlan? Build(DependencyAnalysis analysis, bool push, double? matchingGroups = null)
    {
        var query = analysis.Query;
        using var input = new StringReader(query.ExpandedSql);
        if (new TSql170Parser(true).Parse(input, out var errors) is not TSqlScript
            {
                Batches: [
                {
                    Statements: [SelectStatement
                    {
                        Into: null, WithCtesAndXmlNamespaces: null, OptimizerHints.Count: 0,
                        QueryExpression: QuerySpecification
                        {
                            FromClause.TableReferences: [var root],
                            WhereClause.SearchCondition: BooleanComparisonExpression
                            {
                                ComparisonType: BooleanComparisonType.Equals,
                                FirstExpression: ColumnReferenceExpression filter, SecondExpression: var value
                            },
                            GroupByClause: null, TopRowFilter: null
                        }
                    } select]
                }]
            } || errors.Count != 0 ||
            Read(filter) is not { } driverKey) return null;
        var estimate = value switch
        {
            IntegerLiteral number => number.Value,
            VariableReference variable => query.Parameters.Estimate(variable.Name),
            _ => null
        };
        if (!int.TryParse(estimate, out _)) return null;
        var outer = Chain(root);
        if (outer.Start is not NamedTableReference driver || !Names.Equals(Alias(driver), driverKey.Alias) ||
            outer.Joins.Count == 0 || outer.Joins.Any(j => j.QualifiedJoinType != QualifiedJoinType.Inner || j.JoinHint != JoinHint.None) ||
            outer.Joins[0].SecondTableReference is not QueryDerivedTable
            {
                Columns.Count: 0,
                QueryExpression: QuerySpecification
                {
                    GroupByClause:
                    {
                        GroupByOption: GroupByOption.None,
                        GroupingSpecifications.Count: 2
                    } group, WhereClause: null, HavingClause: null, TopRowFilter: null,
                    FromClause.TableReferences: [var bodyRoot]
                } body
            } derived ||
            !Simple(body) || Equality(outer.Joins[0]) is not { } on ||
            Other(on, driverKey) is not { } output || !Names.Equals(output.Alias, Alias(derived)) ||
            Projection(body, output.Name) is not { } key) return null;

        var groups = group.GroupingSpecifications.Select(g => Read((g as ExpressionGroupingSpecification)?.Expression)).ToArray();
        if (groups.Any(g => g == null) || groups.Count(g => Same(g!, key)) != 1) return null;
        var second = groups.First(g => !Same(g!, key))!;
        var planner = new AggregateJoinPlanner(push, estimate);
        if (!planner.Bind(analysis, select) || !planner.sources.TryGetValue(driver, out var first) ||
            !first.Table.Indexes.Any(i => i.IsUnique && !i.IsDisabled && i.FilterPredicate == null &&
                i.OrderedKeys.Count == 1 && AggregateCost.Leading(i, driverKey.Name))) return null;
        var type = Type(first, driverKey);
        if (type is not ("int" or "bigint" or "smallint" or "tinyint")) return null;
        var start = AggregateCost.Access(first.Table, first.Dependency, first.Label, driverKey.Name, 1, 1, true,
            $"{driverKey.Alias}.{driverKey.Name} = {estimate}");
        if (start == null) return null;
        planner.Add(driver, null, start);
        var chain = Chain(bodyRoot);
        var nodes = chain.Joins.Select(j => j.SecondTableReference).Prepend(chain.Start).ToArray();
        var anchor = nodes.FirstOrDefault(n => Names.Equals(Alias(n), key.Alias));
        if (anchor == null || nodes.Any(n => n != anchor && n is not NamedTableReference) ||
            chain.Joins.Any(j => j.QualifiedJoinType != QualifiedJoinType.Inner)) return null;
        var grouped = nodes.OfType<NamedTableReference>().FirstOrDefault(n => Names.Equals(Alias(n), second.Alias));
        if (grouped == null || !planner.sources.TryGetValue(grouped, out var groupTable) ||
            Distinct(groupTable, second) is not double distinct) return null;

        Route? prefix = null;
        Source origin;
        Key baseKey;
        if (anchor is QueryDerivedTable
            {
                Columns.Count: 0, QueryExpression: QuerySpecification
                { GroupByClause: null, WhereClause: null, HavingClause: null, TopRowFilter: null, FromClause.TableReferences: [var viewRoot] } view
            })
        {
            if (!Simple(view) || Projection(view, key.Name) is not { } projected ||
                view.SelectElements.Any(e => e is not SelectScalarExpression { Expression: ColumnReferenceExpression })) return null;
            var inner = Chain(viewRoot);
            var target = inner.Joins.Select(j => j.SecondTableReference).Prepend(inner.Start)
                .OfType<NamedTableReference>().FirstOrDefault(n => Names.Equals(Alias(n), projected.Alias));
            if (target == null || !planner.sources.TryGetValue(target, out var source)) return null;
            origin = source;
            baseKey = projected;
            var route = planner.Search(viewRoot, target, projected, null);
            if (route == null) return null;
            planner.Emit(view, route, Alias(anchor));
            if (push) Restrict(view, projected, value);
            prefix = new([new(anchor, null, new(0, source.Dependency.Reference, "", "", "", "", route.Rows, 0))], route.Rows);
        }
        else if (anchor is NamedTableReference named && planner.sources.TryGetValue(named, out var source))
        {
            origin = source;
            baseKey = key;
        }
        else return null;
        if (Type(origin, baseKey) != type || Distinct(origin, baseKey) is not double clients) return null;
        var path = planner.Search(bodyRoot, anchor, key, prefix);
        if (path == null) return null;
        planner.Emit(body, path, Alias(derived));
        if (push) Restrict(body, key, value);
        var perKey = push ? path.Rows : path.Rows / clients;
        var groupsPerKey = AggregateCost.Groups(perKey, distinct);
        var matches = matchingGroups ?? groupsPerKey;
        var produced = push ? matches : Math.Max(matches, groupsPerKey * clients);
        var algorithm = push ? "Nested loops" : "Hash join";
        outer.Joins[0].JoinHint = push ? JoinHint.Loop : JoinHint.Hash;
        planner.steps.Add(new JoinStep(0, origin.Dependency.Reference, $"GROUP BY → {Alias(derived)}", algorithm, "",
            push ? "Filtered aggregate" : "Full aggregate", matches, 0,
            Condition: $"{path.Rows:N1} input → {produced:N1} groups · {second.Name} NDV {distinct:N1} · {matches:N1} matching")
        { IsAggregate = true, RowsRead = path.Rows });
        foreach (var join in outer.Joins.Skip(1))
        {
            if (join.SecondTableReference is not NamedTableReference next || Equality(join) is not { } link ||
                !planner.sources.TryGetValue(next, out var table)) return null;
            var (from, to) = Names.Equals(link.B.Alias, Alias(next)) ? (link.A, link.B) : (link.B, link.A);
            if (!Names.Equals(to.Alias, Alias(next)) || !Names.Equals(from.Alias, Alias(derived)) ||
                Projection(body, from.Name) is not { } projected || !Same(projected, second) ||
                Type(groupTable, second) != Type(table, to)) return null;
            var access = Probe(table, to, from, matches, false);
            if (access == null) return null;
            planner.Add(next, join, access);
            matches = access.OutputRows;
        }
        OrderAlternative[] ordering = [];
        if (select.QueryExpression is QuerySpecification { OrderByClause: null, UniqueRowFilter: not UniqueRowFilter.Distinct }
            && body.SelectElements.OfType<SelectScalarExpression>().All(s => s.Expression is ColumnReferenceExpression
                or FunctionCall { UniqueRowFilter: not UniqueRowFilter.Distinct, WithinGroupClause: null, OverClause: null }))
        {
            var inside = planner.steps.Skip(1).TakeWhile(s => !s.IsAggregate).ToArray();
            var driverStep = inside[0];
            var index = origin.Table.Indexes.FirstOrDefault(i => i.Name == driverStep.Index);
            var groupedInput = origin == groupTable && driverStep.Reference == origin.Dependency.Reference && index != null &&
                inside.Skip(1).All(s => s.Algorithm == "Nested loops") &&
                new OrderRequirement(driverStep.Reference, push ? [baseKey.Name] : [], [baseKey.Name, second.Name], [], false)
                    .Match(index, origin.Table).GroupedInput;
            var width = 12d + inside.Sum(s =>
            {
                var dependency = analysis.Dependencies.First(d => d.Reference == s.Reference);
                return query.ResolvedObjects[s.Reference].Columns.Where(c => dependency.Columns.Any(k => c.Name == k.Name))
                    .Sum(c => c.AverageBytes ?? Math.Max(1, IndexSizeEstimator.MaxBytes(c)));
            });
            ordering = OrderAlternative.ForDerivedInput(driverStep, groupedInput, path.Rows, produced,
                inside.Sum(s => s.Pages), width, Alias(derived));
            select.OptimizerHints.Add(new OptimizerHint { HintKind = groupedInput ? OptimizerHintKind.OrderGroup : OptimizerHintKind.HashGroup });
        }
        select.OptimizerHints.Add(new OptimizerHint { HintKind = OptimizerHintKind.ForceOrder });
        var sql = OptimisedSqlGenerator.Format(select).Sql;
        if (sql.Length == 0) return null;
        return new("", planner.steps.Select((s, i) => s with { Number = i + 1 }).ToArray()) { AggregateSql = sql, Ordering = ordering };
    }

    private bool Bind(DependencyAnalysis analysis, SelectStatement select)
    {
        var query = analysis.Query;
        var references = query.References.Where(r => r.ExpandedFrom == null)
            .SelectMany(r => query.ResolvedObjects.GetValueOrDefault(r.Id)?.Kind == ObjectKind.View
                ? query.References.Where(c => c.ExpandedFrom == r.Id) : new[] { r }).ToArray();
        var sites = ReferenceVisitor.Collect(select, Names);
        if (!sites.Select(s => (s.Name, s.Alias)).SequenceEqual(references.Select(r => (r.Name, r.Alias)))) return false;
        foreach (var (site, r) in sites.Zip(references))
        {
            if (site.Node is not NamedTableReference { TableHints.Count: 0, TemporalClause: null, TableSampleClause: null } node ||
                query.ResolvedObjects.GetValueOrDefault(r.Id) is not { Kind: ObjectKind.Table, HasSecurityPolicy: false } table ||
                analysis.Dependencies.FirstOrDefault(d => d.Reference == r.Id) is not { } dep) return false;
            sources[node] = new(node, table, dep);
        }
        return true;
    }

    // Reorder only the connected inner prefix. The outer suffix stays in its original order.
    private Route? Search(TableReference root, TableReference anchor, Key key, Route? prefix)
    {
        var (start, joins) = Chain(root);
        var inner = joins.TakeWhile(j => j.QualifiedJoinType == QualifiedJoinType.Inner).ToArray();
        var nodes = inner.Select(j => j.SecondTableReference).Prepend(start).ToArray();
        if (nodes.Length > 12 || !nodes.Contains(anchor) || joins.Any(j => j.JoinHint != JoinHint.None) ||
            joins.Skip(inner.Length).Any(j => j.QualifiedJoinType != QualifiedJoinType.LeftOuter) ||
            nodes.Select(Alias).Distinct(Names).Count() != nodes.Length) return null;
        var edges = inner.Select(Equality).OfType<Link>().ToArray();
        if (edges.Length != inner.Length) return null;
        var states = new Route?[1 << nodes.Length];
        for (var i = 0; i < nodes.Length; i++)
        {
            var node = nodes[i];
            if ((push || prefix != null) && node != anchor) continue;
            if (prefix != null) { states[1 << i] = prefix; continue; }
            if (node is not NamedTableReference table || !sources.TryGetValue(table, out var source)) return null;
            var rows = push ? AggregateCost.Frequency(source.Table, key.Name, literal) : source.Table.ApproximateTableRows;
            if (rows == null) continue;
            var access = AggregateCost.Access(source.Table, source.Dependency, source.Label, push ? key.Name : null,
                1, rows.Value, true, push ? $"{key.Alias}.{key.Name} = {literal}" : "Full input");
            if (access != null) states[1 << i] = new([new(node, null, access)], rows.Value);
        }
        for (var mask = 1; mask < states.Length; mask++)
        {
            if (states[mask] is not { } route) continue;
            foreach (var edge in edges)
            {
                bool Has(Key k) => route.Parts.Any(p => Names.Equals(Alias(p.Node), k.Alias));
                if (Has(edge.A) == Has(edge.B)) continue;
                var (from, to) = Has(edge.A) ? (edge.A, edge.B) : (edge.B, edge.A);
                var i = Array.FindIndex(nodes, n => Names.Equals(Alias(n), to.Alias));
                if (i < 0 || nodes[i] is not NamedTableReference table || !sources.TryGetValue(table, out var source)) continue;
                var known = push && Same(from, key) ? literal : null;
                var left = route.Parts.First(p => Names.Equals(Alias(p.Node), from.Alias)).Node;
                Source? previous = left is NamedTableReference named ? sources[named] : null;
                if (previous != null && Type(previous, from) != Type(source, to)) continue;
                var step = Probe(source, to, from, route.Rows, false, known, previous);
                if (step == null) continue;
                var next = mask | (1 << i);
                var candidate = new Route([.. route.Parts, new(table, edge.Join, step)], step.OutputRows);
                if (states[next] is not { } prior || candidate.Pages < prior.Pages ||
                    candidate.Pages == prior.Pages && candidate.Rows < prior.Rows) states[next] = candidate;
            }
        }
        if (states[^1] is not { } best) return null;
        foreach (var join in joins.Skip(inner.Length))
        {
            if (join.SecondTableReference is not NamedTableReference table || !sources.TryGetValue(table, out var source) ||
                Equality(join) is not { } edge) return null;
            var (from, to) = Names.Equals(edge.A.Alias, Alias(table)) ? (edge.B, edge.A) : (edge.A, edge.B);
            if (!Names.Equals(to.Alias, Alias(table))) return null;
            var step = Probe(source, to, from, best.Rows, true);
            if (step == null) return null;
            best = new([.. best.Parts, new(table, join, step)], step.OutputRows);
        }
        return best;
    }

    private static JoinStep? Probe(Source source, Key to, Key from, double rows, bool outer, string? known = null, Source? previous = null)
    {
        var frequency = AggregateCost.Frequency(source.Table, to.Name, known);
        if (frequency == null) return null;
        var condition = $"{from.Alias}.{from.Name} = {to.Alias}.{to.Name}";
        var step = AggregateCost.Access(source.Table, source.Dependency, source.Label, to.Name, rows,
            frequency.Value, false, condition);
        if (step == null || !double.IsFinite(step.OutputRows)) return null;
        if (outer) return step with { OutputRows = Math.Max(rows, step.OutputRows), Condition = "LEFT · " + condition };
        // Rows visited per successful seek can exceed average matches per source row.
        if (known == null && previous != null && Distinct(previous, from) is > 0 and double domain &&
            source.Table.ApproximateTableRows is long total)
            return step with { OutputRows = rows * Math.Min(frequency.Value, total / domain) };
        return step;
    }

    private void Add(NamedTableReference table, QualifiedJoin? join, JoinStep step)
    {
        steps.Add(step);
        OptimisedSqlGenerator.ApplyAccess(table, step.Index, step.Access.StartsWith("Seek", StringComparison.Ordinal));
        if (join != null) join.JoinHint = step.Algorithm == "Nested loops" ? JoinHint.Loop : JoinHint.Hash;
    }

    private void Emit(QuerySpecification spec, Route route, string scope)
    {
        var tree = route.Parts[0].Node;
        foreach (var part in route.Parts)
        {
            if (part.Node is not NamedTableReference table) continue;
            Add(table, part.Join, part.Step with { Scope = scope });
            if (part.Join is not { } join) continue;
            tree = new QualifiedJoin
            {
                FirstTableReference = tree,
                SecondTableReference = table,
                JoinHint = join.JoinHint,
                QualifiedJoinType = join.QualifiedJoinType,
                SearchCondition = join.SearchCondition
            };
        }
        spec.FromClause.TableReferences[0] = tree;
    }

    private static bool Simple(QuerySpecification spec)
    {
        var guard = new Guard();
        spec.Accept(guard);
        return !guard.Unsafe && spec.UniqueRowFilter != UniqueRowFilter.Distinct;
    }

    private sealed class Guard : TSqlFragmentVisitor
    {
        public bool Unsafe { get; private set; }
        public override void Visit(OverClause node) => Unsafe = true;
        public override void Visit(ScalarSubquery node) => Unsafe = true;
        public override void Visit(SelectStarExpression node) => Unsafe = true;
    }

    private static void Restrict(QuerySpecification spec, Key key, ScalarExpression value) =>
        spec.WhereClause = new WhereClause
        {
            SearchCondition = new BooleanComparisonExpression
            { FirstExpression = key.Expression, SecondExpression = value, ComparisonType = BooleanComparisonType.Equals }
        };

    private static string? Type(Source source, Key key) =>
        source.Table.Columns.FirstOrDefault(c => Names.Equals(c.Name, key.Name))?.SqlType;
    private static double? Distinct(Source source, Key key) =>
        AggregateCost.Frequency(source.Table, key.Name) is > 0 and var frequency
            ? source.Table.ApproximateTableRows / frequency : null;
    private static bool Same(Key a, Key b) => Names.Equals(a.Alias, b.Alias) && Names.Equals(a.Name, b.Name);
    private static Key? Other(Link link, Key key) => Same(link.A, key) ? link.B : Same(link.B, key) ? link.A : null;
    private static Key? Read(ScalarExpression? e) =>
        e is ColumnReferenceExpression { Collation: null, MultiPartIdentifier.Identifiers: [var a, var b] } column
            ? new(a.Value, b.Value, column) : null;
    private static Key? Projection(QuerySpecification spec, string output)
    {
        foreach (var item in spec.SelectElements.OfType<SelectScalarExpression>())
            if (Read(item.Expression) is { } key && Names.Equals(item.ColumnName?.Value ?? key.Name, output)) return key;
        return null;
    }
    private static string Alias(TableReference node) => (node as TableReferenceWithAlias)?.Alias?.Value ??
        (node as NamedTableReference)?.SchemaObject.BaseIdentifier.Value ?? "";
    private static Link? Equality(QualifiedJoin join)
    {
        var terms = AccessConditions.Terms(join.SearchCondition).ToArray();
        if (terms.Length == 0 || terms.Length != 1 && join.QualifiedJoinType != QualifiedJoinType.LeftOuter) return null;
        return terms[0] is BooleanComparisonExpression { ComparisonType: BooleanComparisonType.Equals } cmp &&
            Read(cmp.FirstExpression) is { } a && Read(cmp.SecondExpression) is { } b ? new(a, b, join) : null;
    }
    private static (TableReference Start, List<QualifiedJoin> Joins) Chain(TableReference root)
    {
        var joins = new List<QualifiedJoin>();
        while (root is QualifiedJoin join)
        {
            joins.Add(join);
            root = join.FirstTableReference;
        }
        joins.Reverse();
        return (root, joins);
    }
}
