using Microsoft.SqlServer.TransactSql.ScriptDom;
using SqlQueryOptimiser.Core.Analysis;

namespace SqlQueryOptimiser.Infrastructure;

internal sealed record BoundColumn(ReferenceId Reference, string Name);

/// <summary>Only direct comparisons on an unmodified column can supply key bounds.</summary>
internal sealed class PredicateReader(Func<ColumnReferenceExpression, BoundColumn?> resolve,
    Action<ReferenceId, ColumnPredicate> record)
{
    public void Read(BooleanExpression? expression)
    {
        switch (expression)
        {
            case BooleanParenthesisExpression group:
                Read(group.Expression);
                break;
            case BooleanBinaryExpression { BinaryExpressionType: BooleanBinaryExpressionType.And } and:
                Read(and.FirstExpression);
                Read(and.SecondExpression);
                break;
            case BooleanBinaryExpression alternative:
                Mark(alternative, PredicateKind.Unknown, "OR branches need separate analysis");
                break;
            case BooleanComparisonExpression comparison:
                Compare(comparison.FirstExpression, comparison.SecondExpression, comparison.ComparisonType);
                Compare(comparison.SecondExpression, comparison.FirstExpression, comparison.ComparisonType);
                break;
            case BooleanIsNullExpression check:
                Add(check.Expression, check.IsNot ? PredicateKind.Range : PredicateKind.Equality,
                    check.IsNot ? "IS NOT NULL range" : "IS NULL equality");
                break;
            case BooleanTernaryExpression between when between.TernaryExpressionType == BooleanTernaryExpressionType.Between
                    && IsValue(between.SecondExpression) && IsValue(between.ThirdExpression):
                Add(between.FirstExpression, PredicateKind.Range, "BETWEEN range");
                break;
            case InPredicate { NotDefined: false, Subquery: null } list when list.Values.All(IsValue):
                Add(list.Expression, PredicateKind.Equality, "IN equality list");
                break;
            case LikePredicate { NotDefined: false, EscapeExpression: null } like:
                if (like.SecondExpression is not StringLiteral pattern)
                    Add(like.FirstExpression, PredicateKind.Unknown, "LIKE prefix depends on the pattern");
                else if (pattern.Value.StartsWith('%') || pattern.Value.StartsWith('_'))
                    Add(like.FirstExpression, PredicateKind.NonSargable, "leading wildcard prevents a prefix seek");
                else if (pattern.Value.StartsWith('['))
                    Add(like.FirstExpression, PredicateKind.Unknown, "LIKE character class");
                else
                    Add(like.FirstExpression, PredicateKind.Range, "LIKE literal prefix");
                break;
            case not null:
                Mark(expression, PredicateKind.Unknown, "unsupported predicate");
                break;
        }
    }

    private void Compare(ScalarExpression left, ScalarExpression right, BooleanComparisonType op)
    {
        left = Unwrap(left);
        right = Unwrap(right);
        if (left is not ColumnReferenceExpression column)
        {
            Transformed(left);
            return;
        }
        if (op is not (BooleanComparisonType.Equals or BooleanComparisonType.LessThan or
            BooleanComparisonType.LessThanOrEqualTo or BooleanComparisonType.GreaterThan or
            BooleanComparisonType.GreaterThanOrEqualTo))
        {
            Add(left, PredicateKind.Unknown, "comparison may require multiple ranges");
            return;
        }
        if (IsValue(right))
        {
            var equality = op == BooleanComparisonType.Equals;
            Add(left, equality ? PredicateKind.Equality : PredicateKind.Range, equality ? "equality" : "range");
        }
        else if (right is ColumnReferenceExpression other && resolve(other) is { } bound && resolve(column) is { } target)
        {
            if (bound.Reference == target.Reference)
                Add(left, PredicateKind.NonSargable, "comparison depends on the same row");
            else if (op == BooleanComparisonType.Equals)
                Add(left, PredicateKind.Join, "join equality");
            else Add(left, PredicateKind.Unknown, "join range depends on the plan");
        }
        else Add(left, PredicateKind.Unknown, "comparison value requires further analysis");
    }

    private static ScalarExpression Unwrap(ScalarExpression value) =>
        value is ParenthesisExpression nested ? Unwrap(nested.Expression) : value;

    private static bool IsValue(ScalarExpression value) => Unwrap(value) switch
    {
        NullLiteral or DefaultLiteral => false,
        Literal or VariableReference or GlobalVariableExpression => true,
        UnaryExpression unary => IsValue(unary.Expression),
        _ => false
    };

    private void Add(ScalarExpression expression, PredicateKind kind, string detail)
    {
        if (Unwrap(expression) is not ColumnReferenceExpression column)
            Transformed(Unwrap(expression));
        else if (resolve(column) is { } target)
            record(target.Reference, new(target.Name, kind, detail));
    }

    private void Transformed(ScalarExpression expression)
    {
        var detail = expression switch
        {
            FunctionCall fn => $"{fn.FunctionName.Value} wraps the key",
            BinaryExpression => "arithmetic or concatenation changes the key",
            CastCall or ConvertCall => "conversion on the key may change seekability",
            _ => "expression on the key"
        };
        var kind = expression is FunctionCall or BinaryExpression ? PredicateKind.NonSargable : PredicateKind.Unknown;
        Mark(expression, kind, detail);
    }

    private void Mark(TSqlFragment fragment, PredicateKind kind, string detail) =>
        fragment.Accept(new Columns(column => Add(column, kind, detail)));

    private sealed class Columns(Action<ColumnReferenceExpression> add) : TSqlFragmentVisitor
    {
        public override void ExplicitVisit(ColumnReferenceExpression node) => add(node);
        public override void ExplicitVisit(ScalarSubquery node) { }
    }
}
