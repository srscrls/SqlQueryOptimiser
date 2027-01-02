using Microsoft.SqlServer.TransactSql.ScriptDom;
using SqlQueryOptimiser.Core.Analysis;

namespace SqlQueryOptimiser.Infrastructure;

internal static class RedundantJoinEliminator
{
    // Flatten a leading, projection-only view over inner joins. Every replacement must
    // refer to the same physical row, even for queries without DISTINCT.
    public static ExpandedQuery Apply(ExpandedQuery query, StringComparer comparer)
    {
        if (query.Diagnostics.Count != 0 || query.References.Count < 3) return query;
        var root = query.References[0];
        var objects = query.ResolvedObjects;
        if (objects[root.Id].Kind != ObjectKind.View ||
            query.References.Skip(1).Any(r => objects[r.Id].Kind != ObjectKind.Table)) return query;

        using var reader = new StringReader(query.ExpandedSql);
        var script = (TSqlScript)new TSql170Parser(true).Parse(reader, out var errors);
        if (errors.Count != 0 || script.Batches is not [{ Statements: [SelectStatement
            { WithCtesAndXmlNamespaces: null, OptimizerHints.Count: 0, QueryExpression: QuerySpecification outer }] }] ||
            outer.FromClause?.TableReferences is not [QualifiedJoin tree]) return query;

        var joins = new List<QualifiedJoin>();
        if (Unroll(tree, joins) is not QueryDerivedTable { Columns.Count: 0, Alias: { } alias,
                QueryExpression: QuerySpecification inner } ||
            inner.FromClause?.TableReferences is not [var innerTree] ||
            inner.WhereClause != null || inner.GroupByClause != null || inner.HavingClause != null ||
            inner.TopRowFilter != null || inner.UniqueRowFilter == UniqueRowFilter.Distinct ||
            inner.OrderByClause != null || inner.OffsetClause != null ||
            Unroll(innerTree, []) is not NamedTableReference { TableHints.Count: 0 }) return query;

        var sources = query.References.Where(r => r.ExpandedFrom == root.Id).ToArray();
        var others = query.References.Skip(1).Where(r => r.ExpandedFrom == null).ToArray();
        var sites = ReferenceVisitor.Collect(script, comparer);
        if (sites.Any(s => s.Node is not NamedTableReference { TemporalClause: null, TableSampleClause: null }))
            return query;
        if (others.Length != joins.Count || !sites.Select(s => (s.Name, s.Alias))
                .SequenceEqual(sources.Concat(others).Select(r => (r.Name, r.Alias)))) return query;

        // Flattening changes the scope of unqualified names. Reject ambiguous bindings.
        var innerColumns = new Columns();
        inner.Accept(innerColumns);
        if (innerColumns.Unsafe || innerColumns.Queries != 1 ||
            sources.Select(Alias).Distinct(comparer).Count() != sources.Length ||
            others.Select(Alias).Append(alias.Value).Distinct(comparer).Count() != others.Length + 1)
            return query;

        var columns = new Columns();
        outer.Accept(columns);
        if (columns.Unsafe || columns.Queries != 1) return query;
        var outputs = new Dictionary<string, ColumnReferenceExpression>(comparer);
        foreach (var item in inner.SelectElements)
        {
            if (item is not SelectScalarExpression { Expression: ColumnReferenceExpression column } scalar ||
                column.MultiPartIdentifier?.Identifiers is not [_, var name] ||
                !comparer.Equals(scalar.ColumnName?.Value ?? name.Value, name.Value) ||
                !outputs.TryAdd(name.Value, column)) return query;
        }

        var sql = query.ExpandedSql;
        var edits = new List<SqlEdit>();
        var replacements = new Dictionary<string, string>(comparer);
        var keep = new List<ObjectReference>(sources);
        for (var i = 0; i < joins.Count; i++)
        {
            var join = joins[i];
            var other = others[i];
            var table = objects[other.Id];
            var otherAlias = Alias(other);
            if (join.SearchCondition is not BooleanComparisonExpression
                { ComparisonType: BooleanComparisonType.Equals, FirstExpression: ColumnReferenceExpression left,
                    SecondExpression: ColumnReferenceExpression right } || join.JoinHint != JoinHint.None)
            {
                keep.Add(other);
                continue;
            }
            var a = left.MultiPartIdentifier.Identifiers;
            var b = right.MultiPartIdentifier.Identifiers;
            if (comparer.Equals(b[0].Value, alias.Value)) (a, b) = (b, a);
            var key = b[1].Value;
            if (!comparer.Equals(a[0].Value, alias.Value) || !comparer.Equals(b[0].Value, otherAlias) ||
                !outputs.TryGetValue(a[1].Value, out var origin) || !comparer.Equals(a[1].Value, key) ||
                !table.Columns.Any(c => comparer.Equals(c.Name, key) && !c.IsNullable) ||
                !table.Indexes.Any(ix => ix.IsUnique && !ix.IsDisabled && ix.FilterPredicate == null &&
                    ix.OrderedKeys is [var k] && comparer.Equals(k.Column, key)))
            {
                keep.Add(other);
                continue;
            }
            var sourceAlias = origin.MultiPartIdentifier.Identifiers[0].Value;
            if (!sources.Any(s => comparer.Equals(Alias(s), sourceAlias) && objects[s.Id].Name == table.Name))
            {
                keep.Add(other);
                continue;
            }
            replacements.Add(otherAlias, sourceAlias);
            var start = End(join.FirstTableReference);
            edits.Add(new(start, End(join) - start, ""));
        }
        if (replacements.Count == 0 || keep.Select(Alias).Distinct(comparer).Count() != keep.Count) return query;

        var derived = joins[0].FirstTableReference;
        edits.Add(new(derived.StartOffset, derived.FragmentLength, SqlEdit.Apply(sql, [], innerTree)));
        foreach (var column in columns.Items)
        {
            if (edits.Any(e => column.StartOffset >= e.Start && column.StartOffset < e.Start + e.Length)) continue;
            var parts = column.MultiPartIdentifier.Identifiers;
            if (comparer.Equals(parts[0].Value, alias.Value))
            {
                if (!outputs.TryGetValue(parts[1].Value, out var origin)) return query;
                edits.Add(new(column.StartOffset, column.FragmentLength, SqlEdit.Apply(sql, [], origin)));
            }
            else if (replacements.TryGetValue(parts[0].Value, out var target) && target != parts[0].Value)
                edits.Add(new(parts[0].StartOffset, parts[0].FragmentLength, "[" + target.Replace("]", "]]") + "]"));
        }
        var flattened = SqlEdit.Apply(sql, edits);
        var parsed = new ScriptDomQueryParser(comparer).Parse(flattened).Query;
        if (parsed == null || !parsed.References.Select(r => (r.Name, r.Alias))
            .SequenceEqual(keep.Select(r => (r.Name, r.Alias)))) return query;

        return query with
        {
            ExpandedSql = flattened, BindingSql = flattened,
            ViewJoins = [.. query.ViewJoins, .. replacements.Select(r =>
                new ViewJoinDecision($"{root.Name.Name} #{root.Id.Value}", r.Key, "INNER", "Removed",
                    $"Same base row as {r.Value} through a non-null unique key."))],
            References = keep.Select(r => r with { ExpandedFrom = null }).ToArray(),
            ResolvedObjects = keep.ToDictionary(r => r.Id, r => objects[r.Id])
        };
    }

    private static int End(TSqlFragment node) => node.StartOffset + node.FragmentLength;
    private static string Alias(ObjectReference r) => r.Alias ?? r.Name.Name;

    private static TableReference Unroll(TableReference node, List<QualifiedJoin> joins)
    {
        while (node is QualifiedJoin { QualifiedJoinType: QualifiedJoinType.Inner,
                   SecondTableReference: NamedTableReference { TableHints.Count: 0 } } join)
        {
            joins.Add(join);
            node = join.FirstTableReference;
        }
        joins.Reverse();
        return node;
    }

    private sealed class Columns : TSqlFragmentVisitor
    {
        public int Queries;
        public bool Unsafe;
        public List<ColumnReferenceExpression> Items { get; } = [];
        public override void ExplicitVisit(QueryDerivedTable node) { }
        public override void Visit(QuerySpecification node) => Queries++;
        public override void Visit(SelectStarExpression node) => Unsafe = true;
        public override void Visit(ColumnReferenceExpression node)
        {
            if (node.MultiPartIdentifier?.Identifiers.Count != 2) Unsafe = true;
            else Items.Add(node);
        }
    }
}
