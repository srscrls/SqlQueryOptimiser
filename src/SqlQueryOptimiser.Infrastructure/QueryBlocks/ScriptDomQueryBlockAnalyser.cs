using Microsoft.SqlServer.TransactSql.ScriptDom;
using SqlQueryOptimiser.Core.Analysis;

namespace SqlQueryOptimiser.Infrastructure;

public sealed class ScriptDomQueryBlockAnalyser(StringComparer? identifierComparer = null,
    IMaterialisationPlanner? planner = null, int previewLimit = 12) : IQueryBlockAnalyser
{
    public ExpandedQuery Analyse(ExpandedQuery query)
    {
        if (query.Blocks.Blocks.Count > 0) return query;
        var comparer = identifierComparer ?? StringComparer.OrdinalIgnoreCase;
        var sql = query.BindingSql ?? query.Original.Sql;
        using var input = new StringReader(sql);
        if (new TSql170Parser(true).Parse(input, out var errors) is not TSqlScript
            { Batches: [{ Statements: [SelectStatement select] }] } || errors.Count != 0) return query;
        var sites = ReferenceVisitor.Collect(select, comparer);
        var refs = query.References.Where(r => r.ExpandedFrom == null).ToArray();
        if (!sites.Select(s => s.Name).SequenceEqual(refs.Select(r => r.Name))) return query;
        var mapping = sites.Zip(refs).ToDictionary(x => x.First.Node, x => x.Second);
        var blocks = new Reader(query, sql, mapping, comparer).Read(select);
        var report = new BlockReport(blocks, null, [], blocks.Count > 1);
        if (blocks.Count > 1)
            report = (planner ?? new SqlMaterialisationPlanner(comparer)).Plan(query, report);
        if (blocks.Count == 2 && refs.Length == query.References.Count &&
            refs.All(r => query.ResolvedObjects.GetValueOrDefault(r.Id)?.Kind == ObjectKind.Table))
        {
            var rewritten = BlockRewriter.TryRewrite(query, select, mapping, report, comparer);
            return rewritten with { Blocks = BlockStrategyPlanner.Add(query, rewritten.Blocks, comparer, previewLimit) };
        }
        return query with { Blocks = BlockStrategyPlanner.Add(query, report, comparer, previewLimit) };
    }

    private sealed record Source(BlockInput Input, IReadOnlyList<BlockColumn> Columns,
        IReadOnlyList<string> Key, ObjectReference? Reference = null, ObjectMetadata? Table = null);

    private sealed class Scope(Scope? parent, StringComparer comparer)
    {
        public List<Source> Sources { get; } = [];
        public HashSet<string> Outer { get; } = new(comparer);
        public List<string> Notes { get; } = [];

        public void NullExtend(int start, int end)
        {
            for (var i = start; i < end; i++)
                Sources[i] = Sources[i] with
                {
                    Columns = Sources[i].Columns.Select(c => c with { Nullable = true }).ToArray()
                };
        }

        public (Source Source, BlockColumn Column)? Resolve(ColumnReferenceExpression expression)
        {
            var parts = expression.MultiPartIdentifier?.Identifiers;
            if (parts is not { Count: > 0 }) return null;
            var alias = parts.Count > 1 ? parts[^2].Value : null;
            var local = Sources.Where(s => alias == null || comparer.Equals(alias, s.Input.Alias)).ToArray();
            var matches = local.SelectMany(s => s.Columns.Where(c => comparer.Equals(c.Name, parts[^1].Value))
                .Select(c => (s, c))).Take(2).ToArray();
            if (matches.Length == 1) return matches[0];
            if (matches.Length > 1 || alias != null && local.Length > 0) return null;
            var outer = parent?.Resolve(expression);
            if (outer != null) Outer.Add($"{outer.Value.Source.Input.Alias}.{outer.Value.Column.Name}");
            return outer;
        }
    }

    private sealed class Reader(ExpandedQuery query, string sql, Dictionary<TSqlFragment, ObjectReference> mapping,
        StringComparer comparer)
    {
        private readonly List<QueryBlock> blocks = [];
        private readonly Dictionary<string, QueryBlock> ctes = new(comparer);
        private readonly Dictionary<int, int> uses = [];
        private int nextId;

        public IReadOnlyList<QueryBlock> Read(SelectStatement select)
        {
            var root = ++nextId;
            if (select.WithCtesAndXmlNamespaces is { } clause)
                foreach (var cte in clause.CommonTableExpressions)
                    ctes[cte.ExpressionName.Value] = Build(cte.QueryExpression, root, BlockKind.Cte,
                        cte.ExpressionName.Value, null, cte.Columns);
            Build(select.QueryExpression, null, BlockKind.Main, "Main query", null, id: root);
            return blocks.OrderBy(b => b.Id).Select(b => b.Kind == BlockKind.Cte
                ? b with { References = uses.GetValueOrDefault(b.Id) } : b).ToArray();
        }

        private string Text(TSqlFragment fragment) => sql.Substring(fragment.StartOffset, fragment.FragmentLength);

        private QueryBlock Build(QueryExpression expression, int? parent, BlockKind kind, string name,
            Scope? outer, IList<Identifier>? names = null, int? id = null)
        {
            var number = id ?? ++nextId;
            var scope = new Scope(outer, comparer);
            var columns = new List<BlockColumn>();
            var key = new List<string>();
            long? input = null, filtered = null, rows = null;
            var body = expression;
            while (body is QueryParenthesisExpression parens) body = parens.QueryExpression;
            if (body is BinaryQueryExpression set)
            {
                var a = Build(set.FirstQueryExpression, number, BlockKind.Branch, "Left branch", outer);
                var b = Build(set.SecondQueryExpression, number, BlockKind.Branch, "Right branch", outer);
                foreach (var branch in new[] { a, b })
                {
                    scope.Outer.UnionWith(branch.OuterColumns);
                    scope.Sources.Add(Virtual(branch.Name, branch));
                }
                foreach (var (left, right) in a.Columns.Zip(b.Columns))
                    columns.Add(new(left.Name, left.Type == right.Type ? left.Type : "unknown",
                        left.Bytes is int x && right.Bytes is int y ? Math.Max(x,y) : null,
                        left.Nullable | right.Nullable, left.Origins.Union(right.Origins, comparer).ToArray()));
                input = filtered = BlockEstimates.Ceiling((double?)a.OutputRows + b.OutputRows);
                if (set.All && set.BinaryQueryExpressionType == BinaryQueryExpressionType.Union) rows = input;
                scope.Notes.Add(rows == null ? "Set overlap unknown." : "UNION ALL adds both inputs.");
            }
            else if (body is QuerySpecification spec)
            {
                input = spec.FromClause == null ? 1 : null;
                if (spec.FromClause != null)
                    foreach (var source in spec.FromClause.TableReferences)
                    {
                        var count = Bind(source, scope, number);
                        input = spec.FromClause.TableReferences.Count == 1 ? count : null;
                    }

                var visitor = new Expressions(this, scope, number);
                spec.Accept(visitor);
                var projected = new Dictionary<string, string>(comparer);
                foreach (var element in spec.SelectElements)
                {
                    if (element is SelectStarExpression star)
                    {
                        foreach (var source in scope.Sources.Where(s => star.Qualifier == null ||
                            comparer.Equals(star.Qualifier.Identifiers.Last().Value, s.Input.Alias)))
                            foreach (var column in source.Columns)
                            {
                                projected[column.Name] = OutputName(column.Name);
                                columns.Add(column with { Name = projected[column.Name] });
                            }
                    }
                    else if (element is SelectScalarExpression item)
                    {
                        var direct = item.Expression is ColumnReferenceExpression col ? scope.Resolve(col)?.Column : null;
                        var label = OutputName(item.ColumnName?.Value ?? direct?.Name ?? $"Expression {columns.Count + 1}");
                        if (direct != null) projected[direct.Name] = label;
                        columns.Add(direct is null ? visitor.Describe(item.Expression, label) : direct with { Name = label });
                    }
                }
                string OutputName(string fallback) => names != null && columns.Count < names.Count
                    ? names[columns.Count].Value : fallback;

                filtered = Filter(scope, input, spec.WhereClause?.SearchCondition);
                rows = filtered;
                if (spec.GroupByClause is { } group)
                {
                    var keys = group.GroupingSpecifications.Select(g => g is ExpressionGroupingSpecification
                        { Expression: ColumnReferenceExpression c } ? scope.Resolve(c)?.Column : null).ToArray();
                    rows = group.GroupByOption == GroupByOption.None
                        ? BlockEstimates.Groups(filtered, keys.Select(k => k?.DistinctValues)) : null;
                    if (scope.Sources.Count == 1 && keys.All(k => k != null && projected.ContainsKey(k.Name)) &&
                        group.GroupByOption == GroupByOption.None)
                        key.AddRange(keys.Select(k => projected[k!.Name]));
                    scope.Notes.Add("Groups use independent distinct counts capped by filtered rows.");
                }
                else if (visitor.Aggregate)
                {
                    rows = 1;
                    scope.Notes.Add("Scalar aggregate produces one row.");
                }
                else if (scope.Sources is [var single] && single.Key.All(projected.ContainsKey))
                    key.AddRange(single.Key.Select(k => projected[k]));

                if (spec.UniqueRowFilter == UniqueRowFilter.Distinct && key.Count == 0)
                {
                    rows = BlockEstimates.Groups(rows, columns.Select(c => c.DistinctValues));
                    key.AddRange(columns.Select(c => c.Name));
                    scope.Notes.Add("DISTINCT uses projected distinct counts.");
                }
                if (spec.HavingClause != null) rows = null;
                if (spec.TopRowFilter is { } top)
                {
                    rows = !top.Percent && !top.WithTies && top.Expression is IntegerLiteral literal &&
                        long.TryParse(literal.Value, out var limit) && rows.HasValue ? Math.Min(rows.Value, limit) : null;
                    scope.Notes.Add("TOP limits output.");
                }
            }
            if (body.OffsetClause != null || expression.OffsetClause != null || body.ForClause != null) rows = null;
            if (scope.Outer.Count > 0) scope.Notes.Add("Per outer invocation.");
            if (rows == null) scope.Notes.Add("Insufficient statistics or unsupported operator.");
            if (scope.Notes.Count == 0) scope.Notes.Add("Projected input cardinality.");
            var block = new QueryBlock(number, parent, kind, name, Text(expression),
                scope.Sources.Select(s => s.Input).ToArray(), columns, key, scope.Outer.ToArray(), 1,
                input, filtered, rows, string.Join(" ", scope.Notes)) { StartOffset = expression.StartOffset };
            blocks.Add(block);
            return block;
        }

        private static Source Virtual(string alias, QueryBlock block) =>
            new(new(alias, block.Name, block.Id, block.OutputRows), block.Columns, block.UniqueKey);

        private long? Bind(TableReference node, Scope scope, int parent, bool apply = false)
        {
            if (node is JoinParenthesisTableReference p) return Bind(p.Join, scope, parent);
            if (node is JoinTableReference join)
            {
                var start = scope.Sources.Count;
                var left = Bind(join.FirstTableReference, scope, parent);
                var split = scope.Sources.Count;
                var lateral = join is UnqualifiedJoin { UnqualifiedJoinType: UnqualifiedJoinType.CrossApply or UnqualifiedJoinType.OuterApply };
                var right = Bind(join.SecondTableReference, scope, parent, lateral);
                if (join is QualifiedJoin { QualifiedJoinType: QualifiedJoinType.RightOuter or QualifiedJoinType.FullOuter })
                    scope.NullExtend(start, split);
                if (join is QualifiedJoin { QualifiedJoinType: QualifiedJoinType.LeftOuter or QualifiedJoinType.FullOuter } or
                    UnqualifiedJoin { UnqualifiedJoinType: UnqualifiedJoinType.OuterApply })
                    scope.NullExtend(split, scope.Sources.Count);
                if (join is UnqualifiedJoin simple)
                    return BlockEstimates.Ceiling((double?)left * (simple.UnqualifiedJoinType == UnqualifiedJoinType.OuterApply &&
                        right == 0 ? 1 : right));
                if (join is not QualifiedJoin { SearchCondition: BooleanComparisonExpression
                    { ComparisonType: BooleanComparisonType.Equals, FirstExpression: ColumnReferenceExpression a,
                        SecondExpression: ColumnReferenceExpression b } } qualified) return null;
                var x = scope.Resolve(a);
                var y = scope.Resolve(b);
                if (x?.Column.DistinctValues is not > 0 || y?.Column.DistinctValues is not > 0 ||
                    left == null || right == null) return null;
                var first = scope.Sources.IndexOf(x.Value.Source);
                var second = scope.Sources.IndexOf(y.Value.Source);
                if (first < start || second < start || (first < split) == (second < split)) return null;
                var matches = BlockEstimates.Ceiling((double?)left * right /
                    Math.Max(x.Value.Column.DistinctValues.Value, y.Value.Column.DistinctValues.Value));
                scope.Notes.Add("Equality join assumes uniform values and overlapping keys.");
                return qualified.QualifiedJoinType switch
                {
                    QualifiedJoinType.LeftOuter => matches < left ? left : matches,
                    QualifiedJoinType.RightOuter => matches < right ? right : matches,
                    QualifiedJoinType.FullOuter => null,
                    _ => matches
                };
            }
            var alias = (node as TableReferenceWithAlias)?.Alias?.Value;
            Source source;
            if (node is QueryDerivedTable derived)
            {
                var child = Build(derived.QueryExpression, parent, apply ? BlockKind.Apply : BlockKind.Derived,
                    alias ?? "Derived", apply ? scope : null, derived.Columns);
                source = Virtual(child.Name, child);
            }
            else if (node is NamedTableReference named && named.SchemaObject.Identifiers.Count == 1 &&
                ctes.TryGetValue(named.SchemaObject.BaseIdentifier.Value, out var cte))
            {
                uses[cte.Id] = uses.GetValueOrDefault(cte.Id) + 1;
                source = Virtual(alias ?? cte.Name, cte);
            }
            else if (mapping.TryGetValue(node, out var reference) &&
                query.ResolvedObjects.TryGetValue(reference.Id, out var table))
                source = Physical(alias ?? reference.Name.Name, reference, table);
            else source = new(new(alias ?? Text(node), Text(node), null, null), [], []);
            scope.Sources.Add(source);
            return source.Input.Rows;
        }

        private Source Physical(string alias, ObjectReference reference, ObjectMetadata table)
        {
            var rows = table.ApproximateTableRows;
            var indexes = table.Indexes.Where(i => i.Eligible && i.FilterPredicate == null && i.OrderedKeys.Count > 0).ToArray();
            var key = indexes.FirstOrDefault(i => i.IsUnique)?.OrderedKeys.Select(k => k.Column).ToArray() ?? [];
            var columns = table.Columns.Select(c =>
            {
                var leading = indexes.Where(i => comparer.Equals(i.OrderedKeys[0].Column, c.Name)).ToArray();
                // Several indexes can describe the same leading column. Prefer a full sample,
                // then fewer modifications, over whichever index the catalog returned first.
                var density = leading.Where(i => i.AverageRowsPerLeadingValue > 0)
                    .OrderByDescending(i => i.Statistics?.SamplePercent)
                    .ThenBy(i => i.Statistics?.Modifications ?? long.MaxValue)
                    .FirstOrDefault()?.AverageRowsPerLeadingValue;
                double? distinct = leading.Any(i => i.IsUnique && i.OrderedKeys.Count == 1) ? rows : rows / density;
                var bytes = c.VariableLength && c.AverageBytes.HasValue ? (int)Math.Ceiling(c.AverageBytes.Value)
                    : IndexSizeEstimator.MaxBytes(c);
                return new BlockColumn(c.Name, c.SqlType, bytes > 0 || c.AverageBytes == 0 ? bytes : null, c.IsNullable,
                    [string.Join(".", new[] { table.Name.Schema, table.Name.Name, c.Name }.Where(n => n != null))], distinct)
                    { MaxBytes = c.MaxBytes };
            }).ToArray();
            return new(new BlockInput(alias, table.Name.Name, null, rows) { Reference = reference.Id }, columns, key, reference, table);
        }

        private long? Filter(Scope scope, long? rows, BooleanExpression? where)
        {
            if (where == null || rows == 0) return rows;
            if (scope.Sources is not [var source]) return null;
            var predicates = new List<ColumnPredicate>();
            var remaining = rows;
            foreach (var term in AccessConditions.Terms(where))
            {
                if (term is BooleanComparisonExpression { ComparisonType: BooleanComparisonType.Equals,
                    FirstExpression: ColumnReferenceExpression a, SecondExpression: ColumnReferenceExpression b })
                {
                    var x = scope.Resolve(a);
                    var y = scope.Resolve(b);
                    if (x == null || y == null || ReferenceEquals(x.Value.Source, source) == ReferenceEquals(y.Value.Source, source))
                        return null;
                    var distinct = (ReferenceEquals(x.Value.Source, source) ? x : y).Value.Column.DistinctValues;
                    if (distinct is not > 0) return null;
                    remaining = BlockEstimates.Ceiling(remaining / distinct);
                    scope.Notes.Add("Correlation uses average rows per key.");
                }
                else if (source.Reference is { } r)
                {
                    var count = predicates.Count;
                    new PredicateReader(c => scope.Resolve(c) is { } binding && ReferenceEquals(binding.Source, source)
                        ? new(r.Id, binding.Column.Name) : null, (_, p) => predicates.Add(p), query.Parameters).Read(term);
                    if (count == predicates.Count) return null;
                }
                else if (term is BooleanComparisonExpression { ComparisonType: BooleanComparisonType.Equals,
                    FirstExpression: ColumnReferenceExpression c, SecondExpression: Literal or VariableReference } &&
                    scope.Resolve(c)?.Column.DistinctValues is > 0 and double ndv)
                {
                    remaining = BlockEstimates.Ceiling(remaining / ndv);
                    scope.Notes.Add("Virtual column equality uses average frequency.");
                }
                else return null;
            }
            if (predicates.Count == 0 || source.Reference == null || source.Table == null) return remaining;
            var estimate = new FilterCostEstimator(new IndexAnalyser()).Estimate(source.Table,
                new(source.Reference.Id, [], []), predicates);
            scope.Notes.Add("Local predicates use the filter cost estimator.");
            return rows > 0 ? BlockEstimates.Ceiling((double?)estimate.OutputRows * remaining / rows) : null;
        }

        private sealed class Expressions(Reader reader, Scope scope, int parent) : TSqlFragmentVisitor
        {
            private readonly Dictionary<ScalarSubquery, QueryBlock> nested = [];
            public bool Aggregate { get; private set; }
            public override void ExplicitVisit(QueryDerivedTable node) { }
            public override void ExplicitVisit(ColumnReferenceExpression node) => scope.Resolve(node);
            public override void ExplicitVisit(ExistsPredicate node) => Add(node.Subquery, BlockKind.Exists);
            public override void ExplicitVisit(InPredicate node)
            {
                if (node.Subquery == null) base.ExplicitVisit(node);
                else
                {
                    node.Expression.Accept(this);
                    Add(node.Subquery, BlockKind.In);
                }
            }
            public override void ExplicitVisit(ScalarSubquery node) => Add(node, BlockKind.Scalar);
            private void Add(ScalarSubquery node, BlockKind kind) =>
                nested[node] = reader.Build(node.QueryExpression, parent, kind, kind.ToString(), scope);
            public override void ExplicitVisit(FunctionCall node)
            {
                if (node.OverClause == null && node.FunctionName.Value.ToUpperInvariant() is
                    "COUNT" or "COUNT_BIG" or "SUM" or "MAX" or "MIN" or "AVG" or "STRING_AGG") Aggregate = true;
                base.ExplicitVisit(node);
            }

            public BlockColumn Describe(ScalarExpression expression, string name)
            {
                if (expression is ScalarSubquery scalar && nested[scalar].Columns.FirstOrDefault() is { } result)
                    return result with { Name = name, Nullable = true };
                var origins = new Origins(scope, nested);
                expression.Accept(origins);
                var (type, bytes) = expression switch
                {
                    IntegerLiteral => ("int", (int?)4),
                    FunctionCall f when f.FunctionName.Value.ToUpperInvariant() is "COUNT" => ("int", 4),
                    FunctionCall f when f.FunctionName.Value.ToUpperInvariant() is "COUNT_BIG" => ("bigint", 8),
                    FunctionCall f when f.FunctionName.Value.ToUpperInvariant() is "MAX" or "MIN" &&
                        origins.Columns is [var col] => (col.Type, col.Bytes),
                    FunctionCall f when f.FunctionName.Value.ToUpperInvariant() is "SUM" or "AVG" &&
                        origins.Columns is [{ Type: "int" or "smallint" or "tinyint" }] => ("int", 4),
                    _ => ("unknown", null)
                };
                return new(name, type, bytes, null, origins.Columns.SelectMany(c => c.Origins).Distinct().ToArray());
            }
        }

        private sealed class Origins(Scope scope, Dictionary<ScalarSubquery, QueryBlock> nested) : TSqlFragmentVisitor
        {
            public List<BlockColumn> Columns { get; } = [];
            public override void ExplicitVisit(ColumnReferenceExpression node)
            {
                if (scope.Resolve(node) is { } binding) Columns.Add(binding.Column);
            }
            public override void ExplicitVisit(ScalarSubquery node) => Columns.AddRange(nested[node].Columns.Take(1));
        }
    }
}
