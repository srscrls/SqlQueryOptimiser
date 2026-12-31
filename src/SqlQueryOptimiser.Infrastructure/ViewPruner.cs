using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace SqlQueryOptimiser.Infrastructure;

// Prune each view occurrence before collecting its references for display and binding.
internal static class ViewPruner
{
    public static void Prune(QuerySpecification caller, SqlOccurrence site, ViewStatementBody view,
        string definition, List<SqlEdit> edits, List<int> ordinals, StringComparer comparer)
    {
        if (site.Node is not NamedTableReference { TableHints.Count: 0 } ||
            view.Columns.Count != 0 || view.SelectStatement.WithCtesAndXmlNamespaces != null ||
            view.SelectStatement.QueryExpression is not QuerySpecification inner ||
            inner.UniqueRowFilter == UniqueRowFilter.Distinct || inner.TopRowFilter != null ||
            inner.GroupByClause != null || inner.HavingClause != null || inner.OrderByClause != null ||
            inner.FromClause?.TableReferences.Count != 1) return;

        var alias = site.Alias ?? site.Name.Name;
        var outer = new Usage(caller.FromClause?.TableReferences is [var only] && only == site.Node ? alias : null);
        caller.Accept(outer);
        if (!outer.Simple) return;
        var needed = outer.Columns.Where(c => comparer.Equals(c.Table, alias))
            .Select(c => c.Name).ToHashSet(comparer);
        if (needed.Count == 0) return;

        var single = inner.FromClause.TableReferences[0] as NamedTableReference;
        var all = new Usage(single?.Alias?.Value ?? single?.SchemaObject.BaseIdentifier.Value);
        inner.Accept(all);
        if (!all.Simple || !all.DuplicateSafe) return;
        var retained = new List<SelectScalarExpression>();
        var used = new Usage();
        for (var i = 0; i < inner.SelectElements.Count; i++)
        {
            var element = inner.SelectElements[i];
            if (element is not SelectScalarExpression item) return;
            var name = item.ColumnName?.Value ??
                (item.Expression as ColumnReferenceExpression)?.MultiPartIdentifier?.Identifiers.LastOrDefault()?.Value;
            if (name == null) return;
            if (!needed.Contains(name)) continue;
            ordinals.Add(i);
            retained.Add(item);
            item.Accept(used);
        }
        if (retained.Count != needed.Count) return;
        if (retained.Count < inner.SelectElements.Count)
        {
            var start = inner.SelectElements[0].StartOffset;
            edits.Add(new(start, End(inner.SelectElements[^1]) - start,
                string.Join(",\n       ", retained.Select(item => SqlEdit.Apply(definition, [], item)))));
        }

        // A trailing LEFT JOIN can add copies but cannot remove rows. DISTINCT absorbs
        // those copies only when nothing in either scope observes their multiplicity.
        if (caller.UniqueRowFilter != UniqueRowFilter.Distinct || !outer.DuplicateSafe ||
            caller.GroupByClause != null || caller.HavingClause != null || caller.TopRowFilter != null) return;
        inner.WhereClause?.Accept(used);
        var root = inner.FromClause.TableReferences[0];
        var remaining = root;
        while (remaining is QualifiedJoin { QualifiedJoinType: QualifiedJoinType.LeftOuter,
                   SecondTableReference: NamedTableReference { TableHints.Count: 0 } right } join)
        {
            var rightName = right.Alias?.Value ?? right.SchemaObject.BaseIdentifier.Value;
            if (used.Columns.Any(c => comparer.Equals(c.Table, rightName))) break;
            remaining = join.FirstTableReference;
        }
        if (remaining != root) edits.Add(new(End(remaining), End(root) - End(remaining), ""));
    }

    private static int End(TSqlFragment node) => node.StartOffset + node.FragmentLength;

    private sealed class Usage(string? implicitTable = null) : TSqlFragmentVisitor
    {
        public readonly List<(string Table, string Name)> Columns = [];
        public bool Simple = true;
        public bool DuplicateSafe = true;
        private int queries;

        public override void Visit(QuerySpecification node) => Simple &= ++queries == 1;
        public override void Visit(SelectStarExpression node) => Simple = false;
        public override void Visit(OverClause node) => DuplicateSafe = false;
        public override void Visit(FunctionCall node) =>
            DuplicateSafe &= node.CallTarget == null && node.FunctionName.Value.Equals("ISNULL", StringComparison.OrdinalIgnoreCase);

        public override void Visit(ColumnReferenceExpression node)
        {
            if (implicitTable != null && node.MultiPartIdentifier?.Identifiers is [var unqualified])
                Columns.Add((implicitTable, unqualified.Value));
            else if (node.MultiPartIdentifier?.Identifiers is not [var table, var column]) Simple = false;
            else Columns.Add((table.Value, column.Value));
        }
    }
}
