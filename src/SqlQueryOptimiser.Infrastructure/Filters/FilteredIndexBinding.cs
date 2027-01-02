using Microsoft.SqlServer.TransactSql.ScriptDom;
using SqlQueryOptimiser.Core.Analysis;

namespace SqlQueryOptimiser.Infrastructure;

internal static class FilteredIndexBinding
{
    public static LiteralFilter? Read(BooleanExpression term, string name)
    {
        if (term is BooleanIsNullExpression check && Unwrap(check.Expression) is ColumnReferenceExpression)
            return new(name, check.IsNot ? "IS NOT NULL" : "IS NULL");
        if (term is InPredicate { NotDefined: false, Subquery: null } list &&
            Unwrap(list.Expression) is ColumnReferenceExpression && list.Values.Count > 0)
        {
            var values = list.Values.Select(v => LiteralSql(Unwrap(v))).ToArray();
            if (values.Any(v => v == null)) return null;
            return new(name, "IN", "(" + string.Join(", ", values.Distinct().Order(StringComparer.Ordinal)) + ")");
        }
        if (term is not BooleanComparisonExpression comparison) return null;
        var left = Unwrap(comparison.FirstExpression);
        var right = Unwrap(comparison.SecondExpression);
        var reverse = right is ColumnReferenceExpression;
        if ((reverse ? right : left) is not ColumnReferenceExpression) return null;
        var value = reverse ? left : right;
        var op = comparison.ComparisonType switch
        {
            BooleanComparisonType.Equals => "=",
            BooleanComparisonType.NotEqualToBrackets or BooleanComparisonType.NotEqualToExclamation => "<>",
            BooleanComparisonType.GreaterThan => reverse ? "<" : ">",
            BooleanComparisonType.GreaterThanOrEqualTo => reverse ? "<=" : ">=",
            BooleanComparisonType.LessThan => reverse ? ">" : "<",
            BooleanComparisonType.LessThanOrEqualTo => reverse ? ">=" : "<=",
            _ => null
        };
        var literal = LiteralSql(value);
        return op == null || literal == null ? null : new(name, op, literal);
    }

    private static string? LiteralSql(ScalarExpression value) => value switch
    {
        IntegerLiteral or NumericLiteral => ((Literal)value).Value,
        StringLiteral s => (s.IsNational ? "N" : "") + "'" + s.Value.Replace("'", "''") + "'",
        UnaryExpression { UnaryExpressionType: UnaryExpressionType.Negative, Expression: IntegerLiteral n } => "-" + n.Value,
        _ => null
    };

    private static ScalarExpression Unwrap(ScalarExpression value) =>
        value is ParenthesisExpression group ? Unwrap(group.Expression) : value;

    public static IndexMetadata Bind(IndexMetadata index, ObjectMetadata table, LiteralFilter[] facts, StringComparer comparer)
    {
        if (index.FilterPredicate == null) return index;
        var unmatched = index with { MatchedFilter = [] };
        if (facts.Length == 0 || index.IsDisabled) return unmatched;
        using var input = new StringReader(index.FilterPredicate);
        var filter = new TSql170Parser(true).ParseBooleanExpression(input, out var errors);
        if (errors.Count != 0 || filter == null) return unmatched;
        var matched = new List<LiteralFilter>();
        foreach (var term in AccessConditions.Terms(filter))
        {
            var column = term switch
            {
                BooleanIsNullExpression check => Unwrap(check.Expression) as ColumnReferenceExpression,
                InPredicate list => Unwrap(list.Expression) as ColumnReferenceExpression,
                BooleanComparisonExpression c => Unwrap(c.FirstExpression) as ColumnReferenceExpression ??
                    Unwrap(c.SecondExpression) as ColumnReferenceExpression,
                _ => null
            };
            if (column?.MultiPartIdentifier?.Identifiers is not [var id]) return unmatched;
            var metadata = table.Columns.FirstOrDefault(c => comparer.Equals(c.Name, id.Value));
            if (metadata == null || Read(term, metadata.Name) is not { } condition ||
                !facts.Any(f => f == condition || (condition.Operator == "IS NOT NULL" ||
                    metadata.SqlType is "int" or "bigint" or "smallint" or "tinyint" or "bit") && f.Implies(condition)))
                return unmatched;
            matched.Add(condition);
        }
        return index with { MatchedFilter = matched };
    }
}
