using Microsoft.SqlServer.TransactSql.ScriptDom;
using SqlQueryOptimiser.Core.Analysis;

namespace SqlQueryOptimiser.Infrastructure;

/// <summary>Only inline a transparent, single-use projection. Grouping is a boundary:
/// a comparison on a grouping key can be copied below it, leaving the outer test intact.</summary>
internal static class BlockRewriter
{
    public static ExpandedQuery TryRewrite(ExpandedQuery query, SelectStatement select,
        Dictionary<TSqlFragment, ObjectReference> mapping, BlockReport report, StringComparer comparer)
    {
        var unchanged = query with { Blocks = report };
        var child = report.Blocks[1];
        if (child.Kind is not (BlockKind.Cte or BlockKind.Derived) || child.Correlated || child.References != 1 ||
            select.Into != null || select.OptimizerHints.Count != 0 ||
            select.WithCtesAndXmlNamespaces is { XmlNamespaces: not null } ||
            select.QueryExpression is not QuerySpecification { FromClause.TableReferences: [var tree],
                ForClause: null, TopRowFilter: null, OffsetClause: null, OrderByClause: null,
                GroupByClause: null, HavingClause: null } outer ||
            outer.SelectElements.Any(e => e is not SelectScalarExpression { Expression: ColumnReferenceExpression }) ||
            !Simple(outer.WhereClause?.SearchCondition)) return unchanged;

        var leaves = new List<TableReference>();
        if (!Collect(tree, leaves)) return unchanged;
        var wrappers = leaves.Where(t => !mapping.ContainsKey(t)).ToArray();
        if (wrappers is not [var wrapper]) return unchanged;
        var cte = select.WithCtesAndXmlNamespaces?.CommonTableExpressions.SingleOrDefault();
        var derived = wrapper as QueryDerivedTable;
        var alias = derived?.Alias ?? (wrapper as NamedTableReference)?.Alias ?? cte?.ExpressionName;
        if (alias == null || (derived?.QueryExpression ?? cte?.QueryExpression) is not QuerySpecification
            { FromClause.TableReferences: [NamedTableReference table], TopRowFilter: null, OffsetClause: null,
              OrderByClause: null, ForClause: null, HavingClause: null, UniqueRowFilter: not UniqueRowFilter.Distinct } inner ||
            !mapping.ContainsKey(table) || !Plain(table) || !Simple(inner.WhereClause?.SearchCondition) ||
            child.Columns.Count != inner.SelectElements.Count) return unchanged;

        var outputs = new Dictionary<string, ColumnReferenceExpression>(comparer);
        for (var i = 0; i < inner.SelectElements.Count; i++)
        {
            if (inner.SelectElements[i] is not SelectScalarExpression item) return unchanged;
            if (item.Expression is ColumnReferenceExpression column && Direct(column))
            {
                if (!outputs.TryAdd(child.Columns[i].Name, column)) return unchanged;
            }
            else if (inner.GroupByClause == null || item.Expression is not FunctionCall
                { OverClause: null, CallTarget: null, Parameters: [ColumnReferenceExpression] } f ||
                f.FunctionName.Value.ToUpperInvariant() is not ("COUNT" or "COUNT_BIG")) return unchanged;
        }
        var generator = new Sql170ScriptGenerator();
        string action;
        var references = query.References;
        if (inner.GroupByClause is { } group)
        {
            if (leaves.Count != 1 || group.GroupByOption != GroupByOption.None ||
                group.GroupingSpecifications.Any(g => g is not ExpressionGroupingSpecification
                    { Expression: ColumnReferenceExpression })) return unchanged;
            var keys = group.GroupingSpecifications.Cast<ExpressionGroupingSpecification>()
                .Select(g => Last((ColumnReferenceExpression)g.Expression).Value).ToHashSet(comparer);
            var pushed = 0;
            foreach (var term in AccessConditions.Terms(outer.WhereClause?.SearchCondition))
            {
                if (term is not BooleanComparisonExpression { FirstExpression: ColumnReferenceExpression c,
                    SecondExpression: Literal or VariableReference } comparison || !Direct(c) ||
                    !outputs.TryGetValue(Last(c).Value, out var original) || !keys.Contains(Last(original).Value)) continue;
                AddFilter(inner, new BooleanComparisonExpression { FirstExpression = original,
                    ComparisonType = comparison.ComparisonType, SecondExpression = comparison.SecondExpression });
                pushed++;
            }
            if (pushed == 0) return unchanged;
            action = $"Copied {pushed} grouping-key predicate(s) into {child.Name} before aggregation. Outer filters retained.";
        }
        else
        {
            var reader = new Columns();
            outer.Accept(reader);
            var replacements = new Dictionary<ColumnReferenceExpression, Identifier>();
            foreach (var column in reader.Items)
            {
                if (!Direct(column)) return unchanged;
                var parts = column.MultiPartIdentifier.Identifiers;
                if (parts.Count == 1 && leaves.Count > 1) return unchanged;
                if (parts.Count == 2 && !comparer.Equals(parts[0].Value, alias.Value)) continue;
                if (!outputs.TryGetValue(Last(column).Value, out var original)) return unchanged;
                replacements[column] = Last(original);
            }
            foreach (var item in outer.SelectElements.Cast<SelectScalarExpression>())
            {
                var column = (ColumnReferenceExpression)item.Expression;
                if (item.ColumnName == null && replacements.TryGetValue(column, out var original) &&
                    Last(column).Value != original.Value)
                    item.ColumnName = new IdentifierOrValueExpression { Identifier = Last(column) };
            }
            foreach (var (column, original) in replacements) Qualify(column, alias, original);
            if (inner.WhereClause != null)
            {
                var filters = new Columns();
                inner.WhereClause.Accept(filters);
                foreach (var c in filters.Items) Qualify(c, alias, Last(c));
                AddFilter(outer, inner.WhereClause.SearchCondition);
            }
            table.Alias = alias;
            outer.FromClause.TableReferences[0] = Replace(tree, wrapper, table);
            select.WithCtesAndXmlNamespaces = null;
            references = leaves.Select(l => (NamedTableReference)(l == wrapper ? table : l))
                .Select(t => mapping[t] with { Alias = t.Alias?.Value }).ToArray();
            action = $"Flattened {child.Name} and bound its predicates directly to the base table.";
        }
        generator.GenerateScript(select, out var sql);
        using var check = new StringReader(sql);
        var parsed = new TSql170Parser(true).Parse(check, out var errors);
        if (errors.Count > 0 || !ReferenceVisitor.Collect(parsed, comparer).Select(s => (s.Name, s.Alias))
            .SequenceEqual(references.Select(r => (r.Name, r.Alias)))) return unchanged;
        return query with { BindingSql = sql, References = references, Blocks = report with
            { HasBoundaries = inner.GroupByClause != null, RewrittenSql = sql, Transformations = [action] } };
    }

    private static bool Plain(NamedTableReference table) =>
        table.TableHints.Count == 0 && table.TemporalClause == null && table.TableSampleClause == null;

    private static bool Collect(TableReference tree, List<TableReference> leaves)
    {
        if (tree is QualifiedJoin join)
            return join.QualifiedJoinType == QualifiedJoinType.Inner && join.JoinHint == JoinHint.None &&
                Simple(join.SearchCondition) && Collect(join.FirstTableReference, leaves) && Collect(join.SecondTableReference, leaves);
        if (tree is not QueryDerivedTable && !(tree is NamedTableReference named && Plain(named))) return false;
        leaves.Add(tree);
        return true;
    }

    private static TableReference Replace(TableReference node, TableReference wrapper, NamedTableReference table)
    {
        if (node is QualifiedJoin join)
        {
            join.FirstTableReference = Replace(join.FirstTableReference, wrapper, table);
            join.SecondTableReference = Replace(join.SecondTableReference, wrapper, table);
        }
        return node == wrapper ? table : node;
    }

    private static bool Simple(BooleanExpression? expression) => expression switch
    {
        null => true,
        BooleanParenthesisExpression p => Simple(p.Expression),
        BooleanBinaryExpression b => Simple(b.FirstExpression) && Simple(b.SecondExpression),
        BooleanComparisonExpression c => Value(c.FirstExpression) && Value(c.SecondExpression),
        BooleanIsNullExpression n => Value(n.Expression),
        _ => false
    };

    private static bool Value(ScalarExpression value) => value is Literal or VariableReference ||
        value is ColumnReferenceExpression column && Direct(column);

    private static bool Direct(ColumnReferenceExpression column) => column.ColumnType == ColumnType.Regular &&
        column.MultiPartIdentifier?.Identifiers.Count is 1 or 2 && column.Collation == null;

    private static Identifier Last(ColumnReferenceExpression c) => c.MultiPartIdentifier.Identifiers.Last();

    private static void Qualify(ColumnReferenceExpression column, Identifier alias, Identifier name) =>
        column.MultiPartIdentifier = new MultiPartIdentifier { Identifiers = { alias, name } };

    private static void AddFilter(QuerySpecification target, BooleanExpression filter)
    {
        if (target.WhereClause == null) target.WhereClause = new WhereClause { SearchCondition = filter };
        else target.WhereClause.SearchCondition = new BooleanBinaryExpression
        {
            BinaryExpressionType = BooleanBinaryExpressionType.And,
            FirstExpression = new BooleanParenthesisExpression { Expression = target.WhereClause.SearchCondition },
            SecondExpression = new BooleanParenthesisExpression { Expression = filter }
        };
    }

    private sealed class Columns : TSqlFragmentVisitor
    {
        public List<ColumnReferenceExpression> Items { get; } = [];
        public override void ExplicitVisit(QueryDerivedTable node) { }
        public override void ExplicitVisit(ColumnReferenceExpression node) => Items.Add(node);
    }
}
