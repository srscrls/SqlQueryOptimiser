using Microsoft.SqlServer.TransactSql.ScriptDom;
using SqlQueryOptimiser.Core.Analysis;

namespace SqlQueryOptimiser.Infrastructure;

/// <summary>Render only supported expressions. Never copy a SQL fragment or original token stream into a probe.</summary>
internal sealed class ProbeExpression(IReadOnlyDictionary<string, string[]> columns, QueryParameters parameters)
{
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    public HashSet<string> Owners { get; } = new(Names);
    public static string Quote(string name) => "[" + name.Replace("]", "]]") + "]";
    private static NotSupportedException Unsupported() => new("Only simple column predicates, literals and supplied parameters can be counted.");

    public string Column(ColumnReferenceExpression column)
    {
        if (column.Collation != null || column.MultiPartIdentifier?.Identifiers is not { Count: 1 or 2 } parts)
            throw Unsupported();
        var candidates = columns.Where(pair => (parts.Count == 1 || Names.Equals(parts[0].Value, pair.Key)) &&
            pair.Value.Contains(parts[^1].Value, Names)).ToArray();
        if (candidates.Length != 1) throw new NotSupportedException("A column in a count probe could not be bound uniquely.");
        var alias = candidates[0].Key;
        Owners.Add(alias);
        return Quote(alias) + "." + Quote(parts[^1].Value);
    }

    private string Scalar(ScalarExpression value) => value switch
    {
        ColumnReferenceExpression c => Column(c),
        IntegerLiteral or NumericLiteral or RealLiteral when value is Literal number => number.Value,
        StringLiteral text => (text.IsNational ? "N" : "") + "'" + text.Value.Replace("'", "''") + "'",
        NullLiteral => "NULL",
        VariableReference variable when parameters.Values.Any(p => Names.Equals(variable.Name, p.Key)) => variable.Name,
        ParenthesisExpression p => "(" + Scalar(p.Expression) + ")",
        UnaryExpression { UnaryExpressionType: UnaryExpressionType.Negative } u => "-(" + Scalar(u.Expression) + ")",
        _ => throw Unsupported()
    };

    public string Predicate(BooleanExpression expr) => expr switch
    {
        BooleanParenthesisExpression p => "(" + Predicate(p.Expression) + ")",
        BooleanNotExpression n => "NOT (" + Predicate(n.Expression) + ")",
        BooleanBinaryExpression b => "(" + Predicate(b.FirstExpression) +
            (b.BinaryExpressionType == BooleanBinaryExpressionType.And ? " AND " : " OR ") + Predicate(b.SecondExpression) + ")",
        BooleanComparisonExpression c => Scalar(c.FirstExpression) + Comparison(c.ComparisonType) + Scalar(c.SecondExpression),
        BooleanIsNullExpression n => Scalar(n.Expression) + (n.IsNot ? " IS NOT NULL" : " IS NULL"),
        InPredicate { Subquery: null, Values.Count: > 0 } list => Scalar(list.Expression) + (list.NotDefined ? " NOT IN (" : " IN (") +
            string.Join(", ", list.Values.Select(Scalar)) + ")",
        LikePredicate { EscapeExpression: null } like => Scalar(like.FirstExpression) + (like.NotDefined ? " NOT LIKE " : " LIKE ") + Scalar(like.SecondExpression),
        BooleanTernaryExpression t => Scalar(t.FirstExpression) + (t.TernaryExpressionType == BooleanTernaryExpressionType.Between ?
            " BETWEEN " : " NOT BETWEEN ") + Scalar(t.SecondExpression) + " AND " + Scalar(t.ThirdExpression),
        _ => throw Unsupported()
    };

    private static string Comparison(BooleanComparisonType kind) => kind switch
    {
        BooleanComparisonType.Equals => " = ",
        BooleanComparisonType.NotEqualToBrackets or BooleanComparisonType.NotEqualToExclamation => " <> ",
        BooleanComparisonType.GreaterThan => " > ",
        BooleanComparisonType.LessThan => " < ",
        BooleanComparisonType.GreaterThanOrEqualTo => " >= ",
        BooleanComparisonType.LessThanOrEqualTo => " <= ",
        _ => throw Unsupported()
    };
}
