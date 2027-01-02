using Microsoft.SqlServer.TransactSql.ScriptDom;
using SqlQueryOptimiser.Core.Analysis;

namespace SqlQueryOptimiser.Infrastructure;

internal sealed class TempIndexUsage(string alias, StringComparer comparer, bool single) : TSqlFragmentVisitor
{
    public List<string> Equalities { get; } = [];
    public List<string> Ranges { get; } = [];
    public override void ExplicitVisit(QueryDerivedTable node) { }
    public override void ExplicitVisit(ScalarSubquery node) { }
    public override void ExplicitVisit(BooleanComparisonExpression node)
    {
        var list = node.ComparisonType == BooleanComparisonType.Equals ? Equalities : Ranges;
        Add(node.FirstExpression, list);
        Add(node.SecondExpression, list);
    }

    private void Add(ScalarExpression expression, List<string> list)
    {
        if (expression is not ColumnReferenceExpression { MultiPartIdentifier.Identifiers: var parts }) return;
        if (parts.Count == 1 && single || parts.Count == 2 && comparer.Equals(parts[0].Value, alias))
            list.Add(parts.Last().Value);
    }

    // Clustered keys use the declared maximum, never sampled average value lengths.
    public static List<string> Eligible(IReadOnlyList<BlockColumn> columns, IEnumerable<string> candidates,
        StringComparer comparer)
    {
        var keys = new List<string>();
        var budget = 900;
        foreach (var key in candidates.Distinct(comparer))
        {
            var column = columns.FirstOrDefault(c => comparer.Equals(c.Name, key));
            if (column == null) continue;
            var size = column.MaxBytes ?? IndexSizeEstimator.MaxBytes(new(column.Name, column.Type, true));
            if (size <= 0 || size > budget) continue;
            budget -= size;
            keys.Add(column.Name);
            if (keys.Count == 16) break;
        }
        return keys;
    }
}
