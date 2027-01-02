using Microsoft.SqlServer.TransactSql.ScriptDom;
using SqlQueryOptimiser.Core.Analysis;

namespace SqlQueryOptimiser.Infrastructure;

internal static class OrderBinder
{
    public static OrderRequirement? Read(DependencyAnalysis analysis, StringComparer comparer)
    {
        var query = analysis.Query;
        if (!analysis.Dependencies.Any(d => d.Columns.Any(c => c.Uses.Contains(ColumnUse.Grouping) ||
            c.Uses.Contains(ColumnUse.Ordering))) && !query.Original.Sql.Contains("order", StringComparison.OrdinalIgnoreCase)) return null;
        using var input = new StringReader(query.BindingSql ?? query.Original.Sql);
        if (new TSql170Parser(true).Parse(input, out var errors) is not TSqlScript
            {
                Batches: [
                    {
                        Statements: [SelectStatement
                        {
                            Into: null, WithCtesAndXmlNamespaces: null,
                            QueryExpression: QuerySpecification { FromClause: not null } body
                        }]
                    }]
            } || errors.Count != 0 ||
            body.UniqueRowFilter == UniqueRowFilter.Distinct || body.GroupByClause is { GroupByOption: not GroupByOption.None } ||
            body.GroupByClause == null && body.OrderByClause == null ||
            query.UnderlyingTables.Count() != query.References.Count) return null;
        var guard = new Guard();
        body.Accept(guard);
        if (guard.Unsupported) return null;
        ReferenceId? owner = null;
        string? Resolve(ScalarExpression expression)
        {
            if (expression is not ColumnReferenceExpression { Collation: null, MultiPartIdentifier.Identifiers: var parts }
                || parts.Count is < 1 or > 2) return null;
            var matches = query.UnderlyingTables.Where(r => parts.Count == 1 || comparer.Equals(parts[0].Value, r.Alias ?? r.Name.Name))
                .SelectMany(r => query.ResolvedObjects[r.Id].Columns.Where(c => comparer.Equals(c.Name, parts[^1].Value))
                    .Select(c => (r.Id, c.Name))).ToArray();
            if (matches.Length != 1 || owner != null && matches[0].Id != owner) return null;
            owner = matches[0].Id;
            return matches[0].Name;
        }

        var groups = new List<string>();
        if (body.GroupByClause != null)
            foreach (var spec in body.GroupByClause.GroupingSpecifications)
            {
                if (spec is not ExpressionGroupingSpecification item || Resolve(item.Expression) is not string column) return null;
                if (!groups.Contains(column)) groups.Add(column);
            }
        bool expressionSort = false;
        var order = new List<IndexKey>();
        if (body.OrderByClause != null)
            foreach (var part in body.OrderByClause.OrderByElements)
            {
                var expr = part.Expression;
                if (expr is IntegerLiteral position && int.TryParse(position.Value, out var n) && n > 0 &&
                    n <= body.SelectElements.Count && body.SelectElements.All(e => e is SelectScalarExpression))
                    expr = ((SelectScalarExpression)body.SelectElements[n - 1]).Expression;
                else if (expr is ColumnReferenceExpression { Collation: null, MultiPartIdentifier.Identifiers: [var alias] })
                {
                    var aliases = body.SelectElements.OfType<SelectScalarExpression>()
                        .Where(s => comparer.Equals(s.ColumnName?.Value, alias.Value)).ToArray();
                    if (aliases.Length == 1) expr = aliases[0].Expression;
                }
                if (Resolve(expr) is not string column)
                {
                    expressionSort = true;
                    continue;
                }
                if (order.All(k => k.Column != column)) order.Add(new(column, part.SortOrder == SortOrder.Descending));
            }
        if (owner == null && query.References.Count == 1) owner = query.References[0].Id;
        if (owner is not { } id) return null;
        var fixedKeys = analysis.Conditions.Where(c => c.Target == id && c.Join == null && c.Alternatives.Count == 0 &&
            c.Predicates is [{ Kind: PredicateKind.Equality }]).Select(c => c.Predicates[0].Column).Distinct().ToArray();
        return new(id, fixedKeys, groups.ToArray(), order.ToArray(), expressionSort);
    }

    private sealed class Guard : TSqlFragmentVisitor
    {
        public bool Unsupported { get; private set; }
        public override void Visit(OverClause node) => Unsupported = true;
        public override void Visit(FunctionCall node)
        {
            if (node.UniqueRowFilter == UniqueRowFilter.Distinct || node.WithinGroupClause != null) Unsupported = true;
        }
    }
}
