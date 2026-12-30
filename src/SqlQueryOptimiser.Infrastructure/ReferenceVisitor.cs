using Microsoft.SqlServer.TransactSql.ScriptDom;
using SqlQueryOptimiser.Core.Analysis;

namespace SqlQueryOptimiser.Infrastructure;

internal record SqlOccurrence(TSqlFragment Node, ObjectName Name, string? Alias);

internal sealed class ReferenceVisitor(StringComparer comparer) : TSqlFragmentVisitor
{
    private readonly List<SqlOccurrence> items = [];
    private readonly List<(int End, IList<CommonTableExpression> Ctes)> scopes = [];

    public static SqlOccurrence[] Collect(TSqlFragment fragment, StringComparer comparer)
    {
        var visitor = new ReferenceVisitor(comparer);
        fragment.Accept(visitor);
        return visitor.items.OrderBy(o => o.Node.StartOffset).ToArray();
    }

    public override void Visit(StatementWithCtesAndXmlNamespaces node)
    {
        if (node.WithCtesAndXmlNamespaces is { } clause)
            scopes.Add((node.StartOffset + node.FragmentLength, clause.CommonTableExpressions));
    }

    public override void Visit(NamedTableReference node)
    {
        var name = node.SchemaObject;
        if (name.Identifiers.Count == 1 && scopes.Any(scope => node.StartOffset < scope.End && scope.Ctes.Any(cte =>
            cte.StartOffset <= node.StartOffset && comparer.Equals(cte.ExpressionName.Value, name.BaseIdentifier.Value))))
            return;

        Add(name, node);
    }

    public override void Visit(SchemaObjectFunctionTableReference node) => Add(node.SchemaObject, node);

    public override void Visit(FunctionCall node)
    {
        if (node.CallTarget is not MultiPartIdentifierCallTarget target)
            return;

        var parts = target.MultiPartIdentifier.Identifiers;
        items.Add(new(node, new ObjectName(node.FunctionName.Value,
            parts[^1].Value, parts.Count >= 2 ? parts[^2].Value : null,
            parts.Count >= 3 ? parts[^3].Value : null), null));
    }

    private void Add(SchemaObjectName name, TableReferenceWithAlias node)
    {
        var identifier = new ObjectName(name.BaseIdentifier.Value, name.SchemaIdentifier?.Value,
            name.DatabaseIdentifier?.Value, name.ServerIdentifier?.Value);
        items.Add(new(node, identifier, node.Alias?.Value));
    }
}
