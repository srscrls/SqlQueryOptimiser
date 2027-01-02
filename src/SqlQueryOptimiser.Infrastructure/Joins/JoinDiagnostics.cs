using Microsoft.SqlServer.TransactSql.ScriptDom;
using SqlQueryOptimiser.Core.Analysis;

namespace SqlQueryOptimiser.Infrastructure;

/// <summary>Record the lexical owner of each table occurrence, including CTE and derived bodies.</summary>
internal sealed class JoinDiagnostics(StringComparer comparer, List<Diagnostic> diagnostics) : TSqlFragmentVisitor
{
    private QuerySpecification? scope;
    public Dictionary<TSqlFragment, QuerySpecification> Owners { get; } = [];

    public override void ExplicitVisit(QuerySpecification node)
    {
        var previous = scope;
        scope = node;
        if (node.FromClause?.TableReferences.Count > 1 && node.WhereClause == null)
            Warn(node, "Comma-separated sources without a WHERE condition form a Cartesian product.");
        base.ExplicitVisit(node);
        scope = previous;
    }

    public override void Visit(NamedTableReference node)
    {
        if (scope != null) Owners[node] = scope;
    }

    public override void Visit(BooleanComparisonExpression node)
    {
        if (node.FirstExpression is ColumnReferenceExpression { MultiPartIdentifier.Identifiers: var a } &&
            node.SecondExpression is ColumnReferenceExpression { MultiPartIdentifier.Identifiers: var b } &&
            a.Select(i => i.Value).SequenceEqual(b.Select(i => i.Value), comparer))
            Warn(node, $"Self-comparison of {string.Join(".", a.Select(i => i.Value))}. Check the table aliases.");
    }

    public override void Visit(QualifiedJoin node)
    {
        var left = Sources(node.FirstTableReference).ToArray();
        var right = Sources(node.SecondTableReference).ToArray();
        foreach (var term in AccessConditions.Terms(node.SearchCondition))
        {
            var refs = new Names(comparer);
            term.Accept(refs);
            if (refs.Unknown || left.Any(refs.Aliases.Contains) && right.Any(refs.Aliases.Contains)) return;
        }
        if (left.Length > 0 && right.Length > 0)
            Warn(node.SearchCondition, $"Possible Cartesian join. ON does not connect {string.Join(", ", left)} to {string.Join(", ", right)}.");
    }

    private static IEnumerable<string> Sources(TableReference table) => table switch
    {
        JoinTableReference join => Sources(join.FirstTableReference).Concat(Sources(join.SecondTableReference)),
        NamedTableReference named => [named.Alias?.Value ?? named.SchemaObject.BaseIdentifier.Value],
        TableReferenceWithAlias { Alias: { } alias } => [alias.Value],
        _ => []
    };

    private void Warn(TSqlFragment fragment, string message) =>
        diagnostics.Add(new(DiagnosticSeverity.Warning, $"Line {fragment.StartLine}: {message}"));

    private sealed class Names(StringComparer comparer) : TSqlFragmentVisitor
    {
        public HashSet<string> Aliases { get; } = new(comparer);
        public bool Unknown { get; private set; }
        public override void Visit(ScalarSubquery node) => Unknown = true;
        public override void Visit(ColumnReferenceExpression node)
        {
            if (node.MultiPartIdentifier?.Identifiers is { Count: >= 2 } parts) Aliases.Add(parts[^2].Value);
            else Unknown = true;
        }
    }
}
