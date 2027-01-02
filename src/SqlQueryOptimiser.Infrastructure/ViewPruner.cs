using Microsoft.SqlServer.TransactSql.ScriptDom;

using SqlQueryOptimiser.Core.Analysis;

namespace SqlQueryOptimiser.Infrastructure;

// Prune each view occurrence before collecting its references for display and binding.
internal static class ViewPruner
{
    public static async Task PruneAsync(QuerySpecification caller, SqlOccurrence site, ViewStatementBody view,
        string definition, List<SqlEdit> edits, List<int> ordinals, StringComparer comparer,
        Func<ObjectName, Task<ObjectMetadata?>> lookup, string label, List<ViewJoinDecision> decisions)
    {
        if (site.Node is not NamedTableReference { TableHints.Count: 0 } ||
            view.Columns.Count != 0 || view.SelectStatement.WithCtesAndXmlNamespaces != null ||
            view.SelectStatement.QueryExpression is not QuerySpecification inner ||
            inner.UniqueRowFilter == UniqueRowFilter.Distinct || inner.TopRowFilter != null ||
            inner.GroupByClause != null || inner.HavingClause != null || inner.OrderByClause != null ||
            inner.FromClause?.TableReferences.Count != 1) return;

        var alias = site.Alias ?? site.Name.Name;
        var outer = new Usage(caller.FromClause?.TableReferences is [var only] && only == site.Node ? alias : null, callerScope: true);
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
        }
        if (retained.Count != needed.Count) return;
        if (retained.Count < inner.SelectElements.Count)
        {
            var start = inner.SelectElements[0].StartOffset;
            edits.Add(new(start, End(inner.SelectElements[^1]) - start,
                string.Join(",\n       ", retained.Select(item => SqlEdit.Apply(definition, [], item)))));
        }

        var distinct = caller.UniqueRowFilter == UniqueRowFilter.Distinct && outer.DuplicateSafe &&
            caller.GroupByClause == null && caller.HavingClause == null && caller.TopRowFilter == null;
        if (inner.FromClause.TableReferences[0] is not QualifiedJoin) return;
        var projected = SqlEdit.Apply(definition, edits);
        var reduced = await new ViewJoinPruner(lookup, comparer, label, decisions).Reduce(projected, distinct);
        if (reduced == projected) return;
        edits.Clear();
        edits.Add(new(0, definition.Length, reduced));
    }

    private static int End(TSqlFragment node) => node.StartOffset + node.FragmentLength;

    private sealed class Usage(string? implicitTable = null, bool callerScope = false) : TSqlFragmentVisitor
    {
        public readonly List<(string Table, string Name)> Columns = [];
        public bool Simple = true;
        public bool DuplicateSafe = true;
        private int queries;

        // A sibling derived table has a separate namespace. APPLY may refer to this scope,
        // so keep the projection conservative for lateral references.
        public override void ExplicitVisit(QueryDerivedTable node)
        {
            if (!callerScope) base.ExplicitVisit(node);
        }
        public override void Visit(UnqualifiedJoin node)
        {
            if (node.UnqualifiedJoinType is UnqualifiedJoinType.CrossApply or UnqualifiedJoinType.OuterApply)
                Simple = false;
        }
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
